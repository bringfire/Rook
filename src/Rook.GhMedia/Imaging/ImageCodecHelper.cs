using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Rook.GhMedia.Imaging
{
    /// <summary>
    /// Raster decoding (including Windows WIC WebP), 4096 px canvas guard,
    /// 10 MiB PNG ceiling before base64 encoding, and 32-parent lineage validation.
    /// </summary>
    public static class ImageCodecHelper
    {
        public const int MaxCanvasEdgePx = 4096;
        public const long MaxSourceDecodePixels = 67_108_864L;
        public const int MaxPngBytesBeforeBase64 = 10 * 1024 * 1024;
        public const int MaxDistinctParentIds = 32;

        private static readonly Guid ClsidWicImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
        private static readonly Guid PixelFormat32bppBgra = new("6FDDC324-4E03-4BFE-B185-3D77768DC90F");
        private const int WicCodecNotFound = unchecked((int)0x88982F50);

        public static bool IsWebpBytes(ReadOnlySpan<byte> bytes)
            => bytes.Length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

        public static (int Width, int Height) ReadImageDimensions(string filePath)
        {
            var bytes = File.ReadAllBytes(filePath);
            if (IsWebpBytes(bytes) || string.Equals(Path.GetExtension(filePath), ".webp", StringComparison.OrdinalIgnoreCase))
            {
                using var bmp = DecodeWebpWithWic(bytes);
                return (bmp.Width, bmp.Height);
            }

            using var ms = new MemoryStream(bytes, writable: false);
            using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
            return (img.Width, img.Height);
        }

        public static Bitmap DecodeTo32bppArgbBitmap(byte[] bytes, string? hintExtension = null)
        {
            if (bytes == null || bytes.Length == 0)
                throw new ArgumentException("Image bytes cannot be empty.", nameof(bytes));

            if (IsWebpBytes(bytes) || string.Equals(hintExtension, ".webp", StringComparison.OrdinalIgnoreCase))
                return DecodeWebpWithWic(bytes);

            using var ms = new MemoryStream(bytes, writable: false);
            using var raw = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            long pixelCount = (long)raw.Width * raw.Height;
            if (raw.Width <= 0 || raw.Height <= 0 || pixelCount > MaxSourceDecodePixels)
                throw new InvalidOperationException($"Source image dimensions {raw.Width}x{raw.Height} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");

            if (raw is Bitmap bmp && bmp.PixelFormat == PixelFormat.Format32bppArgb)
                return bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), PixelFormat.Format32bppArgb);

            var argb = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(argb);
                g.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                g.DrawImage(raw, 0, 0, raw.Width, raw.Height);
                return argb;
            }
            catch
            {
                argb.Dispose();
                throw;
            }
        }

        public static Bitmap DecodeFileTo32bppArgbBitmap(string filePath)
        {
            var bytes = File.ReadAllBytes(filePath);
            return DecodeTo32bppArgbBitmap(bytes, Path.GetExtension(filePath));
        }

        public static byte[] EncodePngWithSizeLimit(Bitmap bitmap, int maxBytes = MaxPngBytesBeforeBase64)
        {
            if (bitmap == null) throw new ArgumentNullException(nameof(bitmap));
            using var ms = new MemoryStream();
            bitmap.Save(ms, ImageFormat.Png);
            var bytes = ms.ToArray();
            if (bytes.Length > maxBytes)
            {
                throw new InvalidOperationException(
                    $"Encoded PNG exceeds {maxBytes / (1024 * 1024)} MiB import ceiling ({bytes.Length} bytes) before base64 encoding. Reduce dimensions or complexity.");
            }
            return bytes;
        }

        public static List<Guid> ValidateAndDeduplicateParentIds(
            IEnumerable<Guid?> rawParentIds,
            int maxDistinct = MaxDistinctParentIds)
        {
            var distinct = new List<Guid>();
            var seen = new HashSet<Guid>();
            if (rawParentIds != null)
            {
                foreach (var maybeId in rawParentIds)
                {
                    if (maybeId is { } id && id != Guid.Empty && seen.Add(id))
                        distinct.Add(id);
                }
            }

            if (distinct.Count > maxDistinct)
            {
                throw new InvalidOperationException(
                    $"Exceeds {maxDistinct}-parent lineage limit (got {distinct.Count} distinct parents). Reduce inputs or flatten upstream.");
            }

            return distinct;
        }

        private static Bitmap DecodeWebpWithWic(byte[] bytes)
        {
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IWICFormatConverter? converter = null;
            IStream? stream = null;

            try
            {
                var hr = CreateStreamOnHGlobal(IntPtr.Zero, true, out stream);
                if (hr < 0 || stream is null)
                    throw new InvalidOperationException("Windows WIC WebP stream could not be initialized.");

                stream.Write(bytes, bytes.Length, IntPtr.Zero);
                stream.Seek(0, 0, IntPtr.Zero);

                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
                if (factoryType is null)
                    throw new InvalidOperationException("Windows WIC imaging factory is unavailable; cannot decode WebP.");

                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                factory.CreateDecoderFromStream(stream, IntPtr.Zero, 1, out decoder);
                decoder.GetFrame(0, out frame);
                frame.GetSize(out var w, out var h);
                ulong pixels = (ulong)w * h;
                if (w == 0 || h == 0 || pixels > (ulong)MaxSourceDecodePixels)
                    throw new InvalidOperationException($"WebP image dimensions {w}x{h} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");

                int width = checked((int)w);
                int height = checked((int)h);

                factory.CreateFormatConverter(out converter);
                var bgra = PixelFormat32bppBgra;
                converter.Initialize((IWICBitmapSource)frame, ref bgra, 0, IntPtr.Zero, 0.0, 0);

                uint wicStride = checked((uint)width * 4u);
                uint totalBytes = checked(wicStride * (uint)height);
                var rawPixels = new byte[totalBytes];
                var handle = GCHandle.Alloc(rawPixels, GCHandleType.Pinned);
                try
                {
                    var rect = new WicRect { X = 0, Y = 0, Width = width, Height = height };
                    converter.CopyPixels(ref rect, wicStride, totalBytes, handle.AddrOfPinnedObject());
                }
                finally
                {
                    handle.Free();
                }

                var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                try
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int rowBytes = width * 4;
                        for (int y = 0; y < height; y++)
                        {
                            var dstPtr = IntPtr.Add(data.Scan0, y * data.Stride);
                            Marshal.Copy(rawPixels, y * rowBytes, dstPtr, rowBytes);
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
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound)
            {
                throw new InvalidOperationException("Windows WebP codec is unavailable; install WebP Image Extensions or convert to PNG/JPEG.", ex);
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException($"WebP image pixel data could not be decoded: {ex.Message}", ex);
            }
            finally
            {
                ReleaseCom(converter);
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
                ReleaseCom(stream);
            }
        }

        private static void ReleaseCom(object? obj)
        {
            if (obj is not null && Marshal.IsComObject(obj))
                Marshal.ReleaseComObject(obj);
        }

        [DllImport("ole32.dll")]
        private static extern int CreateStreamOnHGlobal(IntPtr hGlobal, [MarshalAs(UnmanagedType.Bool)] bool fDeleteOnRelease, out IStream ppstm);

        [StructLayout(LayoutKind.Sequential)]
        private struct WicRect
        {
            public int X;
            public int Y;
            public int Width;
            public int Height;
        }

        [ComImport]
        [Guid("EC5EC8A9-C395-4314-9C77-54D7A935FF70")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICImagingFactory
        {
            void CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string wzFilename, IntPtr pguidVendor, uint dwDesiredAccess, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            void CreateDecoderFromStream(IStream pIStream, IntPtr pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            void CreateDecoderFromFileHandle(IntPtr hFile, IntPtr pguidVendor, uint metadataOptions, out IWICBitmapDecoder ppIDecoder);
            void CreateComponentInfo(ref Guid clsidComponent, out IntPtr ppIInfo);
            void CreateDecoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IWICBitmapDecoder ppIDecoder);
            void CreateEncoder(ref Guid guidContainerFormat, IntPtr pguidVendor, out IntPtr ppIEncoder);
            void CreatePalette(out IntPtr ppIPalette);
            void CreateFormatConverter(out IWICFormatConverter ppIFormatConverter);
        }

        [ComImport]
        [Guid("9EDDE9E7-8DEE-47EA-99DF-E6FAF2ED44BF")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapDecoder
        {
            void QueryCapability(IStream pIStream, out uint pdwCapability);
            void Initialize(IStream pIStream, uint cacheOptions);
            void GetContainerFormat(out Guid pguidContainerFormat);
            void GetDecoderInfo(out IntPtr ppIDecoderInfo);
            void CopyPalette(IntPtr pIPalette);
            void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
            void GetPreview(out IWICBitmapSource ppIBitmapSource);
            void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
            void GetThumbnail(out IWICBitmapSource ppIThumbnail);
            void GetFrameCount(out uint pCount);
            void GetFrame(uint index, out IWICBitmapFrameDecode ppIBitmapFrame);
        }

        [ComImport]
        [Guid("00000120-A8F2-4877-BA0A-FD2B6645FB94")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapSource
        {
            void GetSize(out uint puiWidth, out uint puiHeight);
            void GetPixelFormat(out Guid pPixelFormat);
            void GetResolution(out double pDpiX, out double pDpiY);
            void CopyPalette(IntPtr pIPalette);
            void CopyPixels([In] ref WicRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
        }

        [ComImport]
        [Guid("3B16811B-6A43-4EC9-A813-3D930C13B940")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapFrameDecode
        {
            void GetSize(out uint puiWidth, out uint puiHeight);
            void GetPixelFormat(out Guid pPixelFormat);
            void GetResolution(out double pDpiX, out double pDpiY);
            void CopyPalette(IntPtr pIPalette);
            void CopyPixels([In] ref WicRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
            void GetMetadataQueryReader(out IntPtr ppIMetadataQueryReader);
            void GetColorContexts(uint cCount, IntPtr ppIColorContexts, out uint pcActualCount);
            void GetThumbnail(out IWICBitmapSource ppIThumbnail);
        }

        [ComImport]
        [Guid("00000301-A8F2-4877-BA0A-FD2B6645FB94")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICFormatConverter
        {
            void GetSize(out uint puiWidth, out uint puiHeight);
            void GetPixelFormat(out Guid pPixelFormat);
            void GetResolution(out double pDpiX, out double pDpiY);
            void CopyPalette(IntPtr pIPalette);
            void CopyPixels([In] ref WicRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
            void Initialize(IWICBitmapSource pISource, ref Guid dstFormat, int dither, IntPtr pIPalette, double alphaThresholdPercent, int paletteTranslate);
            void CanConvert(ref Guid srcPixelFormat, ref Guid dstPixelFormat, [MarshalAs(UnmanagedType.Bool)] out bool pfCanConvert);
        }
    }
}
