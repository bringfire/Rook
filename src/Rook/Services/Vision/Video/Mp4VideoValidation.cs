using System;
using System.Text;

namespace Rook.Services.Vision.Video
{
    // A small overlay for the upload stream only. The artifact, source hash and cached
    // bytes remain identical even if a read is cancelled or the stream is rewound.
    internal sealed record Mp4HeaderPatch(int Start, byte[] Bytes, int AudioTailMs)
    {
        internal void Apply(int position, byte[] destination, int offset, int count)
        {
            int first = Math.Max(Start, position), last = Math.Min(Start + Bytes.Length, position + count);
            if (first < last) Buffer.BlockCopy(Bytes, first - Start, destination, offset + first - position, last - first);
        }
    }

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

        // Omni's 15 s MP4s sometimes include an extra AAC packet tail. Only handle
        // the known v0 layout with padding immediately after moov. A presentation
        // edit leaves sample data, chunk offsets and the video timeline untouched.
        internal static Mp4HeaderPatch? EditAudioTail(ReadOnlySpan<byte> bytes)
        {
            const int editSize = 36;
            if (SourceDurationSeconds(bytes) is not (> 15 and <= 15.1)
                || !Find(bytes, 0, bytes.Length, "moov", out int movie, out int end)
                || end - movie > 256 * 1024 || Read32(bytes, movie - 8) != end - movie + 8
                || !Box(bytes, end, bytes.Length, out var next, out int free, out int freeEnd)
                || next != "free" || free != end + 8 || freeEnd - free < editSize
                || !Find(bytes, movie, end, "mvhd", out int header, out _) || bytes[header] != 0
                || Read32(bytes, header + 12) != 1000) return null;

            int audio = 0, audioHeader = 0, insert = 0, video = 0;
            for (int p = movie; p < end;)
            {
                if (!Box(bytes, p, end, out var kind, out int track, out int trackEnd)) return null;
                p = trackEnd;
                if (kind == "mvex") return null;
                if (kind != "trak") continue;
                if (Read32(bytes, track - 8) != trackEnd - track + 8
                    || !Find(bytes, track, trackEnd, "tkhd", out int tk, out int tkEnd)
                    || tkEnd - tk < 24 || bytes[tk] != 0
                    || !Find(bytes, track, trackEnd, "mdia", out int md, out int mdEnd)
                    || !Find(bytes, md, mdEnd, "hdlr", out int handler, out int handlerEnd)
                    || handlerEnd - handler < 12) return null;
                uint ticks = Read32(bytes, tk + 20);
                switch (FourCc(bytes, handler + 8))
                {
                    case "vide" when video == 0 && ticks == 15000:
                        video = track;
                        break;
                    case "soun" when audio == 0 && ticks == Read32(bytes, header + 16):
                        if (Find(bytes, track, trackEnd, "edts", out _, out _)) return null;
                        audio = track; audioHeader = tk; insert = tkEnd;
                        break;
                    default: return null;
                }
            }
            if (audio == 0 || video == 0 || insert <= header + 16) return null;
            int start = movie - 8;
            var patch = bytes.Slice(start, free + editSize - start).ToArray();
            Buffer.BlockCopy(patch, insert - start, patch, insert - start + editSize, end - insert);
            void Put(int at, uint value)
            {
                int i = at - start;
                patch[i] = (byte)(value >> 24); patch[i + 1] = (byte)(value >> 16);
                patch[i + 2] = (byte)(value >> 8); patch[i + 3] = (byte)value;
            }
            Put(start, (uint)(end - start + editSize));
            Put(header + 16, 15000);
            Put(audio - 8, Read32(bytes, audio - 8) + editSize);
            Put(audioHeader + 20, 15000);
            Put(insert, editSize); Put(insert + 4, 0x65647473); // edts
            Put(insert + 8, 28); Put(insert + 12, 0x656c7374); // elst
            Put(insert + 16, 0); Put(insert + 20, 1); // v0, one entry
            Put(insert + 24, 15000); Put(insert + 28, 0); Put(insert + 32, 0x00010000); // 15 s from zero, rate 1
            Put(end + editSize, (uint)(freeEnd - end - editSize));
            Put(end + editSize + 4, 0x66726565); // free
            return new(start, patch, (int)Read32(bytes, header + 16) - 15000);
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
