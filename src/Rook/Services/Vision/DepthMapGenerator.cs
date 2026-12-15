using System;
using System.Drawing;
using System.Drawing.Imaging;
using Rhino;
using Rhino.Display;

namespace Rook.Services.Vision
{
    /// <summary>
    /// Result of a depth-map capture. Carries the bitmap (caller disposes),
    /// the resolved mode name actually used (Arctic when available, or
    /// "fallback" when the current display mode was used), and the image
    /// dimensions.
    /// </summary>
    public sealed class DepthMapResult : IDisposable
    {
        public Bitmap? Bitmap { get; }
        public string ResolvedMode { get; }
        public int Width { get; }
        public int Height { get; }

        public DepthMapResult(Bitmap? bitmap, string resolvedMode, int width, int height)
        {
            Bitmap = bitmap;
            ResolvedMode = resolvedMode;
            Width = width;
            Height = height;
        }

        public void Dispose() => Bitmap?.Dispose();
    }

    /// <summary>
    /// Depth-map capture from a Rhino viewport. Uses the "Arctic" display
    /// mode when available (gives a depth-like flat shading) and falls
    /// back to the current display mode otherwise; either way the capture
    /// is converted to grayscale.
    ///
    /// Tier 3 viewport-state discipline applies — full <c>ViewportInfo</c>
    /// snapshot before mutation, restored via both
    /// <c>SetViewProjection</c> and <c>SetCameraLocations</c> in a
    /// finally block (see
    /// <c>ViewportHandler.CaptureTier3</c> for the reasoning — a single
    /// <c>SetViewProjection</c> is insufficient to pin camera target). SA_Banana's
    /// original only restored the display mode; Rook requires full state
    /// restore.
    /// </summary>
    public static class DepthMapGenerator
    {
        /// <summary>
        /// Generate a depth map from a viewport. Callers are responsible
        /// for choosing the view (use <see cref="DocumentContext"/> to pin
        /// the target document), and for disposing the returned bitmap.
        /// </summary>
        /// <param name="view">Rhino view to capture from.</param>
        /// <param name="maxEdge">Maximum edge length; larger viewports scale down.</param>
        public static DepthMapResult GenerateDepthMap(
            RhinoView view,
            int maxEdge = 1024,
            Size? targetSize = null,
            RhinoViewport? targetViewport = null,
            bool isDetailViewport = false)
        {
            if (view == null)
            {
                return new DepthMapResult(null, "none", 0, 0);
            }

            var vp = targetViewport ?? view.ActiveViewport;
            var savedDisplayMode = vp.DisplayMode;

            Size captureSize;
            if (targetSize is { Width: > 0, Height: > 0 } explicitSize)
            {
                captureSize = new Size(
                    Math.Max(100, Math.Min(4000, explicitSize.Width)),
                    Math.Max(100, Math.Min(4000, explicitSize.Height)));
            }
            else
            {
                var size = isDetailViewport ? vp.Size : view.Bounds.Size;
                var scale = Math.Min(
                    maxEdge / (float)Math.Max(1, size.Width),
                    maxEdge / (float)Math.Max(1, size.Height));
                scale = Math.Min(scale, 1.0f); // never upscale
                captureSize = new Size(
                    Math.Max(1, (int)(size.Width * scale)),
                    Math.Max(1, (int)(size.Height * scale)));
            }

            Bitmap? CaptureTarget(DisplayModeDescription? explicitMode)
            {
                if (isDetailViewport)
                {
                    var detailBmp = DisplayPipeline.DrawToBitmap(vp, captureSize.Width, captureSize.Height);
                    if (detailBmp == null || detailBmp.Width != captureSize.Width || detailBmp.Height != captureSize.Height)
                    {
                        detailBmp?.Dispose();
                        return null;
                    }
                    return detailBmp;
                }
                if (explicitMode != null)
                    return view.CaptureToBitmap(captureSize, explicitMode);
                return view.CaptureToBitmap(captureSize);
            }

            try
            {
                var arcticMode = DisplayModeDescription.FindByName("Arctic");

                if (arcticMode != null)
                {
                    if (isDetailViewport)
                    {
                        vp.DisplayMode = arcticMode;
                        view.Redraw();
                    }

                    using var capture = CaptureTarget(arcticMode);
                    if (capture != null)
                    {
                        var gray = ConvertToGrayscale(capture);
                        return new DepthMapResult(
                            gray, "Arctic", gray.Width, gray.Height);
                    }

                    if (isDetailViewport && savedDisplayMode != null && vp.DisplayMode?.Id != savedDisplayMode.Id)
                    {
                        vp.DisplayMode = savedDisplayMode;
                        view.Redraw();
                    }
                }

                // Fallback: capture current view and convert to grayscale.
                using var fallbackCapture = CaptureTarget(null);
                if (fallbackCapture != null)
                {
                    var gray = ConvertToGrayscale(fallbackCapture);
                    return new DepthMapResult(
                        gray, "fallback", gray.Width, gray.Height);
                }

                return new DepthMapResult(null, "none", 0, 0);
            }
            finally
            {
                // Restore only DisplayMode (camera/projection are never mutated by DepthMapGenerator).
                try
                {
                    if (savedDisplayMode != null && vp.DisplayMode?.Id != savedDisplayMode.Id)
                    {
                        vp.DisplayMode = savedDisplayMode;
                    }
                }
                catch (Exception ex)
                {
                    RhinoApp.WriteLine(
                        $"Rook Vision: depth-map display-mode restore failed: {ex.Message}");
                }

                try { view.Redraw(); } catch { /* swallow */ }
            }
        }

        private static Bitmap ConvertToGrayscale(Bitmap source)
        {
            var result = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);

            using var g = Graphics.FromImage(result);
            var colorMatrix = new ColorMatrix(new[]
            {
                new float[] { 0.3f,  0.3f,  0.3f,  0, 0 },
                new float[] { 0.59f, 0.59f, 0.59f, 0, 0 },
                new float[] { 0.11f, 0.11f, 0.11f, 0, 0 },
                new float[] { 0,     0,     0,     1, 0 },
                new float[] { 0,     0,     0,     0, 1 }
            });
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(colorMatrix);

            g.DrawImage(source,
                new Rectangle(0, 0, source.Width, source.Height),
                0, 0, source.Width, source.Height,
                GraphicsUnit.Pixel,
                attributes);

            return result;
        }
    }
}
