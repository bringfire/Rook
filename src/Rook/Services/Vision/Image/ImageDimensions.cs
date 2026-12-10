using System;
using System.IO;
using System.IO.Compression;

namespace Rook.Services.Vision.Image
{
    internal readonly struct ImageDimensions
    {
        public ImageDimensions(int width, int height)
        {
            if (width <= 0)
                throw new ArgumentOutOfRangeException(nameof(width));
            if (height <= 0)
                throw new ArgumentOutOfRangeException(nameof(height));

            Width = width;
            Height = height;
            PixelCount = (long)width * height;
        }

        public int Width { get; }

        public int Height { get; }

        public long PixelCount { get; }

        public static bool TryRead(byte[] bytes, string mimeType, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (bytes is null || bytes.Length == 0 || string.IsNullOrWhiteSpace(mimeType))
                return false;

            try
            {
                if (string.Equals(mimeType, "image/png", StringComparison.Ordinal))
                    return TryReadPng(bytes, out dimensions);
                if (string.Equals(mimeType, "image/gif", StringComparison.Ordinal))
                    return TryReadGif(bytes, out dimensions);
                if (string.Equals(mimeType, "image/jpeg", StringComparison.Ordinal))
                    return TryReadJpeg(bytes, out dimensions);
                if (string.Equals(mimeType, "image/webp", StringComparison.Ordinal))
                    return TryReadWebp(bytes, out dimensions);
            }
            catch (ArgumentOutOfRangeException)
            {
                dimensions = default;
                return false;
            }
            catch (OverflowException)
            {
                dimensions = default;
                return false;
            }

            return false;
        }

        private static bool TryReadPng(byte[] bytes, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (bytes.Length < 24
                || bytes[0] != 0x89
                || bytes[1] != 0x50
                || bytes[2] != 0x4E
                || bytes[3] != 0x47
                || bytes[4] != 0x0D
                || bytes[5] != 0x0A
                || bytes[6] != 0x1A
                || bytes[7] != 0x0A
                || ReadInt32BigEndian(bytes, 8) != 13
                || bytes[12] != 0x49
                || bytes[13] != 0x48
                || bytes[14] != 0x44
                || bytes[15] != 0x52)
            {
                return false;
            }

            return TryCreate(ReadInt32BigEndian(bytes, 16), ReadInt32BigEndian(bytes, 20), out dimensions);
        }

        private static bool TryReadGif(byte[] bytes, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (bytes.Length < 10
                || bytes[0] != 0x47
                || bytes[1] != 0x49
                || bytes[2] != 0x46
                || bytes[3] != 0x38
                || (bytes[4] != 0x37 && bytes[4] != 0x39)
                || bytes[5] != 0x61)
            {
                return false;
            }

            return TryCreate(ReadUInt16LittleEndian(bytes, 6), ReadUInt16LittleEndian(bytes, 8), out dimensions);
        }

        private static bool TryReadJpeg(byte[] bytes, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8)
                return false;

            var offset = 2;
            while (offset < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                    return false;

                while (offset < bytes.Length && bytes[offset] == 0xFF)
                    offset++;

                if (offset >= bytes.Length)
                    return false;

                var marker = bytes[offset++];
                if (marker == 0x00 || marker == 0xD8)
                    return false;
                if (marker == 0xD9 || marker == 0xDA)
                    return false;
                if (IsStandaloneJpegMarker(marker))
                    continue;

                if (offset + 2 > bytes.Length)
                    return false;

                var segmentLength = ReadUInt16BigEndian(bytes, offset);
                if (segmentLength < 2)
                    return false;

                var segmentStart = offset + 2;
                var segmentEnd = (long)offset + segmentLength;
                if (segmentEnd > bytes.Length)
                    return false;

                if (IsStartOfFrameMarker(marker))
                {
                    if (segmentLength < 7 || segmentStart + 5 > bytes.Length)
                        return false;

                    return TryCreate(
                        ReadUInt16BigEndian(bytes, segmentStart + 3),
                        ReadUInt16BigEndian(bytes, segmentStart + 1),
                        out dimensions);
                }

                offset = (int)segmentEnd;
            }

            return false;
        }

        private static bool TryReadWebp(byte[] bytes, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (bytes.Length < 20
                || bytes[0] != 0x52
                || bytes[1] != 0x49
                || bytes[2] != 0x46
                || bytes[3] != 0x46
                || bytes[8] != 0x57
                || bytes[9] != 0x45
                || bytes[10] != 0x42
                || bytes[11] != 0x50)
            {
                return false;
            }

            var offset = 12;
            while (offset + 8 <= bytes.Length)
            {
                var chunkSize = ReadInt32LittleEndian(bytes, offset + 4);
                if (chunkSize < 0)
                    return false;

                var chunkDataStart = offset + 8;
                var chunkDataEnd = (long)chunkDataStart + chunkSize;
                if (chunkDataEnd > bytes.Length)
                    return false;

                if (IsFourCc(bytes, offset, 0x56, 0x50, 0x38, 0x58))
                    return TryReadWebpVp8x(bytes, chunkDataStart, chunkSize, out dimensions);
                if (IsFourCc(bytes, offset, 0x56, 0x50, 0x38, 0x20))
                    return TryReadWebpVp8(bytes, chunkDataStart, chunkSize, out dimensions);
                if (IsFourCc(bytes, offset, 0x56, 0x50, 0x38, 0x4C))
                    return TryReadWebpVp8l(bytes, chunkDataStart, chunkSize, out dimensions);

                offset = (int)chunkDataEnd + (chunkSize % 2);
            }

            return false;
        }

        private static bool TryReadWebpVp8x(byte[] bytes, int offset, int chunkSize, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (chunkSize < 10)
                return false;

            var width = 1 + ReadUInt24LittleEndian(bytes, offset + 4);
            var height = 1 + ReadUInt24LittleEndian(bytes, offset + 7);
            return TryCreate(width, height, out dimensions);
        }

        private static bool TryReadWebpVp8(byte[] bytes, int offset, int chunkSize, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (chunkSize < 10)
                return false;
            if ((bytes[offset] & 0x01) != 0)
                return false;
            if (bytes[offset + 3] != 0x9D || bytes[offset + 4] != 0x01 || bytes[offset + 5] != 0x2A)
                return false;

            var width = ReadUInt16LittleEndian(bytes, offset + 6) & 0x3FFF;
            var height = ReadUInt16LittleEndian(bytes, offset + 8) & 0x3FFF;
            return TryCreate(width, height, out dimensions);
        }

        private static bool TryReadWebpVp8l(byte[] bytes, int offset, int chunkSize, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (chunkSize < 5 || bytes[offset] != 0x2F)
                return false;

            var width = 1 + (bytes[offset + 1] | ((bytes[offset + 2] & 0x3F) << 8));
            var height = 1 + ((bytes[offset + 2] >> 6) | (bytes[offset + 3] << 2) | ((bytes[offset + 4] & 0x0F) << 10));
            return TryCreate(width, height, out dimensions);
        }

        private static bool TryCreate(int width, int height, out ImageDimensions dimensions)
        {
            dimensions = default;

            if (width <= 0 || height <= 0)
                return false;

            dimensions = new ImageDimensions(width, height);
            return true;
        }

        private static bool IsStandaloneJpegMarker(byte marker) =>
            marker == 0x01
            || (marker >= 0xD0 && marker <= 0xD7);

        private static bool IsStartOfFrameMarker(byte marker) =>
            marker == 0xC0
            || marker == 0xC1
            || marker == 0xC2
            || marker == 0xC3
            || marker == 0xC5
            || marker == 0xC6
            || marker == 0xC7
            || marker == 0xC9
            || marker == 0xCA
            || marker == 0xCB
            || marker == 0xCD
            || marker == 0xCE
            || marker == 0xCF;

        private static bool IsFourCc(byte[] bytes, int offset, byte first, byte second, byte third, byte fourth) =>
            bytes[offset] == first
            && bytes[offset + 1] == second
            && bytes[offset + 2] == third
            && bytes[offset + 3] == fourth;

        private static int ReadInt32BigEndian(byte[] bytes, int offset) =>
            (bytes[offset] << 24)
            | (bytes[offset + 1] << 16)
            | (bytes[offset + 2] << 8)
            | bytes[offset + 3];

        private static int ReadInt32LittleEndian(byte[] bytes, int offset) =>
            bytes[offset]
            | (bytes[offset + 1] << 8)
            | (bytes[offset + 2] << 16)
            | (bytes[offset + 3] << 24);

        private static int ReadUInt16BigEndian(byte[] bytes, int offset) =>
            (bytes[offset] << 8) | bytes[offset + 1];

        private static int ReadUInt16LittleEndian(byte[] bytes, int offset) =>
            bytes[offset] | (bytes[offset + 1] << 8);

        private static int ReadUInt24LittleEndian(byte[] bytes, int offset) =>
            bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);

        public static bool HasValidStructure(byte[] bytes, string mimeType)
        {
            if (!TryRead(bytes, mimeType, out _))
                return false;

            if (string.Equals(mimeType, "image/png", StringComparison.Ordinal))
                return HasValidPngStructure(bytes);
            if (string.Equals(mimeType, "image/jpeg", StringComparison.Ordinal))
                return HasValidJpegStructure(bytes);
            if (string.Equals(mimeType, "image/webp", StringComparison.Ordinal))
                return HasValidWebpStructure(bytes);
            if (string.Equals(mimeType, "image/gif", StringComparison.Ordinal))
                return HasValidGifStructure(bytes);

            return false;
        }

        private static bool HasValidPngStructure(byte[] bytes)
        {
            long offset = 8;
            var chunkIndex = 0;
            var width = 0;
            var height = 0;
            byte bitDepth = 0;
            byte colorType = 0;
            byte interlace = 0;
            using var idatStream = new MemoryStream();

            while (offset + 12 <= bytes.Length)
            {
                var pos = (int)offset;
                var length = (uint)ReadInt32BigEndian(bytes, pos);
                for (var i = 4; i < 8; i++)
                {
                    var b = bytes[pos + i];
                    if (!((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z')))
                        return false;
                }

                var nextOffset = offset + 12L + length;
                if (nextOffset > bytes.Length)
                    return false;

                var isIhdr = IsFourCc(bytes, pos + 4, (byte)'I', (byte)'H', (byte)'D', (byte)'R');
                var isIdat = IsFourCc(bytes, pos + 4, (byte)'I', (byte)'D', (byte)'A', (byte)'T');
                var isIend = IsFourCc(bytes, pos + 4, (byte)'I', (byte)'E', (byte)'N', (byte)'D');

                if (chunkIndex == 0)
                {
                    if (!isIhdr || length != 13)
                        return false;
                    width = ReadInt32BigEndian(bytes, pos + 8);
                    height = ReadInt32BigEndian(bytes, pos + 12);
                    bitDepth = bytes[pos + 16];
                    colorType = bytes[pos + 17];
                    var compression = bytes[pos + 18];
                    var filter = bytes[pos + 19];
                    interlace = bytes[pos + 20];
                    if (width <= 0 || height <= 0 || compression != 0 || filter != 0 || (interlace != 0 && interlace != 1))
                        return false;
                }
                else if (isIhdr)
                {
                    return false;
                }

                if (isIdat && length > 0)
                    idatStream.Write(bytes, pos + 8, (int)length);

                if (isIend)
                    return length == 0
                        && nextOffset == bytes.Length
                        && HasValidPngIdatPayload(idatStream.ToArray(), width, height, bitDepth, colorType, interlace);

                offset = nextOffset;
                chunkIndex++;
            }

            return false;
        }

        private static bool HasValidPngIdatPayload(
            byte[] idatBytes,
            int width,
            int height,
            byte bitDepth,
            byte colorType,
            byte interlace)
        {
            if (idatBytes.Length < 6)
                return false;

            var validDepth = colorType switch
            {
                0 => bitDepth is 1 or 2 or 4 or 8 or 16,
                2 => bitDepth is 8 or 16,
                3 => bitDepth is 1 or 2 or 4 or 8,
                4 => bitDepth is 8 or 16,
                6 => bitDepth is 8 or 16,
                _ => false,
            };
            if (!validDepth)
                return false;

            var samples = colorType switch
            {
                0 => 1,
                2 => 3,
                3 => 1,
                4 => 2,
                6 => 4,
                _ => 0,
            };

            long expectedBytes = 0;
            if (interlace == 0)
            {
                expectedBytes = (long)height * (1L + ((long)width * samples * bitDepth + 7L) / 8L);
            }
            else
            {
                int[] xStart = { 0, 4, 0, 2, 0, 1, 0 };
                int[] xStep = { 8, 8, 4, 4, 2, 2, 1 };
                int[] yStart = { 0, 0, 4, 0, 2, 0, 1 };
                int[] yStep = { 8, 8, 8, 4, 4, 2, 2 };
                for (var pass = 0; pass < 7; pass++)
                {
                    var pw = width <= xStart[pass] ? 0 : (width - xStart[pass] + xStep[pass] - 1) / xStep[pass];
                    var ph = height <= yStart[pass] ? 0 : (height - yStart[pass] + yStep[pass] - 1) / yStep[pass];
                    if (pw > 0 && ph > 0)
                        expectedBytes += (long)ph * (1L + ((long)pw * samples * bitDepth + 7L) / 8L);
                }
            }

            const long maxDecodedScanlineBytes = 512L * 1024L * 1024L;
            if (expectedBytes <= 0 || expectedBytes > maxDecodedScanlineBytes)
                return false;

            var cmf = idatBytes[0];
            var flg = idatBytes[1];
            if ((cmf & 0x0F) != 8 || (((cmf << 8) | flg) % 31) != 0 || (flg & 0x20) != 0)
                return false;

            try
            {
                using var deflateInput = new MemoryStream(idatBytes, 2, idatBytes.Length - 2, writable: false);
                using var deflate = new DeflateStream(deflateInput, CompressionMode.Decompress);
                var buffer = new byte[8192];
                long totalDecoded = 0;
                uint s1 = 1;
                uint s2 = 0;
                const uint modAdler = 65521;
                int read;
                while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    totalDecoded += read;
                    if (totalDecoded > expectedBytes)
                        return false;

                    for (var i = 0; i < read; i++)
                    {
                        s1 += buffer[i];
                        if (s1 >= modAdler) s1 -= modAdler;
                        s2 += s1;
                        if (s2 >= modAdler) s2 -= modAdler;
                    }
                }

                if (totalDecoded != expectedBytes)
                    return false;

                var actualAdler = (s2 << 16) | s1;
                var expectedAdler = (uint)ReadInt32BigEndian(idatBytes, idatBytes.Length - 4);
                return actualAdler == expectedAdler;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        private static bool HasValidJpegStructure(byte[] bytes)
        {
            var offset = 2;
            var hasSof = false;
            var hasSos = false;
            byte? pendingMarker = null;

            while (pendingMarker.HasValue || offset < bytes.Length)
            {
                byte marker;
                if (pendingMarker.HasValue)
                {
                    marker = pendingMarker.Value;
                    pendingMarker = null;
                }
                else
                {
                    if (bytes[offset] != 0xFF)
                        return false;
                    while (offset < bytes.Length && bytes[offset] == 0xFF)
                        offset++;
                    if (offset >= bytes.Length)
                        return false;
                    marker = bytes[offset++];
                }

                if (marker == 0x00 || marker == 0xD8)
                    return false;
                if (marker == 0xD9)
                    return hasSof && hasSos;
                if (IsStandaloneJpegMarker(marker))
                    continue;

                if (offset + 2 > bytes.Length)
                    return false;
                var segmentLength = ReadUInt16BigEndian(bytes, offset);
                if (segmentLength < 2 || (long)offset + segmentLength > bytes.Length)
                    return false;

                if (IsStartOfFrameMarker(marker))
                    hasSof = true;

                offset += segmentLength;

                if (marker == 0xDA)
                {
                    hasSos = true;
                    while (offset < bytes.Length)
                    {
                        if (bytes[offset] != 0xFF)
                        {
                            offset++;
                            continue;
                        }
                        while (offset < bytes.Length && bytes[offset] == 0xFF)
                            offset++;
                        if (offset >= bytes.Length)
                            return false;
                        var next = bytes[offset++];
                        if (next == 0x00 || (next >= 0xD0 && next <= 0xD7))
                            continue;
                        if (next == 0xD9)
                            return hasSof && hasSos;
                        pendingMarker = next;
                        break;
                    }
                }
            }

            return false;
        }

        private static bool HasValidWebpStructure(byte[] bytes)
        {
            if (bytes.Length < 20)
                return false;

            var riffSize = (uint)ReadInt32LittleEndian(bytes, 4);
            var riffEnd = 8L + riffSize;
            if (riffSize < 12 || riffEnd > bytes.Length)
                return false;

            long offset = 12;
            var hasFrameChunk = false;
            while (offset + 8 <= riffEnd)
            {
                var pos = (int)offset;
                var chunkSize = (uint)ReadInt32LittleEndian(bytes, pos + 4);
                var chunkEnd = offset + 8L + chunkSize;
                if (chunkEnd > riffEnd)
                    return false;

                var isVp8l = IsFourCc(bytes, pos, (byte)'V', (byte)'P', (byte)'8', (byte)'L');
                if (isVp8l && (chunkSize < 6 || bytes[pos + 8] != 0x2F || (bytes[pos + 12] >> 5) != 0))
                    return false;

                if (chunkSize > 0
                    && (IsFourCc(bytes, pos, (byte)'V', (byte)'P', (byte)'8', (byte)' ')
                        || isVp8l
                        || IsFourCc(bytes, pos, (byte)'A', (byte)'N', (byte)'M', (byte)'F')))
                {
                    hasFrameChunk = true;
                }

                var paddedEnd = chunkEnd + (chunkSize & 1L);
                offset = paddedEnd > riffEnd && chunkEnd == riffEnd ? chunkEnd : paddedEnd;
                if (offset > riffEnd)
                    return false;
            }

            return hasFrameChunk && offset == riffEnd;
        }

        private static bool HasValidGifStructure(byte[] bytes)
        {
            if (bytes.Length < 14)
                return false;

            var offset = 13;
            if ((bytes[10] & 0x80) != 0)
                offset += 3 * (1 << ((bytes[10] & 0x07) + 1));

            if (offset >= bytes.Length)
                return false;

            var hasImageDescriptor = false;
            while (offset < bytes.Length)
            {
                var block = bytes[offset++];
                if (block == 0x3B)
                    return hasImageDescriptor;

                if (block == 0x2C)
                {
                    if (offset + 9 > bytes.Length)
                        return false;
                    var frameWidth = ReadUInt16LittleEndian(bytes, offset + 4);
                    var frameHeight = ReadUInt16LittleEndian(bytes, offset + 6);
                    if (frameWidth <= 0 || frameHeight <= 0)
                        return false;
                    var packed = bytes[offset + 8];
                    offset += 9;
                    if ((packed & 0x80) != 0)
                        offset += 3 * (1 << ((packed & 0x07) + 1));
                    if (offset >= bytes.Length)
                        return false;
                    var lzwMinCodeSize = bytes[offset++];
                    if (lzwMinCodeSize is < 2 or > 8)
                        return false;
                    if (!ReadGifSubBlocks(bytes, ref offset, out var lzwData))
                        return false;
                    if (!hasImageDescriptor
                        && !CanDecodeGifLzw(lzwData, lzwMinCodeSize, (long)frameWidth * frameHeight))
                    {
                        return false;
                    }
                    hasImageDescriptor = true;
                }
                else if (block == 0x21)
                {
                    if (offset >= bytes.Length)
                        return false;
                    offset++; // extension label
                    if (!SkipGifSubBlocks(bytes, ref offset))
                        return false;
                }
                else
                {
                    return false;
                }
            }

            return false;
        }

        private static bool ReadGifSubBlocks(byte[] bytes, ref int offset, out byte[] data)
        {
            using var ms = new MemoryStream();
            while (offset < bytes.Length)
            {
                var subLength = bytes[offset++];
                if (subLength == 0)
                {
                    data = ms.ToArray();
                    return true;
                }
                if (offset + subLength > bytes.Length)
                {
                    data = Array.Empty<byte>();
                    return false;
                }
                ms.Write(bytes, offset, subLength);
                offset += subLength;
            }

            data = Array.Empty<byte>();
            return false;
        }

        private static bool CanDecodeGifLzw(byte[] lzwData, int minCodeSize, long expectedPixels)
        {
            const long maxGifPixels = 67_108_864L;
            if (lzwData.Length == 0 || expectedPixels <= 0 || expectedPixels > maxGifPixels)
                return false;

            var clearCode = 1 << minCodeSize;
            var eoiCode = clearCode + 1;
            var codeSize = minCodeSize + 1;
            var nextCode = eoiCode + 1;
            var prevCode = -1;
            var lengths = new int[4096];
            for (var i = 0; i < clearCode; i++)
                lengths[i] = 1;

            var bitBuffer = 0;
            var bitCount = 0;
            var byteIndex = 0;
            long decodedPixels = 0;

            while (true)
            {
                while (bitCount < codeSize)
                {
                    if (byteIndex >= lzwData.Length)
                        return false;
                    bitBuffer |= lzwData[byteIndex++] << bitCount;
                    bitCount += 8;
                }

                var mask = (1 << codeSize) - 1;
                var code = bitBuffer & mask;
                bitBuffer >>= codeSize;
                bitCount -= codeSize;

                if (code == clearCode)
                {
                    codeSize = minCodeSize + 1;
                    nextCode = eoiCode + 1;
                    prevCode = -1;
                    continue;
                }

                if (code == eoiCode)
                    return decodedPixels >= expectedPixels;

                if (code > nextCode || (code == nextCode && prevCode < 0))
                    return false;

                var entryLen = code < nextCode ? lengths[code] : lengths[prevCode] + 1;
                decodedPixels += entryLen;
                if (decodedPixels > expectedPixels + 4096L)
                    return false;

                if (prevCode >= 0 && nextCode < 4096)
                {
                    lengths[nextCode++] = lengths[prevCode] + 1;
                    if (nextCode == (1 << codeSize) && codeSize < 12)
                        codeSize++;
                }

                prevCode = code;
            }
        }

        private static bool SkipGifSubBlocks(byte[] bytes, ref int offset)
        {
            while (offset < bytes.Length)
            {
                var subLength = bytes[offset++];
                if (subLength == 0)
                    return true;
                if (offset + subLength > bytes.Length)
                    return false;
                offset += subLength;
            }

            return false;
        }
    }
}
