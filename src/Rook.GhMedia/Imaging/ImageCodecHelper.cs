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
        public const long MaxThumbnailFallbackPixels = 16_777_216L;
        public const int MaxPngBytesBeforeBase64 = 10 * 1024 * 1024;
        public const int MaxDistinctParentIds = 32;

        private static readonly Guid ClsidWicImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
        private static readonly Guid PixelFormat32bppBgra = new("6FDDC324-4E03-4BFE-B185-3D77768DC90F");
        private const int WicCodecNotFound = unchecked((int)0x88982F50);
        private const int HResultOutOfMemory = unchecked((int)0x8007000E);
        private const uint WicDecodeMetadataCacheOnDemand = 0u;
        private const uint WicBitmapInterpolationModeFant = 3u;
        private const uint GenericRead = 0x80000000u;

        public static bool IsWebpBytes(ReadOnlySpan<byte> bytes)
            => bytes.Length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

        public static (int Width, int Height) ReadImageDimensions(string filePath)
            => ReadImageDimensions(filePath, wicProbeOverride: null);

        internal static (int Width, int Height) ReadImageDimensions(
            string filePath,
            Func<string, (int Width, int Height)>? wicProbeOverride)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Image path cannot be empty.", nameof(filePath));

            bool isWebp = string.Equals(Path.GetExtension(filePath), ".webp", StringComparison.OrdinalIgnoreCase);
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;

            try
            {
                if (wicProbeOverride != null)
                {
                    var probe = wicProbeOverride(filePath);
                    if (probe.Width <= 0 || probe.Height <= 0)
                        throw new InvalidOperationException($"Image '{Path.GetFileName(filePath)}' reported zero dimensions.");
                    return probe;
                }

                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory)
                    ?? throw new InvalidOperationException("Windows WIC imaging factory is unavailable.");
                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                factory.CreateDecoderFromFilename(
                    filePath,
                    IntPtr.Zero,
                    GenericRead,
                    WicDecodeMetadataCacheOnDemand,
                    out decoder);
                decoder.GetFrame(0, out frame);
                frame.GetSize(out var w, out var h);
                if (w == 0 || h == 0)
                    throw new InvalidOperationException($"Image '{Path.GetFileName(filePath)}' reported zero dimensions.");
                return (checked((int)w), checked((int)h));
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (COMException ex) when (ex.ErrorCode == HResultOutOfMemory)
            {
                throw new OutOfMemoryException("WIC reported out-of-memory while probing image dimensions.", ex);
            }
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound && isWebp)
            {
                throw new InvalidOperationException("Windows WebP codec is unavailable; install WebP Image Extensions or convert to PNG/JPEG.", ex);
            }
            catch (COMException) when (!isWebp)
            {
                using var fs = File.OpenRead(filePath);
                using var img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
                return (img.Width, img.Height);
            }
            finally
            {
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
            }
        }

        internal static (int Width, int Height) ReadDimensionsAndValidatePixelBudget(
            byte[] bytes,
            string? hintExtension,
            Func<int>? streamHrOverride = null)
        {
            bool isWebp = IsWebpBytes(bytes) || string.Equals(hintExtension, ".webp", StringComparison.OrdinalIgnoreCase);

            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IStream? stream = null;
            uint w = 0, h = 0;
            bool gotDims = false;

            try
            {
                AllocateWicStream(streamHrOverride, out stream, "probing image dimensions", throwComOnFailure: true);
                stream!.Write(bytes, bytes.Length, IntPtr.Zero);
                stream.Seek(0, 0, IntPtr.Zero);
                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
                if (factoryType != null)
                {
                    factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                    factory.CreateDecoderFromStream(stream, IntPtr.Zero, WicDecodeMetadataCacheOnDemand, out decoder);
                    decoder.GetFrame(0, out frame);
                    frame.GetSize(out w, out h);
                    gotDims = true;
                }
            }
            catch (OutOfMemoryException)
            {
                throw;
            }
            catch (COMException ex) when (ex.ErrorCode == HResultOutOfMemory)
            {
                throw new OutOfMemoryException("WIC reported out-of-memory while probing image dimensions.", ex);
            }
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound && isWebp)
            {
                throw new InvalidOperationException("Windows WebP codec is unavailable; install WebP Image Extensions or convert to PNG/JPEG.", ex);
            }
            catch (COMException ex) when (isWebp)
            {
                throw new InvalidOperationException($"WebP header could not be probed via WIC: {ex.Message}", ex);
            }
            catch (COMException) when (!isWebp)
            {
                gotDims = false;
            }
            finally
            {
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
                ReleaseCom(stream);
            }

            if (!gotDims)
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: false);
                w = img.Width > 0 ? (uint)img.Width : 0u;
                h = img.Height > 0 ? (uint)img.Height : 0u;
            }

            ulong pixelCount = (ulong)w * h;
            if (w == 0 || h == 0 || pixelCount > (ulong)MaxSourceDecodePixels)
            {
                throw new InvalidOperationException(
                    $"Source image dimensions {w}x{h} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");
            }

            return (checked((int)w), checked((int)h));
        }

        public static Bitmap DecodeTo32bppArgbBitmap(byte[] bytes, string? hintExtension = null)
        {
            if (bytes == null || bytes.Length == 0)
                throw new ArgumentException("Image bytes cannot be empty.", nameof(bytes));

            if (IsWebpBytes(bytes) || string.Equals(hintExtension, ".webp", StringComparison.OrdinalIgnoreCase))
                return DecodeWithWic(bytes, maxEdge: null, isWebp: true);

            // Enforce pixel budget from header metadata BEFORE allocating/decoding full pixel buffers.
            ReadDimensionsAndValidatePixelBudget(bytes, hintExtension);

            using var ms = new MemoryStream(bytes, writable: false);
            using var raw = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
            long pixelCount = (long)raw.Width * raw.Height;
            if (raw.Width <= 0 || raw.Height <= 0 || pixelCount > MaxSourceDecodePixels)
                throw new InvalidOperationException($"Source image dimensions {raw.Width}x{raw.Height} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");

            if (raw is Bitmap bmp && bmp.PixelFormat == PixelFormat.Format32bppArgb)
            {
                // Copy into a detached in-memory Bitmap before ms disposes (Bitmap.Clone retains stream ties in GDI+).
                var copy = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb);
                try
                {
                    var srcData = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        var dstData = copy.LockBits(new Rectangle(0, 0, copy.Width, copy.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                        try
                        {
                            int rowBytes = bmp.Width * 4;
                            var rowBuf = new byte[rowBytes];
                            for (int y = 0; y < bmp.Height; y++)
                            {
                                Marshal.Copy(IntPtr.Add(srcData.Scan0, y * srcData.Stride), rowBuf, 0, rowBytes);
                                Marshal.Copy(rowBuf, 0, IntPtr.Add(dstData.Scan0, y * dstData.Stride), rowBytes);
                            }
                        }
                        finally
                        {
                            copy.UnlockBits(dstData);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(srcData);
                    }
                    return copy;
                }
                catch
                {
                    copy.Dispose();
                    throw;
                }
            }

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
            var (w, h) = ReadImageDimensions(filePath);
            if ((long)w * h > MaxSourceDecodePixels)
                throw new InvalidOperationException($"Source image dimensions {w}x{h} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");
            var bytes = File.ReadAllBytes(filePath);
            return DecodeTo32bppArgbBitmap(bytes, Path.GetExtension(filePath));
        }

        public static Bitmap DecodeScaledTo32bppArgbBitmap(byte[] bytes, int maxEdge, string? hintExtension = null)
            => DecodeScaledTo32bppArgbBitmap(bytes, maxEdge, hintExtension, wicDecoderOverride: null, fullDecoderOverride: null);

        internal static Bitmap DecodeScaledTo32bppArgbBitmap(
            byte[] bytes,
            int maxEdge,
            string? hintExtension,
            Func<byte[], int, bool, Bitmap>? wicDecoderOverride,
            Func<byte[], string?, Bitmap>? fullDecoderOverride = null,
            Func<int>? streamHrOverride = null)
        {
            if (bytes == null || bytes.Length == 0)
                throw new ArgumentException("Image bytes cannot be empty.", nameof(bytes));
            if (maxEdge <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxEdge), "maxEdge must be positive.");

            bool isWebp = IsWebpBytes(bytes) || string.Equals(hintExtension, ".webp", StringComparison.OrdinalIgnoreCase);
            try
            {
                return wicDecoderOverride != null
                    ? wicDecoderOverride(bytes, maxEdge, isWebp)
                    : DecodeWithWic(bytes, maxEdge, isWebp, wrapComExceptions: false, streamHrOverride: streamHrOverride);
            }
            catch (COMException ex) when (ex.ErrorCode == HResultOutOfMemory)
            {
                throw new OutOfMemoryException("WIC reported out-of-memory while decoding image.", ex);
            }
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound && isWebp)
            {
                throw new InvalidOperationException("Windows WebP codec is unavailable; install WebP Image Extensions or convert to PNG/JPEG.", ex);
            }
            catch (COMException ex) when (!isWebp)
            {
                // Restrict fallback strictly to non-OOM codec initialization/decoding failures;
                // never allocate a full-resolution GDI+ bitmap after OutOfMemoryException or for >16MP sources.
                var (w, h) = ReadDimensionsAndValidatePixelBudget(bytes, hintExtension);
                if ((long)w * h > MaxThumbnailFallbackPixels)
                {
                    throw new InvalidOperationException(
                        $"Thumbnail fallback refused for oversized source image ({w}x{h}); WIC scaler required.", ex);
                }

                using var full = fullDecoderOverride != null
                    ? fullDecoderOverride(bytes, hintExtension)
                    : DecodeTo32bppArgbBitmap(bytes, hintExtension);
                return DownscaleBitmapToMaxEdge(full, maxEdge);
            }
            catch (COMException ex)
            {
                throw new InvalidOperationException($"Image pixel data could not be decoded via WIC: {ex.Message}", ex);
            }
        }

        internal static Action? TestOnScaledFileDecodeInvoked { get; set; }

        public static Bitmap DecodeScaledFileTo32bppArgbBitmap(string filePath, int maxEdge)
            => DecodeScaledFileTo32bppArgbBitmap(
                filePath,
                maxEdge,
                wicProbeOverride: null,
                wicDecoderOverride: null,
                fullDecoderOverride: null);

        internal static Bitmap DecodeScaledFileTo32bppArgbBitmap(
            string filePath,
            int maxEdge,
            Func<string, (int Width, int Height)>? wicProbeOverride,
            Func<byte[], int, bool, Bitmap>? wicDecoderOverride,
            Func<byte[], string?, Bitmap>? fullDecoderOverride = null)
        {
            TestOnScaledFileDecodeInvoked?.Invoke();
            var (w, h) = ReadImageDimensions(filePath, wicProbeOverride);
            if ((long)w * h > MaxSourceDecodePixels)
                throw new InvalidOperationException($"Source image dimensions {w}x{h} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");
            var bytes = File.ReadAllBytes(filePath);
            return DecodeScaledTo32bppArgbBitmap(
                bytes,
                maxEdge,
                Path.GetExtension(filePath),
                wicDecoderOverride,
                fullDecoderOverride);
        }

        private static Bitmap DownscaleBitmapToMaxEdge(Image src, int maxEdge)
        {
            double scale = Math.Min((double)maxEdge / src.Width, (double)maxEdge / src.Height);
            int w = scale < 1.0 && scale > 0 ? Math.Max(1, (int)Math.Round(src.Width * scale)) : src.Width;
            int h = scale < 1.0 && scale > 0 ? Math.Max(1, (int)Math.Round(src.Height * scale)) : src.Height;

            var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(dst);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.DrawImage(src, 0, 0, w, h);
                return dst;
            }
            catch
            {
                dst.Dispose();
                throw;
            }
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

        private static Bitmap DecodeWithWic(
            byte[] bytes,
            int? maxEdge,
            bool isWebp,
            bool wrapComExceptions = true,
            Func<int>? streamHrOverride = null)
        {
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IWICBitmapScaler? scaler = null;
            IWICFormatConverter? converter = null;
            IStream? stream = null;

            try
            {
                AllocateWicStream(streamHrOverride, out stream, "decoding image", throwComOnFailure: !wrapComExceptions);

                stream!.Write(bytes, bytes.Length, IntPtr.Zero);
                stream.Seek(0, 0, IntPtr.Zero);

                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
                if (factoryType is null)
                    throw new InvalidOperationException("Windows WIC imaging factory is unavailable.");

                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                factory.CreateDecoderFromStream(stream, IntPtr.Zero, WicDecodeMetadataCacheOnDemand, out decoder);
                decoder.GetFrame(0, out frame);
                frame.GetSize(out var w, out var h);
                ulong pixels = (ulong)w * h;
                if (w == 0 || h == 0 || pixels > (ulong)MaxSourceDecodePixels)
                    throw new InvalidOperationException($"Source image dimensions {w}x{h} exceed maximum decode limit ({MaxSourceDecodePixels} pixels).");

                int dstWidth = checked((int)w);
                int dstHeight = checked((int)h);
                IWICBitmapSource pixelSource = (IWICBitmapSource)frame;

                if (maxEdge is { } edge && edge > 0 && (dstWidth > edge || dstHeight > edge))
                {
                    double scale = Math.Min((double)edge / dstWidth, (double)edge / dstHeight);
                    dstWidth = Math.Max(1, (int)Math.Round(dstWidth * scale));
                    dstHeight = Math.Max(1, (int)Math.Round(dstHeight * scale));
                    factory.CreateBitmapScaler(out scaler);
                    scaler.Initialize(pixelSource, checked((uint)dstWidth), checked((uint)dstHeight), WicBitmapInterpolationModeFant);
                    pixelSource = (IWICBitmapSource)scaler;
                }

                factory.CreateFormatConverter(out converter);
                var bgra = PixelFormat32bppBgra;
                converter.Initialize(pixelSource, ref bgra, 0, IntPtr.Zero, 0.0, 0);

                uint wicStride = checked((uint)dstWidth * 4u);
                uint totalBytes = checked(wicStride * (uint)dstHeight);
                var rawPixels = new byte[totalBytes];
                var handle = GCHandle.Alloc(rawPixels, GCHandleType.Pinned);
                try
                {
                    var rect = new WicRect { X = 0, Y = 0, Width = dstWidth, Height = dstHeight };
                    converter.CopyPixels(ref rect, wicStride, totalBytes, handle.AddrOfPinnedObject());
                }
                finally
                {
                    handle.Free();
                }

                var bmp = new Bitmap(dstWidth, dstHeight, PixelFormat.Format32bppArgb);
                try
                {
                    var data = bmp.LockBits(new Rectangle(0, 0, dstWidth, dstHeight), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        int rowBytes = dstWidth * 4;
                        for (int y = 0; y < dstHeight; y++)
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
            catch (COMException ex) when (ex.ErrorCode == HResultOutOfMemory)
            {
                throw new OutOfMemoryException("WIC reported out-of-memory while decoding image.", ex);
            }
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound && isWebp)
            {
                throw new InvalidOperationException("Windows WebP codec is unavailable; install WebP Image Extensions or convert to PNG/JPEG.", ex);
            }
            catch (COMException ex) when (wrapComExceptions)
            {
                throw new InvalidOperationException($"Image pixel data could not be decoded via WIC: {ex.Message}", ex);
            }
            finally
            {
                ReleaseCom(converter);
                ReleaseCom(scaler);
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
                ReleaseCom(stream);
            }
        }

        private static int AllocateWicStream(
            Func<int>? streamHrOverride,
            out IStream? stream,
            string context,
            bool throwComOnFailure)
        {
            int hr;
            if (streamHrOverride != null)
            {
                hr = streamHrOverride();
                stream = null;
            }
            else
            {
                hr = CreateStreamOnHGlobal(IntPtr.Zero, true, out stream);
            }

            if (hr == HResultOutOfMemory)
                throw new OutOfMemoryException($"OLE stream allocation failed with E_OUTOFMEMORY while {context}.");

            if (hr < 0 || stream is null)
            {
                if (throwComOnFailure && hr < 0)
                    throw new COMException($"Windows WIC image stream could not be initialized (HRESULT 0x{hr:X8}).", hr);
                throw new InvalidOperationException($"Windows WIC image stream could not be initialized (HRESULT 0x{hr:X8}).");
            }

            return hr;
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
            void CreateBitmapScaler(out IWICBitmapScaler ppIBitmapScaler);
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
        [Guid("00000302-A8F2-4877-BA0A-FD2B6645FB94")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IWICBitmapScaler
        {
            void GetSize(out uint puiWidth, out uint puiHeight);
            void GetPixelFormat(out Guid pPixelFormat);
            void GetResolution(out double pDpiX, out double pDpiY);
            void CopyPalette(IntPtr pIPalette);
            void CopyPixels([In] ref WicRect prc, uint cbStride, uint cbBufferSize, IntPtr pbBuffer);
            void Initialize(IWICBitmapSource pISource, uint uiWidth, uint uiHeight, uint mode);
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
