using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Rook.Gh2.Reader
{
    internal sealed record RequirementPluginRecord(
        bool Core,
        Guid Id,
        string Name,
        IReadOnlyList<Guid> ObjectTypeIds,
        string Version);

    /// <summary>
    /// What phase 9 makes of one manifest (format description §8). A manifest is read while its entry's bytes are at
    /// hand, which is before phase 9's turn: so a refusal is kept here and raised when phase 9 is reached, and what
    /// the result says of the manifest is kept as the bytes it will be written with, never longer than the result
    /// itself may be.
    /// </summary>
    internal sealed class ManifestPart
    {
        /// <summary>The refusal of phase 9 for this manifest; null when the manifest is well-formed.</summary>
        public RefusalException? Refusal;

        /// <summary>Writes the manifest's array of the result into what holds it; null when <see cref="TooLong"/> or refused.</summary>
        public CanonWriter? Json;

        private ChunkSink? _held;

        /// <summary>The ids the manifest names; null when <see cref="TooLong"/>.</summary>
        public HashSet<Guid>? Ids;

        /// <summary>Parsed Requirements.root plugin descriptors; null when not Requirements.root, <see cref="TooLong"/>, or refused.</summary>
        public List<RequirementPluginRecord>? PluginRecords;

        /// <summary>True when the array alone is longer than the room the result has: the result will be refused for its length.</summary>
        public bool TooLong;

        /// <summary>The length of the array in bytes; 0 when it is not kept.</summary>
        public long Length => Json == null ? 0 : Json.Total;

        /// <summary>Begins an array that may be <paramref name="room"/> bytes long.</summary>
        public void Begin(long room)
        {
            _held = new ChunkSink();
            Json = new CanonWriter(_held, room, 4096);
            Ids = new HashSet<Guid>();
            PluginRecords = new List<RequirementPluginRecord>();
        }

        /// <summary>The manifest is read to its end: the array is complete.</summary>
        public void End()
        {
            Json?.Finish();
        }

        /// <summary>Writes the array into the result.</summary>
        public void WriteTo(CanonWriter w) => _held!.CopyTo(w);

        public void Drop()
        {
            Json = null;
            _held = null;
            Ids = null;
            PluginRecords = null;
            TooLong = true;
        }

        /// <summary>The manifest is refused: nothing of it is kept but the refusal.</summary>
        public void Fail(RefusalException refusal)
        {
            Refusal = refusal;
            Json = null;
            _held = null;
            Ids = null;
            PluginRecords = null;
        }
    }

    /// <summary>Phase 9: Requirements.root and Plugins.txt, each read in one pass over its bytes.</summary>
    internal static class Manifests
    {
        private static ManifestPart Begin(long room)
        {
            var part = new ManifestPart();
            if (room < 0) part.TooLong = true; else part.Begin(room);
            return part;
        }

        /// <summary>
        /// Requirements.root, an entry that passed phase 7 (the first <paramref name="length"/> bytes of
        /// <paramref name="data"/>). <paramref name="room"/> is how long its array may be; negative when the result
        /// is already known to be too long, and nothing is then kept.
        /// </summary>
        public static ManifestPart Requirements(byte[] data, int length, long room)
        {
            ManifestPart part = Begin(room);
            try
            {
                ReadRequirements(data, length, part);
                part.End();
            }
            catch (RefusalException refusal)
            {
                part.Fail(refusal);
            }
            return part;
        }

        private static void ReadRequirements(byte[] data, int length, ManifestPart part)
        {
            const string entry = "Requirements.root";
            ReadOnlySpan<byte> d = data.AsSpan(0, length);

            // One node Requirements with exactly one item count and exactly count children plugin[0], plugin[1], ...
            int pos = 0;
            NodeHead root = NodeHead.Read(d, ref pos);
            if (!d.Slice(root.NameOff, root.NameLen).SequenceEqual("Requirements"u8) || root.Index != -1 || root.ItemCount != 1)
                throw Refuse.ManifestMalformed(entry);
            var items = new ItemReader(data, pos, 1);
            items.MoveNext();
            if (!items.NameIs("count"u8) || items.Index != -1 || items.Code != Wire.Integer32) throw Refuse.ManifestMalformed(entry);
            int count = Wire.Int32(d, items.ValueOff);
            if (count < 0 || root.ChildCount != count) throw Refuse.ManifestMalformed(entry);
            pos = items.Position;

            Write(part, w => w.Raw((byte)'['));
            for (int k = 0; k < count; k++)
            {
                NodeHead plugin = NodeHead.Read(d, ref pos);
                if (!d.Slice(plugin.NameOff, plugin.NameLen).SequenceEqual("plugin"u8) || plugin.Index != k || plugin.ChildCount != 0 || plugin.ItemCount != 5)
                    throw Refuse.ManifestMalformed(entry);
                // Exactly five items; in the order of the file they are core, id, name, objects, version.
                var fields = new ItemReader(data, pos, 5);
                if (!Next(ref fields, "core"u8, Wire.Boolean)) throw Refuse.ManifestMalformed(entry);
                bool core = d[fields.ValueOff] != 0;
                if (!Next(ref fields, "id"u8, Wire.Guid128)) throw Refuse.ManifestMalformed(entry);
                int idOff = fields.ValueOff;
                if (!Next(ref fields, "name"u8, Wire.String)) throw Refuse.ManifestMalformed(entry);
                int nameOff = fields.ValueOff;
                if (!Next(ref fields, "objects"u8, -Wire.Guid128)) throw Refuse.ManifestMalformed(entry);
                int objectsOff = fields.ValueOff;
                int objects = fields.Count;
                if (!Next(ref fields, "version"u8, Wire.Version)) throw Refuse.ManifestMalformed(entry);
                int versionOff = fields.ValueOff;
                pos = fields.Position;

                if (part.Json == null) continue;
                try
                {
                    CanonWriter w = part.Json;
                    if (k > 0) w.Raw((byte)',');
                    w.Raw(core ? "{\"core\":true,\"id\":"u8 : "{\"core\":false,\"id\":"u8);
                    TreeValue.WriteGuid(w, d.Slice(idOff, 16));
                    w.Raw(",\"name\":"u8);
                    int p = nameOff;
                    TreeValue.WriteSingle(w, Wire.String, d, ref p);
                    // "objects" is an array of the result: always listed in full.
                    w.Raw(",\"objects\":["u8);
                    for (int g = 0; g < objects; g++)
                    {
                        if (g > 0) w.Raw((byte)',');
                        TreeValue.WriteGuid(w, d.Slice(objectsOff + 16 * g, 16));
                    }
                    w.Raw("],\"version\":"u8);
                    TreeValue.WriteVersion(w, d.Slice(versionOff, 16));
                    w.Raw((byte)'}');
                    var pluginGuid = new Guid(d.Slice(idOff, 16));
                    part.Ids!.Add(pluginGuid);
                    if (part.PluginRecords != null)
                    {
                        int np = nameOff;
                        int nameLen = Wire.ReadLength(d, ref np);
                        string pluginName = Encoding.UTF8.GetString(d.Slice(np, nameLen));
                        var objTypes = new Guid[objects];
                        for (int g = 0; g < objects; g++)
                        {
                            objTypes[g] = new Guid(d.Slice(objectsOff + 16 * g, 16));
                        }
                        var verSpan = d.Slice(versionOff, 16);
                        string pluginVer = string.Create(null, $"{BinaryPrimitives.ReadInt32LittleEndian(verSpan.Slice(0, 4))}.{BinaryPrimitives.ReadInt32LittleEndian(verSpan.Slice(4, 4))}.{BinaryPrimitives.ReadInt32LittleEndian(verSpan.Slice(8, 4))}.{BinaryPrimitives.ReadInt32LittleEndian(verSpan.Slice(12, 4))}");
                        part.PluginRecords.Add(new RequirementPluginRecord(core, pluginGuid, pluginName, objTypes, pluginVer));
                    }
                }
                catch (RefusalException)
                {
                    // Longer than the result may be. The manifest is still read to its end: phase 9 comes before that refusal.
                    part.Drop();
                }
            }
            Write(part, w => w.Raw((byte)']'));
        }

        private static void Write(ManifestPart part, Action<CanonWriter> write)
        {
            if (part.Json == null) return;
            try
            {
                write(part.Json);
            }
            catch (RefusalException)
            {
                part.Drop();
            }
        }

        private static bool Next(ref ItemReader items, ReadOnlySpan<byte> name, int code) =>
            items.MoveNext() && items.NameIs(name) && items.Index == -1 && items.Code == code;

        /// <summary>Plugins.txt; <paramref name="room"/> as for <see cref="Requirements"/>.</summary>
        public static ManifestPart PluginsTxt(ReadOnlySpan<byte> text, long room)
        {
            ManifestPart part = Begin(room);
            try
            {
                ReadPluginsTxt(text, part);
                part.End();
            }
            catch (RefusalException refusal)
            {
                part.Fail(refusal);
            }
            return part;
        }

        private static void ReadPluginsTxt(ReadOnlySpan<byte> text, ManifestPart part)
        {
            const string entry = "Plugins.txt";
            if (!Wire.IsValidUtf8(text)) throw Refuse.ManifestMalformed(entry);

            Write(part, w => w.Raw((byte)'['));
            bool first = true;
            int start = 0;
            while (start < text.Length)
            {
                int lf = text.Slice(start).IndexOf((byte)'\n');
                int end = lf < 0 ? text.Length : start + lf;
                ReadOnlySpan<byte> line = text.Slice(start, end - start);
                start = lf < 0 ? text.Length : end + 1;
                // A line ends with CR LF or LF.
                if (lf >= 0 && line.Length > 0 && line[line.Length - 1] == (byte)'\r') line = line.Slice(0, line.Length - 1);
                if (IsBlank(line)) continue;
                if (!TryParsePluginLine(line, out PluginLine parsed)) throw Refuse.ManifestMalformed(entry);
                if (part.Json != null)
                {
                    try
                    {
                        WritePluginLine(part, line, parsed, first);
                    }
                    catch (RefusalException)
                    {
                        part.Drop();
                    }
                }
                first = false;
            }
            Write(part, w => w.Raw((byte)']'));
        }

        /// <summary>Where the elements of one line of Plugins.txt are.</summary>
        private struct PluginLine
        {
            public bool Standard;
            public int VersionStart, VersionEnd, NameStart, NameEnd;
        }

        private static void WritePluginLine(ManifestPart part, ReadOnlySpan<byte> line, PluginLine parsed, bool first)
        {
            // The id: the token as written, with STANDARD read as 00000000, lower-case.
            Span<byte> id = stackalloc byte[36];
            Span<char> idChars = stackalloc char[36];
            for (int i = 0; i < 36; i++)
            {
                byte b = line[i];
                if (parsed.Standard && i < 8) b = (byte)'0';
                else if (b >= (byte)'A' && b <= (byte)'Z') b = (byte)(b + 32);
                id[i] = b;
                idChars[i] = (char)b;
            }

            CanonWriter w = part.Json!;
            if (!first) w.Raw((byte)',');
            w.Raw("{\"id\":"u8);
            w.StringUtf8(id);
            w.Raw(",\"id_text\":"u8);
            w.StringUtf8(line.Slice(0, 36));
            w.Raw(",\"name\":"u8);
            w.StringUtf8(line.Slice(parsed.NameStart, parsed.NameEnd - parsed.NameStart));
            w.Raw(",\"version\":"u8);
            w.StringUtf8(line.Slice(parsed.VersionStart, parsed.VersionEnd - parsed.VersionStart));
            w.Raw((byte)'}');
            part.Ids!.Add(Guid.ParseExact(idChars, "D"));
        }

        private static bool IsBlank(ReadOnlySpan<byte> line)
        {
            foreach (byte b in line)
                if (b != (byte)' ') return false;
            return true;
        }

        private static bool IsHex(byte b) => (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'a' && b <= (byte)'f') || (b >= (byte)'A' && b <= (byte)'F');

        /// <summary>id token, spaces, (version), spaces, "name", then nothing but spaces. False when the line does not fit.</summary>
        private static bool TryParsePluginLine(ReadOnlySpan<byte> line, out PluginLine parsed)
        {
            parsed = default;

            // A carriage return that does not end the line is not part of any element of a line.
            if (line.IndexOf((byte)'\r') >= 0) return false;

            // The id token: STANDARD or eight hexadecimal digits, then the remaining 27 characters of a GUID's text form.
            if (line.Length < 36) return false;
            ReadOnlySpan<byte> token = line.Slice(0, 36);
            bool standard = token.Slice(0, 8).SequenceEqual("STANDARD"u8);
            for (int i = 0; i < 36; i++)
            {
                byte b = token[i];
                if (i == 8 || i == 13 || i == 18 || i == 23)
                {
                    if (b != (byte)'-') return false;
                }
                else if (i < 8 && standard)
                {
                    continue;
                }
                else if (!IsHex(b))
                {
                    return false;
                }
            }

            int p = 36;
            int spaces = 0;
            while (p < line.Length && line[p] == (byte)' ') { p++; spaces++; }
            if (spaces == 0) return false;

            // ( one to four decimal numbers joined by dots )
            if (p >= line.Length || line[p] != (byte)'(') return false;
            p++;
            int versionStart = p;
            int numbers = 0;
            while (true)
            {
                int digits = 0;
                while (p < line.Length && line[p] >= (byte)'0' && line[p] <= (byte)'9') { p++; digits++; }
                if (digits == 0) return false;
                numbers++;
                if (p < line.Length && line[p] == (byte)'.')
                {
                    p++;
                    continue;
                }
                break;
            }
            if (numbers > 4) return false;
            int versionEnd = p;
            if (p >= line.Length || line[p] != (byte)')') return false;
            p++;

            spaces = 0;
            while (p < line.Length && line[p] == (byte)' ') { p++; spaces++; }
            if (spaces == 0) return false;

            // " a name without " "
            if (p >= line.Length || line[p] != (byte)'"') return false;
            p++;
            int nameStart = p;
            while (p < line.Length && line[p] != (byte)'"') p++;
            if (p >= line.Length) return false;
            int nameEnd = p;
            if (nameEnd == nameStart) return false;
            p++;
            while (p < line.Length)
            {
                if (line[p] != (byte)' ') return false;
                p++;
            }

            parsed = new PluginLine
            {
                Standard = standard,
                VersionStart = versionStart,
                VersionEnd = versionEnd,
                NameStart = nameStart,
                NameEnd = nameEnd,
            };
            return true;
        }
    }
}
