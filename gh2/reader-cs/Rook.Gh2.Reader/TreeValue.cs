using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace Rook.Gh2.Reader
{
    /// <summary>Turns stored bytes into the values of the tree form (contract/canonical-form.md §2 and §3).</summary>
    internal static class TreeValue
    {
        /// <summary>An array of more than this many elements is written as a digest.</summary>
        public const int ListedElements = 64;

        public static string? NameOf(int code)
        {
            switch (code)
            {
                case Wire.Boolean: return "Boolean";
                case Wire.Byte: return "Byte";
                case Wire.Integer32: return "Integer32";
                case Wire.DateTime64: return "DateTime64";
                case Wire.Guid128: return "Guid128";
                case Wire.Float32: return "Float32";
                case Wire.Float64: return "Float64";
                case Wire.Decimal96: return "Decimal96";
                case Wire.Complex128: return "Complex128";
                case Wire.Version: return "Version";
                case Wire.String: return "String";
                case Wire.FilePath: return "FilePath";
                default: return null;
            }
        }

        public static ReadOnlySpan<byte> NameUtf8(int code)
        {
            switch (code)
            {
                case Wire.Boolean: return "Boolean"u8;
                case Wire.Byte: return "Byte"u8;
                case Wire.Integer32: return "Integer32"u8;
                case Wire.DateTime64: return "DateTime64"u8;
                case Wire.Guid128: return "Guid128"u8;
                case Wire.Float32: return "Float32"u8;
                case Wire.Float64: return "Float64"u8;
                case Wire.Decimal96: return "Decimal96"u8;
                case Wire.Complex128: return "Complex128"u8;
                case Wire.Version: return "Version"u8;
                case Wire.String: return "String"u8;
                case Wire.FilePath: return "FilePath"u8;
                default: throw new ArgumentException("not a value type of the format", nameof(code));
            }
        }

        /// <summary>The code of a type name; 0 when the name is not one of the twelve.</summary>
        public static int CodeOf(string name)
        {
            switch (name)
            {
                case "Boolean": return Wire.Boolean;
                case "Byte": return Wire.Byte;
                case "Integer32": return Wire.Integer32;
                case "DateTime64": return Wire.DateTime64;
                case "Guid128": return Wire.Guid128;
                case "Float32": return Wire.Float32;
                case "Float64": return Wire.Float64;
                case "Decimal96": return Wire.Decimal96;
                case "Complex128": return Wire.Complex128;
                case "Version": return Wire.Version;
                case "String": return Wire.String;
                case "FilePath": return Wire.FilePath;
                default: return 0;
            }
        }

        public static void WriteGuid(CanonWriter w, ReadOnlySpan<byte> stored16)
        {
            // The first three groups are stored little-endian, the last eight bytes in text order: as System.Guid reads them.
            Span<char> text = stackalloc char[36];
            new Guid(stored16).TryFormat(text, out _, "D");
            Span<byte> ascii = stackalloc byte[38];
            ascii[0] = (byte)'"';
            for (int i = 0; i < 36; i++) ascii[i + 1] = (byte)text[i];
            ascii[37] = (byte)'"';
            w.Raw(ascii);
        }

        public static void WriteVersion(CanonWriter w, ReadOnlySpan<byte> stored16)
        {
            w.Raw((byte)'"');
            for (int i = 0; i < 4; i++)
            {
                if (i > 0) w.Raw((byte)'.');
                w.Number(BinaryPrimitives.ReadInt32LittleEndian(stored16.Slice(4 * i, 4)));
            }
            w.Raw((byte)'"');
        }

        /// <summary>Writes one stored path form (folders, file name, extension) and moves past it.</summary>
        private static void WriteForm(CanonWriter w, ReadOnlySpan<byte> d, ref int pos)
        {
            int folders = Wire.Int32(d, pos);
            pos += 4;
            int foldersStart = pos;
            for (int i = 0; i < folders; i++) Wire.SkipText(d, ref pos);
            int fileLen = Wire.ReadLength(d, ref pos);
            int fileOff = pos;
            pos += fileLen;
            int extLen = Wire.ReadLength(d, ref pos);
            int extOff = pos;
            pos += extLen;

            w.Raw("{\"extension\":"u8);
            w.StringUtf8(d.Slice(extOff, extLen));
            w.Raw(",\"file\":"u8);
            w.StringUtf8(d.Slice(fileOff, fileLen));
            w.Raw(",\"folders\":["u8);
            int p = foldersStart;
            for (int i = 0; i < folders; i++)
            {
                if (i > 0) w.Raw((byte)',');
                int len = Wire.ReadLength(d, ref p);
                w.StringUtf8(d.Slice(p, len));
                p += len;
            }
            w.Raw("]}"u8);
        }

        /// <summary>Writes <c>"absolute":form|null,"relative":form|null</c> (without braces) for a stored path at <paramref name="pos"/>.</summary>
        public static void WritePathMembers(CanonWriter w, ReadOnlySpan<byte> d, int pos)
        {
            w.Raw("\"absolute\":"u8);
            if (d[pos++] == 0) w.Null(); else WriteForm(w, d, ref pos);
            w.Raw(",\"relative\":"u8);
            if (d[pos++] == 0) w.Null(); else WriteForm(w, d, ref pos);
        }

        /// <summary>Which forms a stored path at <paramref name="pos"/> has.</summary>
        public static void PathForms(ReadOnlySpan<byte> d, int pos, out bool absolute, out bool relative)
        {
            absolute = d[pos++] != 0;
            if (absolute)
            {
                int folders = Wire.Int32(d, pos);
                pos += 4;
                for (int i = 0; i < folders + 2; i++) Wire.SkipText(d, ref pos);
            }
            relative = d[pos] != 0;
        }

        /// <summary>Writes the single value of type <paramref name="code"/> stored at <paramref name="pos"/> and moves past it.</summary>
        public static void WriteSingle(CanonWriter w, int code, ReadOnlySpan<byte> d, ref int pos)
        {
            switch (code)
            {
                case Wire.Boolean:
                    w.Bool(d[pos] != 0);
                    pos += 1;
                    break;
                case Wire.Byte:
                    w.Number(d[pos]);
                    pos += 1;
                    break;
                case Wire.Integer32:
                    w.Number(Wire.Int32(d, pos));
                    pos += 4;
                    break;
                case Wire.DateTime64:
                    w.Raw((byte)'"');
                    w.Number(BinaryPrimitives.ReadInt64LittleEndian(d.Slice(pos, 8)));
                    w.Raw((byte)'"');
                    pos += 8;
                    break;
                case Wire.Guid128:
                    WriteGuid(w, d.Slice(pos, 16));
                    pos += 16;
                    break;
                case Wire.Float32:
                    w.HexString(d.Slice(pos, 4));
                    pos += 4;
                    break;
                case Wire.Float64:
                    w.HexString(d.Slice(pos, 8));
                    pos += 8;
                    break;
                case Wire.Decimal96:
                case Wire.Complex128:
                    w.HexString(d.Slice(pos, 16));
                    pos += 16;
                    break;
                case Wire.Version:
                    WriteVersion(w, d.Slice(pos, 16));
                    pos += 16;
                    break;
                case Wire.String:
                {
                    int length = Wire.ReadLength(d, ref pos);
                    w.StringUtf8(d.Slice(pos, length));
                    pos += length;
                    break;
                }
                case Wire.FilePath:
                {
                    int start = pos;
                    w.Raw((byte)'{');
                    WritePathMembers(w, d, start);
                    w.Raw((byte)'}');
                    pos = Wire.SkipSingle(d, start, Wire.FilePath);
                    break;
                }
                default:
                    throw new ArgumentException("not a value type of the format", nameof(code));
            }
        }

        /// <summary>
        /// Writes the value of an array whose <paramref name="count"/> elements begin at <paramref name="pos"/>:
        /// a Byte array as length and hash; up to 64 elements listed; more as count and digest.
        /// </summary>
        public static void WriteArray(CanonWriter w, int code, int count, ReadOnlySpan<byte> d, int pos)
        {
            if (code == Wire.Byte)
            {
                Span<byte> hash = stackalloc byte[32];
                SHA256.HashData(d.Slice(pos, count), hash);
                w.Raw("{\"length\":"u8);
                w.Number(count);
                w.Raw(",\"sha256\":"u8);
                w.HexString(hash);
                w.Raw((byte)'}');
                return;
            }
            if (count <= ListedElements)
            {
                w.Raw((byte)'[');
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    WriteSingle(w, code, d, ref pos);
                }
                w.Raw((byte)']');
                return;
            }
            Span<byte> digest = stackalloc byte[32];
            Digest(code, count, d, pos, digest);
            w.Raw("{\"count\":"u8);
            w.Number(count);
            w.Raw(",\"sha256\":"u8);
            w.HexString(digest);
            w.Raw((byte)'}');
        }

        /// <summary>SHA-256 over the elements' canonical JSON texts joined by one line feed, none after the last.</summary>
        private static void Digest(int code, int count, ReadOnlySpan<byte> d, int pos, Span<byte> hash32)
        {
            using IncrementalHash sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var scratch = new CanonWriter(4096);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) scratch.Raw((byte)'\n');
                WriteSingle(scratch, code, d, ref pos);
                if (scratch.Length >= 65536)
                {
                    sha.AppendData(scratch.Written);
                    scratch.Reset();
                }
            }
            sha.AppendData(scratch.Written);
            sha.GetHashAndReset(hash32);
        }

        /// <summary>The digest of an array's elements as lower-case hexadecimal, whatever their number.</summary>
        public static string DigestHex(int typeCode, int count, ReadOnlySpan<byte> elements)
        {
            Span<byte> hash = stackalloc byte[32];
            Digest(typeCode, count, elements, 0, hash);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        /// <summary>
        /// The canonical bytes of one tree value: for a single value <paramref name="stored"/> is its stored bytes,
        /// for an array its elements (the count is given apart).
        /// </summary>
        public static byte[] ToCanonical(string typeName, bool array, int count, ReadOnlySpan<byte> stored)
        {
            int code = CodeOf(typeName);
            if (code == 0) throw new ArgumentException("not a type name of the format", nameof(typeName));
            var w = new CanonWriter();
            if (array)
            {
                WriteArray(w, code, count, stored, 0);
            }
            else
            {
                int pos = 0;
                WriteSingle(w, code, stored, ref pos);
            }
            return w.ToArray();
        }
    }

    /// <summary>Writes the tree form of an archive (contract/canonical-form.md §3) from entries that passed phases 1 to 7.</summary>
    internal static class TreeEmitter
    {
        public static void WriteNodeEntry(CanonWriter w, NodeTable table)
        {
            // Nodes are in file order: a node, then its children. Each open node waits on a stack for its "nodes" list to end.
            var open = new List<int>();          // table index after the open node's subtree
            var hasChild = new List<bool>();
            for (int i = 0; i < table.Count; i++)
            {
                while (open.Count > 0 && i >= open[open.Count - 1])
                {
                    w.Raw("]}"u8);
                    open.RemoveAt(open.Count - 1);
                    hasChild.RemoveAt(hasChild.Count - 1);
                }
                if (open.Count > 0)
                {
                    if (hasChild[hasChild.Count - 1]) w.Raw((byte)',');
                    hasChild[hasChild.Count - 1] = true;
                }

                NodeRec node = table.Nodes[i];
                w.Raw("{\"index\":"u8);
                w.Number(node.Index);
                w.Raw(",\"items\":["u8);
                ItemReader items = table.Items(i);
                bool first = true;
                while (items.MoveNext())
                {
                    if (!first) w.Raw((byte)',');
                    first = false;
                    WriteItem(w, table.Data, ref items);
                }
                w.Raw("],\"name\":"u8);
                w.StringUtf8(table.Name(i));
                w.Raw(",\"nodes\":["u8);
                open.Add(node.Next);
                hasChild.Add(false);
            }
            for (int k = open.Count; k > 0; k--) w.Raw("]}"u8);
        }

        private static void WriteItem(CanonWriter w, ReadOnlySpan<byte> data, ref ItemReader item)
        {
            bool array = item.Code < 0;
            int code = array ? -item.Code : item.Code;
            w.Raw(array ? "{\"array\":true,\"index\":"u8 : "{\"array\":false,\"index\":"u8);
            w.Number(item.Index);
            w.Raw(",\"name\":"u8);
            w.StringUtf8(item.Name);
            w.Raw(",\"type\":\""u8);
            w.Raw(TreeValue.NameUtf8(code));
            w.Raw("\",\"value\":"u8);
            if (array)
            {
                TreeValue.WriteArray(w, code, item.Count, data, item.ValueOff);
            }
            else
            {
                int pos = item.ValueOff;
                TreeValue.WriteSingle(w, code, data, ref pos);
            }
            w.Raw((byte)'}');
        }
    }
}
