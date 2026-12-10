using System;
using System.Collections.Generic;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Camera
{
    /// <summary>
    /// Pure Rhino-independent camera optics, Horster-parity authoring rules,
    /// OpenNURBS aspect adaptation, and frustum wireframe generation.
    /// </summary>
    public static class CameraMath
    {
        // Rhino / OpenNURBS maps 35mm lens length onto a 24mm minimum-dimension
        // film gate (12.0mm half-radius at 1:1 aspect).
        public const double FilmGateHeightMm = 24.0;
        public const double FilmGateHalfMm = 12.0;
        public const double MinLensMm = 1.0;
        public const double MaxLensMm = 500.0;

        public readonly record struct CameraFrame(Vec3 Right, Vec3 Up, Vec3 Forward);

        public readonly record struct FrustumExtents(double Left, double Right, double Bottom, double Top);

        public readonly record struct WireSegment(Vec3 A, Vec3 B);

        public static CameraFrame ComputeRightHandedFrame(
            Vec3 eye,
            Vec3 aimPoint,
            Vec3? explicitUp = null,
            double rollDegrees = 0.0)
        {
            var delta = aimPoint - eye;
            var dist = delta.Length;
            if (!double.IsFinite(dist) || dist <= 1e-6)
                throw new ArgumentException("Camera location and LookAt target must be separated by more than 1e-6.");

            if (!double.IsFinite(rollDegrees))
                throw new ArgumentException("Camera roll must be finite.", nameof(rollDegrees));

            var forward = delta / dist;
            var upCandidate = ResolveNonCollinearUp(forward, explicitUp);

            if (!forward.Cross(upCandidate).TryUnitize(out var right0))
                throw new ArgumentException("Unable to construct camera right axis from direction and up.");
            if (!right0.Cross(forward).TryUnitize(out var up0))
                throw new ArgumentException("Unable to construct camera up axis.");

            // Positive clockwise roll looking along +Forward: Right turns toward -Up, Up turns toward +Right.
            var rad = rollDegrees * (Math.PI / 180.0);
            var c = Math.Cos(rad);
            var s = Math.Sin(rad);
            var right = (right0 * c - up0 * s);
            var up = (right0 * s + up0 * c);

            if (!right.TryUnitize(out right) || !up.TryUnitize(out up))
                throw new InvalidOperationException("Rolled camera axes failed normalization.");

            return new CameraFrame(right, up, forward);
        }

        public static CameraToken AuthorCamera(
            Vec3 eye,
            Vec3 aimPoint,
            CameraProjection projection,
            double lensMm = 50.0,
            Vec3? explicitUp = null,
            double rollDegrees = 0.0,
            double? parallelWidth = null,
            string? name = null)
        {
            if (!double.IsFinite(lensMm) || lensMm < MinLensMm || lensMm > MaxLensMm)
                throw new ArgumentOutOfRangeException(nameof(lensMm), lensMm, $"LensMm must be in [{MinLensMm}, {MaxLensMm}].");

            var delta = aimPoint - eye;
            var d = delta.Length;
            if (!double.IsFinite(d) || d <= 1e-6)
                throw new ArgumentException("Camera Location and LookAt cannot coincide.");

            var near = Math.Max(1e-3, 1e-4 * d);
            var far = Math.Max(near * 100.0, d * 10.0);

            if (projection == CameraProjection.TwoPoint)
            {
                var f = delta / d;
                if (Math.Abs(f.Z) >= 0.9999)
                    throw new ArgumentException("Two-point perspective cannot look straight up or straight down.");
                if (Math.Abs(rollDegrees) > 1e-4)
                    throw new ArgumentException("Two-point perspective requires zero roll.");

                var horiz = new Vec3(delta.X, delta.Y, 0.0);
                if (!horiz.TryUnitize(out var fHoriz))
                    throw new ArgumentException("Two-point perspective requires nonzero horizontal aim component.");

                var dHoriz = delta.Dot(fHoriz);
                if (dHoriz <= 1e-6)
                    throw new ArgumentException("Two-point perspective horizontal aim distance is too small.");

                var half = near * (FilmGateHalfMm / lensMm);
                var shiftY = near * (delta.Z / dHoriz);

                return CameraToken.Create(
                    CameraProjection.TwoPoint,
                    location: eye,
                    direction: fHoriz,
                    up: new Vec3(0.0, 0.0, 1.0),
                    frustumLeft: -half,
                    frustumRight: half,
                    frustumBottom: -half + shiftY,
                    frustumTop: half + shiftY,
                    frustumNear: near,
                    frustumFar: far,
                    axialTargetDistance: dHoriz,
                    lensMm: lensMm,
                    aimTarget: aimPoint,
                    name: name);
            }

            var frame = ComputeRightHandedFrame(eye, aimPoint, explicitUp, rollDegrees);
            if (projection == CameraProjection.Parallel)
            {
                double widthPar;
                if (parallelWidth.HasValue)
                {
                    if (!double.IsFinite(parallelWidth.Value) || parallelWidth.Value <= 0.0)
                        throw new ArgumentOutOfRangeException(nameof(parallelWidth), "ParallelWidth must be positive when provided.");
                    widthPar = parallelWidth.Value;
                }
                else
                {
                    widthPar = d * (FilmGateHeightMm / lensMm);
                }

                var half = 0.5 * widthPar;
                return CameraToken.Create(
                    CameraProjection.Parallel,
                    location: eye,
                    direction: frame.Forward,
                    up: frame.Up,
                    frustumLeft: -half,
                    frustumRight: half,
                    frustumBottom: -half,
                    frustumTop: half,
                    frustumNear: near,
                    frustumFar: far,
                    axialTargetDistance: d,
                    lensMm: lensMm,
                    aimTarget: aimPoint,
                    name: name);
            }

            // Perspective (1:1 reference aspect using Rhino's 12mm film half-height gate).
            var halfPersp = near * (FilmGateHalfMm / lensMm);
            return CameraToken.Create(
                CameraProjection.Perspective,
                location: eye,
                direction: frame.Forward,
                up: frame.Up,
                frustumLeft: -halfPersp,
                frustumRight: halfPersp,
                frustumBottom: -halfPersp,
                frustumTop: halfPersp,
                frustumNear: near,
                frustumFar: far,
                axialTargetDistance: d,
                lensMm: lensMm,
                aimTarget: aimPoint,
                name: name);
        }

        /// <summary>
        /// Exact OpenNURBS <c>ON_Viewport::SetFrustumAspect</c> minimum-dimension rule
        /// preserving frustum center (cx, cy).
        /// </summary>
        public static FrustumExtents AdaptFrustumToAspect(
            double left,
            double right,
            double bottom,
            double top,
            int width,
            int height)
        {
            if (width <= 0 || height <= 0)
                throw new ArgumentOutOfRangeException(nameof(width), "Capture dimensions must be positive.");
            if (!(left < right) || !(bottom < top))
                throw new ArgumentException("Invalid frustum bounds.");

            var aspect = width / (double)height;
            var w0 = right - left;
            var h0 = top - bottom;
            var cx = 0.5 * (left + right);
            var cy = 0.5 * (bottom + top);

            var s = Math.Min(w0, h0);
            var w = s * Math.Max(1.0, aspect);
            var h = s * Math.Max(1.0, 1.0 / aspect);

            return new FrustumExtents(
                cx - 0.5 * w,
                cx + 0.5 * w,
                cy - 0.5 * h,
                cy + 0.5 * h);
        }

        /// <summary>
        /// Matches OpenNURBS <c>ON_Viewport::TargetDistance(true)</c>: returns projected
        /// target distance when positive, otherwise <c>0.5 * (near + far)</c>.
        /// </summary>
        public static double ComputeTargetDistance(
            Vec3 eye,
            Vec3 unitDir,
            Vec3? targetPoint,
            double near,
            double far)
        {
            if (targetPoint.HasValue)
            {
                var proj = (targetPoint.Value - eye).Dot(unitDir);
                if (double.IsFinite(proj) && proj > 1e-6)
                    return proj;
            }

            return 0.5 * (near + far);
        }

        /// <summary>
        /// Builds 3D wireframe frustum segments in world coordinates for viewport preview.
        /// </summary>
        public static IReadOnlyList<WireSegment> BuildFrustumWireframeSegments(
            CameraToken token,
            double previewDepth,
            int outputWidth = 1,
            int outputHeight = 1)
        {
            if (token == null) throw new ArgumentNullException(nameof(token));

            var depth = previewDepth > 0.0 && double.IsFinite(previewDepth)
                ? previewDepth
                : token.AxialTargetDistance;

            var dir = token.Direction;
            var up = token.Up;
            if (!dir.Cross(up).TryUnitize(out var right))
                return Array.Empty<WireSegment>();

            var adapted = AdaptFrustumToAspect(
                token.FrustumLeft,
                token.FrustumRight,
                token.FrustumBottom,
                token.FrustumTop,
                Math.Max(1, outputWidth),
                Math.Max(1, outputHeight));

            var scaleFar = token.ProjectionKind == CameraProjection.Parallel
                ? 1.0
                : depth / token.FrustumNear;
            var nearDist = Math.Min(token.FrustumNear, depth * 0.25);
            var scaleNear = token.ProjectionKind == CameraProjection.Parallel
                ? 1.0
                : nearDist / token.FrustumNear;

            Vec3 CornerAt(double zDist, double xCoord, double yCoord)
                => token.Location + dir * zDist + right * xCoord + up * yCoord;

            var f0 = CornerAt(depth, adapted.Left * scaleFar, adapted.Bottom * scaleFar);
            var f1 = CornerAt(depth, adapted.Right * scaleFar, adapted.Bottom * scaleFar);
            var f2 = CornerAt(depth, adapted.Right * scaleFar, adapted.Top * scaleFar);
            var f3 = CornerAt(depth, adapted.Left * scaleFar, adapted.Top * scaleFar);

            var n0 = CornerAt(token.ProjectionKind == CameraProjection.Parallel ? 0.0 : nearDist, adapted.Left * scaleNear, adapted.Bottom * scaleNear);
            var n1 = CornerAt(token.ProjectionKind == CameraProjection.Parallel ? 0.0 : nearDist, adapted.Right * scaleNear, adapted.Bottom * scaleNear);
            var n2 = CornerAt(token.ProjectionKind == CameraProjection.Parallel ? 0.0 : nearDist, adapted.Right * scaleNear, adapted.Top * scaleNear);
            var n3 = CornerAt(token.ProjectionKind == CameraProjection.Parallel ? 0.0 : nearDist, adapted.Left * scaleNear, adapted.Top * scaleNear);

            var segs = new List<WireSegment>(16)
            {
                // Far rectangle
                new(f0, f1), new(f1, f2), new(f2, f3), new(f3, f0),
                // Near rectangle
                new(n0, n1), new(n1, n2), new(n2, n3), new(n3, n0),
                // Side rails
                new(n0, f0), new(n1, f1), new(n2, f2), new(n3, f3),
            };

            if (token.ProjectionKind != CameraProjection.Parallel)
            {
                segs.Add(new(token.Location, n0));
                segs.Add(new(token.Location, n1));
                segs.Add(new(token.Location, n2));
                segs.Add(new(token.Location, n3));
            }

            // Up tick marker above top-mid of far plane for instant orientation read.
            var topMid = 0.5 * (f2 + f3);
            var upTick = topMid + up * (0.15 * (adapted.Top - adapted.Bottom) * scaleFar);
            segs.Add(new(topMid, upTick));

            return segs;
        }

        private static Vec3 ResolveNonCollinearUp(Vec3 unitForward, Vec3? explicitUp)
        {
            if (explicitUp.HasValue
                && double.IsFinite(explicitUp.Value.X)
                && double.IsFinite(explicitUp.Value.Y)
                && double.IsFinite(explicitUp.Value.Z)
                && explicitUp.Value.TryUnitize(out var u)
                && unitForward.Cross(u).Length >= 1e-6)
            {
                return u;
            }

            return Math.Abs(unitForward.Z) < 0.999
                ? new Vec3(0.0, 0.0, 1.0)
                : new Vec3(0.0, 1.0, 0.0);
        }

        public static bool IsLiveDriveCompatibleWithLocks(
            CameraToken requested,
            bool lockedProjection,
            bool locLocked,
            Vec3 currentLoc,
            bool dirLocked,
            Vec3 currentDir,
            bool upLocked,
            Vec3 currentUp,
            bool lrSymLocked,
            bool tbSymLocked,
            out string? reason)
        {
            if (requested == null) throw new ArgumentNullException(nameof(requested));
            reason = null;

            if (lockedProjection)
            {
                reason = "target viewport projection is locked";
                return false;
            }

            if (locLocked)
            {
                if (Math.Abs(requested.LocationX - currentLoc.X) > 1e-6 + 5.1e-7 * Math.Abs(currentLoc.X)
                    || Math.Abs(requested.LocationY - currentLoc.Y) > 1e-6 + 5.1e-7 * Math.Abs(currentLoc.Y)
                    || Math.Abs(requested.LocationZ - currentLoc.Z) > 1e-6 + 5.1e-7 * Math.Abs(currentLoc.Z))
                {
                    reason = "target viewport camera location is locked";
                    return false;
                }
            }

            if (dirLocked)
            {
                if (!requested.Direction.TryUnitize(out var reqDir)
                    || !currentDir.TryUnitize(out var curDir)
                    || reqDir.Dot(curDir) < 1.0 - 1e-6)
                {
                    reason = "target viewport camera direction is locked";
                    return false;
                }
            }

            if (upLocked)
            {
                if (!requested.Up.TryUnitize(out var reqUp)
                    || !currentUp.TryUnitize(out var curUp)
                    || reqUp.Dot(curUp) < 1.0 - 1e-6)
                {
                    reason = "target viewport camera up axis is locked";
                    return false;
                }
            }

            if (lrSymLocked)
            {
                double lrWidth = Math.Abs(requested.FrustumRight - requested.FrustumLeft);
                if (Math.Abs(requested.FrustumLeft + requested.FrustumRight) > 1e-6 * (1.0 + lrWidth))
                {
                    reason = "target viewport frustum left/right symmetry is locked";
                    return false;
                }
            }

            if (tbSymLocked)
            {
                if (requested.ProjectionKind == CameraProjection.TwoPoint)
                {
                    reason = "two-point perspective is incompatible with locked top/bottom frustum symmetry";
                    return false;
                }

                double tbHeight = Math.Abs(requested.FrustumTop - requested.FrustumBottom);
                if (Math.Abs(requested.FrustumBottom + requested.FrustumTop) > 1e-6 * (1.0 + tbHeight))
                {
                    reason = "target viewport frustum top/bottom symmetry is locked";
                    return false;
                }
            }

            if (requested.ProjectionKind == CameraProjection.Perspective && upLocked && lrSymLocked && !tbSymLocked)
            {
                reason = "regular perspective is incompatible with locked up axis and left/right symmetry (two-point locks)";
                return false;
            }

            return true;
        }
    }
}
