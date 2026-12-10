using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

namespace Rook.GhMedia.Imaging
{
    public enum CompositeBlendMode
    {
        Normal = 0,
        Multiply = 1,
        Screen = 2,
        Overlay = 3,
        SplitAB = 4,
    }

    public enum CompositeFitMode
    {
        Cover = 0,
        Stretch = 1,
        Contain = 2,
    }

    /// <summary>
    /// Exact straight-alpha RGBA compositor supporting Cover/Contain/Stretch,
    /// Rec. 709 luminance masking, half-open SplitAB, and negative-stride DIB rows.
    /// </summary>
    public static class ImageCompositor
    {
        public static CompositeBlendMode ParseBlendMode(string? raw)
        {
            var norm = (raw ?? "Normal").Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
            return norm switch
            {
                "" or "normal" => CompositeBlendMode.Normal,
                "multiply" => CompositeBlendMode.Multiply,
                "screen" => CompositeBlendMode.Screen,
                "overlay" => CompositeBlendMode.Overlay,
                "splitab" => CompositeBlendMode.SplitAB,
                _ => throw new ArgumentException($"Unsupported BlendMode '{raw}'. Allowed: Normal, Multiply, Screen, Overlay, SplitAB."),
            };
        }

        public static CompositeFitMode ParseFitMode(string? raw)
        {
            var norm = (raw ?? "Cover").Trim().ToLowerInvariant().Replace("-", "").Replace("_", "").Replace(" ", "");
            return norm switch
            {
                "" or "cover" => CompositeFitMode.Cover,
                "stretch" => CompositeFitMode.Stretch,
                "contain" => CompositeFitMode.Contain,
                _ => throw new ArgumentException($"Unsupported FitMode '{raw}'. Allowed: Cover, Stretch, Contain."),
            };
        }

        public static Bitmap Composite(
            Bitmap baseSrc,
            Bitmap overlaySrc,
            Bitmap? maskSrc,
            CompositeBlendMode blendMode,
            double opacity,
            CompositeFitMode fitMode,
            CancellationToken ct = default)
        {
            if (baseSrc == null) throw new ArgumentNullException(nameof(baseSrc));
            if (overlaySrc == null) throw new ArgumentNullException(nameof(overlaySrc));
            if (!double.IsFinite(opacity)) throw new ArgumentException("Opacity must be finite.", nameof(opacity));

            opacity = Math.Clamp(opacity, 0.0, 1.0);

            int width = baseSrc.Width;
            int height = baseSrc.Height;
            if (width <= 0 || height <= 0 || width > ImageCodecHelper.MaxCanvasEdgePx || height > ImageCodecHelper.MaxCanvasEdgePx)
                throw new ArgumentOutOfRangeException(nameof(baseSrc), $"Base dimensions {width}x{height} exceed {ImageCodecHelper.MaxCanvasEdgePx} px limit.");

            ct.ThrowIfCancellationRequested();

            using var baseArgb = Ensure32bppArgbExactSize(baseSrc, width, height);
            using var ovFitted = FitToCanvas(overlaySrc, width, height, fitMode);
            using var maskFitted = maskSrc != null && blendMode != CompositeBlendMode.SplitAB
                ? FitToCanvas(maskSrc, width, height, fitMode)
                : null;

            var baseBuf = CopyBitmapRows(baseArgb, out int rowStride);
            var ovBuf = CopyBitmapRows(ovFitted, out _);
            byte[]? maskBuf = maskFitted != null ? CopyBitmapRows(maskFitted, out _) : null;

            var resultBuf = CompositeRawBuffers(
                width,
                height,
                baseBuf,
                rowStride,
                ovBuf,
                rowStride,
                maskBuf,
                rowStride,
                blendMode,
                opacity,
                ct);

            return Create32bppBitmapFromTopDownBytes(width, height, resultBuf, rowStride);
        }

        /// <summary>
        /// Pure byte-buffer compositor supporting both positive (top-down) and negative (bottom-up) row strides.
        /// BGRA byte order (Format32bppArgb on little-endian Windows).
        /// </summary>
        internal static byte[] CompositeRawBuffers(
            int width,
            int height,
            byte[] baseBuf,
            int baseStride,
            byte[] ovBuf,
            int ovStride,
            byte[]? maskBuf,
            int maskStride,
            CompositeBlendMode blendMode,
            double opacity,
            CancellationToken ct = default)
        {
            int outStride = width * 4;
            var outBuf = new byte[height * outStride];
            opacity = Math.Clamp(opacity, 0.0, 1.0);
            int splitCol = Math.Clamp((int)Math.Round(opacity * width), 0, width);

            for (int y = 0; y < height; y++)
            {
                if ((y & 63) == 0) ct.ThrowIfCancellationRequested();

                int bRow = RowOffset(y, height, baseStride);
                int oRow = RowOffset(y, height, ovStride);
                int mRow = maskBuf != null ? RowOffset(y, height, maskStride) : 0;
                int dRow = y * outStride;

                if (blendMode == CompositeBlendMode.SplitAB)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int px = x * 4;
                        int srcOff = x < splitCol ? (bRow + px) : (oRow + px);
                        byte[] srcArr = x < splitCol ? baseBuf : ovBuf;
                        int dstOff = dRow + px;
                        outBuf[dstOff] = srcArr[srcOff];
                        outBuf[dstOff + 1] = srcArr[srcOff + 1];
                        outBuf[dstOff + 2] = srcArr[srcOff + 2];
                        outBuf[dstOff + 3] = srcArr[srcOff + 3];
                    }
                    continue;
                }

                for (int x = 0; x < width; x++)
                {
                    int px = x * 4;
                    int bi = bRow + px;
                    int oi = oRow + px;
                    int di = dRow + px;

                    double bB = baseBuf[bi] / 255.0;
                    double gB = baseBuf[bi + 1] / 255.0;
                    double rB = baseBuf[bi + 2] / 255.0;
                    double aB = baseBuf[bi + 3] / 255.0;

                    double bO = ovBuf[oi] / 255.0;
                    double gO = ovBuf[oi + 1] / 255.0;
                    double rO = ovBuf[oi + 2] / 255.0;
                    double aO = ovBuf[oi + 3] / 255.0;

                    double m = 1.0;
                    if (maskBuf != null)
                    {
                        int mi = mRow + px;
                        double lum = (0.2126 * maskBuf[mi + 2] + 0.7152 * maskBuf[mi + 1] + 0.0722 * maskBuf[mi]) / 255.0;
                        m = lum * (maskBuf[mi + 3] / 255.0);
                    }

                    double aEff = Math.Clamp(aO * opacity * m, 0.0, 1.0);
                    double aOut = aEff + aB * (1.0 - aEff);

                    if (aOut <= 1e-9)
                    {
                        outBuf[di] = 0;
                        outBuf[di + 1] = 0;
                        outBuf[di + 2] = 0;
                        outBuf[di + 3] = 0;
                        continue;
                    }

                    double rOut = BlendChannel(rB, rO, aB, aEff, aOut, blendMode);
                    double gOut = BlendChannel(gB, gO, aB, aEff, aOut, blendMode);
                    double bOut = BlendChannel(bB, bO, aB, aEff, aOut, blendMode);

                    outBuf[di] = ClampByte(bOut * 255.0);
                    outBuf[di + 1] = ClampByte(gOut * 255.0);
                    outBuf[di + 2] = ClampByte(rOut * 255.0);
                    outBuf[di + 3] = ClampByte(aOut * 255.0);
                }
            }

            return outBuf;
        }

        private static double BlendChannel(double cb, double co, double ab, double aEff, double aOut, CompositeBlendMode mode)
        {
            double f = mode switch
            {
                CompositeBlendMode.Multiply => cb * co,
                CompositeBlendMode.Screen => 1.0 - (1.0 - cb) * (1.0 - co),
                CompositeBlendMode.Overlay => cb < 0.5 ? (2.0 * cb * co) : (1.0 - 2.0 * (1.0 - cb) * (1.0 - co)),
                _ => co,
            };

            double cBlended = (1.0 - ab) * co + ab * f;
            return (aEff * cBlended + ab * (1.0 - aEff) * cb) / aOut;
        }

        private static byte ClampByte(double v)
        {
            int iv = (int)Math.Round(v, MidpointRounding.AwayFromZero);
            return (byte)Math.Clamp(iv, 0, 255);
        }

        private static int RowOffset(int y, int height, int stride)
            => stride >= 0 ? y * stride : (height - 1 - y) * (-stride);

        private static Bitmap Ensure32bppArgbExactSize(Bitmap src, int width, int height)
        {
            if (src.PixelFormat == PixelFormat.Format32bppArgb && src.Width == width && src.Height == height)
                return src.Clone(new Rectangle(0, 0, width, height), PixelFormat.Format32bppArgb);

            var dst = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(dst);
            g.CompositingMode = CompositingMode.SourceCopy;
            g.DrawImage(src, 0, 0, width, height);
            return dst;
        }

        internal static Bitmap FitToCanvas(Bitmap src, int targetW, int targetH, CompositeFitMode fitMode)
        {
            if (src.Width == targetW && src.Height == targetH && src.PixelFormat == PixelFormat.Format32bppArgb)
                return src.Clone(new Rectangle(0, 0, targetW, targetH), PixelFormat.Format32bppArgb);

            var dst = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(dst);
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            if (fitMode == CompositeFitMode.Stretch)
            {
                g.DrawImage(src, new Rectangle(0, 0, targetW, targetH));
                return dst;
            }

            double scaleX = targetW / (double)src.Width;
            double scaleY = targetH / (double)src.Height;
            double scale = fitMode == CompositeFitMode.Cover ? Math.Max(scaleX, scaleY) : Math.Min(scaleX, scaleY);

            if (fitMode == CompositeFitMode.Contain)
            {
                int drawW = Math.Max(1, (int)Math.Round(src.Width * scale));
                int drawH = Math.Max(1, (int)Math.Round(src.Height * scale));
                int offX = (targetW - drawW) / 2;
                int offY = (targetH - drawH) / 2;
                g.DrawImage(src, new Rectangle(offX, offY, drawW, drawH));
                return dst;
            }

            // Cover: centered aspect-preserving crop from source into full target rectangle.
            float cropW = (float)(targetW / scale);
            float cropH = (float)(targetH / scale);
            float srcX = (src.Width - cropW) * 0.5f;
            float srcY = (src.Height - cropH) * 0.5f;
            g.DrawImage(src, new RectangleF(0, 0, targetW, targetH), new RectangleF(srcX, srcY, cropW, cropH), GraphicsUnit.Pixel);
            return dst;
        }

        private static byte[] CopyBitmapRows(Bitmap bmp, out int topDownStride)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            topDownStride = w * 4;
            var result = new byte[h * topDownStride];
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                for (int y = 0; y < h; y++)
                {
                    var rowPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(rowPtr, result, y * topDownStride, topDownStride);
                }
            }
            finally
            {
                bmp.UnlockBits(data);
            }
            return result;
        }

        private static Bitmap Create32bppBitmapFromTopDownBytes(int width, int height, byte[] topDownBytes, int rowBytes)
        {
            var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            try
            {
                var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    for (int y = 0; y < height; y++)
                    {
                        var rowPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                        Marshal.Copy(topDownBytes, y * rowBytes, rowPtr, rowBytes);
                    }
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }
    }
}
