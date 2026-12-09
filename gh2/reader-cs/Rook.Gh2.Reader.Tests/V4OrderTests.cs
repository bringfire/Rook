using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Rook.Gh2.Reader.Cli;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>
    /// Bundle v4, "Bounded": the reader expands every entry into one buffer and looks at an entry while its bytes are
    /// there, which is not the order of the checks. These tests hold it to the order of the format description
    /// whatever the order of the entries, and to the same result.
    /// </summary>
    public class V4OrderTests
    {
        private const string HashA = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string HashB = "1a1a1a1a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string PluginId = "2b2b2b2b-390c-4df5-8778-eca7227dc7cb";

        private static ZipEntrySpec Version() => new ZipEntrySpec("version", Ghz.VersionBytes());

        private static ZipEntrySpec Document(N? document = null) =>
            new ZipEntrySpec("Document.root", (document ?? Ghz.Document(Ghz.PlainObj(1), Ghz.PlainObj(2))).ToBytes(), 8);

        private static N Plugin(int k, string name = "Grasshopper", int objects = 2)
        {
            var ids = new byte[objects][];
            for (int i = 0; i < objects; i++) ids[i] = W.Guid(new Guid(i + 1, 7, 7, 0, 0, 0, 0, 0, 0, 0, 0));
            return new N("plugin", k)
                .Item("core", 1, W.Bool(k == 0))
                .Item("id", 128, W.Guid(new Guid(PluginId)))
                .Item("name", 16384, W.Str(name))
                .Item("objects", -128, W.Array(objects, ids))
                .Item("version", 8192, W.Concat(W.Int(2), W.Int(0), W.Int(0), W.Int(1)));
        }

        private static ZipEntrySpec Requirements(N? requirements = null) =>
            new ZipEntrySpec("Requirements.root", (requirements ?? new N("Requirements").Item("count", 4, W.Int(1)).Child(Plugin(0))).ToBytes(), 8);

        private static ZipEntrySpec Plugins(string? text = null) =>
            new ZipEntrySpec("Plugins.txt", Encoding.UTF8.GetBytes(text ?? PluginId + " (2.0.0.1) \"Grasshopper\"\r\nSTANDARD-390c-4df5-8778-eca7227dc7cb (1) \"Core\"\n"), 8);

        private static byte[] Zip(params ZipEntrySpec[] entries) => ZipBuilder.Build(entries);

        private static string Member(string json, string name)
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            return parsed.RootElement.GetProperty(name).GetRawText();
        }

        [Fact]
        public void The_result_does_not_depend_on_where_in_the_archive_an_entry_stands()
        {
            string first = Ghz.AssertRead(Ghz.Inspect(Zip(Version(), Document(), Requirements(), Plugins())));
            foreach (byte[] file in new[]
            {
                Zip(Version(), Plugins(), Requirements(), Document()),
                Zip(Requirements(), Document(), Plugins(), Version()),
                Zip(Plugins(), Version(), Document(), new ZipEntrySpec("canvas.png", new byte[100]), Requirements()),
            })
            {
                string other = Ghz.AssertRead(Ghz.Inspect(file));
                foreach (string member in new[] { "declared", "documents", "manifests", "objects", "unexamined", "work" })
                    Assert.Equal(Member(first, member), Member(other, member));
                Ghz.AssertRead(Ghz.Tree(file));
            }
            Assert.Contains("\"agree\":false,\"both_present\":true,\"plugins_txt\":[{\"id\":\"" + PluginId + "\",\"id_text\":\"" + PluginId + "\",\"name\":\"Grasshopper\",\"version\":\"2.0.0.1\"}," +
                "{\"id\":\"00000000-390c-4df5-8778-eca7227dc7cb\",\"id_text\":\"STANDARD-390c-4df5-8778-eca7227dc7cb\",\"name\":\"Core\",\"version\":\"1\"}]," +
                "\"requirements\":[{\"core\":true,\"id\":\"" + PluginId + "\",\"name\":\"Grasshopper\",\"objects\":[\"00000001-0007-0007-0000-000000000000\",\"00000002-0007-0007-0000-000000000000\"],\"version\":\"2.0.0.1\"}]}", first);
            // The two manifests agree when they name the same ids.
            string agreeing = Ghz.AssertRead(Ghz.Inspect(Zip(Version(), Plugins(PluginId.ToUpperInvariant() + " (1) \"x\""), Document(), Requirements())));
            Assert.Contains("\"agree\":true,\"both_present\":true", agreeing);
        }

        [Fact]
        public void The_tree_form_is_the_same_bytes_whichever_entry_was_expanded_last()
        {
            // A second node entry after the first: the first is expanded again when the output is written.
            byte[] file = Zip(Version(), Document(), Plugins(), Requirements(), new ZipEntrySpec("z.bin", new byte[5]));
            string tree = Ghz.AssertRead(Ghz.Tree(file));
            int document = tree.IndexOf("\"name\":\"Document.root\",\"node\":{\"index\":-1,\"items\":[],\"name\":\"Document\"", StringComparison.Ordinal);
            int requirements = tree.IndexOf("\"name\":\"Requirements.root\",\"node\":{\"index\":-1,\"items\":[{\"array\":false,\"index\":-1,\"name\":\"count\"", StringComparison.Ordinal);
            Assert.True(document > 0 && requirements > document);
            Assert.StartsWith("{\"entries\":[{\"kind\":\"other\",\"length\":25,\"name\":\"version\",", tree);
            Assert.EndsWith("{\"kind\":\"other\",\"length\":5,\"name\":\"z.bin\",\"sha256\":\"" + Hex.Of(System.Security.Cryptography.SHA256.HashData(new byte[5])) + "\"}]}", tree);

            // The command line prints the same bytes as the entry point, for both commands.
            string directory = Path.Combine(AppContext.BaseDirectory, "v4-order-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                string path = Path.Combine(directory, "a.ghz");
                File.WriteAllBytes(path, file);
                string limits = Path.Combine(directory, "limits.json");
                File.WriteAllText(limits, TestLimits.Json(TestLimits.DefaultValues(), "2"));
                string table = Path.Combine(directory, "table.json");
                File.WriteAllText(table, Ghz.TableJson);
                var stdout = new MemoryStream();
                Assert.Equal(0, CliProgram.Run(new[] { "tree", path, "--limits", limits }, stdout, new StringWriter()));
                Assert.Equal(tree, Encoding.UTF8.GetString(stdout.ToArray()));
                stdout = new MemoryStream();
                Assert.Equal(0, CliProgram.Run(new[] { "inspect", path, "--table", table, "--limits", limits }, stdout, new StringWriter()));
                Assert.Equal(Ghz.AssertRead(Ghz.Inspect(file)), Encoding.UTF8.GetString(stdout.ToArray()));
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }

        [Fact]
        public void A_tree_fault_found_early_waits_for_phases_5_and_6()
        {
            var broken = new ZipEntrySpec("Requirements.root", new byte[] { 2, 0x80 }, 8);
            foreach (bool tree in new[] { false, true })
            {
                InspectionOutcome run(byte[] file) => tree ? Ghz.Tree(file) : Ghz.Inspect(file);
                // Alone: phase 7.
                Ghz.AssertRefused(run(Zip(Version(), broken, Document())), "tree_truncated");
                // A later entry fails its checksum: phase 5.
                Ghz.AssertRefused(run(Zip(Version(), broken, Document(), new ZipEntrySpec("x.bin", new byte[3]) { Crc = 1 })), "zip_integrity_failure");
                // A later entry is too large: phase 5.
                Ghz.AssertRefused(run(Zip(Version(), broken, Document(), new ZipEntrySpec("big.bin", new byte[10], 8) { USize = 1u << 30 })), "entry_too_large");
                // A later entry has a reserved name: phase 6.
                Ghz.AssertRefused(run(Zip(Version(), broken, Document(), new ZipEntrySpec("x.data", new byte[3]))), "node_entry_unlisted");
                // No Document.root: phase 6.
                Ghz.AssertRefused(run(Zip(Version(), broken)), "document_entry_missing");
                // Two broken node entries: the first in directory order.
                InspectionOutcome both = run(Zip(Version(), new ZipEntrySpec("Document.root", new byte[] { 9 }, 8), broken));
                Ghz.AssertRefused(both, "tree_malformed");
            }
        }

        [Fact]
        public void The_totals_of_phase_7_run_across_the_node_entries_in_directory_order()
        {
            // Document.root holds 4 nodes (Document, Objects, blob, obj), Requirements.root 2.
            N document = Ghz.Document(Ghz.PlainObj(1));
            Ghz.AssertRead(Ghz.Inspect(Zip(Version(), Requirements(), Document(document)), TestLimits.With("total_nodes", 6)));
            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), Requirements(), Document(document)), TestLimits.With("total_nodes", 5)), "tree_too_many_nodes");
            Ghz.AssertRefused(Ghz.Tree(Zip(Version(), Document(document), Requirements()), TestLimits.With("total_nodes", 5)), "tree_too_many_nodes");
            // The work counts of the result are those of both entries, though only the document is parsed again.
            string result = Ghz.AssertRead(Ghz.Inspect(Zip(Version(), Requirements(), Document(document))));
            Assert.Contains("\"nodes\":6,\"objects\":1}}", result);
        }

        [Fact]
        public void A_manifest_fault_found_early_waits_for_phase_8_and_comes_before_phase_10()
        {
            ZipEntrySpec badPlugins = Plugins("not a line");
            ZipEntrySpec badRequirements = Requirements(new N("Requirements"));
            N malformed = Ghz.Document(new N("obj"));   // an object without ids: phase 8

            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), badPlugins, Document())), "manifest_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), badPlugins, badRequirements, Document(malformed))), "object_malformed");
            InspectionOutcome both = Ghz.Inspect(Zip(Version(), badPlugins, badRequirements, Document()));
            Ghz.AssertRefused(both, "manifest_malformed");
            Assert.Contains("Requirements.root", both.Refusal!.Cause);
            InspectionOutcome work = Ghz.Inspect(Zip(Version(), badPlugins, Document()), TestLimits.With(("total_work", 0), ("result_bytes", 0)));
            Ghz.AssertRefused(work, "manifest_malformed");
            Assert.Contains("Plugins.txt", work.Refusal!.Cause);
            // tree does not judge manifests.
            Ghz.AssertRead(Ghz.Tree(Zip(Version(), badPlugins, badRequirements, Document(malformed))));
        }

        [Fact]
        public void Manifests_longer_than_the_result_may_be_are_refused_last_of_all()
        {
            // 300 plug-in lines make a plugins_txt array of far more than 4,000 bytes.
            var text = new StringBuilder();
            for (int i = 0; i < 300; i++) text.Append(i.ToString("x8")).Append("-390c-4df5-8778-eca7227dc7cb (1) \"p\"\n");
            ZipEntrySpec longPlugins = Plugins(text.ToString());
            N manyNames = new N("Requirements").Item("count", 4, W.Int(2)).Child(Plugin(0, new string('n', 3000))).Child(Plugin(1, new string('m', 3000)));

            foreach (byte[] file in new[]
            {
                Zip(Version(), longPlugins, Document()),
                Zip(Version(), Document(), Requirements(manyNames)),
                Zip(Version(), Requirements(manyNames), longPlugins, Document()),
            })
            {
                // (The result names the limits' revision, so it is measured under the revision it is then read under.)
                string full = Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With("result_bytes", 16777216)));
                int length = Encoding.UTF8.GetByteCount(full);
                Assert.True(length > 6000);
                // At the limit: read, the same bytes. One byte under: refused, and for nothing but its length.
                Assert.Equal(full, Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With("result_bytes", length))));
                foreach (long limit in new long[] { length - 1, 4000, 1, 0 })
                {
                    InspectionOutcome outcome = Ghz.Inspect(file, TestLimits.With("result_bytes", limit));
                    Ghz.AssertRefused(outcome, "work_limit_exceeded");
                    Assert.Contains("result_bytes", outcome.Refusal!.Cause);
                    Assert.Contains(limit.ToString(), outcome.Refusal.Cause);
                }
                // Every other check comes first.
                InspectionOutcome work = Ghz.Inspect(file, TestLimits.With(("result_bytes", 4000), ("total_work", 0)));
                Ghz.AssertRefused(work, "work_limit_exceeded");
                Assert.Contains("total_work", work.Refusal!.Cause);
                InspectionOutcome expanded = Ghz.Inspect(file, TestLimits.With(("result_bytes", 4000), ("expanded_objects", 1)));
                Ghz.AssertRefused(expanded, "work_limit_exceeded");
                Assert.Contains("expanded_objects", expanded.Refusal!.Cause);
            }

            // A manifest that is too long and then turns out malformed: malformed (phase 9).
            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), Plugins(text + "bad"), Document()), TestLimits.With("result_bytes", 4000)), "manifest_malformed");
            // The second manifest is still judged when the first was too long.
            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), longPlugins, Requirements(new N("Requirements")), Document()), TestLimits.With("result_bytes", 4000)), "manifest_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Zip(Version(), Requirements(manyNames), Plugins("bad"), Document()), TestLimits.With("result_bytes", 4000)), "manifest_malformed");
        }

        [Fact]
        public void A_tree_form_that_is_too_long_waits_for_the_node_trees_of_later_entries()
        {
            N big = Ghz.Document(Ghz.PlainObj(1), Ghz.PlainObj(2), Ghz.PlainObj(3));
            byte[] file = Zip(Version(), Document(big), Requirements());
            string tree = Ghz.AssertRead(Ghz.Tree(file));
            int length = Encoding.UTF8.GetByteCount(tree);
            Assert.Equal(tree, Ghz.AssertRead(Ghz.Tree(file, TestLimits.With("result_bytes", length))));
            foreach (long limit in new long[] { length - 1, length - 2, 600, 13, 1, 0 })
            {
                InspectionOutcome outcome = Ghz.Tree(file, TestLimits.With("result_bytes", limit));
                Ghz.AssertRefused(outcome, "work_limit_exceeded");
                Assert.Contains("result_bytes", outcome.Refusal!.Cause);
            }
            // The output is already too long after Document.root; Requirements.root is not a node tree: phase 7 first.
            byte[] later = Zip(Version(), Document(big), new ZipEntrySpec("Requirements.root", new byte[] { 9 }, 8));
            Ghz.AssertRefused(Ghz.Tree(later, TestLimits.With("result_bytes", 600)), "tree_malformed");
            // And phases 5 and 6 before both.
            Ghz.AssertRefused(Ghz.Tree(Zip(Version(), Document(big), new ZipEntrySpec("x.bin", new byte[3]) { Crc = 1 }), TestLimits.With("result_bytes", 600)), "zip_integrity_failure");
            Ghz.AssertRefused(Ghz.Tree(Zip(Version(), Document(big), new ZipEntrySpec("x.root", new byte[3])), TestLimits.With("result_bytes", 600)), "node_entry_unlisted");
        }

        // ---- more stored documents than may be expanded: the reader lets go of them, and refuses in the same order

        private static N Inner(params N[] objs) => Ghz.InnerDocument(objs);

        private const string HashDeep = "4d4d4d4d-0b0b-0c0c-0d0d-0e0e0e0e0e0e";

        /// <summary>
        /// Four stored documents: the root, /0, /1 and /1/0. Then whatever objects follow. (Until bundle v5 the
        /// deepest carrier had the hash of object 0: an earlier carrier of an enclosing list is in scope now, and
        /// that is refused, so it has a hash of its own.)
        /// </summary>
        private static N Nested(params N[] more)
        {
            var objs = new List<N>
            {
                Ghz.ClusterObj(1, HashA, Inner(Ghz.PlainObj(10))),
                Ghz.ClusterObj(2, HashB, Inner(Ghz.ClusterObj(20, HashDeep, Inner()))),
            };
            objs.AddRange(more);
            return Ghz.Document(objs.ToArray());
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void Too_many_stored_documents_are_refused_in_phase_10_and_not_before(long limit)
        {
            Limits limits = TestLimits.With("expanded_documents", limit);

            InspectionOutcome plain = Ghz.Inspect(Ghz.File(Nested()), limits);
            Ghz.AssertRefused(plain, "work_limit_exceeded");
            Assert.Contains("expanded_documents", plain.Refusal!.Cause);
            Assert.Contains("\"documents\":4,", Ghz.AssertRead(Ghz.Inspect(Ghz.File(Nested()), TestLimits.With("expanded_documents", 4))));

            // Phase 8 goes on as before: objects after the documents were let go are still judged, in their order.
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Nested(new N("obj"))), limits), "object_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Nested(Ghz.ClusterObj(3, HashA, Inner()))), limits), "shared_reference_ambiguous");
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Nested(Ghz.ClusterObj(3, "3c3c3c3c-0b0b-0c0c-0d0d-0e0e0e0e0e0e"))), limits), "shared_reference_unresolved");
            // Two objects bound to /0 after it was let go: with the carrier, three references.
            N bound = Nested(Ghz.ClusterObj(3, HashA), Ghz.ClusterObj(4, HashA));
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(bound), TestLimits.With(("expanded_documents", limit), ("shared_references", 2))), "too_many_shared_references");
            InspectionOutcome within = Ghz.Inspect(Ghz.File(bound), TestLimits.With(("expanded_documents", limit), ("shared_references", 3)));
            Ghz.AssertRefused(within, "work_limit_exceeded");
            Assert.Contains("expanded_documents", within.Refusal!.Cause);

            // Phase 9, and total_work in phase 10, come before it; the other expanded limits after it.
            List<ZipEntrySpec> entries = Ghz.Entries(Nested());
            entries.Add(Plugins("bad"));
            Ghz.AssertRefused(Ghz.Inspect(ZipBuilder.Build(entries), limits), "manifest_malformed");
            InspectionOutcome work = Ghz.Inspect(Ghz.File(Nested()), TestLimits.With(("expanded_documents", limit), ("total_work", 0)));
            Assert.Contains("total_work", work.Refusal!.Cause);
            InspectionOutcome objects = Ghz.Inspect(Ghz.File(Nested()), TestLimits.With(("expanded_documents", limit), ("expanded_objects", 0), ("expanded_bytes", 0), ("result_bytes", 0)));
            Assert.Contains("expanded_documents", objects.Refusal!.Cause);
        }

        [Fact]
        public void References_count_documents_again_also_when_few_are_stored()
        {
            // Two stored documents (the root and /0), three objects bound to /0: four documents are expanded.
            N document = Ghz.Document(Ghz.ClusterObj(1, HashA, Inner()), Ghz.ClusterObj(2, HashA), Ghz.ClusterObj(3, HashA));
            Assert.Contains("\"expanded\":{\"bytes\":", Ghz.AssertRead(Ghz.Inspect(Ghz.File(document), TestLimits.With("expanded_documents", 4))));
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(document), TestLimits.With("expanded_documents", 3));
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            Assert.Contains("expanded_documents", outcome.Refusal!.Cause);
        }
    }
}
