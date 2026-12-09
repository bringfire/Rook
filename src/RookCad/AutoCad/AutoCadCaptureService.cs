using System;
using System.Drawing.Imaging;
using System.IO;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadCaptureService
    {
        private static readonly TimeSpan CaptureTimeout = TimeSpan.FromMilliseconds(10000);
        private readonly AutoCadApiDispatcher dispatcher;

        public AutoCadCaptureService(AutoCadApiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public CadApiResponse Capture(CadCaptureRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteCapture(request),
                    CaptureTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out capturing AutoCAD preview image: {ex.Message}",
                    503);
            }
        }

        private static CadApiResponse ExecuteCapture(CadCaptureRequest request)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error,
                requireActive: true))
            {
                return error!;
            }

            var activeLayout = LayoutManager.Current.CurrentLayout ?? "Model";
            var tileMode = doc!.Database.TileMode;

            if (!string.IsNullOrWhiteSpace(request.Layout) &&
                !string.Equals(activeLayout, request.Layout!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.LayoutNotActive,
                    $"Requested layout '{request.Layout}' is not active (active layout is '{activeLayout}'). " +
                    "RookCAD /cad/capture is read-only and does not switch tabs.",
                    409);
            }

            using var bitmap = DocumentExtension.CapturePreviewImage(
                doc,
                (uint)request.Width,
                (uint)request.Height);
            if (bitmap == null)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InternalError,
                    "AutoCAD DocumentExtension.CapturePreviewImage returned null.",
                    500);
            }

            var captureDir = Path.Combine(Path.GetTempPath(), "rook", "cad_captures");
            Directory.CreateDirectory(captureDir);
            var fileName = $"cad_capture_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.png";
            var filePath = Path.Combine(captureDir, fileName);
            bitmap.Save(filePath, ImageFormat.Png);

            return CadApiResponse.Ok(new CadCaptureResponse
            {
                FilePath = filePath,
                Width = bitmap.Width,
                Height = bitmap.Height,
                Format = "png",
                ActiveLayout = activeLayout,
                TileMode = tileMode,
                DocumentKey = docSummary!.DocumentKey,
                DocumentName = docSummary.Name,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                Message = "AutoCAD preview captured to PNG file.",
            });
        }
    }
}
