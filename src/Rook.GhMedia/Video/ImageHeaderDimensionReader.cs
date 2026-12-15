using System;
using System.Buffers.Binary;
using System.IO;

namespace Rook.GhMedia.Video
{
    /// <summary>
    /// Bounded, zero-pixel-allocation header dimension parser operating directly on an
    /// already-open seekable Stream (never opening files through WIC or GDI+ Image.FromStream).
    /// </summary>
    internal static class ImageHeaderDimensionReader
    {
        private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        public static (int Width, int Height) ReadValidatedDimensions(
            Stream stream,
            string expectedFormat,
            int maxWidth,
            int maxHeight,
            long maxPixels)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead || !stream.CanSeek)
                throw new InvalidOperationException("Header validation requires an open readable seekable stream.");

            stream.Position = 0;
            bool parsed;
            int w, h;
            if (string.Equals(expectedFormat, "png", StringComparison.OrdinalIgnoreCase))
            {
                parsed = TryReadPngHeaderDimensions(stream, out w, out h);
            }
            else if (string.Equals(expectedFormat, "jpeg", StringComparison.OrdinalIgnoreCase)
                || string.Equals(expectedFormat, "jpg", StringComparison.OrdinalIgnoreCase))
            {
                parsed = TryReadJpegHeaderDimensions(stream, out w, out h);
            }
            else
            {
                throw new ArgumentException($"Unsupported header validation format '{expectedFormat}'.", nameof(expectedFormat));
            }

            stream.Position = 0;

            if (!parsed || w <= 0 || h <= 0)
                throw new InvalidOperationException($"Invalid or truncated {expectedFormat.ToUpperInvariant()} header dimensions.");

            if (w > maxWidth || h > maxHeight || (long)w * h > maxPixels)
            {
                throw new InvalidOperationException(
                    $"Extracted {expectedFormat.ToUpperInvariant()} dimensions {w}x{h} exceed limit ({maxWidth}x{maxHeight}, {maxPixels} pixels).");
            }

            return (w, h);
        }

        public static bool TryReadPngHeaderDimensions(Stream stream, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (stream == null || !stream.CanSeek || stream.Length < 24)
                return false;

            stream.Position = 0;
            Span<byte> header = stackalloc byte[24];
            if (!TryReadExact(stream, header))
                return false;

            if (!header[..8].SequenceEqual(PngSignature))
                return false;

            uint ihdrLen = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
            if (ihdrLen < 13)
                return false;

            if (header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
                return false;

            uint rawW = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(16, 4));
            uint rawH = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(20, 4));
            if (rawW == 0 || rawH == 0 || rawW > int.MaxValue || rawH > int.MaxValue)
                return false;

            width = (int)rawW;
            height = (int)rawH;
            return true;
        }

        public static bool TryReadJpegHeaderDimensions(Stream stream, out int width, out int height)
        {
            width = 0;
            height = 0;
            if (stream == null || !stream.CanSeek || stream.Length < 4)
                return false;

            stream.Position = 0;
            Span<byte> sig = stackalloc byte[2];
            if (!TryReadExact(stream, sig) || sig[0] != 0xFF || sig[1] != 0xD8)
                return false;

            const long maxHeaderScanBytes = 65536;
            const int maxMarkers = 128;
            int markers = 0;
            Span<byte> buf = stackalloc byte[7];

            while (markers++ < maxMarkers && stream.Position < Math.Min(stream.Length, maxHeaderScanBytes))
            {
                int b = stream.ReadByte();
                if (b < 0) return false;
                if (b != 0xFF) continue;

                int marker;
                do
                {
                    marker = stream.ReadByte();
                    if (marker < 0) return false;
                }
                while (marker == 0xFF);

                // Zero / fill / RST / standalone SOI / EOI markers have no length payload.
                if (marker == 0x00 || marker == 0x01 || marker == 0xD8 || (marker >= 0xD0 && marker <= 0xD7))
                    continue;
                if (marker == 0xD9 || marker == 0xDA) // EOI or SOS (scan data) reached before SOF
                    return false;

                if (!TryReadExact(stream, buf[..2]))
                    return false;
                ushort segLen = BinaryPrimitives.ReadUInt16BigEndian(buf[..2]);
                if (segLen < 2)
                    return false;

                bool isSof = (marker >= 0xC0 && marker <= 0xC3)
                    || (marker >= 0xC5 && marker <= 0xC7)
                    || (marker >= 0xC9 && marker <= 0xCB)
                    || (marker >= 0xCD && marker <= 0xCF);

                if (isSof)
                {
                    if (segLen < 7 || !TryReadExact(stream, buf[..5]))
                        return false;
                    // [0] = sample precision, [1..2] = height, [3..4] = width
                    height = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(1, 2));
                    width = BinaryPrimitives.ReadUInt16BigEndian(buf.Slice(3, 2));
                    return width > 0 && height > 0;
                }

                long nextPos = stream.Position + (segLen - 2);
                if (nextPos > stream.Length || nextPos > maxHeaderScanBytes)
                    return false;
                stream.Position = nextPos;
            }

            return false;
        }

        private static bool TryReadExact(Stream stream, Span<byte> dest)
        {
            int total = 0;
            while (total < dest.Length)
            {
                int n = stream.Read(dest[total..]);
                if (n <= 0) return false;
                total += n;
            }
            return true;
        }
    }
}
