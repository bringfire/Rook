using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>The frozen bundle: every fixture, negative, boundary case and vector. Skipped without ROOK_GH2_FIXTURES.</summary>
    public class BundleTests
    {
        public static IEnumerable<object[]> Fixtures => Bundle.Ids("fixtures");
        public static IEnumerable<object[]> Negatives => Bundle.Ids("negatives");
        public static IEnumerable<object[]> Boundaries => Bundle.Ids("boundary");

        public static IEnumerable<object[]> Vectors
        {
            get
            {
                if (Bundle.Root == null) yield break;
                using JsonDocument doc = JsonDocument.Parse(Bundle.Read("contract/canonical-vectors.json"));
                foreach (JsonElement v in doc.RootElement.EnumerateArray())
                    yield return new object[] { v.GetProperty("id").GetString()! };
            }
        }

        private static InspectionOutcome Inspect(byte[] file, Limits limits) =>
            GhzReader.Inspect(new MemoryStream(file, writable: false), Bundle.Table, limits);

        private static byte[] Printed(InspectionOutcome outcome) =>
            outcome.Refusal != null ? outcome.Refusal.ToCanonicalJson() : outcome.CanonicalJson!;

        private static void AssertSameBytes(byte[] expected, byte[] actual)
        {
            if (expected.AsSpan().SequenceEqual(actual)) return;
            string e = Encoding.UTF8.GetString(expected);
            string a = Encoding.UTF8.GetString(actual);
            int at = 0;
            while (at < e.Length && at < a.Length && e[at] == a[at]) at++;
            int from = Math.Max(0, at - 120);
            Assert.Fail("output differs at character " + at + "\nexpected: ..." + e.Substring(from, Math.Min(e.Length - from, 360)) +
                "\nactual:   ..." + a.Substring(from, Math.Min(a.Length - from, 360)));
        }

        // 1. Every development fixture gives exactly the bytes of its expected file.
        [BundleTheory]
        [MemberData(nameof(Fixtures))]
        public void Development_fixture_gives_exactly_its_expected_bytes(string id)
        {
            JsonElement entry = Bundle.Find("fixtures", id);
            byte[] file = Bundle.Read(entry.GetProperty("file").GetString()!);
            byte[] expected = Bundle.Read(entry.GetProperty("expected").GetString()!);
            Limits limits = Bundle.LimitsFor(entry.GetProperty("limits").GetString()!);

            InspectionOutcome outcome = Inspect(file, limits);

            AssertSameBytes(expected, Printed(outcome));
            string disposition = entry.GetProperty("disposition").GetString()!;
            Assert.Equal(disposition == "read", outcome.Refusal == null);
            if (outcome.Refusal != null) Assert.Equal(entry.GetProperty("code").GetString(), outcome.Refusal.Code);

            // The tree form of the same file is a result too (phases 1 to 7 only), and is already canonical.
            InspectionOutcome tree = GhzReader.Tree(new MemoryStream(file, writable: false), limits);
            Assert.Null(tree.Refusal);
            Assert.Equal(Hex.Of(tree.CanonicalJson!), Hex.Of(CanonicalJson.Serialize(CanonicalJson.Parse(tree.CanonicalJson!))));
        }

        // The facts files: size, hash and members agree with what the reader reports.
        [BundleFact]
        public void Archive_facts_agree_with_the_facts_files()
        {
            int checkedFiles = 0;
            foreach (JsonElement entry in Bundle.Index.GetProperty("fixtures").EnumerateArray())
            {
                if (entry.GetProperty("disposition").GetString() != "read") continue;
                string file = entry.GetProperty("file").GetString()!;
                using JsonDocument facts = JsonDocument.Parse(Bundle.Read(file.Substring(0, file.Length - 4) + ".facts.json"));
                using JsonDocument result = JsonDocument.Parse(Inspect(Bundle.Read(file), Bundle.LimitsFor("contract/limits.json")).CanonicalJson!);
                JsonElement archive = result.RootElement.GetProperty("archive");
                Assert.Equal(facts.RootElement.GetProperty("size").GetInt64(), archive.GetProperty("size").GetInt64());
                Assert.Equal(facts.RootElement.GetProperty("sha256").GetString(), archive.GetProperty("sha256").GetString());
                JsonElement[] members = facts.RootElement.GetProperty("zip_members").EnumerateArray().ToArray();
                JsonElement[] entries = archive.GetProperty("entries").EnumerateArray().ToArray();
                Assert.Equal(members.Length, entries.Length);
                for (int i = 0; i < members.Length; i++)
                {
                    Assert.Equal(members[i].GetProperty("name").GetString(), entries[i].GetProperty("name").GetString());
                    Assert.Equal(members[i].GetProperty("uncompressed").GetInt64(), entries[i].GetProperty("uncompressed").GetInt64());
                    Assert.Equal(members[i].GetProperty("sha256").GetString(), entries[i].GetProperty("sha256").GetString());
                }
                checkedFiles++;
            }
            Assert.True(checkedFiles > 1900);
        }

        // 2. Every negative is refused with exactly its code, under its limits file, with a cause that fits the template.
        [BundleTheory]
        [MemberData(nameof(Negatives))]
        public void Negative_is_refused_with_its_code_and_a_cause_of_its_template(string id)
        {
            using JsonDocument made = JsonDocument.Parse(Bundle.Read("negatives/" + id + "/made.json"));
            JsonElement expected = made.RootElement.GetProperty("expected");
            Assert.Equal("refuse", expected.GetProperty("disposition").GetString());
            string code = expected.GetProperty("code").GetString()!;
            Limits limits = Bundle.LimitsFor(Bundle.LimitsPathFromMade(expected.GetProperty("limits").GetString()!));
            byte[] file = Bundle.Read("negatives/" + id + "/file.ghz");

            InspectionOutcome outcome = Inspect(file, limits);

            Assert.True(outcome.Refusal != null, id + " was read");
            Assert.Null(outcome.CanonicalJson);
            Assert.Equal(code, outcome.Refusal!.Code);
            Templates.AssertInstance(TemplateOf(code), outcome.Refusal.Cause);

            // index.json says the same thing as made.json.
            JsonElement entry = Bundle.Find("negatives", id);
            Assert.Equal(code, entry.GetProperty("code").GetString());

            // The tree form applies phases 1 to 7 only.
            InspectionOutcome tree = GhzReader.Tree(new MemoryStream(file, writable: false), limits);
            int phase = made.RootElement.GetProperty("phase").GetInt32();
            if (phase <= 7)
            {
                Assert.True(tree.Refusal != null, id + " was read as a tree");
                Assert.Equal(code, tree.Refusal!.Code);
            }
            else if (tree.Refusal != null)
            {
                // Objects, manifests and work are not judged by tree; only the size of its own output can refuse it.
                Assert.Equal("work_limit_exceeded", tree.Refusal.Code);
                Assert.Equal("the file exceeds the limit result_bytes of " + limits.ResultBytes, tree.Refusal.Cause);
                Assert.True(limits.ResultBytes < 16777216, id + ": the tree is refused under the default result_bytes");
            }
        }

        private static string TemplateOf(string code)
        {
            using JsonDocument doc = JsonDocument.Parse(Bundle.Read("contract/refusal-codes.json"));
            foreach (JsonElement c in doc.RootElement.GetProperty("codes").EnumerateArray())
                if (c.GetProperty("code").GetString() == code) return c.GetProperty("cause_template").GetString()!;
            throw new InvalidOperationException("code " + code + " is not in refusal-codes.json");
        }

        // A path's folder count is held to array_elements (rule C1): the two cases of the bundle that pin it.
        [BundleFact]
        public void Array_elements_cases_of_the_bundle_turn_on_a_folder_count()
        {
            byte[] file = Bundle.Read("boundary/limit-array_elements-at/file.ghz");
            Assert.Null(Inspect(file, Bundle.LimitsFor("limits/array_elements=10.json")).Refusal);
            Assert.Equal("an array declares 10 elements; the limit is 9",
                Inspect(Bundle.Read("negatives/limit-array_elements-over/file.ghz"), Bundle.LimitsFor("limits/array_elements=9.json")).Refusal!.Cause);
        }

        // 3. Every boundary case gives exactly its expected.json under the limits file it names.
        [BundleTheory]
        [MemberData(nameof(Boundaries))]
        public void Boundary_case_gives_exactly_its_expected_bytes(string id)
        {
            using JsonDocument made = JsonDocument.Parse(Bundle.Read("boundary/" + id + "/made.json"));
            JsonElement expected = made.RootElement.GetProperty("expected");
            Assert.Equal("read", expected.GetProperty("disposition").GetString());
            Limits limits = Bundle.LimitsFor(Bundle.LimitsPathFromMade(expected.GetProperty("limits").GetString()!));

            InspectionOutcome outcome = Inspect(Bundle.Read("boundary/" + id + "/file.ghz"), limits);

            Assert.True(outcome.Refusal == null, id + " was refused: " + outcome.Refusal?.Code + " " + outcome.Refusal?.Cause);
            AssertSameBytes(Bundle.Read("boundary/" + id + "/expected.json"), outcome.CanonicalJson!);

            // Where the case names a tree_code, tree under the same limits is refused with it; otherwise the tree is read.
            InspectionOutcome tree = GhzReader.Tree(new MemoryStream(Bundle.Read("boundary/" + id + "/file.ghz"), writable: false), limits);
            JsonElement entry = Bundle.Find("boundary", id);
            bool madeHas = expected.TryGetProperty("tree_code", out JsonElement madeCode);
            bool indexHas = entry.TryGetProperty("tree_code", out JsonElement indexCode);
            Assert.Equal(madeHas, indexHas);
            if (madeHas)
            {
                Assert.Equal(madeCode.GetString(), indexCode.GetString());
                Assert.True(tree.Refusal != null, id + ": the tree was read");
                Assert.Null(tree.CanonicalJson);
                Assert.Equal(madeCode.GetString(), tree.Refusal!.Code);
                Templates.AssertInstance(TemplateOf(tree.Refusal.Code), tree.Refusal.Cause);
            }
            else
            {
                Assert.True(tree.Refusal == null, id + ": the tree was refused: " + tree.Refusal?.Code + " " + tree.Refusal?.Cause);
                Assert.True(tree.CanonicalJson!.Length <= limits.ResultBytes);
            }
        }

        // C2: the size of the output is bounded for both commands, on the file the bundle uses for it.
        [BundleFact]
        public void Result_bytes_cases_of_the_bundle_fit_together()
        {
            byte[] file = Bundle.Read("boundary/limit-result_bytes-at/file.ghz");
            Limits at = Bundle.LimitsFor("limits/result_bytes=96760.json");
            Limits inspectAt = Bundle.LimitsFor("limits/result_bytes=6788.json");
            Limits inspectOver = Bundle.LimitsFor("limits/result_bytes=6787.json");
            Assert.Equal(96760, GhzReader.Tree(new MemoryStream(file), at).CanonicalJson!.Length);
            Assert.Equal(6788, Inspect(file, inspectAt).CanonicalJson!.Length);
            Assert.Equal("the file exceeds the limit result_bytes of 6787", Inspect(file, inspectOver).Refusal!.Cause);
            Assert.Equal("the file exceeds the limit result_bytes of 6788", GhzReader.Tree(new MemoryStream(file), inspectAt).Refusal!.Cause);
        }

        // 4. The canonical vectors of the contract.
        [BundleTheory]
        [MemberData(nameof(Vectors))]
        public void Canonical_vector(string id)
        {
            using JsonDocument doc = JsonDocument.Parse(Bundle.Read("contract/canonical-vectors.json"));
            JsonElement v = doc.RootElement.EnumerateArray().First(e => e.GetProperty("id").GetString() == id);
            string kind = v.GetProperty("kind").GetString()!;
            string expectedHex = v.GetProperty("canonical_utf8_hex").GetString()!;
            Assert.Equal(expectedHex, Hex.Of(Encoding.UTF8.GetBytes(v.GetProperty("canonical_text").GetString()!)));
            JsonElement input = v.GetProperty("input");
            switch (kind)
            {
                case "json":
                {
                    // The input is a JSON text (a string), or the JSON value itself.
                    byte[] text = input.ValueKind == JsonValueKind.String
                        ? Encoding.UTF8.GetBytes(input.GetString()!)
                        : Encoding.UTF8.GetBytes(input.GetRawText());
                    Assert.Equal(expectedHex, Hex.Of(CanonicalJson.Serialize(CanonicalJson.Parse(text))));
                    break;
                }
                case "value":
                {
                    bool array = input.GetProperty("array").GetBoolean();
                    int count = array ? input.GetProperty("count").GetInt32() : 0;
                    byte[] canonical = TreeValue.ToCanonical(input.GetProperty("type").GetString()!, array, count, Hex.Bytes(input.GetProperty("stored_hex").GetString()!));
                    Assert.Equal(expectedHex, Hex.Of(canonical));
                    break;
                }
                case "digest":
                {
                    var stored = new MemoryStream();
                    int count = 0;
                    foreach (JsonElement element in input.GetProperty("elements").EnumerateArray())
                    {
                        W.Text(stored, Encoding.UTF8.GetBytes(element.GetString()!));
                        count++;
                    }
                    Assert.Equal(v.GetProperty("canonical_text").GetString(), TreeValue.DigestHex(16384, count, stored.ToArray()));
                    break;
                }
                default:
                    Assert.Fail("unknown vector kind " + kind);
                    break;
            }
        }

        // 5. No input makes Inspect or Tree throw: every development file cut at every 97th byte.
        [BundleFact]
        public void Development_files_truncated_at_every_97th_byte_give_a_result_or_a_refusal()
        {
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            int runs = 0;
            foreach (JsonElement entry in Bundle.Index.GetProperty("fixtures").EnumerateArray())
            {
                byte[] file = Bundle.Read(entry.GetProperty("file").GetString()!);
                for (int cut = 0; cut < file.Length; cut += 97)
                {
                    byte[] part = file.AsSpan(0, cut).ToArray();
                    AssertComplete(Inspect(part, limits));
                    AssertComplete(GhzReader.Tree(new MemoryStream(part, writable: false), limits));
                    runs++;
                }
            }
            Assert.True(runs > 20000);
        }

        // 5 (continued). The node entries themselves cut at every 97th byte, inside an archive that is otherwise whole.
        [BundleFact]
        public void Node_entries_truncated_at_every_97th_byte_give_a_result_or_a_refusal()
        {
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            int runs = 0;
            int n = 0;
            foreach (JsonElement entry in Bundle.Index.GetProperty("fixtures").EnumerateArray())
            {
                if (n++ % 40 != 0) continue;
                byte[] file = Bundle.Read(entry.GetProperty("file").GetString()!);
                List<ZipEntrySpec> entries = TestZip.Entries(file);
                int document = entries.FindIndex(e => e.Name == "Document.root");
                byte[] whole = entries[document].Data;
                for (int cut = 0; cut < whole.Length; cut += 97)
                {
                    entries[document] = new ZipEntrySpec("Document.root", whole.AsSpan(0, cut).ToArray(), 8);
                    byte[] rebuilt = ZipBuilder.Build(entries);
                    InspectionOutcome outcome = Inspect(rebuilt, limits);
                    AssertComplete(outcome);
                    Assert.True(outcome.Refusal != null, "a cut tree was read");
                    Assert.Contains(outcome.Refusal!.Code, new[] { "tree_truncated", "count_out_of_range" });
                    AssertComplete(GhzReader.Tree(new MemoryStream(rebuilt, writable: false), limits));
                    runs++;
                }
            }
            Assert.True(runs > 500);
        }

        // 5 (continued). Every negative, as Inspect and as Tree, under the default limits as well.
        [BundleFact]
        public void Negatives_never_throw_under_any_of_the_limits_files()
        {
            string[] limitFiles = Directory.GetFiles(Bundle.PathOf("limits"), "*.json").Select(Path.GetFileName).ToArray()!;
            foreach (JsonElement entry in Bundle.Index.GetProperty("negatives").EnumerateArray())
            {
                byte[] file = Bundle.Read(entry.GetProperty("file").GetString()!);
                AssertComplete(Inspect(file, Bundle.LimitsFor("contract/limits.json")));
                foreach (string name in limitFiles)
                {
                    Limits limits = Bundle.LimitsFor("limits/" + name);
                    AssertComplete(Inspect(file, limits));
                    AssertComplete(GhzReader.Tree(new MemoryStream(file, writable: false), limits));
                }
            }
        }

        private static void AssertComplete(InspectionOutcome outcome)
        {
            Assert.True((outcome.Refusal == null) != (outcome.CanonicalJson == null), "an outcome is a result or a refusal, never both and never neither");
            if (outcome.Refusal != null)
            {
                Templates.AssertEmbedded(outcome.Refusal);
            }
        }

        // 6. The order of checks: the multi-fault negatives, by name.
        [BundleTheory]
        [InlineData("multi-duplicate-and-no-document", "entry_name_duplicate")]
        [InlineData("multi-unresolved-and-unlisted", "shared_reference_unresolved")]
        [InlineData("multi-unsafe-name-and-method", "zip_unsupported_feature")]
        [InlineData("multi-wrong-type-and-unlisted-earlier", "examined_field_wrong_type")]
        [InlineData("inner-document-without-hash", "examined_field_missing")]
        [InlineData("inner-document-twice", "duplicate_name_index")]
        [InlineData("tree-truncated-name", "count_out_of_range")]
        [InlineData("huge-unused-entry", "entry_too_large")]
        [InlineData("zip-entries-on-disk-differs", "zip_unsupported_feature")]
        [InlineData("zip64-locator", "zip_unsupported_feature")]
        [InlineData("inner-document-on-unexamined-object", "object_malformed")]
        [InlineData("multi-disk-number-and-broken-directory", "zip_unsupported_feature")]
        [InlineData("multi-missing-child-and-field", "examined_field_missing")]
        [InlineData("empty-archive", "version_entry_missing")]
        public void Order_of_checks_on_a_file_that_breaks_several_rules(string id, string code)
        {
            InspectionOutcome outcome = Inspect(Bundle.Read("negatives/" + id + "/file.ghz"), Bundle.LimitsFor("contract/limits.json"));
            Assert.NotNull(outcome.Refusal);
            Assert.Equal(code, outcome.Refusal!.Code);
        }

        [BundleFact]
        public void Multi_fault_causes_name_the_first_fault()
        {
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            Assert.Equal("object 6 of document  refers to an inner document that no earlier object of its list or of an enclosing list stores",
                Inspect(Bundle.Read("negatives/multi-unresolved-and-unlisted/file.ghz"), limits).Refusal!.Cause);
            Assert.EndsWith(": compression method",
                Inspect(Bundle.Read("negatives/multi-unsafe-name-and-method/file.ghz"), limits).Refusal!.Cause);
            Assert.Contains("obj | Requirement with an unexpected value type",
                Inspect(Bundle.Read("negatives/multi-wrong-type-and-unlisted-earlier/file.ghz"), limits).Refusal!.Cause);
            Assert.EndsWith(": zip64", Inspect(Bundle.Read("negatives/zip64-locator/file.ghz"), limits).Refusal!.Cause);
            Assert.StartsWith("entry -1 ", Inspect(Bundle.Read("negatives/zip-multiple-disks/file.ghz"), limits).Refusal!.Cause);
            // v2: A1, A5, A7 and A8 of its CHANGES.md.
            Assert.Equal("object -1 of document  is not laid out as an object",
                Inspect(Bundle.Read("negatives/blob-index-gap/file.ghz"), limits).Refusal!.Cause);
            Assert.EndsWith(": obj/CustomValues (child)",
                Inspect(Bundle.Read("negatives/multi-missing-child-and-field/file.ghz"), limits).Refusal!.Cause);
            Assert.Equal("entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks",
                Inspect(Bundle.Read("negatives/zip-entries-on-disk-differs/file.ghz"), limits).Refusal!.Cause);
            Assert.Equal("entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks",
                Inspect(Bundle.Read("negatives/multi-disk-number-and-broken-directory/file.ghz"), limits).Refusal!.Cause);
        }

        // The embedded copies of the contract are the contract.
        [BundleFact]
        public void Embedded_refusal_codes_are_those_of_the_contract()
        {
            using JsonDocument doc = JsonDocument.Parse(Bundle.Read("contract/refusal-codes.json"));
            JsonElement[] codes = doc.RootElement.GetProperty("codes").EnumerateArray().ToArray();
            Assert.Equal(codes.Length, RefusalCodes.All.Count);
            for (int i = 0; i < codes.Length; i++)
            {
                Assert.Equal(codes[i].GetProperty("code").GetString(), RefusalCodes.All[i].Code);
                Assert.Equal(codes[i].GetProperty("phase").GetInt32(), RefusalCodes.All[i].Phase);
                Assert.Equal(codes[i].GetProperty("cause_template").GetString(), RefusalCodes.All[i].Template);
                Assert.Equal(codes[i].GetProperty("parameters").EnumerateArray().Select(p => p.GetString()).ToArray(), RefusalCodes.All[i].Parameters);
            }
        }

        [BundleFact]
        public void Embedded_default_limits_are_those_of_the_contract()
        {
            Limits contract = Bundle.LimitsFor("contract/limits.json");
            Assert.Equal("2", contract.Revision);
            Dictionary<string, long> embedded = TestLimits.DefaultValues();
            Assert.Equal(embedded.Count, Limits.Names.Count);
            foreach (string name in Limits.Names) Assert.Equal(embedded[name], contract[name]);
        }

        [BundleFact]
        public void Every_limits_file_and_the_table_of_the_bundle_are_valid()
        {
            foreach (string path in Directory.GetFiles(Bundle.PathOf("limits"), "*.json"))
            {
                Limits limits = Limits.Parse(File.ReadAllBytes(path));
                Assert.StartsWith("2+", limits.Revision);
            }
            Assert.Equal("3", Bundle.Table.Revision);
        }
    }

    /// <summary>Takes a real archive apart with the reader's own tree form, so that a test can rebuild it with one entry changed.</summary>
    internal static class TestZip
    {
        public static List<ZipEntrySpec> Entries(byte[] file)
        {
            // A test-side reading of the directory: stored and deflated entries only, as the fixtures are.
            var entries = new List<ZipEntrySpec>();
            int end = file.Length - 22;
            int count = BitConverter.ToUInt16(file, end + 10);
            int pos = (int)BitConverter.ToUInt32(file, end + 16);
            for (int i = 0; i < count; i++)
            {
                ushort method = BitConverter.ToUInt16(file, pos + 10);
                int csize = (int)BitConverter.ToUInt32(file, pos + 20);
                int usize = (int)BitConverter.ToUInt32(file, pos + 24);
                int nameLength = BitConverter.ToUInt16(file, pos + 28);
                int extraLength = BitConverter.ToUInt16(file, pos + 30);
                int commentLength = BitConverter.ToUInt16(file, pos + 32);
                int local = (int)BitConverter.ToUInt32(file, pos + 42);
                string name = Encoding.ASCII.GetString(file, pos + 46, nameLength);
                int dataStart = local + 30 + BitConverter.ToUInt16(file, local + 26) + BitConverter.ToUInt16(file, local + 28);
                byte[] data = new byte[usize];
                if (method == 0)
                {
                    Array.Copy(file, dataStart, data, 0, usize);
                }
                else
                {
                    using var ds = new System.IO.Compression.DeflateStream(new MemoryStream(file, dataStart, csize), System.IO.Compression.CompressionMode.Decompress);
                    int read = 0;
                    while (read < usize)
                    {
                        int n = ds.Read(data, read, usize - read);
                        if (n == 0) break;
                        read += n;
                    }
                }
                entries.Add(new ZipEntrySpec(name, data, method));
                pos += 46 + nameLength + extraLength + commentLength;
            }
            return entries;
        }
    }
}
