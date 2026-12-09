using System;
using System.Collections.Generic;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>What bundle v4 (format description revision 3, CHANGES.md A1, A2, B1, B3) added or said exactly.</summary>
    public class V4Tests
    {
        private const string HashA = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string HashB = "1a1a1a1a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";

        private static byte[] FileWith(params ZipEntrySpec[] extra)
        {
            List<ZipEntrySpec> entries = Ghz.Entries(Ghz.Document(Ghz.PlainObj(1)));
            entries.AddRange(extra);
            return ZipBuilder.Build(entries);
        }

        // ---- A1: an entry whose name ends in .data

        [Theory]
        [InlineData("x.data")]
        [InlineData("EXTRA.DATA")]
        [InlineData("sub/Document.Data")]
        [InlineData(".data")]
        [InlineData("Document.root.dAtA")]
        public void A1_an_entry_whose_name_ends_in_data_is_refused_whatever_it_holds(string name)
        {
            foreach (ZipEntrySpec held in new[]
            {
                new ZipEntrySpec(name, new N("x").ToBytes(), 8),   // a valid node tree
                new ZipEntrySpec(name, Array.Empty<byte>()),        // nothing at all
                new ZipEntrySpec(name, new byte[] { 1, 2, 3 }),     // opaque bytes
            })
            {
                byte[] file = FileWith(new ZipEntrySpec("a.txt", new byte[2]), held);
                InspectionOutcome inspected = Ghz.Inspect(file);
                Ghz.AssertRefused(inspected, "node_entry_unlisted");
                Assert.Equal("the archive holds a node entry that is not a known one: entry 3", inspected.Refusal!.Cause);
                InspectionOutcome tree = Ghz.Tree(file);
                Ghz.AssertRefused(tree, "node_entry_unlisted");
                Assert.Equal(inspected.Refusal.Cause, tree.Refusal!.Cause);
            }
        }

        [Theory]
        [InlineData("data")]
        [InlineData("x.data.txt")]
        [InlineData("x.dat")]
        [InlineData("x.dataa")]
        [InlineData("x.data ")]
        [InlineData("x_data")]
        public void A1_a_name_that_does_not_end_in_data_is_carried_as_before(string name)
        {
            byte[] file = FileWith(new ZipEntrySpec(name, new byte[] { 1, 2, 3 }));
            string json = Ghz.AssertRead(Ghz.Inspect(file));
            Assert.Contains("\"name\":\"" + name + "\"", json);
            Ghz.AssertRead(Ghz.Tree(file));
        }

        [Fact]
        public void A1_the_first_unlisted_record_is_reported_be_it_data_or_root()
        {
            InspectionOutcome dataFirst = Ghz.Inspect(FileWith(new ZipEntrySpec("a.data", new byte[1]), new ZipEntrySpec("b.root", new byte[1])));
            Ghz.AssertRefused(dataFirst, "node_entry_unlisted");
            Assert.EndsWith("entry 2", dataFirst.Refusal!.Cause);
            InspectionOutcome rootFirst = Ghz.Inspect(FileWith(new ZipEntrySpec("b.root", new byte[1]), new ZipEntrySpec("a.data", new byte[1])));
            Ghz.AssertRefused(rootFirst, "node_entry_unlisted");
            Assert.EndsWith("entry 2", rootFirst.Refusal!.Cause);
        }

        [Fact]
        public void A1_a_data_entry_comes_after_phase_5_and_before_the_missing_document()
        {
            // Phase 5 first: the .data entry itself fails its checksum.
            Ghz.AssertRefused(Ghz.Inspect(FileWith(new ZipEntrySpec("a.data", new byte[3]) { Crc = 1 })), "zip_integrity_failure");
            // Phase 5 first: a later entry fails its checksum.
            Ghz.AssertRefused(Ghz.Tree(FileWith(new ZipEntrySpec("a.data", new byte[3]), new ZipEntrySpec("b.bin", new byte[3]) { Crc = 1 })), "zip_integrity_failure");
            // Within phase 6 the unlisted entry comes before the missing Document.root.
            byte[] noDocument = ZipBuilder.Build(new[]
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                new ZipEntrySpec("a.data", new byte[3]),
            });
            Ghz.AssertRefused(Ghz.Inspect(noDocument), "node_entry_unlisted");
            // Phase 6 before phase 7: Document.root is not a node tree at all.
            byte[] brokenTree = ZipBuilder.Build(new[]
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                new ZipEntrySpec("Document.root", new byte[] { 9, 9, 9 }, 8),
                new ZipEntrySpec("a.data", new byte[3]),
            });
            Ghz.AssertRefused(Ghz.Inspect(brokenTree), "node_entry_unlisted");
            Ghz.AssertRefused(Ghz.Tree(brokenTree), "node_entry_unlisted");
        }

        // ---- A2: a later carrier, said exactly

        private static N Blob(int k, params N[] children)
        {
            var blob = new N("blob", k);
            foreach (N child in children) blob.Child(child);
            return blob;
        }

        private static N DocumentOf(params N[] blobs)
        {
            var objects = new N("Objects").Item("No", 4, W.Int(blobs.Length));
            foreach (N blob in blobs) objects.Child(blob);
            return new N("Document").Child(objects);
        }

        private static N Bound() => Ghz.ClusterObj(1, HashA);

        private static N Carrier(string hash = HashA) => Ghz.ClusterObj(2, hash, Ghz.InnerDocument());

        private static N Indexed(N node, int index)
        {
            node.Index = index;
            return node;
        }

        private static void AssertBoundObject(string code, params N[] laterBlobs)
        {
            var blobs = new List<N> { Blob(0, Bound()) };
            blobs.AddRange(laterBlobs);
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(DocumentOf(blobs.ToArray())));
            Ghz.AssertRefused(outcome, code);
            Assert.StartsWith("object 0 of document  refers to an inner document", outcome.Refusal!.Cause);
        }

        [Fact]
        public void A2_a_later_blob_with_a_second_child_beside_obj_is_still_a_later_carrier()
        {
            AssertBoundObject("shared_reference_form_unsupported", Blob(1, Carrier(), new N("zz")));
            AssertBoundObject("shared_reference_form_unsupported", Blob(1, new N("aux"), Carrier()));
            AssertBoundObject("shared_reference_form_unsupported", Blob(1, new N("aux"), Carrier(), new N("zz", 3)));
        }

        [Fact]
        public void A2_an_indexed_InnerDocument_makes_the_later_blob_no_carrier()
        {
            N obj = Ghz.ClusterObj(2, HashA, Indexed(Ghz.InnerDocument(), 0));
            AssertBoundObject("shared_reference_unresolved", Blob(1, obj));
            // Also beside the named child: an indexed namesake of any of the three makes the blob no carrier.
            N both = Ghz.ClusterObj(2, HashA, Ghz.InnerDocument()).Child(Indexed(Ghz.InnerDocument(), 0));
            AssertBoundObject("shared_reference_unresolved", Blob(1, both));
        }

        [Fact]
        public void A2_an_indexed_obj_makes_the_later_blob_no_carrier()
        {
            AssertBoundObject("shared_reference_unresolved", Blob(1, Indexed(Carrier(), 0)));
            AssertBoundObject("shared_reference_unresolved", Blob(1, Carrier(), Indexed(Carrier(), 0)));
            AssertBoundObject("shared_reference_unresolved", Blob(1, Carrier(), Indexed(new N("obj"), 7)));
        }

        [Fact]
        public void A2_an_indexed_InnerDocumentHash_makes_the_later_blob_no_carrier()
        {
            N indexed = new N("obj").Item("InnerDocumentHash", 128, W.Guid(HashA), 0).Child(Ghz.InnerDocument());
            AssertBoundObject("shared_reference_unresolved", Blob(1, indexed));
            N both = new N("obj").Item("InnerDocumentHash", 128, W.Guid(HashA)).Item("InnerDocumentHash", 128, W.Guid(HashA), 0).Child(Ghz.InnerDocument());
            AssertBoundObject("shared_reference_unresolved", Blob(1, both));
        }

        [Fact]
        public void A2_a_later_object_with_another_hash_or_a_hash_of_another_form_is_no_carrier()
        {
            AssertBoundObject("shared_reference_unresolved", Blob(1, Carrier(HashB)));
            N array = new N("obj").Item("InnerDocumentHash", -128, W.Array(1, W.Guid(HashA))).Child(Ghz.InnerDocument());
            AssertBoundObject("shared_reference_unresolved", Blob(1, array));
            N text = new N("obj").Item("InnerDocumentHash", 16384, W.Str("x")).Child(Ghz.InnerDocument());
            AssertBoundObject("shared_reference_unresolved", Blob(1, text));
            // The hash without the child: another bound object, not a carrier.
            AssertBoundObject("shared_reference_unresolved", Blob(1, Ghz.ClusterObj(2, HashA)));
            // No obj at all.
            AssertBoundObject("shared_reference_unresolved", Blob(1, new N("other")));
        }

        [Fact]
        public void A2_any_later_blob_that_is_a_carrier_counts_and_nothing_else_about_it_is_judged()
        {
            N notOne = Ghz.ClusterObj(2, HashA, Indexed(Ghz.InnerDocument(), 0));
            AssertBoundObject("shared_reference_form_unsupported", Blob(1, notOne), Blob(2, Ghz.PlainObj(3)), Blob(3, Carrier()));
            // The later carrier has no id and its InnerDocument is not a document: it is still the later carrier.
            N broken = new N("obj").Item("InnerDocumentHash", 128, W.Guid(HashA)).Child(new N("InnerDocument"));
            AssertBoundObject("shared_reference_form_unsupported", Blob(1, broken, new N("zz")));
        }

        // ---- B3: a member name twice in any object of a limits or table file

        [Theory]
        [InlineData("\"rule\":\"x\",", "\"rule\":[{\"a\":{\"b\":1,\"b\":2}}],")]
        [InlineData("\"rule\":\"x\",", "\"rule\":\"x\",\"counting\":{\"deep\":[[{\"k\":null,\"k\":null}]]},")]
        [InlineData("\"node_depth\":{\"value\":64,", "\"node_depth\":{\"value\":64,\"note\":[{\"a\":1,\"\\u0061\":2}],")]
        public void B3_limits_file_with_a_member_name_twice_deep_inside_an_unused_member_is_not_valid(string find, string replace)
        {
            string good = TestLimits.Json(TestLimits.DefaultValues());
            Assert.Contains(find, good);
            Limits.Parse(Encoding.UTF8.GetBytes(good));
            Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(good.Replace(find, replace))));
        }

        [Theory]
        [InlineData("\"kind\":\"shout\",", "\"kind\":\"shout\",\"locations\":[[{\"x\":{\"y\":1,\"y\":2}}]],")]
        [InlineData("\"presence\":\"always\"}", "\"presence\":\"always\",\"witness\":{\"a\":[{\"b\":1,\"b\":1}]}}")]
        [InlineData("{\"revision\":\"1\",", "{\"revision\":\"1\",\"left_out\":{\"a\":1,\"\\u0061\":2},")]
        public void B3_table_file_with_a_member_name_twice_deep_inside_an_unused_member_is_not_valid(string find, string replace)
        {
            const string good = "{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"shout\",\"fields\":[" +
                "{\"path\":\"obj\",\"name\":\"a\",\"indexed\":false,\"channel\":\"store\",\"value_types\":[\"Integer32\"],\"presence\":\"always\"}]," +
                "\"children\":[],\"traversed_children\":[]}]}";
            Assert.Contains(find, good);
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(good));
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(good.Replace(find, replace))));
        }

        // ---- B1: a digest is fed as its texts are produced

        [Fact]
        public void B1_a_digest_does_not_hold_the_escaped_texts()
        {
            // 65 texts, one of them 4 MiB of U+0001: its canonical text is six times as long (24 MiB).
            const int big = 4 * 1024 * 1024;
            var stored = new System.IO.MemoryStream();
            byte[] text = new byte[big];
            Array.Fill(text, (byte)1);
            W.Text(stored, text);
            for (int i = 1; i < 65; i++) W.Text(stored, Array.Empty<byte>());
            byte[] elements = stored.ToArray();

            // The expected digest, fed in pieces by the test itself.
            using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            sha.AppendData(new[] { (byte)'"' });
            byte[] escaped = Encoding.ASCII.GetBytes("\\u0001");
            byte[] piece = new byte[6 * 4096];
            for (int i = 0; i < 4096; i++) escaped.CopyTo(piece, 6 * i);
            for (int i = 0; i < big / 4096; i++) sha.AppendData(piece);
            sha.AppendData(new[] { (byte)'"' });
            for (int i = 1; i < 65; i++) sha.AppendData(Encoding.ASCII.GetBytes("\n\"\""));
            string expected = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();

            TreeValue.DigestHex(16384, 65, elements);   // once before measuring, so that nothing is counted that is made only once
            long before = GC.GetAllocatedBytesForCurrentThread();
            string digest = TreeValue.DigestHex(16384, 65, elements);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(expected, digest);
            Assert.True(allocated < 1024 * 1024, "the digest of a 4 MiB text allocated " + allocated + " bytes: the escaped text was held");
        }

        [Fact]
        public void B1_a_tree_form_that_will_be_refused_for_its_length_is_not_held()
        {
            // Four texts of 4 MiB: the tree form would be longer than result_bytes (16 MiB). The file itself is small.
            var pad = new N("pad");
            for (int i = 0; i < 4; i++) pad.Item("s", 16384, W.Str(new string('a', 4 * 1024 * 1024)), i);
            byte[] file = Ghz.File(Ghz.Document(Ghz.PlainObj(1).Child(pad)));
            Assert.True(file.Length < 1024 * 1024);
            Ghz.Tree(file);
            long before = GC.GetAllocatedBytesForCurrentThread();
            InspectionOutcome outcome = Ghz.Tree(file);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            Assert.Contains("result_bytes", outcome.Refusal!.Cause);
            // The entry's own 16 MiB, expanded once; nothing of the output.
            Assert.True(allocated < 20 * 1024 * 1024, "refusing a tree form for its length allocated " + allocated + " bytes");

            // And when it is read, it is written once into an array of exactly its length.
            var one = new N("pad").Item("s", 16384, W.Str(new string('a', 4 * 1024 * 1024)));
            byte[] readable = Ghz.File(Ghz.Document(Ghz.PlainObj(1).Child(one)));
            Ghz.Tree(readable);
            before = GC.GetAllocatedBytesForCurrentThread();
            InspectionOutcome read = Ghz.Tree(readable);
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.NotNull(read.CanonicalJson);
            Assert.True(read.CanonicalJson!.Length > 4 * 1024 * 1024);
            Assert.True(allocated < 10 * 1024 * 1024, "a tree form of 4 MiB allocated " + allocated + " bytes");
        }

        [Fact]
        public void B1_a_manifest_that_makes_the_result_too_long_is_not_held()
        {
            // Plugins.txt of 8 MiB of the shortest lines: 186,413 plug-ins. Under result_bytes of 65,536 their array
            // is given up after a few hundred of them, and the lines are never held as anything but the entry's bytes.
            var text = new StringBuilder(8 * 1024 * 1024);
            for (int i = 0; text.Length + 45 <= 8 * 1024 * 1024; i++) text.Append(i.ToString("x8")).Append("-0000-0000-0000-000000000000 (1) \"a\"\n");
            List<ZipEntrySpec> entries = Ghz.Entries(Ghz.Document(Ghz.PlainObj(1)));
            entries.Add(new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes(text.ToString()), 8));
            byte[] file = ZipBuilder.Build(entries);
            Limits limits = TestLimits.With("result_bytes", 65536);
            Ghz.Inspect(file, limits);
            long before = GC.GetAllocatedBytesForCurrentThread();
            InspectionOutcome outcome = Ghz.Inspect(file, limits);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            Assert.Contains("result_bytes", outcome.Refusal!.Cause);
            Assert.True(allocated < 12 * 1024 * 1024, "a Plugins.txt of 8 MiB allocated " + allocated + " bytes");

            // The same file is read under the default limits when its lines are few.
            Assert.Contains("\"plugins_txt\":[{\"id\":\"00000000-0000-0000-0000-000000000000\"",
                Ghz.AssertRead(Ghz.Inspect(ZipBuilder.Build(new List<ZipEntrySpec>(Ghz.Entries(Ghz.Document(Ghz.PlainObj(1))))
                {
                    new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes(text.ToString(0, 45 * 3)), 8),
                }))));
        }

        // ---- B2: one reading

        /// <summary>A stream that can be read once, forwards only, and says how it was used.</summary>
        private sealed class OneShotStream : System.IO.Stream
        {
            private readonly byte[] _bytes;
            private int _position;
            public int BytesTaken;
            public int ReadsAfterTheEnd;
            public bool Sought;

            public OneShotStream(byte[] bytes)
            {
                _bytes = bytes;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _bytes.Length;

            public override long Position
            {
                get => _position;
                set => Sought = true;
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position == _bytes.Length)
                {
                    ReadsAfterTheEnd++;
                    return 0;
                }
                int n = Math.Min(count, _bytes.Length - _position);
                Array.Copy(_bytes, _position, buffer, offset, n);
                // What was handed out is spoiled behind the reader: going back to the stream would find other bytes.
                Array.Clear(_bytes, _position, n);
                _position += n;
                BytesTaken += n;
                return n;
            }

            public override long Seek(long offset, System.IO.SeekOrigin origin)
            {
                Sought = true;
                return _position;
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [Fact]
        public void B2_a_result_is_of_one_reading_of_the_file()
        {
            List<ZipEntrySpec> entries = Ghz.Entries(Ghz.Document(Ghz.ClusterObj(1, HashA, Ghz.InnerDocument(Ghz.PlainObj(2))), Ghz.PlainObj(3)));
            entries.Add(new ZipEntrySpec("Notes.txt", new byte[100], 8));
            byte[] file = ZipBuilder.Build(entries);
            string sha = Hex.Of(System.Security.Cryptography.SHA256.HashData(file));

            foreach (bool tree in new[] { false, true })
            {
                var stream = new OneShotStream((byte[])file.Clone());
                InspectionOutcome outcome = tree ? GhzReader.Tree(stream, TestLimits.Default) : GhzReader.Inspect(stream, Ghz.Table, TestLimits.Default);
                string json = Ghz.AssertRead(outcome);
                Assert.False(stream.Sought, "the reader moved in the stream");
                Assert.Equal(file.Length, stream.BytesTaken);
                Assert.True(stream.ReadsAfterTheEnd <= 1);
                if (!tree) Assert.Contains("\"sha256\":\"" + sha + "\",\"size\":" + file.Length + ",", json);
                // The same bytes from an array give the same output.
                Assert.Equal(json, Ghz.AssertRead(tree ? Ghz.Tree(file) : Ghz.Inspect(file)));
            }
        }

        // ---- the cases bundle v4 added, by name

        [BundleTheory]
        [InlineData("node-entry-unlisted-data-case", "node_entry_unlisted", 2)]
        [InlineData("node-entry-unlisted-data-empty", "node_entry_unlisted", 2)]
        [InlineData("node-entry-unlisted-case", "node_entry_unlisted", 2)]
        [InlineData("reference-later-inner-document-indexed", "shared_reference_unresolved", 0)]
        [InlineData("reference-later-obj-indexed", "shared_reference_unresolved", 0)]
        public void Cases_of_bundle_v4_that_must_be_refused(string id, string code, int treeToo)
        {
            byte[] file = Bundle.Read("negatives/" + id + "/file.ghz");
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            Ghz.AssertRefused(GhzReader.Inspect(new System.IO.MemoryStream(file), Bundle.Table, limits), code);
            // A refusal of phases 1 to 7 is the same for tree; a file refused in phase 8 is printed as a tree.
            InspectionOutcome tree = GhzReader.Tree(new System.IO.MemoryStream(file), limits);
            if (treeToo != 0) Ghz.AssertRefused(tree, code); else Ghz.AssertRead(tree);
        }

        [BundleTheory]
        [InlineData("requirements-65-objects", 65)]
        [InlineData("requirements-300-objects", 300)]
        public void Objects_of_a_plugin_are_digested_by_tree_and_listed_in_full_by_inspect(string id, int objects)
        {
            byte[] file = Bundle.Read("boundary/" + id + "/file.ghz");
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            string tree = Ghz.AssertRead(GhzReader.Tree(new System.IO.MemoryStream(file), limits));
            Assert.Contains("\"name\":\"objects\",\"type\":\"Guid128\",\"value\":{\"count\":" + objects + ",\"sha256\":\"", tree);
            string result = Ghz.AssertRead(GhzReader.Inspect(new System.IO.MemoryStream(file), Bundle.Table, limits));
            using System.Text.Json.JsonDocument parsed = System.Text.Json.JsonDocument.Parse(result);
            int most = 0;
            foreach (System.Text.Json.JsonElement plugin in parsed.RootElement.GetProperty("manifests").GetProperty("requirements").EnumerateArray())
                most = Math.Max(most, plugin.GetProperty("objects").GetArrayLength());
            Assert.Equal(objects, most);
        }

        [BundleTheory]
        [InlineData("digest-strings-1x4MiB")]
        [InlineData("digest-strings-15x4MiB")]
        public void A_long_array_of_long_texts_is_read_and_tree_gives_its_digest(string id)
        {
            byte[] file = Bundle.Read("boundary/" + id + "/file.ghz");
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            string tree = Ghz.AssertRead(GhzReader.Tree(new System.IO.MemoryStream(file), limits));
            Assert.Contains("\"array\":true,\"index\":-1,\"name\":\"Zz\",\"type\":\"String\",\"value\":{\"count\":65,\"sha256\":\"", tree);
            Assert.True(tree.Length < 65536, "the tree form holds the texts");
            Ghz.AssertRead(GhzReader.Inspect(new System.IO.MemoryStream(file), Bundle.Table, limits));
        }

        [BundleFact]
        public void The_digest_of_the_bundles_one_long_text_is_the_one_this_test_computes()
        {
            // "a String[] of 65 texts, one of 4,194,304 bytes of U+0001 and 64 empty": wherever the long one stands.
            byte[] file = Bundle.Read("boundary/digest-strings-1x4MiB/file.ghz");
            string tree = Ghz.AssertRead(GhzReader.Tree(new System.IO.MemoryStream(file), Bundle.LimitsFor("contract/limits.json")));
            byte[] longText = new byte[2 + 6 * 4194304];
            longText[0] = (byte)'"';
            longText[longText.Length - 1] = (byte)'"';
            byte[] escaped = Encoding.ASCII.GetBytes("\\u0001");
            for (int i = 0; i < 4194304; i++) escaped.CopyTo(longText, 1 + 6 * i);
            var digests = new List<string>();
            for (int at = 0; at < 65; at++)
            {
                using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                for (int i = 0; i < 65; i++)
                {
                    if (i > 0) sha.AppendData(new[] { (byte)'\n' });
                    if (i == at) sha.AppendData(longText); else sha.AppendData(new[] { (byte)'"', (byte)'"' });
                }
                digests.Add(Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
            }
            Assert.Contains(digests, digest => tree.Contains("\"value\":{\"count\":65,\"sha256\":\"" + digest + "\"}", StringComparison.Ordinal));
        }
    }
}
