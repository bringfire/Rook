using System;
using System.Reflection;
using System.Threading;

namespace Rook.GhMedia.Camera
{
    /// <summary>
    /// Coordinates Grasshopper camera-rig preview suppression across both local
    /// Rook.GhMedia capture batches and external HTTP/MCP captures executed through
    /// Rook.Handlers.ViewportHandler (DrawToBitmap / CaptureToBitmap).
    /// </summary>
    public static class CameraPreviewSuppressor
    {
        private static int _localDepth;
        private static int _resolvedHostField;
        private static FieldInfo? _hostActiveCaptureField;

        public static event Action? SuppressionReleased;

        public static bool IsSuppressed
            => Volatile.Read(ref _localDepth) > 0 || ReadHostActiveCaptureCount() > 0;

        public static IDisposable Enter()
        {
            Interlocked.Increment(ref _localDepth);
            return new Scope();
        }

        private static int ReadHostActiveCaptureCount()
        {
            var field = GetHostActiveCaptureField();
            if (field == null) return 0;
            try
            {
                return field.GetValue(null) is int count ? count : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static FieldInfo? GetHostActiveCaptureField()
        {
            if (Volatile.Read(ref _resolvedHostField) != 0)
                return _hostActiveCaptureField;

            FieldInfo? found = null;
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var vpType = asm.GetType("Rook.Handlers.ViewportHandler", throwOnError: false);
                    if (vpType == null) continue;
                    var f = vpType.GetField("ActiveCaptureCount", BindingFlags.Public | BindingFlags.Static);
                    if (f != null && f.FieldType == typeof(int))
                    {
                        found = f;
                        break;
                    }
                }
            }
            catch
            {
            }

            if (found != null)
            {
                _hostActiveCaptureField = found;
                Volatile.Write(ref _resolvedHostField, 1);
            }
            return _hostActiveCaptureField;
        }

        private sealed class Scope : IDisposable
        {
            private int _disposed;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (Interlocked.Decrement(ref _localDepth) == 0)
                    {
                        try { SuppressionReleased?.Invoke(); } catch { }
                    }
                }
            }
        }
    }
}
