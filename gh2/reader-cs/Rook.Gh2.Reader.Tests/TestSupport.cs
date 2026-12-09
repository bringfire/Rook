using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>The frozen bundle, found through ROOK_GH2_FIXTURES. Null when the variable is not set.</summary>
    internal static class Bundle
    {
        public const string Variable = "ROOK_GH2_FIXTURES";
        public const string SkipReason = "ROOK_GH2_FIXTURES is not set: this test reads the frozen bundle (fixtures, cases, contract files).";

        public static readonly string? Root = ResolveRoot();

        private static readonly Dictionary<string, Limits> LimitsCache = new Dictionary<string, Limits>(StringComparer.Ordinal);
        private static ExaminedTypesTable? _table;
        private static JsonDocument? _index;

        private static string? ResolveRoot()
        {
            string? value = Environment.GetEnvironmentVariable(Variable);
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        public static string PathOf(string relative) =>
            Path.Combine(Root ?? throw new InvalidOperationException(SkipReason), relative.Replace('/', Path.DirectorySeparatorChar));

        public static byte[] Read(string relative) => File.ReadAllBytes(PathOf(relative));

        public static Limits LimitsFor(string relative)
        {
            lock (LimitsCache)
            {
                if (!LimitsCache.TryGetValue(relative, out Limits? limits))
                {
                    limits = Limits.Parse(Read(relative));
                    LimitsCache[relative] = limits;
                }
                return limits;
            }
        }

        /// <summary>made.json names a limits file as "limits.json" (the contract's) or a file of limits/.</summary>
        public static string LimitsPathFromMade(string name) =>
            name == "limits.json" ? "contract/limits.json" : "limits/" + name;

        public static ExaminedTypesTable Table
        {
            get
            {
                lock (LimitsCache)
                {
                    return _table ??= ExaminedTypesTable.Parse(Read("contract/examined-types-table.json"));
                }
            }
        }

        public static JsonElement Index
        {
            get
            {
                lock (LimitsCache)
                {
                    _index ??= JsonDocument.Parse(Read("index.json"));
                    return _index.RootElement;
                }
            }
        }

        public static IEnumerable<object[]> Ids(string section)
        {
            if (Root == null) yield break;
            foreach (JsonElement e in Index.GetProperty(section).EnumerateArray())
                yield return new object[] { e.GetProperty("id").GetString()! };
        }

        public static JsonElement Find(string section, string id)
        {
            foreach (JsonElement e in Index.GetProperty(section).EnumerateArray())
                if (e.GetProperty("id").GetString() == id) return e;
            throw new InvalidOperationException("no " + section + " entry " + id);
        }
    }

    /// <summary>A fact that needs the bundle: skipped, with the reason, when ROOK_GH2_FIXTURES is not set.</summary>
    public sealed class BundleFactAttribute : FactAttribute
    {
        public BundleFactAttribute()
        {
            if (Bundle.Root == null) Skip = Bundle.SkipReason;
        }
    }

    /// <summary>A theory that needs the bundle: skipped, with the reason, when ROOK_GH2_FIXTURES is not set.</summary>
    public sealed class BundleTheoryAttribute : TheoryAttribute
    {
        public BundleTheoryAttribute()
        {
            if (Bundle.Root == null) Skip = Bundle.SkipReason;
        }
    }

    internal static class Hex
    {
        public static byte[] Bytes(string hex)
        {
            byte[] result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
                result[i] = byte.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return result;
        }

        public static string Of(ReadOnlySpan<byte> bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    /// <summary>The default limits of contract/limits.json, embedded so that tests run without the bundle.</summary>
    internal static class TestLimits
    {
        public static Dictionary<string, long> DefaultValues() => new Dictionary<string, long>(StringComparer.Ordinal)
        {
            ["archive_bytes"] = 67108864,
            ["declared_entries"] = 64,
            ["actual_entries"] = 64,
            ["directory_bytes"] = 65536,
            ["entry_uncompressed_bytes"] = 67108864,
            ["total_uncompressed_bytes"] = 134217728,
            ["node_depth"] = 64,
            ["total_nodes"] = 1000000,
            ["total_items"] = 4000000,
            ["string_bytes"] = 4194304,
            ["array_elements"] = 4000000,
            ["cluster_nesting"] = 16,
            ["shared_references"] = 256,
            ["expanded_documents"] = 1024,
            ["expanded_objects"] = 200000,
            ["expanded_bytes"] = 268435456,
            ["total_work"] = 16000000,
            ["result_bytes"] = 16777216,
        };

        public static Limits Default => new Limits("2", DefaultValues());

        public static Limits With(string name, long value)
        {
            Dictionary<string, long> values = DefaultValues();
            values[name] = value;
            return new Limits("1+" + name, values);
        }

        public static Limits With(params (string Name, long Value)[] changes)
        {
            Dictionary<string, long> values = DefaultValues();
            foreach ((string name, long value) in changes) values[name] = value;
            return new Limits("1+test", values);
        }

        public static string Json(Dictionary<string, long> values, string revision = "1")
        {
            var sb = new StringBuilder();
            sb.Append("{\"revision\":\"").Append(revision).Append("\",\"rule\":\"x\",\"limits\":{");
            bool first = true;
            foreach (KeyValuePair<string, long> pair in values)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(pair.Key).Append("\":{\"value\":").Append(pair.Value.ToString(CultureInfo.InvariantCulture)).Append(",\"headroom\":null}");
            }
            sb.Append("}}");
            return sb.ToString();
        }
    }

    /// <summary>Checks that a refusal's cause is its code's template with the parameters filled.</summary>
    internal static class Templates
    {
        private static readonly HashSet<string> Numeric = new HashSet<string>(StringComparer.Ordinal)
        {
            "limit", "size", "count", "index", "first", "second", "version", "expected", "offset", "type",
        };

        public static Regex ToRegex(string template)
        {
            var sb = new StringBuilder("^");
            int i = 0;
            while (i < template.Length)
            {
                int open = template.IndexOf('{', i);
                if (open < 0)
                {
                    sb.Append(Regex.Escape(template.Substring(i)));
                    break;
                }
                int close = template.IndexOf('}', open);
                sb.Append(Regex.Escape(template.Substring(i, open - i)));
                string name = template.Substring(open + 1, close - open - 1);
                sb.Append(Numeric.Contains(name) ? "-?[0-9]+" : ".*");
                i = close + 1;
            }
            sb.Append('$');
            return new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
        }

        public static void AssertInstance(string template, string cause)
        {
            Assert.True(ToRegex(template).IsMatch(cause), "cause \"" + cause + "\" is not an instance of \"" + template + "\"");
        }

        public static void AssertEmbedded(Refusal refusal)
        {
            RefusalCode? code = RefusalCodes.All.FirstOrDefault(c => c.Code == refusal.Code);
            Assert.True(code != null, "code " + refusal.Code + " is not in the closed list");
            Assert.True(ToRegex(code!.Template).IsMatch(refusal.Cause), "cause \"" + refusal.Cause + "\" is not an instance of \"" + code.Template + "\"");
        }
    }

    /// <summary>Writes the node layout of the format description, for tests that build their own trees.</summary>
    internal sealed class N
    {
        public string Name;
        public byte[]? RawName;
        public int Index = -1;
        public byte Marker = 2;
        public byte Flag = 0;
        public int? DeclaredItems;
        public int? DeclaredChildren;
        public readonly List<I> Items = new List<I>();
        public readonly List<N> Children = new List<N>();

        public N(string name, int index = -1)
        {
            Name = name;
            Index = index;
        }

        public N Item(string name, int code, byte[] value, int index = -1)
        {
            Items.Add(new I { Name = name, Code = code, Value = value, Index = index });
            return this;
        }

        public N Item(I item)
        {
            Items.Add(item);
            return this;
        }

        public N Child(N child)
        {
            Children.Add(child);
            return this;
        }

        public byte[] ToBytes()
        {
            var ms = new MemoryStream();
            Write(ms);
            return ms.ToArray();
        }

        public void Write(Stream s)
        {
            s.WriteByte(Marker);
            W.Text(s, RawName ?? Encoding.UTF8.GetBytes(Name));
            W.Int(s, Index);
            s.WriteByte(Flag);
            W.Int(s, DeclaredItems ?? Items.Count);
            W.Int(s, DeclaredChildren ?? Children.Count);
            foreach (I item in Items)
            {
                W.Text(s, item.RawName ?? Encoding.UTF8.GetBytes(item.Name));
                W.Int(s, item.Index);
                W.Int(s, item.Code);
                s.Write(item.Value, 0, item.Value.Length);
            }
            foreach (N child in Children) child.Write(s);
        }
    }

    internal sealed class I
    {
        public string Name = "";
        public byte[]? RawName;
        public int Index = -1;
        public int Code;
        public byte[] Value = Array.Empty<byte>();
    }

    /// <summary>Stored forms of values.</summary>
    internal static class W
    {
        public static void Int(Stream s, int v)
        {
            s.WriteByte((byte)v);
            s.WriteByte((byte)(v >> 8));
            s.WriteByte((byte)(v >> 16));
            s.WriteByte((byte)(v >> 24));
        }

        public static void Length(Stream s, int length)
        {
            uint v = (uint)length;
            while (v >= 0x80)
            {
                s.WriteByte((byte)(v | 0x80));
                v >>= 7;
            }
            s.WriteByte((byte)v);
        }

        public static void Text(Stream s, byte[] utf8)
        {
            Length(s, utf8.Length);
            s.Write(utf8, 0, utf8.Length);
        }

        public static byte[] Int(int v) => BitConverter.GetBytes(v);
        public static byte[] Bool(bool v) => new[] { (byte)(v ? 1 : 0) };
        public static byte[] Guid(Guid g) => g.ToByteArray();
        public static byte[] Guid(string g) => new Guid(g).ToByteArray();

        public static byte[] Str(string text)
        {
            var ms = new MemoryStream();
            Text(ms, Encoding.UTF8.GetBytes(text));
            return ms.ToArray();
        }

        public static byte[] Array(int count, params byte[][] elements)
        {
            var ms = new MemoryStream();
            Int(ms, count);
            foreach (byte[] e in elements) ms.Write(e, 0, e.Length);
            return ms.ToArray();
        }

        public static byte[] PathForm(string[] folders, string file, string extension)
        {
            var ms = new MemoryStream();
            ms.WriteByte(1);
            Int(ms, folders.Length);
            foreach (string f in folders) Text(ms, Encoding.UTF8.GetBytes(f));
            Text(ms, Encoding.UTF8.GetBytes(file));
            Text(ms, Encoding.UTF8.GetBytes(extension));
            return ms.ToArray();
        }

        public static byte[] Path(byte[]? absolute, byte[]? relative)
        {
            var ms = new MemoryStream();
            if (absolute == null) ms.WriteByte(0); else ms.Write(absolute, 0, absolute.Length);
            if (relative == null) ms.WriteByte(0); else ms.Write(relative, 0, relative.Length);
            return ms.ToArray();
        }

        public static byte[] Concat(params byte[][] parts)
        {
            var ms = new MemoryStream();
            foreach (byte[] p in parts) ms.Write(p, 0, p.Length);
            return ms.ToArray();
        }
    }

    internal sealed class ZipEntrySpec
    {
        public string Name = "";
        public byte[]? NameBytes;
        public byte[] Data = Array.Empty<byte>();
        public ushort Method;
        public byte[]? Compressed;
        public ushort Flags;
        public ushort VersionNeeded = 20;
        public uint? Crc;
        public uint? USize;
        public uint? CSize;
        public byte[] Extra = Array.Empty<byte>();
        public byte[] Comment = Array.Empty<byte>();
        public ushort DiskStart;
        public byte[]? LocalNameBytes;
        public byte[] LocalExtra = Array.Empty<byte>();
        public ushort? LocalFlags;
        public ushort? LocalMethod;
        public uint? LocalCrc;
        public uint? LocalUSize;
        public uint? LocalCSize;
        public uint? LocalSignature;
        public uint? DirectorySignature;
        public uint? LocalOffset;

        public ZipEntrySpec() { }

        public ZipEntrySpec(string name, byte[] data, ushort method = 0)
        {
            Name = name;
            Data = data;
            Method = method;
        }

        public byte[] NameOnWire => NameBytes ?? Encoding.ASCII.GetBytes(Name);
    }

    internal sealed class ZipEndSpec
    {
        public uint Signature = 0x06054b50;
        public ushort? Disk;
        public ushort? DirectoryDisk;
        public ushort? EntriesOnDisk;
        public ushort? EntriesTotal;
        public uint? DirectorySize;
        public uint? DirectoryOffset;
        public ushort CommentLength;
        public byte[] Comment = Array.Empty<byte>();
        public byte[] GapBeforeEnd = Array.Empty<byte>();
    }

    /// <summary>A zip writer for tests: every field of every record can be set wrongly on purpose.</summary>
    internal static class ZipBuilder
    {
        public static byte[] Deflate(byte[] data, CompressionLevel level = CompressionLevel.Optimal)
        {
            var ms = new MemoryStream();
            using (var ds = new DeflateStream(ms, level, leaveOpen: true))
                ds.Write(data, 0, data.Length);
            return ms.ToArray();
        }

        public static byte[] Build(IEnumerable<ZipEntrySpec> entries, Action<ZipEndSpec>? tweakEnd = null)
        {
            var ms = new MemoryStream();
            var bw = new BinaryWriter(ms);
            var records = new List<(ZipEntrySpec Spec, uint Offset, uint Crc, uint CSize, uint USize)>();
            foreach (ZipEntrySpec e in entries)
            {
                byte[] compressed = e.Compressed ?? (e.Method == 8 ? Deflate(e.Data) : e.Data);
                uint crc = e.Crc ?? Crc32.Compute(e.Data);
                uint csize = e.CSize ?? (uint)compressed.Length;
                uint usize = e.USize ?? (uint)e.Data.Length;
                uint offset = (uint)ms.Position;
                byte[] localName = e.LocalNameBytes ?? e.NameOnWire;
                bw.Write(e.LocalSignature ?? 0x04034b50u);
                bw.Write(e.VersionNeeded);
                bw.Write(e.LocalFlags ?? e.Flags);
                bw.Write(e.LocalMethod ?? e.Method);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(e.LocalCrc ?? crc);
                bw.Write(e.LocalCSize ?? csize);
                bw.Write(e.LocalUSize ?? usize);
                bw.Write((ushort)localName.Length);
                bw.Write((ushort)e.LocalExtra.Length);
                bw.Write(localName);
                bw.Write(e.LocalExtra);
                bw.Write(compressed);
                records.Add((e, e.LocalOffset ?? offset, crc, csize, usize));
            }

            uint dirOffset = (uint)ms.Position;
            foreach ((ZipEntrySpec e, uint offset, uint crc, uint csize, uint usize) in records)
            {
                byte[] name = e.NameOnWire;
                bw.Write(e.DirectorySignature ?? 0x02014b50u);
                bw.Write((ushort)20);
                bw.Write(e.VersionNeeded);
                bw.Write(e.Flags);
                bw.Write(e.Method);
                bw.Write((ushort)0);
                bw.Write((ushort)0);
                bw.Write(crc);
                bw.Write(csize);
                bw.Write(usize);
                bw.Write((ushort)name.Length);
                bw.Write((ushort)e.Extra.Length);
                bw.Write((ushort)e.Comment.Length);
                bw.Write(e.DiskStart);
                bw.Write((ushort)0);
                bw.Write(0u);
                bw.Write(offset);
                bw.Write(name);
                bw.Write(e.Extra);
                bw.Write(e.Comment);
            }

            uint dirSize = (uint)ms.Position - dirOffset;
            var end = new ZipEndSpec();
            tweakEnd?.Invoke(end);
            bw.Write(end.GapBeforeEnd);
            bw.Write(end.Signature);
            bw.Write(end.Disk ?? (ushort)0);
            bw.Write(end.DirectoryDisk ?? (ushort)0);
            bw.Write(end.EntriesOnDisk ?? (ushort)records.Count);
            bw.Write(end.EntriesTotal ?? (ushort)records.Count);
            bw.Write(end.DirectorySize ?? dirSize);
            bw.Write(end.DirectoryOffset ?? dirOffset);
            bw.Write(end.CommentLength);
            bw.Write(end.Comment);
            bw.Flush();
            return ms.ToArray();
        }
    }

    /// <summary>Small valid .ghz files built by the tests themselves.</summary>
    internal static class Ghz
    {
        public const string ExaminedType = "11111111-2222-3333-4444-555555555555";
        public const string ClusterType = "aaaaaaaa-2222-3333-4444-555555555555";
        public const string PlainType = "99999999-2222-3333-4444-555555555555";

        public const string TableJson = @"{
 ""revision"": ""t1"",
 ""types"": [
  {""type_id"": ""11111111-2222-3333-4444-555555555555"", ""kind"": ""shout"",
   ""fields"": [
     {""path"": ""blob"", ""name"": ""kind"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""Access"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""Slot"", ""indexed"": true, ""channel"": ""store"", ""value_types"": [""FilePath""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [
     {""path"": ""obj/CustomValues"", ""multiplicity"": ""one"", ""fields"": [
        {""name"": ""StreamPath"", ""indexed"": false, ""channel"": ""keyed-bag"", ""typ"": [10], ""value_types"": [""String""], ""presence"": ""optional""},
        {""name"": ""StreamData"", ""indexed"": false, ""channel"": ""keyed-bag"", ""typ"": [1], ""value_types"": [""Boolean""], ""presence"": ""optional""}]},
     {""path"": ""obj/Kids"", ""multiplicity"": ""optional"", ""fields"": []},
     {""path"": ""obj/Kids/k[*]"", ""multiplicity"": ""indexed"", ""fields"": [
        {""name"": ""v"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""always""}]}],
   ""traversed_children"": []},
  {""type_id"": ""aaaaaaaa-2222-3333-4444-555555555555"", ""kind"": ""cluster"",
   ""fields"": [
     {""path"": ""blob"", ""name"": ""kind"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""InnerDocumentHash"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [],
   ""traversed_children"": [""obj/InnerDocument""]}
 ]
}";

        public static ExaminedTypesTable Table => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableJson));

        public static byte[] VersionBytes(int formatVersion = 2)
        {
            byte[] v = new byte[25];
            BitConverter.GetBytes(formatVersion).CopyTo(v, 0);
            v[10] = 0x40;
            v[24] = 0x08;
            return v;
        }

        public static N Objects(params N[] objs)
        {
            var objects = new N("Objects").Item("No", 4, W.Int(objs.Length));
            for (int k = 0; k < objs.Length; k++)
                objects.Child(new N("blob", k).Child(objs[k]));
            return objects;
        }

        public static N Document(params N[] objs) => new N("Document").Child(Objects(objs));

        public static N InnerDocument(params N[] objs) => new N("InnerDocument").Child(Objects(objs));

        public static N PlainObj(int serial) =>
            new N("obj").Item("__ioid", 128, W.Guid(PlainType)).Item("id", 128, W.Guid(new Guid(serial, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)));

        /// <summary>An obj of the cluster type of <see cref="TableJson"/>; a document makes it a carrier.</summary>
        public static N ClusterObj(int serial, string hash, N? innerDocument = null)
        {
            var obj = new N("obj")
                .Item("InnerDocumentHash", 128, W.Guid(hash))
                .Item("__ioid", 128, W.Guid(ClusterType))
                .Item("id", 128, W.Guid(new Guid(serial, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)));
            if (innerDocument != null) obj.Child(innerDocument);
            return obj;
        }

        public static List<ZipEntrySpec> Entries(N document)
        {
            return new List<ZipEntrySpec>
            {
                new ZipEntrySpec("version", VersionBytes()),
                new ZipEntrySpec("Document.root", document.ToBytes(), 8),
            };
        }

        public static byte[] File(N document) => ZipBuilder.Build(Entries(document));

        public static byte[] FileWithDocumentBytes(byte[] documentRoot) => ZipBuilder.Build(new[]
        {
            new ZipEntrySpec("version", VersionBytes()),
            new ZipEntrySpec("Document.root", documentRoot, 8),
        });

        public static InspectionOutcome Inspect(byte[] file, Limits? limits = null, ExaminedTypesTable? table = null) =>
            GhzReader.Inspect(new MemoryStream(file, writable: false), table ?? Table, limits ?? TestLimits.Default);

        public static InspectionOutcome Tree(byte[] file, Limits? limits = null) =>
            GhzReader.Tree(new MemoryStream(file, writable: false), limits ?? TestLimits.Default);

        public static void AssertRefused(InspectionOutcome outcome, string code)
        {
            Assert.True(outcome.Refusal != null, "expected refusal " + code + " but the file was read: " +
                (outcome.CanonicalJson == null ? "" : Encoding.UTF8.GetString(outcome.CanonicalJson)));
            Assert.Null(outcome.CanonicalJson);
            Assert.Equal(code, outcome.Refusal!.Code);
            Templates.AssertEmbedded(outcome.Refusal);
        }

        public static string AssertRead(InspectionOutcome outcome)
        {
            Assert.True(outcome.Refusal == null, "expected a result but got " + outcome.Refusal?.Code + ": " + outcome.Refusal?.Cause);
            Assert.NotNull(outcome.CanonicalJson);
            byte[] json = outcome.CanonicalJson!;
            // What the reader printed is already canonical: parsing it and serialising it again changes nothing.
            Assert.Equal(Hex.Of(json), Hex.Of(CanonicalJson.Serialize(CanonicalJson.Parse(json))));
            return Encoding.UTF8.GetString(json);
        }
    }
}
