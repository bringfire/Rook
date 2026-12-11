using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace Rook.Services.Vision.Image
{
    /// <summary>
    /// Bounded Windows WIC WebP pixel-decode check used during local image import.
    /// Avoids adding external codecs or WindowsBase dependencies to Rook.csproj.
    /// </summary>
    internal static class WicWebpValidator
    {
        private static readonly Guid ClsidWicImagingFactory = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
        private static readonly Guid PixelFormat32bppBgra = new("6FDDC324-4E03-4BFE-B185-3D77768DC90F");
        private static readonly Guid ContainerFormatWebp = new("E094B0E2-67F2-45B3-B0EA-115337CA7CF3");
        private const int WicCodecNotFound = unchecked((int)0x88982F50);
        private const int WicBitmapInterpolationModeFant = 3;

        internal static bool IsWebpCodecAvailable()
        {
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            try
            {
                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
                if (factoryType is null)
                    return false;

                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                var format = ContainerFormatWebp;
                factory.CreateDecoder(ref format, IntPtr.Zero, out decoder);
                return decoder is not null;
            }
            catch (COMException)
            {
                return false;
            }
            finally
            {
                ReleaseCom(decoder);
                ReleaseCom(factory);
            }
        }

        internal static bool Validate(byte[] bytes, ImageDimensions expected, out string? error) =>
            Validate(bytes, expected, DecodeWithWic, out error);

        internal static bool Validate(
            byte[] bytes,
            ImageDimensions expected,
            Action<byte[], ImageDimensions> decodeAction,
            out string? error)
        {
            error = null;
            try
            {
                decodeAction(bytes, expected);
                return true;
            }
            catch (COMException ex) when (ex.ErrorCode == WicCodecNotFound)
            {
                error = "Windows WebP codec is unavailable; WebP pixel data could not be validated.";
                return false;
            }
            catch (COMException)
            {
                error = "Image pixel data could not be decoded.";
                return false;
            }
            catch (InvalidOperationException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void DecodeWithWic(byte[] bytes, ImageDimensions expected)
        {
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IWICFormatConverter? converter = null;
            IStream? stream = null;
            var rowBuffer = IntPtr.Zero;

            try
            {
                var hr = CreateStreamOnHGlobal(IntPtr.Zero, true, out stream);
                if (hr < 0 || stream is null)
                    throw new InvalidOperationException("Windows WebP decoder stream could not be initialized.");

                stream.Write(bytes, bytes.Length, IntPtr.Zero);
                stream.Seek(0, 0, IntPtr.Zero);

                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory);
                if (factoryType is null)
                    throw new InvalidOperationException("Windows WIC imaging factory is unavailable; WebP pixel data could not be validated.");

                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                factory.CreateDecoderFromStream(stream, IntPtr.Zero, 1, out decoder);
                decoder.GetFrame(0, out frame);
                frame.GetSize(out var w, out var h);
                if (w != (uint)expected.Width || h != (uint)expected.Height)
                    throw new InvalidOperationException("Image pixel data dimensions do not match its header.");

                // Convert to 32bppBGRA and copy the first row (1-row WICRect) to force
                // full VP8/VP8L frame decode without allocating a giant full-frame managed buffer.
                factory.CreateFormatConverter(out converter);
                var bgra = PixelFormat32bppBgra;
                var source = (IWICBitmapSource)frame;
                converter.Initialize(source, ref bgra, 0, IntPtr.Zero, 0.0, 0);
                var rect = new WicRect { X = 0, Y = 0, Width = expected.Width, Height = 1 };
                var stride = checked((uint)expected.Width * 4u);
                rowBuffer = Marshal.AllocHGlobal(checked((int)stride));
                converter.CopyPixels(ref rect, stride, stride, rowBuffer);
            }
            finally
            {
                if (rowBuffer != IntPtr.Zero)
                    Marshal.FreeHGlobal(rowBuffer);
                ReleaseCom(converter);
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
                ReleaseCom(stream);
            }
        }

        internal static Bitmap DecodeScaledBitmap(string sourcePath, int maxEdge)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new ArgumentException("Source path is required.", nameof(sourcePath));
            if (maxEdge <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxEdge));

            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            bool handleAdded = false;
            IWICImagingFactory? factory = null;
            IWICBitmapDecoder? decoder = null;
            IWICBitmapFrameDecode? frame = null;
            IWICFormatConverter? converter = null;
            IWICBitmapScaler? scaler = null;
            Bitmap? bitmap = null;

            try
            {
                fs.SafeFileHandle.DangerousAddRef(ref handleAdded);
                var factoryType = Type.GetTypeFromCLSID(ClsidWicImagingFactory)
                    ?? throw new InvalidOperationException("Windows WIC imaging factory is unavailable.");

                factory = (IWICImagingFactory)Activator.CreateInstance(factoryType)!;
                factory.CreateDecoderFromFileHandle(fs.SafeFileHandle.DangerousGetHandle(), IntPtr.Zero, 1, out decoder);
                decoder.GetFrame(0, out frame);
                frame.GetSize(out uint srcW, out uint srcH);
                if (srcW == 0
                    || srcH == 0
                    || srcW > ImageDimensionValidator.MaxEdgePixels
                    || srcH > ImageDimensionValidator.MaxEdgePixels
                    || (long)srcW * srcH > ImageDimensionValidator.MaxSingleOutputPixelArea)
                {
                    throw new InvalidOperationException("WebP image dimensions are outside supported thumbnail bounds.");
                }

                double scale = Math.Max(srcW, srcH) > maxEdge
                    ? (double)maxEdge / Math.Max(srcW, srcH)
                    : 1.0;
                int targetW = Math.Max(1, (int)Math.Round(srcW * scale));
                int targetH = Math.Max(1, (int)Math.Round(srcH * scale));

                factory.CreateFormatConverter(out converter);
                var bgra = PixelFormat32bppBgra;
                converter.Initialize((IWICBitmapSource)frame, ref bgra, 0, IntPtr.Zero, 0.0, 0);

                factory.CreateBitmapScaler(out scaler);
                scaler.Initialize((IWICBitmapSource)converter, (uint)targetW, (uint)targetH, WicBitmapInterpolationModeFant);

                bitmap = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
                var bmpRect = new Rectangle(0, 0, targetW, targetH);
                var bmpData = bitmap.LockBits(bmpRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
                try
                {
                    if (bmpData.Stride < targetW * 4)
                        throw new InvalidOperationException("Unexpected GDI+ bitmap stride.");
                    var wicRect = new WicRect { X = 0, Y = 0, Width = targetW, Height = targetH };
                    uint bufSize = checked((uint)(bmpData.Stride * targetH));
                    scaler.CopyPixels(ref wicRect, (uint)bmpData.Stride, bufSize, bmpData.Scan0);
                }
                finally
                {
                    bitmap.UnlockBits(bmpData);
                }

                var result = bitmap;
                bitmap = null;
                return result;
            }
            catch
            {
                bitmap?.Dispose();
                throw;
            }
            finally
            {
                ReleaseCom(scaler);
                ReleaseCom(converter);
                ReleaseCom(frame);
                ReleaseCom(decoder);
                ReleaseCom(factory);
                if (handleAdded)
                    fs.SafeFileHandle.DangerousRelease();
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
            void CreateBitmapScaler(out IWICBitmapScaler ppIBitmapScaler);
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
            void Initialize(IWICBitmapSource pISource, uint uiWidth, uint uiHeight, int mode);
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
