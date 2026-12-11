using System;
using System.IO;

namespace Rook.Services.Vision.Image
{
    internal readonly record struct ValidatedImageDimensions(int Width, int Height);

    internal static class ImageDimensionValidator
    {
        internal const int MaxEdgePixels = 24576;
        internal const long MaxSingleOutputPixelArea = 75_000_000L;
        internal const long MaxLayerPixelArea = 25_000_000L;

        public static bool TryReadDimensions(
            string path,
            string detectedMime,
            out ValidatedImageDimensions dimensions)
        {
            dimensions = default;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            bool parsed = detectedMime switch
            {
                "image/png" => TryReadPngDimensions(stream, out dimensions),
                "image/jpeg" => TryReadJpegDimensions(stream, out dimensions),
                "image/gif" => TryReadGifDimensions(stream, out dimensions),
                "image/webp" => TryReadWebpDimensions(stream, out dimensions),
                _ => false,
            };
            return parsed && dimensions.Width > 0 && dimensions.Height > 0;
        }

        public static bool TryValidateFile(
            string path,
            string detectedMime,
            long maxPixelArea,
            out ValidatedImageDimensions dimensions,
            out string? error)
        {
            dimensions = default;
            error = null;
            if (!TryReadDimensions(path, detectedMime, out dimensions))
            {
                error = $"Unable to read valid {detectedMime} header or image framing.";
                return false;
            }

            if (dimensions.Width > MaxEdgePixels || dimensions.Height > MaxEdgePixels)
            {
                error = $"Image dimensions {dimensions.Width}x{dimensions.Height} exceed maximum edge bound ({MaxEdgePixels}px).";
                return false;
            }

            long area = (long)dimensions.Width * dimensions.Height;
            if (area > maxPixelArea)
            {
                error = $"Image pixel area {dimensions.Width}x{dimensions.Height} ({area} px) exceeds maximum allowed budget ({maxPixelArea} px).";
                return false;
            }

            return true;
        }

        private static bool TryReadPngDimensions(Stream stream, out ValidatedImageDimensions dimensions)
        {
            dimensions = default;
            var hdr = new byte[33];
            if (ReadExact(stream, hdr, 33) < 33) return false;

            if (hdr[0] != 0x89 || hdr[1] != 0x50 || hdr[2] != 0x4E || hdr[3] != 0x47
                || hdr[4] != 0x0D || hdr[5] != 0x0A || hdr[6] != 0x1A || hdr[7] != 0x0A)
                return false;

            uint ihdrLen = ReadUInt32BE(hdr, 8);
            if (ihdrLen != 13) return false;
            if (hdr[12] != (byte)'I' || hdr[13] != (byte)'H' || hdr[14] != (byte)'D' || hdr[15] != (byte)'R')
                return false;
            if (ComputeCrc32(hdr, 12, 17) != ReadUInt32BE(hdr, 29)) return false;

            uint w = ReadUInt32BE(hdr, 16);
            uint h = ReadUInt32BE(hdr, 20);
            if (w == 0 || h == 0 || w > int.MaxValue || h > int.MaxValue) return false;

            bool sawIdat = false;
            var chunkHdr = new byte[8];
            var crcBuf = new byte[4];
            for (int chunks = 0; chunks < 65536; chunks++)
            {
                if (ReadExact(stream, chunkHdr, 8) < 8) return false;
                uint len = ReadUInt32BE(chunkHdr, 0);
                if (len > int.MaxValue - 4) return false;

                bool isIdat = chunkHdr[4] == (byte)'I' && chunkHdr[5] == (byte)'D'
                    && chunkHdr[6] == (byte)'A' && chunkHdr[7] == (byte)'T';
                bool isIend = chunkHdr[4] == (byte)'I' && chunkHdr[5] == (byte)'E'
                    && chunkHdr[6] == (byte)'N' && chunkHdr[7] == (byte)'D';

                if (isIend)
                {
                    if (len != 0 || ReadExact(stream, crcBuf, 4) < 4) return false;
                    if (ReadUInt32BE(crcBuf, 0) != 0xAE426082u) return false;
                    if (!sawIdat) return false;
                    dimensions = new ValidatedImageDimensions((int)w, (int)h);
                    return true;
                }

                if (isIdat && len > 0) sawIdat = true;
                if (!SkipBytes(stream, (long)len + 4)) return false;
            }
            return false;
        }

        internal static uint ComputeCrc32(byte[] data, int offset, int length)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < length; i++)
            {
                crc ^= data[offset + i];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
            return crc ^ 0xFFFFFFFFu;
        }

        private static bool TryReadGifDimensions(Stream stream, out ValidatedImageDimensions dimensions)
        {
            dimensions = default;
            var buf = new byte[10];
            if (ReadExact(stream, buf, 10) < 10) return false;
            if (buf[0] != (byte)'G' || buf[1] != (byte)'I' || buf[2] != (byte)'F'
                || buf[3] != (byte)'8' || (buf[4] != (byte)'7' && buf[4] != (byte)'9') || buf[5] != (byte)'a')
                return false;

            int w = buf[6] | (buf[7] << 8);
            int h = buf[8] | (buf[9] << 8);
            if (w <= 0 || h <= 0) return false;
            dimensions = new ValidatedImageDimensions(w, h);
            return true;
        }

        private static bool TryReadJpegDimensions(Stream stream, out ValidatedImageDimensions dimensions)
        {
            dimensions = default;
            var reader = new BufferedStreamReader(stream);
            var sig = new byte[2];
            if (reader.ReadExact(sig, 2) < 2 || sig[0] != 0xFF || sig[1] != 0xD8) return false;

            var seg = new byte[7];
            bool hasSof = false;
            bool hasSos = false;
            ValidatedImageDimensions candidate = default;
            int? pendingMarker = null;

            for (int segments = 0; segments < 65536; segments++)
            {
                int marker;
                if (pendingMarker.HasValue)
                {
                    marker = pendingMarker.Value;
                    pendingMarker = null;
                }
                else
                {
                    int b = reader.ReadByte();
                    if (b != 0xFF) return false;
                    do { marker = reader.ReadByte(); if (marker < 0) return false; } while (marker == 0xFF);
                }

                if (marker == 0x00 || marker == 0xD8) return false;
                if (marker == 0xD9)
                {
                    if (!hasSof || !hasSos) return false;
                    dimensions = candidate;
                    return true;
                }
                if ((marker >= 0xD0 && marker <= 0xD7) || marker == 0x01) continue; // RST / TEM

                if (reader.ReadExact(seg, 2) < 2) return false;
                int length = (seg[0] << 8) | seg[1];
                if (length < 2) return false;

                bool isSof = (marker >= 0xC0 && marker <= 0xC3)
                    || (marker >= 0xC5 && marker <= 0xC7)
                    || (marker >= 0xC9 && marker <= 0xCB)
                    || (marker >= 0xCD && marker <= 0xCF);
                if (isSof)
                {
                    if (length < 7 || reader.ReadExact(seg, 5, offset: 2) < 5) return false;
                    int h = (seg[3] << 8) | seg[4];
                    int w = (seg[5] << 8) | seg[6];
                    if (w <= 0 || h <= 0) return false;
                    if (!hasSof)
                    {
                        candidate = new ValidatedImageDimensions(w, h);
                        hasSof = true;
                    }
                    if (!reader.Skip(length - 7)) return false;
                    continue;
                }

                if (!reader.Skip(length - 2)) return false;

                if (marker == 0xDA) // SOS
                {
                    if (!hasSof) return false;
                    hasSos = true;
                    if (!reader.ScanEntropyUntilNextMarker(out int nextMarker)) return false;
                    if (nextMarker == 0xD9)
                    {
                        dimensions = candidate;
                        return true;
                    }
                    pendingMarker = nextMarker;
                }
            }

            return false;
        }

        private ref struct BufferedStreamReader
        {
            private readonly Stream _stream;
            private readonly byte[] _buf;
            private int _pos;
            private int _len;

            public BufferedStreamReader(Stream stream)
            {
                _stream = stream;
                _buf = new byte[8192];
                _pos = 0;
                _len = 0;
            }

            public int ReadByte()
            {
                if (_pos >= _len && !Refill()) return -1;
                return _buf[_pos++];
            }

            public int ReadExact(byte[] dest, int count, int offset = 0)
            {
                int total = 0;
                while (total < count)
                {
                    int avail = _len - _pos;
                    if (avail <= 0)
                    {
                        if (!Refill()) break;
                        avail = _len - _pos;
                    }
                    int take = Math.Min(count - total, avail);
                    Buffer.BlockCopy(_buf, _pos, dest, offset + total, take);
                    _pos += take;
                    total += take;
                }
                return total;
            }

            public bool Skip(long count)
            {
                if (count < 0) return false;
                if (count == 0) return true;
                int avail = _len - _pos;
                if (count <= avail)
                {
                    _pos += (int)count;
                    return true;
                }
                count -= avail;
                _pos = _len;
                return SkipBytes(_stream, count);
            }

            public bool ScanEntropyUntilNextMarker(out int nextMarker)
            {
                nextMarker = -1;
                while (true)
                {
                    if (_pos >= _len && !Refill()) return false;
                    int markerPrefix = Array.IndexOf<byte>(_buf, 0xFF, _pos, _len - _pos);
                    if (markerPrefix < 0)
                    {
                        _pos = _len;
                        continue;
                    }

                    _pos = markerPrefix + 1;
                    int next;
                    do
                    {
                        next = ReadByte();
                        if (next < 0) return false;
                    }
                    while (next == 0xFF);

                    if (next == 0x00 || (next >= 0xD0 && next <= 0xD7))
                        continue;

                    nextMarker = next;
                    return true;
                }
            }

            private bool Refill()
            {
                _pos = 0;
                _len = _stream.Read(_buf, 0, _buf.Length);
                return _len > 0;
            }
        }

        private static bool TryReadWebpDimensions(Stream stream, out ValidatedImageDimensions dimensions)
        {
            dimensions = default;
            var hdr = new byte[30];
            int read = ReadExact(stream, hdr, 30);
            if (read < 20) return false;
            if (hdr[0] != (byte)'R' || hdr[1] != (byte)'I' || hdr[2] != (byte)'F' || hdr[3] != (byte)'F'
                || hdr[8] != (byte)'W' || hdr[9] != (byte)'E' || hdr[10] != (byte)'B' || hdr[11] != (byte)'P')
                return false;
            uint riffSize = (uint)(hdr[4] | (hdr[5] << 8) | (hdr[6] << 16) | (hdr[7] << 24));
            if (riffSize < 12) return false;
            if (stream.CanSeek && 8L + riffSize > stream.Length) return false;

            if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)' ')
            {
                if (read < 30 || hdr[23] != 0x9D || hdr[24] != 0x01 || hdr[25] != 0x2A) return false;
                int w = (hdr[26] | (hdr[27] << 8)) & 0x3FFF;
                int h = (hdr[28] | (hdr[29] << 8)) & 0x3FFF;
                if (w <= 0 || h <= 0) return false;
                dimensions = new ValidatedImageDimensions(w, h);
                return true;
            }
            if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'L')
            {
                if (read < 25 || hdr[20] != 0x2F) return false;
                uint bits = (uint)(hdr[21] | (hdr[22] << 8) | (hdr[23] << 16) | (hdr[24] << 24));
                int w = (int)(bits & 0x3FFF) + 1;
                int h = (int)((bits >> 14) & 0x3FFF) + 1;
                dimensions = new ValidatedImageDimensions(w, h);
                return true;
            }
            if (hdr[12] == (byte)'V' && hdr[13] == (byte)'P' && hdr[14] == (byte)'8' && hdr[15] == (byte)'X')
            {
                if (read < 30) return false;
                int w = 1 + (hdr[24] | (hdr[25] << 8) | (hdr[26] << 16));
                int h = 1 + (hdr[27] | (hdr[28] << 8) | (hdr[29] << 16));
                dimensions = new ValidatedImageDimensions(w, h);
                return true;
            }
            return false;
        }

        private static uint ReadUInt32BE(byte[] b, int offset) =>
            ((uint)b[offset] << 24) | ((uint)b[offset + 1] << 16) | ((uint)b[offset + 2] << 8) | b[offset + 3];

        private static int ReadExact(Stream stream, byte[] buffer, int count, int offset = 0)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, offset + total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static bool SkipBytes(Stream stream, long count)
        {
            if (count == 0) return true;
            if (stream.CanSeek)
            {
                if (stream.Position + count > stream.Length) return false;
                stream.Seek(count, SeekOrigin.Current);
                return true;
            }
            byte[] scratch = new byte[(int)Math.Min(4096, count)];
            while (count > 0)
            {
                int n = stream.Read(scratch, 0, (int)Math.Min(scratch.Length, count));
                if (n <= 0) return false;
                count -= n;
            }
            return true;
        }
    }
}
