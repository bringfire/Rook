using System;
using System.Text.Json.Serialization;
using Rook.GhMedia.Client;

namespace Rook.GhMedia.Tokens
{
    public enum CameraProjection
    {
        Perspective = 0,
        TwoPoint = 1,
        Parallel = 2,
    }

    public readonly record struct Vec3(double X, double Y, double Z)
    {
        public double LengthSquared => X * X + Y * Y + Z * Z;
        public double Length => Math.Sqrt(LengthSquared);

        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Vec3 operator -(Vec3 a) => new(-a.X, -a.Y, -a.Z);
        public static Vec3 operator *(Vec3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator *(double s, Vec3 a) => new(a.X * s, a.Y * s, a.Z * s);
        public static Vec3 operator /(Vec3 a, double s) => new(a.X / s, a.Y / s, a.Z / s);

        public double Dot(Vec3 other) => X * other.X + Y * other.Y + Z * other.Z;

        public Vec3 Cross(Vec3 other) => new(
            Y * other.Z - Z * other.Y,
            Z * other.X - X * other.Z,
            X * other.Y - Y * other.X);

        public bool TryUnitize(out Vec3 unit)
        {
            var len = Length;
            if (!double.IsFinite(len) || len <= 1e-12)
            {
                unit = default;
                return false;
            }
            unit = this / len;
            return true;
        }
    }

    /// <summary>
    /// Canonical detached camera specification separating the resolved optical frame
    /// (used identically for rendering and quantized hashing) from optional display metadata.
    /// </summary>
    public sealed record CameraToken
    {
        public string Projection { get; init; }
        public double LocationX { get; init; }
        public double LocationY { get; init; }
        public double LocationZ { get; init; }
        public double DirectionX { get; init; }
        public double DirectionY { get; init; }
        public double DirectionZ { get; init; }
        public double UpX { get; init; }
        public double UpY { get; init; }
        public double UpZ { get; init; }
        public double FrustumLeft { get; init; }
        public double FrustumRight { get; init; }
        public double FrustumBottom { get; init; }
        public double FrustumTop { get; init; }
        public double FrustumNear { get; init; }
        public double FrustumFar { get; init; }
        public double AxialTargetDistance { get; init; }
        public double LensMm { get; init; }
        public string Hash { get; init; }

        // Display/editorial metadata excluded from Hash so camera rename or aim-target
        // display annotation does not trigger unnecessary downstream renders.
        public double? AimTargetX { get; init; }
        public double? AimTargetY { get; init; }
        public double? AimTargetZ { get; init; }
        public string? Name { get; init; }

        [JsonIgnore]
        public Vec3 Location => new(LocationX, LocationY, LocationZ);

        [JsonIgnore]
        public Vec3 Direction => new(DirectionX, DirectionY, DirectionZ);

        [JsonIgnore]
        public Vec3 Up => new(UpX, UpY, UpZ);

        [JsonIgnore]
        public Vec3? AimTarget => AimTargetX.HasValue && AimTargetY.HasValue && AimTargetZ.HasValue
            ? new Vec3(AimTargetX.Value, AimTargetY.Value, AimTargetZ.Value)
            : null;

        [JsonIgnore]
        public double ReferenceAspect => (FrustumRight - FrustumLeft) / (FrustumTop - FrustumBottom);

        [JsonIgnore]
        public CameraProjection ProjectionKind => ParseProjection(Projection);

        [JsonConstructor]
        public CameraToken(
            string projection,
            double locationX, double locationY, double locationZ,
            double directionX, double directionY, double directionZ,
            double upX, double upY, double upZ,
            double frustumLeft, double frustumRight, double frustumBottom, double frustumTop,
            double frustumNear, double frustumFar,
            double axialTargetDistance,
            double lensMm,
            string hash,
            double? aimTargetX = null,
            double? aimTargetY = null,
            double? aimTargetZ = null,
            string? name = null)
        {
            Projection = projection;
            LocationX = locationX;
            LocationY = locationY;
            LocationZ = locationZ;
            DirectionX = directionX;
            DirectionY = directionY;
            DirectionZ = directionZ;
            UpX = upX;
            UpY = upY;
            UpZ = upZ;
            FrustumLeft = frustumLeft;
            FrustumRight = frustumRight;
            FrustumBottom = frustumBottom;
            FrustumTop = frustumTop;
            FrustumNear = frustumNear;
            FrustumFar = frustumFar;
            AxialTargetDistance = axialTargetDistance;
            LensMm = lensMm;
            Hash = hash;
            AimTargetX = aimTargetX;
            AimTargetY = aimTargetY;
            AimTargetZ = aimTargetZ;
            Name = name;
        }

        public static string ProjectionToWire(CameraProjection projection) => projection switch
        {
            CameraProjection.Perspective => "perspective",
            CameraProjection.TwoPoint => "two_point",
            CameraProjection.Parallel => "parallel",
            _ => throw new ArgumentOutOfRangeException(nameof(projection), projection, "Unknown camera projection."),
        };

        public static CameraProjection ParseProjection(string? projection)
        {
            return projection?.Trim().ToLowerInvariant() switch
            {
                "perspective" => CameraProjection.Perspective,
                "two_point" => CameraProjection.TwoPoint,
                "parallel" => CameraProjection.Parallel,
                _ => throw new ArgumentException($"Unsupported camera projection '{projection}'.", nameof(projection)),
            };
        }

        public static CameraToken Create(
            CameraProjection projection,
            Vec3 location,
            Vec3 direction,
            Vec3 up,
            double frustumLeft,
            double frustumRight,
            double frustumBottom,
            double frustumTop,
            double frustumNear,
            double frustumFar,
            double axialTargetDistance,
            double lensMm,
            Vec3? aimTarget = null,
            string? name = null)
        {
            ValidateFinite(location, nameof(location));
            ValidateFinite(direction, nameof(direction));
            ValidateFinite(up, nameof(up));
            if (aimTarget.HasValue)
                ValidateFinite(aimTarget.Value, nameof(aimTarget));

            if (!direction.TryUnitize(out var unitDir))
                throw new ArgumentException("Camera direction must be non-zero.", nameof(direction));
            if (!up.TryUnitize(out var unitUp))
                throw new ArgumentException("Camera up vector must be non-zero.", nameof(up));
            if (unitDir.Cross(unitUp).Length <= 1e-6)
                throw new ArgumentException("Camera direction and up vectors cannot be collinear.", nameof(up));

            if (!double.IsFinite(frustumLeft) || !double.IsFinite(frustumRight) || !(frustumLeft < frustumRight))
                throw new ArgumentException("Camera frustum requires left < right.");
            if (!double.IsFinite(frustumBottom) || !double.IsFinite(frustumTop) || !(frustumBottom < frustumTop))
                throw new ArgumentException("Camera frustum requires bottom < top.");
            if (!double.IsFinite(frustumNear) || !double.IsFinite(frustumFar) || !(frustumNear > 0.0) || !(frustumNear < frustumFar))
                throw new ArgumentException("Camera frustum requires 0 < near < far.");
            if (!double.IsFinite(axialTargetDistance) || !(axialTargetDistance > 0.0))
                throw new ArgumentException("AxialTargetDistance must be positive and finite.", nameof(axialTargetDistance));
            if (!double.IsFinite(lensMm) || !(lensMm > 0.0))
                throw new ArgumentException("LensMm must be positive and finite.", nameof(lensMm));

            var wireProj = ProjectionToWire(projection);

            // Quantize through the canonical 7-significant-digit formatter so rendered optics
            // and the content-addressable camera hash match without clipping-plane rounding drift.
            double qLx = RecipeHasher.QuantizeCanonicalDouble(location.X);
            double qLy = RecipeHasher.QuantizeCanonicalDouble(location.Y);
            double qLz = RecipeHasher.QuantizeCanonicalDouble(location.Z);
            double qDx = RecipeHasher.QuantizeCanonicalDouble(unitDir.X);
            double qDy = RecipeHasher.QuantizeCanonicalDouble(unitDir.Y);
            double qDz = RecipeHasher.QuantizeCanonicalDouble(unitDir.Z);
            double qUx = RecipeHasher.QuantizeCanonicalDouble(unitUp.X);
            double qUy = RecipeHasher.QuantizeCanonicalDouble(unitUp.Y);
            double qUz = RecipeHasher.QuantizeCanonicalDouble(unitUp.Z);
            double qN = RecipeHasher.QuantizeCanonicalDouble(frustumNear);
            double qF = RecipeHasher.QuantizeCanonicalDouble(frustumFar);
            double qL, qR, qB, qT;
            if (projection == CameraProjection.Parallel)
            {
                qL = RecipeHasher.QuantizeCanonicalDouble(frustumLeft);
                qR = RecipeHasher.QuantizeCanonicalDouble(frustumRight);
                qB = RecipeHasher.QuantizeCanonicalDouble(frustumBottom);
                qT = RecipeHasher.QuantizeCanonicalDouble(frustumTop);
            }
            else
            {
                // Canonicalize perspective/two-point frustum tangents BEFORE multiplying by near
                // so changing auto-computed near/far planes cannot alter left/near .. top/near.
                double tanL = RecipeHasher.QuantizeCanonicalDouble(frustumLeft / frustumNear);
                double tanR = RecipeHasher.QuantizeCanonicalDouble(frustumRight / frustumNear);
                double tanB = RecipeHasher.QuantizeCanonicalDouble(frustumBottom / frustumNear);
                double tanT = RecipeHasher.QuantizeCanonicalDouble(frustumTop / frustumNear);
                qL = tanL * qN;
                qR = tanR * qN;
                qB = tanB * qN;
                qT = tanT * qN;
            }
            double qTarget = RecipeHasher.QuantizeCanonicalDouble(axialTargetDistance);
            double qLens = RecipeHasher.QuantizeCanonicalDouble(lensMm);

            if (!(qL < qR) || !(qB < qT) || !(qN > 0.0) || !(qN < qF))
                throw new ArgumentException("Quantized camera frustum collapsed; increase frustum separation.");

            var hash = RecipeHasher.ComputeAppliedCameraHash(
                wireProj,
                qLx, qLy, qLz,
                qDx, qDy, qDz,
                qUx, qUy, qUz,
                qL, qR, qB, qT, qN, qF);

            return new CameraToken(
                wireProj,
                qLx, qLy, qLz,
                qDx, qDy, qDz,
                qUx, qUy, qUz,
                qL, qR, qB, qT, qN, qF,
                qTarget,
                qLens,
                hash,
                aimTarget?.X,
                aimTarget?.Y,
                aimTarget?.Z,
                string.IsNullOrWhiteSpace(name) ? null : name.Trim());
        }

        public CameraSpecDto ToCameraSpecDto() => new(
            Projection: Projection,
            Location: new[] { LocationX, LocationY, LocationZ },
            Direction: new[] { DirectionX, DirectionY, DirectionZ },
            Up: new[] { UpX, UpY, UpZ },
            Frustum: new[] { FrustumLeft, FrustumRight, FrustumBottom, FrustumTop, FrustumNear, FrustumFar },
            AxialTargetDistance: AxialTargetDistance,
            LensMm: LensMm);

        private static void ValidateFinite(Vec3 v, string paramName)
        {
            if (!double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z))
                throw new ArgumentException($"Vector/point {paramName} must have finite coordinates.", paramName);
        }
    }
}
