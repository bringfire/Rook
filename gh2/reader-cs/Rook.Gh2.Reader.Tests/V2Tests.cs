using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Rook.Gh2.Reader.Cli;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>What bundle v2 added (its CHANGES.md): C1 folder counts, C2 result_bytes, A1 and A6.</summary>
    public class V2Tests
    {
        private const string HashA = "0000000a-0000-0000-0000-000000000000";

        private static byte[] Form(int declaredFolders, params string[] folders)
        {
            var ms = new MemoryStream();
            ms.WriteByte(1);
            W.Int(ms, declaredFolders);
            foreach (string f in folders) W.Text(ms, Encoding.UTF8.GetBytes(f));
            W.Text(ms, Encoding.UTF8.GetBytes("p1"));
            W.Text(ms, Encoding.UTF8.GetBytes(".ghz"));
            return ms.ToArray();
        }

        private static byte[] Form(params string[] folders) => Form(folders.Length, folders);

        private static N DocWithPath(byte[] path) => Ghz.Document().Item("p", 65536, path);

        private static long Count(string json, string section, string member)
        {
            Match m = Regex.Match(json, "\"" + section + "\":\\{[^}]*\"" + member + "\":([0-9]+)");
            Assert.True(m.Success, section + "." + member);
            return long.Parse(m.Groups[1].Value);
        }

        // ---- C1: a path's folder count is checked like an array count; its folders are elements

        [Fact]
        public void C1_folder_count_is_checked_against_zero_the_limit_and_the_bytes_that_remain()
        {
            InspectionOutcome tooLong = Ghz.Tree(Ghz.File(DocWithPath(W.Path(Form(4000001), Form(".")))));
            Ghz.AssertRefused(tooLong, "array_too_long");
            Assert.Equal("an array declares 4000001 elements; the limit is 4000000", tooLong.Refusal!.Cause);

            InspectionOutcome outOfRange = Ghz.Tree(Ghz.File(DocWithPath(W.Path(Form(1000000), Form(".")))));
            Ghz.AssertRefused(outOfRange, "count_out_of_range");
            Assert.StartsWith("a count of 1000000 at offset ", outOfRange.Refusal!.Cause);

            Ghz.AssertRefused(Ghz.Tree(Ghz.File(DocWithPath(W.Path(Form(-1), Form("."))))), "tree_malformed");
            // The relative form's count is checked the same way.
            Ghz.AssertRefused(Ghz.Tree(Ghz.File(DocWithPath(W.Path(Form("C:"), Form(4000001))))), "array_too_long");
            Ghz.AssertRefused(Ghz.Tree(Ghz.File(DocWithPath(W.Path(null, Form(1000000))))), "count_out_of_range");
            Ghz.AssertRefused(Ghz.Tree(Ghz.File(DocWithPath(W.Path(null, Form(-5))))), "tree_malformed");
        }

        [Fact]
        public void C1_folder_count_against_a_smaller_limit()
        {
            byte[] file = Ghz.File(DocWithPath(W.Path(Form("C:", "a", "b"), Form("."))));
            Ghz.AssertRead(Ghz.Tree(file, TestLimits.With("array_elements", 3)));
            InspectionOutcome outcome = Ghz.Tree(file, TestLimits.With("array_elements", 2));
            Ghz.AssertRefused(outcome, "array_too_long");
            Assert.Equal("an array declares 3 elements; the limit is 2", outcome.Refusal!.Cause);
        }

        [Fact]
        public void C1_a_count_that_fits_the_bytes_but_not_the_folders_ends_in_the_text_that_is_missing()
        {
            // Three folders declared, one present, and the entry ends: the count (3) fits the bytes that remain.
            byte[] bytes = new N("Document").Item("p", 65536, W.Concat(new byte[] { 1 }, W.Int(3), W.Str("C:"), new byte[4])).ToBytes();
            InspectionOutcome outcome = Ghz.Tree(Ghz.FileWithDocumentBytes(bytes.Take(bytes.Length - 3).ToArray()));
            Ghz.AssertRefused(outcome, "tree_truncated");
        }

        [Fact]
        public void C1_folders_of_every_form_are_counted_as_elements()
        {
            N obj = Ghz.PlainObj(1)
                .Item("p", 65536, W.Path(Form("C:", "a"), Form(".")))
                .Item("q", -4, W.Array(3, new byte[12]))
                .Item("r", 65536, W.Path(null, Form()));
            string json = Ghz.AssertRead(Ghz.Inspect(Ghz.File(Ghz.Document(obj))));
            // 2 + 1 folders, 3 array elements, 0 folders: the file name and the extension are not elements.
            Assert.Equal(6, Count(json, "stored", "elements"));
            Assert.Equal(6, Count(json, "expanded", "elements"));
        }

        [Fact]
        public void C1_folders_count_towards_total_work_and_are_counted_again_for_every_binding()
        {
            N inner = Ghz.InnerDocument(Ghz.PlainObj(9).Item("p", 65536, W.Path(Form("C:", "a"), Form("."))));
            byte[] file = Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA, inner), Ghz.ClusterObj(2, HashA)));
            string json = Ghz.AssertRead(Ghz.Inspect(file));
            Assert.Equal(3, Count(json, "stored", "elements"));
            Assert.Equal(6, Count(json, "expanded", "elements"));
            long work = Count(json, "stored", "nodes") + Count(json, "stored", "items") + 3;
            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With("total_work", work)));
            InspectionOutcome outcome = Ghz.Inspect(file, TestLimits.With("total_work", work - 1));
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            Assert.Equal("the file exceeds the limit total_work of " + (work - 1), outcome.Refusal!.Cause);
        }

        // ---- C2: result_bytes

        private static N SomeDocument()
        {
            N inner = Ghz.InnerDocument(Ghz.PlainObj(9), Ghz.PlainObj(10));
            return Ghz.Document(Ghz.ClusterObj(1, HashA, inner), Ghz.ClusterObj(2, HashA), Ghz.PlainObj(3).Item("text", 16384, W.Str("some text")));
        }

        [Fact]
        public void C2_inspection_result_of_exactly_result_bytes_is_read_and_one_byte_more_is_refused()
        {
            byte[] file = Ghz.File(SomeDocument());
            // The revision of the limits is part of the output; these three limits have the same revision.
            int length = Ghz.Inspect(file, TestLimits.With("result_bytes", 1000000)).CanonicalJson!.Length;
            InspectionOutcome at = Ghz.Inspect(file, TestLimits.With("result_bytes", length));
            Ghz.AssertRead(at);
            Assert.Equal(length, at.CanonicalJson!.Length);
            InspectionOutcome over = Ghz.Inspect(file, TestLimits.With("result_bytes", length - 1));
            Ghz.AssertRefused(over, "work_limit_exceeded");
            Assert.Equal("the file exceeds the limit result_bytes of " + (length - 1), over.Refusal!.Cause);
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("result_bytes", 0)), "work_limit_exceeded");
        }

        [Fact]
        public void C2_tree_of_exactly_result_bytes_is_read_and_one_byte_more_is_refused()
        {
            byte[] file = Ghz.File(SomeDocument());
            int length = Ghz.Tree(file).CanonicalJson!.Length;
            InspectionOutcome at = Ghz.Tree(file, TestLimits.With("result_bytes", length));
            Ghz.AssertRead(at);
            Assert.Equal(length, at.CanonicalJson!.Length);
            InspectionOutcome over = Ghz.Tree(file, TestLimits.With("result_bytes", length - 1));
            Ghz.AssertRefused(over, "work_limit_exceeded");
            Assert.Equal("the file exceeds the limit result_bytes of " + (length - 1), over.Refusal!.Cause);
            Ghz.AssertRefused(Ghz.Tree(file, TestLimits.With("result_bytes", 0)), "work_limit_exceeded");
        }

        [Fact]
        public void C2_result_bytes_is_the_last_check_of_inspect()
        {
            byte[] file = Ghz.File(SomeDocument());
            // total_work, the three expanded limits, then result_bytes.
            string[] order = { "total_work", "expanded_documents", "expanded_objects", "expanded_bytes" };
            foreach (string name in order)
            {
                InspectionOutcome outcome = Ghz.Inspect(file, TestLimits.With((name, 0), ("result_bytes", 0)));
                Ghz.AssertRefused(outcome, "work_limit_exceeded");
                Assert.Equal("the file exceeds the limit " + name + " of 0", outcome.Refusal!.Cause);
            }
            // A manifest fault (phase 9) and an object fault (phase 8) come before it.
            var entries = Ghz.Entries(SomeDocument());
            entries.Add(new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes("bad"), 8));
            Ghz.AssertRefused(Ghz.Inspect(ZipBuilder.Build(entries), TestLimits.With("result_bytes", 0)), "manifest_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Ghz.Document(new N("obj"))), TestLimits.With("result_bytes", 0)), "object_malformed");
        }

        [Fact]
        public void C2_result_bytes_is_the_one_check_of_tree_after_the_node_trees()
        {
            byte[] file = Ghz.File(SomeDocument());
            // The tree form does not judge total_work or the expanded limits, objects or manifests.
            Limits loose = TestLimits.With(("total_work", 0), ("expanded_documents", 0), ("expanded_objects", 0), ("expanded_bytes", 0));
            Ghz.AssertRead(Ghz.Tree(file, loose));
            InspectionOutcome outcome = Ghz.Tree(file, TestLimits.With(("total_work", 0), ("result_bytes", 10)));
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            Assert.Equal("the file exceeds the limit result_bytes of 10", outcome.Refusal!.Cause);
            // A fault of the node trees comes first.
            Ghz.AssertRefused(Ghz.Tree(Ghz.FileWithDocumentBytes(new byte[] { 1 }), TestLimits.With("result_bytes", 0)), "tree_malformed");
            // A malformed object is not judged by tree, so the output limit is what refuses.
            Ghz.AssertRefused(Ghz.Tree(Ghz.File(Ghz.Document(new N("obj"))), TestLimits.With("result_bytes", 0)), "work_limit_exceeded");
        }

        private static byte[] ManyItems(int count)
        {
            N doc = Ghz.Document();
            for (int i = 0; i < count; i++) doc.Item("", 4, W.Int(i), i);
            return Ghz.File(doc);
        }

        [Fact]
        public void C2_an_over_long_output_is_not_built_in_memory()
        {
            // 200,000 items: a tree form of about 13 MB from a document of 2.6 MB.
            byte[] file = ManyItems(200000);
            InspectionOutcome whole = Ghz.Tree(file);
            Assert.Null(whole.Refusal);
            Assert.True(whole.CanonicalJson!.Length > 12000000);
            whole = null!;

            long before = GC.GetAllocatedBytesForCurrentThread();
            InspectionOutcome outcome = Ghz.Tree(file, TestLimits.With("result_bytes", 100000));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Ghz.AssertRefused(outcome, "work_limit_exceeded");
            // The archive, the expanded entry, the node table and at most result_bytes of output: far less than the output.
            Assert.True(allocated < 9000000, "allocated " + allocated + " bytes");
        }

        [Fact]
        public void C2_the_command_line_prints_nothing_of_an_over_long_output()
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "v2-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                byte[] file = ManyItems(5000);
                string filePath = Path.Combine(dir, "a.ghz");
                File.WriteAllBytes(filePath, file);
                Dictionary<string, long> values = TestLimits.DefaultValues();
                values["result_bytes"] = 200000;
                string limitsPath = Path.Combine(dir, "limits.json");
                File.WriteAllText(limitsPath, TestLimits.Json(values, "2+test"));
                string tablePath = Path.Combine(dir, "table.json");
                File.WriteAllText(tablePath, Ghz.TableJson);

                // The tree is about 330,000 bytes: refused, and stdout holds the refusal alone.
                var stdout = new MemoryStream();
                var stderr = new StringWriter();
                int exit = CliProgram.Run(new[] { "tree", filePath, "--limits", limitsPath }, stdout, stderr);
                Assert.Equal(3, exit);
                Assert.Equal(string.Empty, stderr.ToString());
                Assert.Equal("{\"refused\":{\"cause\":\"the file exceeds the limit result_bytes of 200000\",\"code\":\"work_limit_exceeded\"}}", Encoding.UTF8.GetString(stdout.ToArray()));

                // The inspection result is short: read, and the same bytes as the entry point gives.
                stdout = new MemoryStream();
                exit = CliProgram.Run(new[] { "inspect", filePath, "--table", tablePath, "--limits", limitsPath }, stdout, stderr);
                Assert.Equal(0, exit);
                Limits limits = Limits.Parse(File.ReadAllBytes(limitsPath));
                Assert.Equal(Hex.Of(Ghz.Inspect(file, limits).CanonicalJson!), Hex.Of(stdout.ToArray()));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        // ---- A1: every breach of D-3 reports object index -1

        [Fact]
        public void A1_a_blob_that_is_not_the_one_its_position_calls_for_reports_index_minus_one()
        {
            const string cause = "object -1 of document  is not laid out as an object";
            N gap = Ghz.Document(Ghz.PlainObj(1), Ghz.PlainObj(2));
            gap.Children[0].Children[1].Index = 2;
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(gap));
            Ghz.AssertRefused(outcome, "object_malformed");
            Assert.Equal(cause, outcome.Refusal!.Cause);

            N named = Ghz.Document(Ghz.PlainObj(1), Ghz.PlainObj(2));
            named.Children[0].Children[1].Name = "blub";
            Assert.Equal(cause, Ghz.Inspect(Ghz.File(named)).Refusal!.Cause);

            // In an inner document too: the document is named, the index is -1.
            N inner = Ghz.InnerDocument(Ghz.PlainObj(5), Ghz.PlainObj(6));
            inner.Children[0].Children[1].Index = 7;
            InspectionOutcome nested = Ghz.Inspect(Ghz.File(Ghz.Document(Ghz.PlainObj(1), Ghz.ClusterObj(2, HashA, inner))));
            Ghz.AssertRefused(nested, "object_malformed");
            Assert.Equal("object -1 of document /1 is not laid out as an object", nested.Refusal!.Cause);
        }

        // ---- A6: the order of the cluster checks at one object

        [Fact]
        public void A6_at_a_carrier_nesting_comes_before_the_reference_count_and_both_before_its_document()
        {
            // The carried document is not a document (D-2); the carrier is nested too deep; the carrier is one reference too many.
            N carrier = Ghz.ClusterObj(1, HashA, new N("InnerDocument"));
            byte[] file = Ghz.File(Ghz.Document(carrier));
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With(("cluster_nesting", 0), ("shared_references", 0))), "cluster_nesting_too_deep");
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("shared_references", 0)), "too_many_shared_references");
            InspectionOutcome document = Ghz.Inspect(file);
            Ghz.AssertRefused(document, "object_malformed");
            Assert.Equal("object -1 of document /0 is not laid out as an object", document.Refusal!.Cause);
        }

        [Fact]
        public void A6_at_a_bound_object_the_binding_is_resolved_before_the_references_are_counted()
        {
            byte[] unresolved = Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA)));
            Ghz.AssertRefused(Ghz.Inspect(unresolved, TestLimits.With("shared_references", 0)), "shared_reference_unresolved");
            byte[] later = Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA), Ghz.ClusterObj(2, HashA, Ghz.InnerDocument())));
            Ghz.AssertRefused(Ghz.Inspect(later, TestLimits.With("shared_references", 0)), "shared_reference_form_unsupported");
            byte[] bound = Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA, Ghz.InnerDocument()), Ghz.ClusterObj(2, HashA)));
            Ghz.AssertRefused(Ghz.Inspect(bound, TestLimits.With("shared_references", 1)), "too_many_shared_references");
            Ghz.AssertRead(Ghz.Inspect(bound, TestLimits.With("shared_references", 2)));
        }

        [Fact]
        public void A6_a_later_carrier_is_judged_by_its_hash_and_its_child_only()
        {
            // The later object carries under the hash but is otherwise broken (it has no id): it is still the later carrier.
            N broken = new N("obj").Item("InnerDocumentHash", 128, W.Guid(HashA)).Child(Ghz.InnerDocument());
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA), broken))), "shared_reference_form_unsupported");
            // An indexed InnerDocumentHash is another item: no carrier, so the reference is unresolved.
            N indexed = new N("obj").Item("InnerDocumentHash", 128, W.Guid(HashA), 0).Child(Ghz.InnerDocument());
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Ghz.Document(Ghz.ClusterObj(1, HashA), indexed))), "shared_reference_unresolved");
        }
    }
}
