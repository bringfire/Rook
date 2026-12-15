#nullable enable
using System;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Rook.Handlers
{
    internal sealed class CameraOverrideSpec
    {
        public string Projection { get; }
        public int ProjectionKind { get; }
        public double[] Location { get; }
        public double[] Direction { get; }
        public double[] Up { get; }
        public double[] Frustum { get; }
        public double AxialTargetDistance { get; }
        public double LensMm { get; }

        public CameraOverrideSpec(
            string projection,
            int projectionKind,
            double[] location,
            double[] direction,
            double[] up,
            double[] frustum,
            double axialTargetDistance,
            double lensMm)
        {
            Projection = projection;
            ProjectionKind = projectionKind;
            Location = location;
            Direction = direction;
            Up = up;
            Frustum = frustum;
            AxialTargetDistance = axialTargetDistance;
            LensMm = lensMm;
        }
    }

    internal static class CameraOverrideHelper
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetModuleHandleExW(uint dwFlags, string lpModuleName, out IntPtr phModule);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetViewportNoHistoryDelegate(
            uint docSerial,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? viewportIdUtf8,
            int projectionKind,
            [In] double[] location,
            [In] double[] direction,
            [In] double[] up,
            [In] double[] frustum,
            double axialTargetDistance,
            double lensMm,
            int hasTarget,
            [In] double[] target);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SetViewportNoHistoryWithSnapshotDelegate(
            ulong snapshotHandle,
            uint docSerial,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? viewportIdUtf8,
            int projectionKind,
            [In] double[] location,
            [In] double[] direction,
            [In] double[] up,
            [In] double[] frustum,
            double axialTargetDistance,
            double lensMm,
            int hasTarget,
            [In] double[] target);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate ulong PushViewportSnapshotNoHistoryDelegate(
            uint docSerial,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? viewportIdUtf8);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int PopViewportSnapshotNoHistoryDelegate(ulong handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void DiscardViewportSnapshotDelegate(ulong handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void AcknowledgeViewportRecoveryDelegate(ulong handle);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int GetVisibleDocumentBoundingBoxDelegate(
            uint docSerial,
            [Out] double[] minOut,
            [Out] double[] maxOut);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int CaptureDetachedRgbDelegate(
            uint docSerial,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? hostViewportIdUtf8,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? displayModeIdUtf8,
            int width,
            int height,
            int projectionKind,
            [In] double[] location,
            [In] double[] direction,
            [In] double[] up,
            [In] double[] frustum,
            double axialTargetDistance,
            double lensMm,
            [MarshalAs(UnmanagedType.LPWStr)] string outPngPath,
            out double outClipNear,
            out double outClipFar,
            [Out] byte[] outHashBuf,
            int outHashBufLen);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int CaptureViewportWithDisplayModeDelegate(
            uint docSerial,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? hostViewportIdUtf8,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? displayModeIdUtf8,
            int width,
            int height,
            int expandFrustumToAspect,
            [MarshalAs(UnmanagedType.LPWStr)] string outPngPath);

        private static readonly object NativeSync = new();
        private static SetViewportNoHistoryDelegate? _cachedSetViewportNoHistory;
        private static SetViewportNoHistoryWithSnapshotDelegate? _cachedSetViewportNoHistoryWithSnapshot;
        private static PushViewportSnapshotNoHistoryDelegate? _cachedPushSnapshot;
        private static PopViewportSnapshotNoHistoryDelegate? _cachedPopSnapshot;
        private static DiscardViewportSnapshotDelegate? _cachedDiscardSnapshot;
        private static AcknowledgeViewportRecoveryDelegate? _cachedAckRecovery;
        private static GetVisibleDocumentBoundingBoxDelegate? _cachedGetVisibleBounds;
        private static CaptureDetachedRgbDelegate? _cachedCaptureDetachedRgb;
        private static CaptureViewportWithDisplayModeDelegate? _cachedCaptureViewportWithDisplayMode;

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

        internal static bool TryParseCameraOverride(
            JsonElement element,
            out CameraOverrideSpec? spec,
            out string? error)
        {
            spec = null;
            error = null;

            if (element.ValueKind != JsonValueKind.Object)
            {
                error = "camera must be a JSON object.";
                return false;
            }

            if (!element.TryGetProperty("projection", out var projEl) || projEl.ValueKind != JsonValueKind.String)
            {
                error = "camera.projection must be a string.";
                return false;
            }

            var proj = (projEl.GetString() ?? string.Empty).Trim().ToLowerInvariant();
            int projKind;
            switch (proj)
            {
                case "perspective":
                    projKind = 0;
                    break;
                case "two_point":
                    projKind = 1;
                    break;
                case "parallel":
                    projKind = 2;
                    break;
                default:
                    error = "camera.projection must be 'perspective', 'two_point', or 'parallel'.";
                    return false;
            }

            if (!TryReadFiniteDoubleArray(element, "location", 3, out var loc, out error)
                || !TryReadFiniteDoubleArray(element, "direction", 3, out var dir, out error)
                || !TryReadFiniteDoubleArray(element, "up", 3, out var up, out error)
                || !TryReadFiniteDoubleArray(element, "frustum", 6, out var frustum, out error))
            {
                return false;
            }

            if (!TryNormalizeVector(dir[0], dir[1], dir[2], out var dx, out var dy, out var dz)
                || !TryNormalizeVector(up[0], up[1], up[2], out var ux, out var uy, out var uz)
                || CrossLength(dx, dy, dz, ux, uy, uz) <= 1e-6)
            {
                error = "camera direction and up vectors must be non-zero and non-collinear.";
                return false;
            }

            if (!(frustum[0] < frustum[1])
                || !(frustum[2] < frustum[3])
                || !(frustum[4] > 0.0)
                || !(frustum[4] < frustum[5]))
            {
                error = "camera.frustum requires left < right, bottom < top, and 0 < near < far.";
                return false;
            }

            if (!element.TryGetProperty("axial_target_distance", out var targetEl)
                || targetEl.ValueKind != JsonValueKind.Number
                || !targetEl.TryGetDouble(out var axialDist)
                || !IsFinite(axialDist)
                || !(axialDist > 0.0))
            {
                error = "camera.axial_target_distance must be a positive finite number.";
                return false;
            }

            if (!element.TryGetProperty("lens_mm", out var lensEl)
                || lensEl.ValueKind != JsonValueKind.Number
                || !lensEl.TryGetDouble(out var lensMm)
                || !IsFinite(lensMm)
                || !(lensMm > 0.0))
            {
                error = "camera.lens_mm must be a positive finite number.";
                return false;
            }

            spec = new CameraOverrideSpec(
                proj,
                projKind,
                loc,
                new[] { dx, dy, dz },
                new[] { ux, uy, uz },
                frustum,
                axialDist,
                lensMm);
            return true;
        }

        private static bool TryReadFiniteDoubleArray(
            JsonElement obj,
            string key,
            int expectedLength,
            out double[] result,
            out string? error)
        {
            result = Array.Empty<double>();
            error = null;

            if (!obj.TryGetProperty(key, out var arrEl)
                || arrEl.ValueKind != JsonValueKind.Array
                || arrEl.GetArrayLength() != expectedLength)
            {
                error = $"camera.{key} must be a numeric array of length {expectedLength}.";
                return false;
            }

            var buf = new double[expectedLength];
            int idx = 0;
            foreach (var item in arrEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out var v) || !IsFinite(v))
                {
                    error = $"camera.{key} entries must be finite numbers.";
                    return false;
                }
                buf[idx++] = v;
            }

            result = buf;
            return true;
        }

        internal static void AdaptFrustumToAspect(
            double left, double right, double bottom, double top,
            int width, int height,
            out double outLeft, out double outRight, out double outBottom, out double outTop)
        {
            double aspect = width / (double)height;
            double w0 = right - left;
            double h0 = top - bottom;
            double cx = 0.5 * (left + right);
            double cy = 0.5 * (bottom + top);

            double s = Math.Min(w0, h0);
            double w = s * Math.Max(1.0, aspect);
            double h = s * Math.Max(1.0, 1.0 / aspect);

            outLeft = cx - 0.5 * w;
            outRight = cx + 0.5 * w;
            outBottom = cy - 0.5 * h;
            outTop = cy + 0.5 * h;
        }

        internal static bool TrySetCameraBasis(ViewportInfo vpInfo, Vector3d dir, Vector3d up)
        {
            if (vpInfo == null) return false;
            var curDir = vpInfo.CameraDirection;
            var curUp = vpInfo.CameraUp;
            if (curDir.Unitize() && curUp.Unitize() && Math.Abs(Vector3d.Multiply(dir, curUp)) > 0.9)
            {
                var safeUp = Vector3d.CrossProduct(curDir, dir);
                if (!safeUp.Unitize())
                {
                    safeUp = Vector3d.CrossProduct(curDir, Math.Abs(curDir.X) < 0.9 ? Vector3d.XAxis : Vector3d.YAxis);
                    safeUp.Unitize();
                }
                if (!vpInfo.SetCameraUp(safeUp))
                    return false;
            }
            return vpInfo.SetCameraDirection(dir) && vpInfo.SetCameraUp(up);
        }

        internal static ViewportInfo BuildClippedViewportInfo(
            RhinoDoc doc,
            CameraOverrideSpec spec,
            int width,
            int height,
            out double clipNear,
            out double clipFar)
        {
            AdaptFrustumToAspect(
                spec.Frustum[0], spec.Frustum[1], spec.Frustum[2], spec.Frustum[3],
                width, height,
                out var l, out var r, out var b, out var t);

            var n0 = spec.Frustum[4];
            var f0 = spec.Frustum[5];
            var dir = new Vector3d(spec.Direction[0], spec.Direction[1], spec.Direction[2]);
            var up = new Vector3d(spec.Up[0], spec.Up[1], spec.Up[2]);
            dir.Unitize();
            up.Unitize();

            var loc = new Point3d(spec.Location[0], spec.Location[1], spec.Location[2]);
            var vpInfo = new ViewportInfo();
            vpInfo.ScreenPort = new Rectangle(0, 0, width, height);

            if (!vpInfo.SetCameraLocation(loc)
                || !TrySetCameraBasis(vpInfo, dir, up)
                || !vpInfo.SetFrustum(l, r, b, t, n0, f0))
            {
                throw new InvalidOperationException("Failed priming camera override onto ViewportInfo.");
            }

            bool projOk = spec.ProjectionKind switch
            {
                1 => vpInfo.ChangeToTwoPointPerspectiveProjection(spec.AxialTargetDistance, up, spec.LensMm),
                2 => vpInfo.ChangeToParallelProjection(false),
                _ => vpInfo.ChangeToPerspectiveProjection(spec.AxialTargetDistance, false, spec.LensMm),
            };

            if (!projOk
                || !vpInfo.SetCameraLocation(loc)
                || !TrySetCameraBasis(vpInfo, dir, up)
                || !vpInfo.SetFrustum(l, r, b, t, n0, f0))
            {
                throw new InvalidOperationException("Failed applying camera override onto ViewportInfo.");
            }

            // Shared clipping bounds policy: use shared native CRhinoDoc::BoundingBox(false, true, true)
            // so page-space objects + custom render meshes match depth & GH mask paths identically.
            double minNear = Math.Max(1e-3, 1e-4 * spec.AxialTargetDistance);
            if (!TryGetVisibleDocumentBoundingBox(doc.RuntimeSerialNumber, out var bDoc))
                bDoc = doc.Objects.BoundingBoxVisible;
            double resolvedNear = minNear;
            double resolvedFar = Math.Max(minNear * 1000.0, spec.AxialTargetDistance * 10.0);
            if (bDoc.IsValid
                && vpInfo.GetBoundingBoxDepth(bDoc, out var bbNear, out var bbFar)
                && bbFar > 0.0)
            {
                resolvedNear = bbNear > minNear ? Math.Max(minNear, bbNear * 0.99) : minNear;
                resolvedFar = Math.Max(bbFar * 1.01, resolvedNear * 1.05);
                if (!(resolvedNear < resolvedFar))
                    resolvedFar = resolvedNear * 1.05;
            }

            if (!vpInfo.SetFrustumNearFar(resolvedNear, resolvedFar) || !vpInfo.IsValidCamera || !vpInfo.IsValidFrustum)
                throw new InvalidOperationException("Failed fitting frustum clipping planes to document bounds.");

            vpInfo.ScreenPort = new Rectangle(0, 0, width, height);
            clipNear = vpInfo.FrustumNear;
            clipFar = vpInfo.FrustumFar;
            return vpInfo;
        }

        private static long RoundHalfToEvenInt64(double x)
        {
            double fl = Math.Floor(x);
            double frac = x - fl;
            long i = (long)fl;
            if (frac > 0.5 || (frac == 0.5 && (i & 1L) != 0))
                i++;
            return i;
        }

        internal static string FormatCanonicalDouble(double value)
        {
            if (!IsFinite(value))
                throw new ArgumentException("Camera numeric value must be finite.", nameof(value));

            if (Math.Abs(value) < 1e-12 || value == 0.0)
                return "0.000000e+00";

            bool neg = value < 0.0;
            double a = Math.Abs(value);
            int exp = (int)Math.Floor(Math.Log10(a));
            long mant = RoundHalfToEvenInt64(a * Math.Pow(10.0, 6 - exp));
            if (mant >= 10000000L)
            {
                exp++;
                mant = 1000000L;
            }
            else if (mant < 1000000L)
            {
                exp--;
                mant = RoundHalfToEvenInt64(a * Math.Pow(10.0, 6 - exp));
                if (mant >= 10000000L)
                {
                    exp++;
                    mant = 1000000L;
                }
            }

            long lead = mant / 1000000L;
            long frac = mant % 1000000L;
            int absExp = Math.Abs(exp);
            var sb = new StringBuilder(16);
            if (neg) sb.Append('-');
            sb.Append((char)('0' + lead)).Append('.');
            long div = 100000L;
            for (int i = 0; i < 6; i++)
            {
                sb.Append((char)('0' + ((frac / div) % 10L)));
                div /= 10L;
            }
            sb.Append('e').Append(exp >= 0 ? '+' : '-');
            if (absExp < 10)
                sb.Append('0').Append((char)('0' + absExp));
            else
                sb.Append(absExp.ToString(CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        internal static string ComputeAppliedCameraHash(ViewportInfo vpInfo)
        {
            string proj = vpInfo.IsTwoPointPerspectiveProjection
                ? "two_point"
                : (vpInfo.IsParallelProjection ? "parallel" : "perspective");

            var loc = vpInfo.CameraLocation;
            var dir = vpInfo.CameraDirection;
            var up = vpInfo.CameraUp;
            return ComputeAppliedCameraHash(
                proj,
                loc.X, loc.Y, loc.Z,
                dir.X, dir.Y, dir.Z,
                up.X, up.Y, up.Z,
                vpInfo.FrustumLeft,
                vpInfo.FrustumRight,
                vpInfo.FrustumBottom,
                vpInfo.FrustumTop,
                vpInfo.FrustumNear,
                vpInfo.FrustumFar);
        }

        internal static string ComputeAppliedCameraHash(
            string projection,
            double lx, double ly, double lz,
            double dx, double dy, double dz,
            double ux, double uy, double uz,
            double left, double right, double bottom, double top, double near, double far)
        {
            if (string.IsNullOrWhiteSpace(projection))
                throw new ArgumentException("Projection must be non-empty.", nameof(projection));
            if (!TryNormalizeVector(dx, dy, dz, out var udx, out var udy, out var udz)
                || !TryNormalizeVector(ux, uy, uz, out var uux, out var uuy, out var uuz))
                throw new ArgumentException("Camera direction and up vectors must be non-zero.");

            var normProj = projection.Trim().ToLowerInvariant();
            double fl, fr, fb, ft;
            if (normProj == "parallel")
            {
                fl = left;
                fr = right;
                fb = bottom;
                ft = top;
            }
            else
            {
                if (!IsFinite(near) || !(near > 0.0))
                    throw new ArgumentOutOfRangeException(nameof(near), near, "Perspective frustum near plane must be finite and positive.");
                fl = left / near;
                fr = right / near;
                fb = bottom / near;
                ft = top / near;
            }

            _ = far;

            var canonical =
                $"cam_v2|{normProj}|" +
                $"{FormatCanonicalDouble(lx)},{FormatCanonicalDouble(ly)},{FormatCanonicalDouble(lz)}|" +
                $"{FormatCanonicalDouble(udx)},{FormatCanonicalDouble(udy)},{FormatCanonicalDouble(udz)}|" +
                $"{FormatCanonicalDouble(uux)},{FormatCanonicalDouble(uuy)},{FormatCanonicalDouble(uuz)}|" +
                $"{FormatCanonicalDouble(fl)},{FormatCanonicalDouble(fr)},{FormatCanonicalDouble(fb)},{FormatCanonicalDouble(ft)}";

            var bytes = Encoding.UTF8.GetBytes(canonical);
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(bytes);
            return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static bool TryNormalizeVector(
            double x, double y, double z,
            out double ux, out double uy, out double uz)
        {
            ux = uy = uz = 0.0;
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z))
                return false;
            double len = Math.Sqrt(x * x + y * y + z * z);
            if (!IsFinite(len) || len <= 1e-12)
                return false;
            ux = x / len;
            uy = y / len;
            uz = z / len;
            return true;
        }

        private static double CrossLength(
            double ax, double ay, double az,
            double bx, double by, double bz)
        {
            double cx = ay * bz - az * by;
            double cy = az * bx - ax * bz;
            double cz = ax * by - ay * bx;
            return Math.Sqrt(cx * cx + cy * cy + cz * cz);
        }

        internal static bool TrySetViewportNoHistory(
            uint docSerial,
            string? viewportId,
            ViewportInfo vpInfo,
            Point3d? target,
            out string? error)
        {
            error = null;
            var fn = ResolveNativeSetter(out error);
            if (fn == null)
                return false;

            if (!PrepareNativeViewportArgs(
                    vpInfo, target,
                    out var projKind, out var locArr, out var dirArr, out var upArr,
                    out var frustumArr, out var axialDist, out var lens, out var targetArr))
            {
                error = "Failed preparing camera projection arguments.";
                return false;
            }

            int rc = fn(
                docSerial,
                viewportId,
                projKind,
                locArr,
                dirArr,
                upArr,
                frustumArr,
                axialDist,
                lens,
                target.HasValue ? 1 : 0,
                targetArr);

            if (rc == -2)
            {
                error = "Target viewport or layout detail projection/camera is locked.";
                return false;
            }
            if (rc != 1)
            {
                error = "RookNative_SetViewportNoHistory failed applying camera projection without history.";
                return false;
            }
            return true;
        }

        internal static bool TrySetViewportNoHistoryWithSnapshot(
            ulong snapshotHandle,
            uint docSerial,
            string? viewportId,
            ViewportInfo vpInfo,
            Point3d? target,
            out string? error)
        {
            error = null;
            if (snapshotHandle == 0)
            {
                error = "Snapshot handle must be non-zero for temporary live viewport mutation.";
                return false;
            }

            var fn = ResolveNativeSetterWithSnapshot(out error);
            if (fn == null)
                return false;

            if (!PrepareNativeViewportArgs(
                    vpInfo, target,
                    out var projKind, out var locArr, out var dirArr, out var upArr,
                    out var frustumArr, out var axialDist, out var lens, out var targetArr))
            {
                error = "Failed preparing camera projection arguments.";
                return false;
            }

            int rc = fn(
                snapshotHandle,
                docSerial,
                viewportId,
                projKind,
                locArr,
                dirArr,
                upArr,
                frustumArr,
                axialDist,
                lens,
                target.HasValue ? 1 : 0,
                targetArr);

            if (rc != 1)
            {
                error = "RookNative_SetViewportNoHistoryWithSnapshot failed applying camera projection without history.";
                return false;
            }
            return true;
        }

        private static bool PrepareNativeViewportArgs(
            ViewportInfo vpInfo,
            Point3d? target,
            out int projKind,
            out double[] locArr,
            out double[] dirArr,
            out double[] upArr,
            out double[] frustumArr,
            out double axialDist,
            out double lens,
            out double[] targetArr)
        {
            projKind = vpInfo.IsTwoPointPerspectiveProjection
                ? 1
                : (vpInfo.IsParallelProjection ? 2 : 0);
            var loc = vpInfo.CameraLocation;
            var dir = vpInfo.CameraDirection;
            var up = vpInfo.CameraUp;
            dir.Unitize();
            up.Unitize();

            lens = IsFinite(vpInfo.Camera35mmLensLength) && vpInfo.Camera35mmLensLength > 0.0
                ? vpInfo.Camera35mmLensLength
                : 50.0;
            axialDist = target.HasValue
                ? Vector3d.Multiply(target.Value - loc, dir)
                : 0.0;
            if (!IsFinite(axialDist) || axialDist <= 1e-6)
                axialDist = Math.Max(1e-3, 0.5 * (vpInfo.FrustumNear + vpInfo.FrustumFar));

            locArr = new[] { loc.X, loc.Y, loc.Z };
            dirArr = new[] { dir.X, dir.Y, dir.Z };
            upArr = new[] { up.X, up.Y, up.Z };
            frustumArr = new[]
            {
                vpInfo.FrustumLeft,
                vpInfo.FrustumRight,
                vpInfo.FrustumBottom,
                vpInfo.FrustumTop,
                vpInfo.FrustumNear,
                vpInfo.FrustumFar,
            };
            targetArr = target.HasValue
                ? new[] { target.Value.X, target.Value.Y, target.Value.Z }
                : new[] { 0.0, 0.0, 0.0 };
            return true;
        }

        internal static bool TryResolveTargetViewport(
            RhinoDoc doc,
            string? viewId,
            out Rhino.Display.RhinoView? view,
            out Rhino.Display.RhinoViewport? viewport)
            => TryResolveTargetViewport(doc, viewId, out view, out viewport, out _);

        internal static bool TryResolveTargetViewport(
            RhinoDoc doc,
            string? viewId,
            out Rhino.Display.RhinoView? view,
            out Rhino.Display.RhinoViewport? viewport,
            out Rhino.DocObjects.DetailViewObject? detailObject)
        {
            view = null;
            viewport = null;
            detailObject = null;

            if (string.IsNullOrWhiteSpace(viewId))
            {
                view = doc.Views.ActiveView;
                viewport = view?.ActiveViewport;
                if (view is Rhino.Display.RhinoPageView activePage && !activePage.PageIsActive)
                    detailObject = activePage.ActiveDetail;
                return view != null && viewport != null;
            }

            var trimmed = viewId!.Trim();
            if (uint.TryParse(trimmed, out var serial))
            {
                foreach (var v in doc.Views)
                {
                    if (v != null && v.RuntimeSerialNumber == serial)
                    {
                        view = v;
                        viewport = v.ActiveViewport;
                        if (v is Rhino.Display.RhinoPageView page && !page.PageIsActive)
                            detailObject = page.ActiveDetail;
                        return true;
                    }
                }
            }

            if (Guid.TryParse(trimmed, out var vpGuid) && vpGuid != Guid.Empty)
            {
                foreach (var v in doc.Views)
                {
                    if (v == null) continue;

                    if (v is Rhino.Display.RhinoPageView page)
                    {
                        var details = page.GetDetailViews();
                        if (details != null)
                        {
                            foreach (var detail in details)
                            {
                                if (detail != null && (detail.Id == vpGuid || detail.Viewport?.Id == vpGuid))
                                {
                                    view = page;
                                    viewport = detail.Id == vpGuid && page.ActiveDetailId == detail.Id
                                        ? page.ActiveViewport
                                        : detail.Viewport;
                                    detailObject = detail;
                                    return viewport != null;
                                }
                            }
                        }

                        if (page.MainViewport.Id == vpGuid)
                        {
                            view = page;
                            viewport = page.MainViewport;
                            detailObject = null;
                            return true;
                        }
                    }
                    else if (v.ActiveViewport.Id == vpGuid || v.MainViewport.Id == vpGuid)
                    {
                        view = v;
                        viewport = v.ActiveViewport.Id == vpGuid ? v.ActiveViewport : v.MainViewport;
                        detailObject = null;
                        return true;
                    }
                }
            }

            return false;
        }

        internal static bool TryActivateAndReacquireTargetViewport(
            Rhino.Display.RhinoView view,
            Rhino.Display.RhinoViewport initialViewport,
            Rhino.DocObjects.DetailViewObject? detailObject,
            out Rhino.Display.RhinoViewport liveViewport,
            out bool activeDetailChanged,
            out string? error)
        {
            liveViewport = initialViewport;
            activeDetailChanged = false;
            error = null;

            if (view is not Rhino.Display.RhinoPageView page)
                return true;

            if (detailObject != null)
            {
                if (page.ActiveDetailId != detailObject.Id)
                {
                    if (!page.SetActiveDetail(detailObject.Id))
                    {
                        error = "Failed activating pinned layout detail viewport.";
                        return false;
                    }
                    activeDetailChanged = true;
                }

                var activeVp = page.ActiveViewport;
                if (page.ActiveDetailId != detailObject.Id || activeVp == null)
                {
                    error = "Activated layout detail viewport could not be verified.";
                    return false;
                }

                liveViewport = activeVp;
                return true;
            }

            if (!page.PageIsActive)
            {
                page.SetPageAsActive();
                activeDetailChanged = true;
            }
            liveViewport = page.MainViewport;
            return true;
        }

        internal static bool TryPushViewportSnapshotNoHistory(
            uint docSerial,
            string? viewportId,
            out ulong handle,
            out string? error)
        {
            handle = 0;
            error = null;
            var fn = ResolveNativePushSnapshot(out error);
            if (fn == null)
                return false;

            handle = fn(docSerial, viewportId);
            if (handle == 0)
            {
                error = "RookNative_PushViewportSnapshotNoHistory failed capturing viewport state.";
                return false;
            }
            return true;
        }

        internal static bool TryGetVisibleDocumentBoundingBox(uint docSerial, out BoundingBox box)
        {
            box = BoundingBox.Empty;
            var fn = ResolveNativeGetVisibleDocumentBoundingBox(out var moduleLoaded, out var error);
            if (fn == null)
            {
                if (!moduleLoaded)
                    return false;
                throw new InvalidOperationException(
                    error ?? "Loaded RookNative.rhp is missing RookNative_GetVisibleDocumentBoundingBox.");
            }

            var minOut = new double[3];
            var maxOut = new double[3];
            int rc = fn(docSerial, minOut, maxOut);
            if (rc == 1)
            {
                box = new BoundingBox(
                    new Point3d(minOut[0], minOut[1], minOut[2]),
                    new Point3d(maxOut[0], maxOut[1], maxOut[2]));
                return true;
            }
            if (rc == -1)
            {
                box = BoundingBox.Empty;
                return true;
            }
            throw new InvalidOperationException(
                "RookNative_GetVisibleDocumentBoundingBox failed querying visible document bounds on the Rhino main thread.");
        }

        internal static bool TryRestorePageDetailFocus(
            Rhino.Display.RhinoPageView pageView,
            bool savedPageWasActive,
            Guid savedActiveDetailId,
            out string? error)
        {
            error = null;
            try
            {
                if (savedPageWasActive)
                {
                    pageView.SetPageAsActive();
                    if (!pageView.PageIsActive)
                    {
                        error = "Failed restoring page-level active focus on layout view after capture.";
                        return false;
                    }
                    return true;
                }

                if (savedActiveDetailId != Guid.Empty)
                {
                    if (!pageView.SetActiveDetail(savedActiveDetailId) || pageView.ActiveDetailId != savedActiveDetailId)
                    {
                        error = "Failed restoring previously active layout detail focus after capture.";
                        return false;
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed restoring layout detail focus after capture: {ex.Message}";
                return false;
            }
        }

        internal static bool IsDetachedProjectionAccepted(
            bool setProjectionOk,
            bool modeMatches,
            string? expectedCameraHash,
            string? actualCameraHash)
            => setProjectionOk
                && modeMatches
                && !string.IsNullOrEmpty(expectedCameraHash)
                && string.Equals(expectedCameraHash, actualCameraHash, StringComparison.OrdinalIgnoreCase);

        internal static int PopViewportSnapshotNoHistory(ulong handle)
        {
            if (handle == 0) return -1;
            var fn = ResolveNativePopSnapshot();
            return fn != null ? fn(handle) : 0;
        }

        internal static bool TryPopViewportSnapshotNoHistory(ulong handle)
            => PopViewportSnapshotNoHistory(handle) == 1;

        internal static void TryDiscardViewportSnapshot(ulong handle)
        {
            if (handle == 0) return;
            try
            {
                var fn = ResolveNativeDiscardSnapshot();
                fn?.Invoke(handle);
            }
            catch
            {
            }
        }

        internal static void TryAcknowledgeViewportRecovery(ulong handle)
        {
            if (handle == 0) return;
            try
            {
                var fn = ResolveNativeAcknowledgeRecovery();
                fn?.Invoke(handle);
            }
            catch
            {
            }
        }

        private static PushViewportSnapshotNoHistoryDelegate? ResolveNativePushSnapshot(out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedPushSnapshot != null)
                    return _cachedPushSnapshot;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_PushViewportSnapshotNoHistory");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_PushViewportSnapshotNoHistory export is missing from loaded RookNative.rhp.";
                    return null;
                }

                _cachedPushSnapshot = Marshal.GetDelegateForFunctionPointer<PushViewportSnapshotNoHistoryDelegate>(proc);
                return _cachedPushSnapshot;
            }
        }

        private static PopViewportSnapshotNoHistoryDelegate? ResolveNativePopSnapshot()
        {
            lock (NativeSync)
            {
                if (_cachedPopSnapshot != null)
                    return _cachedPopSnapshot;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_PopViewportSnapshotNoHistory");
                if (proc == IntPtr.Zero)
                    return null;

                _cachedPopSnapshot = Marshal.GetDelegateForFunctionPointer<PopViewportSnapshotNoHistoryDelegate>(proc);
                return _cachedPopSnapshot;
            }
        }

        private static SetViewportNoHistoryDelegate? ResolveNativeSetter(out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedSetViewportNoHistory != null)
                    return _cachedSetViewportNoHistory;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_SetViewportNoHistory");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_SetViewportNoHistory export is missing from loaded RookNative.rhp.";
                    return null;
                }

                _cachedSetViewportNoHistory = Marshal.GetDelegateForFunctionPointer<SetViewportNoHistoryDelegate>(proc);
                return _cachedSetViewportNoHistory;
            }
        }

        private static SetViewportNoHistoryWithSnapshotDelegate? ResolveNativeSetterWithSnapshot(out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedSetViewportNoHistoryWithSnapshot != null)
                    return _cachedSetViewportNoHistoryWithSnapshot;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_SetViewportNoHistoryWithSnapshot");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_SetViewportNoHistoryWithSnapshot export is missing from loaded RookNative.rhp.";
                    return null;
                }

                _cachedSetViewportNoHistoryWithSnapshot = Marshal.GetDelegateForFunctionPointer<SetViewportNoHistoryWithSnapshotDelegate>(proc);
                return _cachedSetViewportNoHistoryWithSnapshot;
            }
        }

        private static DiscardViewportSnapshotDelegate? ResolveNativeDiscardSnapshot()
        {
            lock (NativeSync)
            {
                if (_cachedDiscardSnapshot != null)
                    return _cachedDiscardSnapshot;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_DiscardViewportSnapshot");
                if (proc == IntPtr.Zero)
                    return null;

                _cachedDiscardSnapshot = Marshal.GetDelegateForFunctionPointer<DiscardViewportSnapshotDelegate>(proc);
                return _cachedDiscardSnapshot;
            }
        }

        private static AcknowledgeViewportRecoveryDelegate? ResolveNativeAcknowledgeRecovery()
        {
            lock (NativeSync)
            {
                if (_cachedAckRecovery != null)
                    return _cachedAckRecovery;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_AcknowledgeViewportRecovery");
                if (proc == IntPtr.Zero)
                    return null;

                _cachedAckRecovery = Marshal.GetDelegateForFunctionPointer<AcknowledgeViewportRecoveryDelegate>(proc);
                return _cachedAckRecovery;
            }
        }

        private static GetVisibleDocumentBoundingBoxDelegate? ResolveNativeGetVisibleDocumentBoundingBox(
            out bool moduleLoaded,
            out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedGetVisibleBounds != null)
                {
                    moduleLoaded = true;
                    return _cachedGetVisibleBounds;
                }

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    moduleLoaded = false;
                    return null;
                }

                moduleLoaded = true;
                var proc = GetProcAddress(module, "RookNative_GetVisibleDocumentBoundingBox");
                if (proc == IntPtr.Zero)
                {
                    error = "Loaded RookNative.rhp is missing RookNative_GetVisibleDocumentBoundingBox; deploy matching RookNative binary.";
                    return null;
                }

                _cachedGetVisibleBounds = Marshal.GetDelegateForFunctionPointer<GetVisibleDocumentBoundingBoxDelegate>(proc);
                return _cachedGetVisibleBounds;
            }
        }

        internal static bool TryCaptureDetachedRgb(
            uint docSerial,
            string? hostViewportId,
            Guid? displayModeId,
            CameraOverrideSpec spec,
            int width,
            int height,
            string outPngPath,
            out double clipNear,
            out double clipFar,
            out string? appliedCameraHash,
            out string? error)
        {
            clipNear = 0.0;
            clipFar = 0.0;
            appliedCameraHash = null;
            error = null;

            var fn = ResolveNativeCaptureDetachedRgb(out error);
            if (fn == null)
                return false;

            var modeIdStr = displayModeId.HasValue && displayModeId.Value != Guid.Empty
                ? displayModeId.Value.ToString("D")
                : null;
            var hashBuf = new byte[128];

            int rc = fn(
                docSerial,
                hostViewportId,
                modeIdStr,
                width,
                height,
                spec.ProjectionKind,
                spec.Location,
                spec.Direction,
                spec.Up,
                spec.Frustum,
                spec.AxialTargetDistance,
                spec.LensMm,
                outPngPath,
                out clipNear,
                out clipFar,
                hashBuf,
                hashBuf.Length);

            if (rc == 1)
            {
                int zeroIdx = Array.IndexOf(hashBuf, (byte)0);
                int len = zeroIdx >= 0 ? zeroIdx : hashBuf.Length;
                appliedCameraHash = Encoding.ASCII.GetString(hashBuf, 0, len);
                if (string.IsNullOrEmpty(appliedCameraHash))
                {
                    error = "Native detached RGB capture omitted applied_camera_hash.";
                    return false;
                }
                return true;
            }

            error = rc == -1
                ? "Requested detached RGB host viewport or layout detail is unavailable."
                : "RookNative_CaptureDetachedRgb failed drawing detached viewport.";
            return false;
        }

        private static CaptureDetachedRgbDelegate? ResolveNativeCaptureDetachedRgb(out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedCaptureDetachedRgb != null)
                    return _cachedCaptureDetachedRgb;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_CaptureDetachedRgb");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_CaptureDetachedRgb export is missing from loaded RookNative.rhp.";
                    return null;
                }

                _cachedCaptureDetachedRgb = Marshal.GetDelegateForFunctionPointer<CaptureDetachedRgbDelegate>(proc);
                return _cachedCaptureDetachedRgb;
            }
        }

        internal static bool TryCaptureViewportWithDisplayMode(
            uint docSerial,
            string? hostViewportId,
            Guid? displayModeId,
            int width,
            int height,
            bool expandFrustumToAspect,
            string outPngPath,
            out string? error)
        {
            error = null;

            var fn = ResolveNativeCaptureViewportWithDisplayMode(out error);
            if (fn == null)
                return false;

            var modeIdStr = displayModeId.HasValue && displayModeId.Value != Guid.Empty
                ? displayModeId.Value.ToString("D")
                : null;

            int rc = fn(
                docSerial,
                hostViewportId,
                modeIdStr,
                width,
                height,
                expandFrustumToAspect ? 1 : 0,
                outPngPath);

            if (rc == 1)
                return true;

            error = rc == -1
                ? "Requested detached RGB host viewport or layout detail is unavailable."
                : "RookNative_CaptureViewportWithDisplayMode failed drawing detached viewport.";
            return false;
        }

        private static CaptureViewportWithDisplayModeDelegate? ResolveNativeCaptureViewportWithDisplayMode(out string? error)
        {
            error = null;
            lock (NativeSync)
            {
                if (_cachedCaptureViewportWithDisplayMode != null)
                    return _cachedCaptureViewportWithDisplayMode;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_CaptureViewportWithDisplayMode");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_CaptureViewportWithDisplayMode export is missing from loaded RookNative.rhp.";
                    return null;
                }

                _cachedCaptureViewportWithDisplayMode = Marshal.GetDelegateForFunctionPointer<CaptureViewportWithDisplayModeDelegate>(proc);
                return _cachedCaptureViewportWithDisplayMode;
            }
        }
    }
}
