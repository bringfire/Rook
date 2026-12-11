using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace Rook.GhMedia.Masking
{
    public readonly record struct Point2F(float X, float Y);
    public readonly record struct Triangle2F(Point2F A, Point2F B, Point2F C);

    /// <summary>
    /// Pure C# 2D mask rasterizer producing white-on-black grayscale PNG bytes
    /// with optional morphological dilation, box-blur feathering, and inversion.
    /// </summary>
    public static class GeometricMaskRasterizer
    {
        public static byte[] RasterizeToPng(
            int width,
            int height,
            IReadOnlyList<Triangle2F>? triangles = null,
            IReadOnlyList<IReadOnlyList<Point2F>>? polygons = null,
            int dilatePx = 0,
            int featherPx = 0,
            bool invert = false)
        {
            var buf = RasterizeToGrayscaleBuffer(width, height, triangles, polygons, dilatePx, featherPx, invert);
            return EncodeGrayscaleBufferAsPng(buf, width, height);
        }

        public static byte[] RasterizeToGrayscaleBuffer(
            int width,
            int height,
            IReadOnlyList<Triangle2F>? triangles = null,
            IReadOnlyList<IReadOnlyList<Point2F>>? polygons = null,
            int dilatePx = 0,
            int featherPx = 0,
            bool invert = false)
        {
            if (width <= 0 || width > 4096)
                throw new ArgumentOutOfRangeException(nameof(width), "Width must be between 1 and 4096.");
            if (height <= 0 || height > 4096)
                throw new ArgumentOutOfRangeException(nameof(height), "Height must be between 1 and 4096.");

            var buffer = new byte[width * height];

            if (triangles != null)
            {
                foreach (var tri in triangles)
                {
                    FillTriangle(buffer, width, height, tri);
                }
            }

            if (polygons != null)
            {
                foreach (var poly in polygons)
                {
                    if (poly is { Count: >= 3 })
                        FillPolygon(buffer, width, height, poly);
                }
            }

            if (dilatePx > 0)
            {
                buffer = Dilate(buffer, width, height, Math.Min(dilatePx, 64));
            }
            else if (dilatePx < 0)
            {
                buffer = Erode(buffer, width, height, Math.Min(-dilatePx, 64));
            }

            if (featherPx > 0)
            {
                buffer = BoxBlur(buffer, width, height, Math.Min(featherPx, 64));
            }

            if (invert)
            {
                for (int i = 0; i < buffer.Length; i++)
                    buffer[i] = (byte)(255 - buffer[i]);
            }

            return buffer;
        }

        private static void FillTriangle(byte[] buf, int width, int height, Triangle2F tri)
        {
            float minX = Math.Min(tri.A.X, Math.Min(tri.B.X, tri.C.X));
            float maxX = Math.Max(tri.A.X, Math.Max(tri.B.X, tri.C.X));
            float minY = Math.Min(tri.A.Y, Math.Min(tri.B.Y, tri.C.Y));
            float maxY = Math.Max(tri.A.Y, Math.Max(tri.B.Y, tri.C.Y));

            int x0 = Math.Max(0, (int)Math.Floor(minX));
            int x1 = Math.Min(width - 1, (int)Math.Ceiling(maxX));
            int y0 = Math.Max(0, (int)Math.Floor(minY));
            int y1 = Math.Min(height - 1, (int)Math.Ceiling(maxY));

            if (x0 > x1 || y0 > y1)
                return;

            float area = EdgeFunction(tri.A, tri.B, tri.C);
            if (Math.Abs(area) < 1e-6f)
                return;

            bool ccw = area > 0;
            for (int y = y0; y <= y1; y++)
            {
                float py = y + 0.5f;
                int rowOffset = y * width;
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f;
                    var p = new Point2F(px, py);
                    float w0 = EdgeFunction(tri.B, tri.C, p);
                    float w1 = EdgeFunction(tri.C, tri.A, p);
                    float w2 = EdgeFunction(tri.A, tri.B, p);

                    if (ccw ? (w0 >= 0 && w1 >= 0 && w2 >= 0) : (w0 <= 0 && w1 <= 0 && w2 <= 0))
                    {
                        buf[rowOffset + x] = 255;
                    }
                }
            }
        }

        private static float EdgeFunction(Point2F a, Point2F b, Point2F c)
            => (c.X - a.X) * (b.Y - a.Y) - (c.Y - a.Y) * (b.X - a.X);

        private static void FillPolygon(byte[] buf, int width, int height, IReadOnlyList<Point2F> poly)
        {
            float minY = float.MaxValue, maxY = float.MinValue;
            for (int i = 0; i < poly.Count; i++)
            {
                if (poly[i].Y < minY) minY = poly[i].Y;
                if (poly[i].Y > maxY) maxY = poly[i].Y;
            }

            int y0 = Math.Max(0, (int)Math.Floor(minY));
            int y1 = Math.Min(height - 1, (int)Math.Ceiling(maxY));
            var xs = new List<float>(poly.Count);

            for (int y = y0; y <= y1; y++)
            {
                float py = y + 0.5f;
                xs.Clear();
                int j = poly.Count - 1;
                for (int i = 0; i < poly.Count; i++)
                {
                    var pi = poly[i];
                    var pj = poly[j];
                    if ((pi.Y < py && pj.Y >= py) || (pj.Y < py && pi.Y >= py))
                    {
                        float ix = pi.X + (py - pi.Y) / (pj.Y - pi.Y) * (pj.X - pi.X);
                        xs.Add(ix);
                    }
                    j = i;
                }

                if (xs.Count < 2) continue;
                xs.Sort();
                int rowOffset = y * width;
                for (int k = 0; k + 1 < xs.Count; k += 2)
                {
                    int xStart = Math.Max(0, (int)Math.Floor(xs[k]));
                    int xEnd = Math.Min(width - 1, (int)Math.Ceiling(xs[k + 1]));
                    for (int x = xStart; x <= xEnd; x++)
                        buf[rowOffset + x] = 255;
                }
            }
        }

        private static byte[] Dilate(byte[] src, int width, int height, int radius)
        {
            // Separable square-approximating horizontal + vertical max filter.
            var horiz = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte maxVal = 0;
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(width - 1, x + radius);
                    for (int kx = x0; kx <= x1; kx++)
                    {
                        var v = src[row + kx];
                        if (v > maxVal) maxVal = v;
                        if (maxVal == 255) break;
                    }
                    horiz[row + x] = maxVal;
                }
            }

            var dst = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(height - 1, y + radius);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte maxVal = 0;
                    for (int ky = y0; ky <= y1; ky++)
                    {
                        var v = horiz[ky * width + x];
                        if (v > maxVal) maxVal = v;
                        if (maxVal == 255) break;
                    }
                    dst[row + x] = maxVal;
                }
            }

            return dst;
        }

        private static byte[] Erode(byte[] src, int width, int height, int radius)
        {
            var horiz = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte minVal = 255;
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(width - 1, x + radius);
                    for (int kx = x0; kx <= x1; kx++)
                    {
                        var v = src[row + kx];
                        if (v < minVal) minVal = v;
                        if (minVal == 0) break;
                    }
                    horiz[row + x] = minVal;
                }
            }

            var dst = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(height - 1, y + radius);
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    byte minVal = 255;
                    for (int ky = y0; ky <= y1; ky++)
                    {
                        var v = horiz[ky * width + x];
                        if (v < minVal) minVal = v;
                        if (minVal == 0) break;
                    }
                    dst[row + x] = minVal;
                }
            }

            return dst;
        }

        private static byte[] BoxBlur(byte[] src, int width, int height, int radius)
        {
            // Separable 1D box blur (2 passes for smoother falloff).
            var tmp = BoxBlurPass(src, width, height, radius);
            return BoxBlurPass(tmp, width, height, radius);
        }

        private static byte[] BoxBlurPass(byte[] src, int width, int height, int radius)
        {
            var horiz = new float[src.Length];
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(width - 1, x + radius);
                    int sum = 0;
                    for (int kx = x0; kx <= x1; kx++)
                        sum += src[row + kx];
                    horiz[row + x] = sum / (float)(x1 - x0 + 1);
                }
            }

            var dst = new byte[src.Length];
            for (int y = 0; y < height; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(height - 1, y + radius);
                int count = y1 - y0 + 1;
                int row = y * width;
                for (int x = 0; x < width; x++)
                {
                    float sum = 0f;
                    for (int ky = y0; ky <= y1; ky++)
                        sum += horiz[ky * width + x];
                    dst[row + x] = (byte)Math.Clamp((int)Math.Round(sum / count), 0, 255);
                }
            }
            return dst;
        }

        private static byte[] EncodeGrayscaleBufferAsPng(byte[] buf, int width, int height)
        {
            using var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            var rect = new Rectangle(0, 0, width, height);
            var bmpData = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = bmpData.Stride;
                var rgb = new byte[stride * height];
                for (int y = 0; y < height; y++)
                {
                    int srcRow = y * width;
                    int dstRow = y * stride;
                    for (int x = 0; x < width; x++)
                    {
                        byte v = buf[srcRow + x];
                        int p = dstRow + x * 3;
                        rgb[p] = v;
                        rgb[p + 1] = v;
                        rgb[p + 2] = v;
                    }
                }
                Marshal.Copy(rgb, 0, bmpData.Scan0, rgb.Length);
            }
            finally
            {
                bmp.UnlockBits(bmpData);
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }
}
