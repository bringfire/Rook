using System;
using System.Runtime.InteropServices;
using System.Threading;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Camera
{
    /// <summary>
    /// Resolves <c>RookNative_SetViewportNoHistory</c> in loaded <c>RookNative.rhp</c>
    /// so <c>LiveDrive</c> and live-restore calls never pollute Rhino's UndoView stack
    /// and preserves independent target points.
    /// </summary>
    internal static class NativeViewportBridge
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
        private delegate int GetVisibleDocumentBoundingBoxDelegate(
            uint docSerial,
            [Out] double[] minOut,
            [Out] double[] maxOut);

        private static readonly object Sync = new();
        private static SetViewportNoHistoryDelegate? _cachedSetter;
        private static GetVisibleDocumentBoundingBoxDelegate? _cachedBoundsGetter;
        private static int _liveDriveWriteDepth;

        public static bool IsWritingLiveDrive => Volatile.Read(ref _liveDriveWriteDepth) > 0;

        public static event Action<uint, Guid>? LiveDriveSettled;

        public static IDisposable EnterLiveDriveWrite()
        {
            Interlocked.Increment(ref _liveDriveWriteDepth);
            return new WriteScope();
        }

        public static void NotifyLiveDriveSettled(uint docSerial, Guid viewportId)
        {
            try
            {
                LiveDriveSettled?.Invoke(docSerial, viewportId);
            }
            catch
            {
            }
        }

        public static bool TryApplyCameraNoHistory(
            uint docSerial,
            string? viewportId,
            CameraToken token,
            out string? error)
        {
            if (token == null) throw new ArgumentNullException(nameof(token));

            var targetArr = token.AimTarget is { } aim
                ? new[] { aim.X, aim.Y, aim.Z }
                : new[] { 0.0, 0.0, 0.0 };

            return TryInvokeNative(
                docSerial,
                viewportId,
                (int)token.ProjectionKind,
                new[] { token.LocationX, token.LocationY, token.LocationZ },
                new[] { token.DirectionX, token.DirectionY, token.DirectionZ },
                new[] { token.UpX, token.UpY, token.UpZ },
                new[]
                {
                    token.FrustumLeft,
                    token.FrustumRight,
                    token.FrustumBottom,
                    token.FrustumTop,
                    token.FrustumNear,
                    token.FrustumFar,
                },
                token.AxialTargetDistance,
                token.LensMm,
                token.AimTarget.HasValue ? 1 : 0,
                targetArr,
                out error);
        }

        public static bool TryApplyViewportInfoNoHistory(
            uint docSerial,
            string? viewportId,
            ViewportInfo vpInfo,
            Point3d? target,
            out string? error)
        {
            if (vpInfo == null) throw new ArgumentNullException(nameof(vpInfo));

            int projKind = vpInfo.IsTwoPointPerspectiveProjection
                ? 1
                : (vpInfo.IsParallelProjection ? 2 : 0);

            var loc = vpInfo.CameraLocation;
            var dir = vpInfo.CameraDirection;
            var up = vpInfo.CameraUp;
            dir.Unitize();
            up.Unitize();

            double lens = double.IsFinite(vpInfo.Camera35mmLensLength) && vpInfo.Camera35mmLensLength > 0.0
                ? vpInfo.Camera35mmLensLength
                : 50.0;
            double axialDist = target.HasValue
                ? (target.Value - loc) * dir
                : 0.0;
            if (!double.IsFinite(axialDist) || axialDist <= 1e-6)
                axialDist = Math.Max(1e-3, 0.5 * (vpInfo.FrustumNear + vpInfo.FrustumFar));

            var targetArr = target.HasValue
                ? new[] { target.Value.X, target.Value.Y, target.Value.Z }
                : new[] { 0.0, 0.0, 0.0 };

            return TryInvokeNative(
                docSerial,
                viewportId,
                projKind,
                new[] { loc.X, loc.Y, loc.Z },
                new[] { dir.X, dir.Y, dir.Z },
                new[] { up.X, up.Y, up.Z },
                new[]
                {
                    vpInfo.FrustumLeft,
                    vpInfo.FrustumRight,
                    vpInfo.FrustumBottom,
                    vpInfo.FrustumTop,
                    vpInfo.FrustumNear,
                    vpInfo.FrustumFar,
                },
                axialDist,
                lens,
                target.HasValue ? 1 : 0,
                targetArr,
                out error);
        }

        private static bool TryInvokeNative(
            uint docSerial,
            string? viewportId,
            int projKind,
            double[] loc,
            double[] dir,
            double[] up,
            double[] frustum,
            double axialDist,
            double lensMm,
            int hasTarget,
            double[] target,
            out string? error)
        {
            var fn = ResolveNativeSetter(out error);
            if (fn == null)
                return false;

            int rc = fn(
                docSerial,
                viewportId,
                projKind,
                loc,
                dir,
                up,
                frustum,
                axialDist,
                lensMm,
                hasTarget,
                target);

            if (rc == -2)
            {
                error = "LiveDrive skipped: target viewport or detail projection/camera is locked.";
                return false;
            }
            if (rc != 1)
            {
                error = "RookNative_SetViewportNoHistory failed applying viewport state without UndoView history.";
                return false;
            }
            return true;
        }

        private static SetViewportNoHistoryDelegate? ResolveNativeSetter(out string? error)
        {
            error = null;
            lock (Sync)
            {
                if (_cachedSetter != null)
                    return _cachedSetter;

                const uint GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT = 0x00000002;
                if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT, "RookNative.rhp", out var module)
                    || module == IntPtr.Zero)
                {
                    error = "RookNative.rhp is not loaded in this Rhino process.";
                    return null;
                }

                var proc = GetProcAddress(module, "RookNative_SetViewportNoHistory");
                if (proc == IntPtr.Zero)
                {
                    error = "RookNative_SetViewportNoHistory export is missing from loaded RookNative.rhp. Deploy latest RookNative.";
                    return null;
                }

                _cachedSetter = Marshal.GetDelegateForFunctionPointer<SetViewportNoHistoryDelegate>(proc);
                return _cachedSetter;
            }
        }

        public static bool TryGetVisibleDocumentBoundingBox(uint docSerial, out BoundingBox box)
        {
            box = BoundingBox.Empty;
            var fn = ResolveNativeBoundsGetter(out var moduleLoaded, out var error);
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

        private static GetVisibleDocumentBoundingBoxDelegate? ResolveNativeBoundsGetter(
            out bool moduleLoaded,
            out string? error)
        {
            error = null;
            lock (Sync)
            {
                if (_cachedBoundsGetter != null)
                {
                    moduleLoaded = true;
                    return _cachedBoundsGetter;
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

                _cachedBoundsGetter = Marshal.GetDelegateForFunctionPointer<GetVisibleDocumentBoundingBoxDelegate>(proc);
                return _cachedBoundsGetter;
            }
        }

        private sealed class WriteScope : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Decrement(ref _liveDriveWriteDepth);
            }
        }
    }
}
