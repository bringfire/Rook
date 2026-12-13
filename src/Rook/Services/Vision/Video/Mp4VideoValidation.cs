using System;
using System.Text;

namespace Rook.Services.Vision.Video
{
    // Validate the bounded ISO BMFF container before publication. Codec decoding
    // and quality are separate; a file-type header alone is not a video.
    internal static class Mp4VideoValidation
    {
        // Read the movie duration, not a single audio or video track. Version 1
        // movie headers use 64-bit creation, modification and duration fields.
        internal static double? SourceDurationSeconds(ReadOnlySpan<byte> bytes)
        {
            if (!IsValid(bytes)
                || !Find(bytes, 0, bytes.Length, "moov", out var movie, out var movieEnd)
                || !Find(bytes, movie, movieEnd, "mvhd", out var header, out var headerEnd)
                || headerEnd - header < 20) return null;
            bool wide = bytes[header] == 1;
            if (bytes[header] > 1 || (wide && headerEnd - header < 32)) return null;
            var scale = Read32(bytes, header + (wide ? 20 : 12));
            ulong duration = wide
                ? ((ulong)Read32(bytes, header + 24) << 32) | Read32(bytes, header + 28)
                : Read32(bytes, header + 16);
            return scale == 0 || duration == 0 ? null : (double)duration / scale;
        }

        public static bool IsValid(ReadOnlySpan<byte> bytes)
        {
            bool fileType = false, videoTrack = false, media = false;
            for (int offset = 0; offset < bytes.Length;)
            {
                if (!Box(bytes, offset, bytes.Length, out var type, out var payload, out var end)) return false;
                if (type == "ftyp") fileType |= end - payload >= 8;
                if (type == "mdat") media |= end > payload;
                if (type == "moov")
                {
                    for (int child = payload; child < end;)
                    {
                        if (!Box(bytes, child, end, out var childType, out var childPayload, out var childEnd)) return false;
                        if (childType == "trak") videoTrack |= VideoTrack(bytes, childPayload, childEnd);
                        child = childEnd;
                    }
                }
                offset = end;
            }
            return fileType && videoTrack && media;
        }
        private static bool VideoTrack(ReadOnlySpan<byte> bytes, int start, int end)
        {
            if (!Find(bytes, start, end, "mdia", out var mdia, out var mdiaEnd)
                || !Find(bytes, mdia, mdiaEnd, "hdlr", out var handler, out var handlerEnd)
                || handlerEnd - handler < 12 || FourCc(bytes, handler + 8) != "vide"
                || !Find(bytes, mdia, mdiaEnd, "minf", out var minf, out var minfEnd)
                || !Find(bytes, minf, minfEnd, "stbl", out var stbl, out var stblEnd)
                || !Find(bytes, stbl, stblEnd, "stsd", out var stsd, out var stsdEnd)
                || stsdEnd - stsd < 8 || Read32(bytes, stsd + 4) == 0) return false;
            if (!Box(bytes, stsd + 8, stsdEnd, out var codec, out var sample, out var sampleEnd) || sampleEnd - sample < 78) return false;
            return codec is "avc1" or "avc3" or "hvc1" or "hev1" or "av01" or "vp09" or "mp4v" or "encv";
        }
        private static bool Find(ReadOnlySpan<byte> bytes, int start, int end, string wanted, out int payload, out int boxEnd)
        {
            for (int offset = start; offset < end;)
            {
                if (!Box(bytes, offset, end, out var type, out payload, out boxEnd)) return false;
                if (type == wanted) return true;
                offset = boxEnd;
            }
            payload = boxEnd = 0; return false;
        }
        private static bool Box(ReadOnlySpan<byte> bytes, int offset, int limit, out string type, out int payload, out int end)
        {
            type = ""; payload = end = 0;
            if (offset < 0 || limit > bytes.Length || limit - offset < 8) return false;
            ulong size = Read32(bytes, offset); int header = 8;
            if (size == 1)
            {
                if (limit - offset < 16) return false;
                size = ((ulong)Read32(bytes, offset + 8) << 32) | Read32(bytes, offset + 12); header = 16;
            }
            if (size == 0) size = (ulong)(limit - offset);
            if (size < (ulong)header || size > (ulong)(limit - offset)) return false;
            type = FourCc(bytes, offset + 4); payload = offset + header; end = offset + (int)size; return true;
        }
        private static string FourCc(ReadOnlySpan<byte> bytes, int offset) => Encoding.ASCII.GetString(bytes.Slice(offset, 4).ToArray());
        private static uint Read32(ReadOnlySpan<byte> bytes, int offset) => ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) | ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
    }
}
