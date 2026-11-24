using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>
    /// What bundle v5 (format description revision 4, CHANGES.md A1 to A5, A7, B2, B3) changed: a bound cluster looks
    /// for its carrier in its own list and in every enclosing list; a document counts at the depth it is used;
    /// {field} in a cause is at most 512 bytes of the file's text.
    /// </summary>
    public class V5Tests
    {
        private const string HashA = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string HashB = "1b1b1b1b-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string HashC = "2c2c2c2c-0b0b-0c0c-0d0d-0e0e0e0e0e0e";
        private const string HashD = "3d3d3d3d-0b0b-0c0c-0d0d-0e0e0e0e0e0e";

        private static int _serial = 100;

        private static N Carrier(string hash, params N[] inner) => Ghz.ClusterObj(++_serial, hash, Ghz.InnerDocument(inner));

        private static N Bound(string hash) => Ghz.ClusterObj(++_serial, hash);

        private static N Plain() => Ghz.PlainObj(++_serial);

        private static InspectionOutcome Inspect(Limits? limits, params N[] objs) => Ghz.Inspect(Ghz.File(Ghz.Document(objs)), limits);

        private static InspectionOutcome Inspect(params N[] objs) => Inspect(null, objs);

        private static string Unresolved(int index, string doc) =>
            "object " + index + " of document " + doc + " refers to an inner document that no earlier object of its list or of an enclosing list stores";

        private static string Ambiguous(int index, string doc) =>
            "object " + index + " of document " + doc + " stores an inner document under a hash that an earlier object of its list or of an enclosing list already stores one under";

        private static string FormUnsupported(int index, string doc) =>
            "object " + index + " of document " + doc + " refers to an inner document in an arrangement no known file shows";

        private static void AssertCause(InspectionOutcome outcome, string code, string cause)
        {
            Ghz.AssertRefused(outcome, code);
            Assert.Equal(cause, outcome.Refusal!.Cause);
        }

        /// <summary>The member "inner" of the object at (doc, index) in a result, as its JSON text.</summary>
        private static string InnerOf(string json, string doc, int index)
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            foreach (JsonElement o in parsed.RootElement.GetProperty("objects").EnumerateArray())
                if (o.GetProperty("doc").GetString() == doc && o.GetProperty("index").GetInt32() == index) return o.GetProperty("inner").GetRawText();
            throw new InvalidOperationException("no such object");
        }

        private static long ReferencesOf(string json, string doc)
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            foreach (JsonElement d in parsed.RootElement.GetProperty("documents").EnumerateArray())
                if (d.GetProperty("doc").GetString() == doc) return d.GetProperty("references").GetInt64();
            throw new InvalidOperationException("no such document");
        }

        private static string Work(string json, string which)
        {
            using JsonDocument parsed = JsonDocument.Parse(json);
            return parsed.RootElement.GetProperty("work").GetProperty(which).GetRawText();
        }

        // ---- A1: the carriers in scope

        [Fact]
        public void A1_a_bound_object_is_bound_to_an_earlier_carrier_of_an_enclosing_list()
        {
            // The top list carries A at object 0; the cluster at object 1 holds a cluster bound to A.
            string json = Ghz.AssertRead(Inspect(Carrier(HashA, Plain()), Carrier(HashB, Bound(HashA))));
            Assert.Equal("{\"doc\":\"/0\",\"stored\":false}", InnerOf(json, "/1", 0));
            Assert.Equal("{\"doc\":\"/0\",\"stored\":true}", InnerOf(json, "", 0));
            Assert.Equal(2, ReferencesOf(json, "/0"));
            Assert.Equal(1, ReferencesOf(json, "/1"));
            Assert.Contains("\"documents\":[{\"doc\":\"\",\"objects\":2,\"references\":1},{\"doc\":\"/0\",\"objects\":1,\"references\":2},{\"doc\":\"/1\",\"objects\":1,\"references\":1}]", json);
        }

        [Fact]
        public void A1_the_scope_is_every_enclosing_list_and_the_nearest_is_not_special()
        {
            // Two lists up.
            string two = Ghz.AssertRead(Inspect(Carrier(HashA), Carrier(HashB, Plain(), Carrier(HashC, Bound(HashA)))));
            Assert.Equal("{\"doc\":\"/0\",\"stored\":false}", InnerOf(two, "/1/1", 0));
            // One in the same list, one in the enclosing list, one two lists up: three places, one document.
            string three = Ghz.AssertRead(Inspect(Carrier(HashA), Bound(HashA), Carrier(HashB, Bound(HashA), Carrier(HashC, Bound(HashA)))));
            Assert.Equal(4, ReferencesOf(three, "/0"));
            Assert.Equal("{\"doc\":\"/0\",\"stored\":false}", InnerOf(three, "/2/1", 0));
            // A carrier of the middle list is found from the deepest list too.
            string middle = Ghz.AssertRead(Inspect(Carrier(HashB, Carrier(HashA), Carrier(HashC, Bound(HashA)))));
            Assert.Equal("{\"doc\":\"/0/0\",\"stored\":false}", InnerOf(middle, "/0/1", 0));
        }

        [Fact]
        public void A1_what_is_not_in_scope_is_not_found()
        {
            // The object that carries the document X sits in.
            AssertCause(Inspect(Carrier(HashA, Bound(HashA))), "shared_reference_unresolved", Unresolved(0, "/0"));
            // A later object of an enclosing list: never looked at, so not "an arrangement no known file shows" either.
            AssertCause(Inspect(Carrier(HashB, Bound(HashA)), Carrier(HashA)), "shared_reference_unresolved", Unresolved(0, "/0"));
            // Another cluster's document.
            AssertCause(Inspect(Carrier(HashB, Carrier(HashA)), Carrier(HashC, Bound(HashA))), "shared_reference_unresolved", Unresolved(0, "/1"));
            // A deeper list, though it comes earlier in the file.
            AssertCause(Inspect(Carrier(HashB, Carrier(HashA)), Bound(HashA)), "shared_reference_unresolved", Unresolved(1, ""));
            // Two lists up, but after the way down.
            AssertCause(Inspect(Carrier(HashB, Carrier(HashC, Bound(HashA)), Carrier(HashA))), "shared_reference_unresolved", Unresolved(0, "/0/0"));
        }

        [Fact]
        public void A2_a_later_carrier_counts_in_the_objects_own_list_only()
        {
            // Later in its own, deeper list.
            AssertCause(Inspect(Carrier(HashB, Bound(HashA), Carrier(HashA))), "shared_reference_form_unsupported", FormUnsupported(0, "/0"));
            // A carrier in scope comes first: the object is bound, and the later carrier of its own list is the one at fault (A3).
            AssertCause(Inspect(Carrier(HashA), Carrier(HashB, Bound(HashA), Carrier(HashA))), "shared_reference_ambiguous", Ambiguous(1, "/1"));
            // The top list, as before.
            AssertCause(Inspect(Bound(HashA), Carrier(HashA)), "shared_reference_form_unsupported", FormUnsupported(0, ""));
            AssertCause(Inspect(Plain(), Bound(HashA)), "shared_reference_unresolved", Unresolved(1, ""));
        }

        // ---- A3: C-4 is about a carrier in scope

        [Fact]
        public void A3_an_object_does_not_carry_under_a_hash_a_carrier_in_scope_already_carries()
        {
            AssertCause(Inspect(Carrier(HashA), Carrier(HashA)), "shared_reference_ambiguous", Ambiguous(1, ""));
            AssertCause(Inspect(Carrier(HashA), Carrier(HashB, Carrier(HashA))), "shared_reference_ambiguous", Ambiguous(0, "/1"));
            AssertCause(Inspect(Carrier(HashA), Carrier(HashB, Plain(), Carrier(HashC, Plain(), Plain(), Carrier(HashA)))), "shared_reference_ambiguous", Ambiguous(2, "/1/1"));
        }

        [Fact]
        public void A3_the_same_hash_carried_where_neither_carrier_is_in_scope_at_the_other_is_two_documents()
        {
            // Two different clusters' documents.
            string siblings = Ghz.AssertRead(Inspect(Carrier(HashB, Carrier(HashA)), Carrier(HashC, Carrier(HashA), Bound(HashA))));
            Assert.Equal("{\"doc\":\"/0/0\",\"stored\":true}", InnerOf(siblings, "/0", 0));
            Assert.Equal("{\"doc\":\"/1/0\",\"stored\":true}", InnerOf(siblings, "/1", 0));
            Assert.Equal("{\"doc\":\"/1/0\",\"stored\":false}", InnerOf(siblings, "/1", 1));
            Assert.Equal(1, ReferencesOf(siblings, "/0/0"));
            Assert.Equal(2, ReferencesOf(siblings, "/1/0"));
            // A deeper list, then the list around it.
            string outerLater = Ghz.AssertRead(Inspect(Carrier(HashB, Carrier(HashA)), Carrier(HashA), Bound(HashA)));
            Assert.Equal("{\"doc\":\"/1\",\"stored\":false}", InnerOf(outerLater, "", 2));
            Assert.Equal(1, ReferencesOf(outerLater, "/0/0"));
            // The hash of the object that carries the list itself.
            string own = Ghz.AssertRead(Inspect(Carrier(HashA, Carrier(HashA, Plain()), Bound(HashA))));
            Assert.Equal("{\"doc\":\"/0/0\",\"stored\":false}", InnerOf(own, "/0", 1));
        }

        // ---- A4: a document counts at the depth it is used

        [Fact]
        public void A4_a_document_bound_to_from_a_deeper_list_counts_at_that_depth()
        {
            // A's document holds a cluster: its height is 2. It is stored at nesting 1 and used at nesting 2.
            N[] file() => new[] { Carrier(HashA, Carrier(HashC)), Carrier(HashB, Bound(HashA)) };
            Ghz.AssertRead(Inspect(TestLimits.With("cluster_nesting", 3), file()));
            AssertCause(Inspect(TestLimits.With("cluster_nesting", 2), file()), "cluster_nesting_too_deep", "clusters are nested deeper than 2");
            // In the carrier's own list the same document is used where it is stored: that never fails.
            Ghz.AssertRead(Inspect(TestLimits.With("cluster_nesting", 2), Carrier(HashA, Carrier(HashC)), Bound(HashA)));
        }

        [Fact]
        public void A4_height_counts_the_documents_a_documents_objects_are_bound_to()
        {
            // D's document (height 2) is bound to from inside A's: A's document has height 3 though it carries nothing.
            N[] file() => new[] { Carrier(HashD, Carrier(HashC)), Carrier(HashA, Bound(HashD)), Carrier(HashB, Bound(HashA)) };
            Ghz.AssertRead(Inspect(TestLimits.With("cluster_nesting", 4), file()));
            InspectionOutcome three = Inspect(TestLimits.With("cluster_nesting", 3), file());
            AssertCause(three, "cluster_nesting_too_deep", "clusters are nested deeper than 3");
            // With 2 the first use too deep is the one inside A's document (1 + 2).
            AssertCause(Inspect(TestLimits.With("cluster_nesting", 2), file()), "cluster_nesting_too_deep", "clusters are nested deeper than 2");
            // A height of 1 used one list down is as deep as a carrier there.
            Ghz.AssertRead(Inspect(TestLimits.With("cluster_nesting", 2), Carrier(HashA), Carrier(HashB, Bound(HashA))));
            AssertCause(Inspect(TestLimits.With("cluster_nesting", 1), Carrier(HashA), Carrier(HashB, Bound(HashA))), "cluster_nesting_too_deep", "clusters are nested deeper than 1");
        }

        // ---- A5: the order at a bound object, and C-6 across lists

        [Fact]
        public void A5_at_a_bound_object_the_carrier_is_found_then_the_depth_then_the_references()
        {
            N[] file() => new[] { Carrier(HashA, Carrier(HashC)), Carrier(HashB, Bound(HashA)) };
            // Too deep and one reference too many: the depth comes first.
            AssertCause(Inspect(TestLimits.With(("cluster_nesting", 2), ("shared_references", 1)), file()), "cluster_nesting_too_deep", "clusters are nested deeper than 2");
            AssertCause(Inspect(TestLimits.With(("cluster_nesting", 3), ("shared_references", 1)), file()), "too_many_shared_references", "an inner document is referred to more than 1 times");
            // No carrier in scope: that comes before both.
            Ghz.AssertRefused(Inspect(TestLimits.With(("cluster_nesting", 1), ("shared_references", 1)), Carrier(HashB, Bound(HashA))), "shared_reference_unresolved");
        }

        [Fact]
        public void A5_references_to_one_document_are_counted_in_whatever_lists_they_are()
        {
            N[] file() => new[] { Carrier(HashA), Carrier(HashB, Bound(HashA)), Bound(HashA) };
            string json = Ghz.AssertRead(Inspect(TestLimits.With("shared_references", 3), file()));
            Assert.Equal(3, ReferencesOf(json, "/0"));
            InspectionOutcome outcome = Inspect(TestLimits.With("shared_references", 2), file());
            AssertCause(outcome, "too_many_shared_references", "an inner document is referred to more than 2 times");
        }

        // ---- work.expanded: every object bound to a stored document counts that document again, wherever it is carried

        [Fact]
        public void Expanded_counts_a_document_at_each_object_bound_to_it_also_from_a_deeper_list()
        {
            // root: A (one object inside), B (one cluster inside, bound to A), and a second object bound to B.
            // live(A) = 1 document, 1 object. live(B) = 1 + live(A) = 2 documents, 1 + 1 = 2 objects.
            // live(root) = 1 + live(A) + live(B) + live(B) = 6 documents; 3 + 1 + 2 + 2 = 8 objects.
            string json = Ghz.AssertRead(Inspect(Carrier(HashA, Plain()), Carrier(HashB, Bound(HashA)), Bound(HashB)));
            using JsonDocument expanded = JsonDocument.Parse(Work(json, "expanded"));
            using JsonDocument stored = JsonDocument.Parse(Work(json, "stored"));
            Assert.Equal(3, stored.RootElement.GetProperty("documents").GetInt64());
            Assert.Equal(5, stored.RootElement.GetProperty("objects").GetInt64());
            Assert.Equal(6, expanded.RootElement.GetProperty("documents").GetInt64());
            Assert.Equal(8, expanded.RootElement.GetProperty("objects").GetInt64());

            // The limits are those counts.
            N[] file() => new[] { Carrier(HashA, Plain()), Carrier(HashB, Bound(HashA)), Bound(HashB) };
            Ghz.AssertRead(Inspect(TestLimits.With(("expanded_documents", 6), ("expanded_objects", 8)), file()));
            InspectionOutcome documents = Inspect(TestLimits.With("expanded_documents", 5), file());
            Ghz.AssertRefused(documents, "work_limit_exceeded");
            Assert.Contains("expanded_documents", documents.Refusal!.Cause);
            InspectionOutcome objects = Inspect(TestLimits.With("expanded_objects", 7), file());
            Ghz.AssertRefused(objects, "work_limit_exceeded");
            Assert.Contains("expanded_objects", objects.Refusal!.Cause);
        }

        [Fact]
        public void Expanded_nodes_items_elements_and_bytes_follow_the_same_sum()
        {
            // Bound from the same list and bound from a deeper list give the same expanded counts when the document
            // around the bound object is used once: the bound object's own nodes move, the sums do not.
            string same = Ghz.AssertRead(Inspect(Carrier(HashA, Plain()), Bound(HashA), Carrier(HashB)));
            string deeper = Ghz.AssertRead(Inspect(Carrier(HashA, Plain()), Carrier(HashB, Bound(HashA))));
            using JsonDocument a = JsonDocument.Parse(Work(same, "expanded"));
            using JsonDocument b = JsonDocument.Parse(Work(deeper, "expanded"));
            foreach (string count in new[] { "bytes", "documents", "elements", "items", "nodes", "objects" })
                Assert.Equal(a.RootElement.GetProperty(count).GetInt64(), b.RootElement.GetProperty(count).GetInt64());
        }

        [Fact]
        public void Too_many_stored_documents_do_not_change_what_a_bound_object_in_a_deeper_list_is_refused_for()
        {
            // With expanded_documents 0 the reader keeps no record of documents; phase 8 must go on as before.
            Limits few = TestLimits.With(("expanded_documents", 0), ("cluster_nesting", 2));
            AssertCause(Inspect(few, Carrier(HashA, Carrier(HashC)), Carrier(HashB, Bound(HashA))), "cluster_nesting_too_deep", "clusters are nested deeper than 2");
            Limits references = TestLimits.With(("expanded_documents", 0), ("shared_references", 2));
            AssertCause(Inspect(references, Carrier(HashA), Carrier(HashB, Bound(HashA)), Bound(HashA)), "too_many_shared_references", "an inner document is referred to more than 2 times");
            AssertCause(Inspect(TestLimits.With("expanded_documents", 0), Carrier(HashA), Carrier(HashB, Carrier(HashA))), "shared_reference_ambiguous", Ambiguous(0, "/1"));
            AssertCause(Inspect(TestLimits.With("expanded_documents", 0), Carrier(HashB, Carrier(HashA)), Bound(HashA)), "shared_reference_unresolved", Unresolved(1, ""));
            InspectionOutcome read = Inspect(TestLimits.With("expanded_documents", 0), Carrier(HashA), Carrier(HashB, Bound(HashA)));
            Ghz.AssertRefused(read, "work_limit_exceeded");
            Assert.Contains("expanded_documents", read.Refusal!.Cause);
        }

        // ---- A7: {field} is at most 512 bytes of the file's own text

        private static N Bag(params string[] keys)
        {
            var bag = new N("CustomValues").Item("Count", 4, W.Int(keys.Length));
            for (int i = 0; i < keys.Length; i++) bag.Item("Key", 16384, W.Str(keys[i]), i);
            for (int i = 0; i < keys.Length; i++) bag.Item("Typ", 4, W.Int(10), i);
            for (int i = 0; i < keys.Length; i++) bag.Item("Val", 16384, W.Str("v"), i);
            return bag;
        }

        /// <summary>A valid object of the examined type of the test table, its items in the order of the format.</summary>
        private static N Examined(N bag, Action<N>? more = null)
        {
            var obj = new N("obj")
                .Item("Access", 4, W.Int(1))
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid(new Guid(7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)));
            more?.Invoke(obj);
            obj.Child(bag);
            return obj;
        }

        private static N DocumentOf(N obj) =>
            new N("Document").Child(new N("Objects").Item("No", 4, W.Int(1)).Child(new N("blob", 0).Item("kind", 16384, W.Str("k")).Child(obj)));

        private const string Unexpected = "object 0 of document  stores a field its type is not known to store: ";

        private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));

        [Fact]
        public void A7_a_long_key_is_cut_to_512_bytes_and_followed_by_its_whole_length()
        {
            // The description's own example: a key of 600 letters k at obj/CustomValues.
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(new string('k', 600))))));
            AssertCause(outcome, "examined_field_unexpected", Unexpected + "obj/CustomValues | key:" + new string('k', 489) + "…(623 bytes)");
        }

        [Fact]
        public void A7_the_cut_never_falls_inside_a_character()
        {
            // 300 times é: 600 bytes. "obj/CustomValues | key:" is 23 bytes; 244 é end at byte 511, the 245th would end at 513.
            InspectionOutcome two = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(Repeat("é", 300))))));
            AssertCause(two, "examined_field_unexpected", Unexpected + "obj/CustomValues | key:" + Repeat("é", 244) + "…(623 bytes)");
            // A character of four bytes (U+1D11E), 150 times, as an item's name: "obj | " is 6 bytes; 126 of them end at byte 510.
            string clef = char.ConvertFromUtf32(0x1D11E);
            InspectionOutcome four = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(), o => o.Item(Repeat(clef, 150), 4, W.Int(0))))));
            AssertCause(four, "examined_field_unexpected", Unexpected + "obj | " + Repeat(clef, 126) + "…(606 bytes)");
            // What a cause holds is still UTF-8 of whole characters.
            byte[] refusal = four.Refusal!.ToCanonicalJson();
            Assert.Equal(Hex.Of(refusal), Hex.Of(Encoding.UTF8.GetBytes(new UTF8Encoding(false, true).GetString(refusal))));
        }

        [Theory]
        [InlineData(100)]
        [InlineData(505)]
        [InlineData(506)]
        public void A7_a_field_of_512_bytes_or_fewer_is_written_whole(int nameLength)
        {
            // "obj | " and the name: 6 + 506 = 512 bytes.
            string name = new string('n', nameLength);
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(), o => o.Item(name, 4, W.Int(0))))));
            AssertCause(outcome, "examined_field_unexpected", Unexpected + "obj | " + name);
        }

        [Fact]
        public void A7_the_whole_field_text_is_measured_with_what_the_reader_adds_to_the_name()
        {
            // One byte over: an item's name of 507.
            InspectionOutcome item = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(), o => o.Item(new string('n', 507), 4, W.Int(0))))));
            AssertCause(item, "examined_field_unexpected", Unexpected + "obj | " + new string('n', 506) + "…(513 bytes)");
            // An indexed item is written Name[*]: with a name of 504 the text is 513 bytes, and the cut falls inside "[*]".
            InspectionOutcome indexed = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(), o => o.Item(new string('n', 504), 4, W.Int(0), 3)))));
            AssertCause(indexed, "examined_field_unexpected", Unexpected + "obj | " + new string('n', 504) + "[*" + "…(513 bytes)");
            // An unlisted child is its path followed by " (child)".
            N withChild = Examined(Bag());
            withChild.Child(new N(new string('x', 600)));
            InspectionOutcome child = Ghz.Inspect(Ghz.File(DocumentOf(withChild)));
            AssertCause(child, "examined_field_unexpected", Unexpected + "obj/" + new string('x', 508) + "…(612 bytes)");
        }

        [Fact]
        public void A7_a_refusal_is_short_whatever_the_file_holds()
        {
            // A key as long as string_bytes allows.
            InspectionOutcome outcome = Ghz.Inspect(Ghz.File(DocumentOf(Examined(Bag(new string('k', 4 * 1024 * 1024))))));
            Ghz.AssertRefused(outcome, "examined_field_unexpected");
            Assert.EndsWith(new string('k', 489) + "…(4194327 bytes)", outcome.Refusal!.Cause);
            Assert.True(outcome.Refusal.ToCanonicalJson().Length < 700, "the refusal is " + outcome.Refusal.ToCanonicalJson().Length + " bytes long");
        }

        // ---- B3: a child path below a traversed child

        private static string TableWithChildren(string children, string traversed) =>
            "{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"cluster\",\"fields\":[]," +
            "\"children\":[" + children + "],\"traversed_children\":[" + traversed + "]}]}";

        private static string Child(string path, string multiplicity = "optional") =>
            "{\"path\":\"" + path + "\",\"multiplicity\":\"" + multiplicity + "\",\"fields\":[]}";

        [Fact]
        public void B3_a_child_path_below_a_traversed_child_is_not_valid()
        {
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(Child("obj/Other"), "\"obj/InnerDocument\"")));
            // Beside it, with a name that only begins the same way: valid.
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(Child("obj/InnerDocuments"), "\"obj/InnerDocument\"")));
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(Child("obj/A") + "," + Child("obj/A/C"), "\"obj/A/B\"")));

            foreach (string children in new[]
            {
                Child("obj/InnerDocument/Objects"),
                Child("obj/Other") + "," + Child("obj/InnerDocument/Objects/blob[*]", "indexed"),
            })
            {
                Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(children, "\"obj/InnerDocument\""))));
            }
            // Below a traversed child that is itself below a listed child.
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(
                TableWithChildren(Child("obj/A") + "," + Child("obj/A/B/C"), "\"obj/A/B\""))));
        }

        [Fact]
        public void B3_a_traversed_path_below_a_traversed_path_is_not_valid_either()
        {
            // Not named by cli.md; the reading that refuses more.
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(string.Empty, "\"obj/A\",\"obj/B\"")));
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(string.Empty, "\"obj/A\",\"obj/A/B\""))));
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWithChildren(string.Empty, "\"obj/A/B\",\"obj/A\""))));
        }

        // ---- the cases bundle v5 added, by name

        [BundleTheory]
        [InlineData("reference-enclosing-later", "shared_reference_unresolved")]
        [InlineData("reference-other-branch", "shared_reference_unresolved")]
        [InlineData("reference-deeper-earlier", "shared_reference_unresolved")]
        [InlineData("reference-later-hash-indexed", "shared_reference_unresolved")]
        [InlineData("reference-unresolved", "shared_reference_unresolved")]
        [InlineData("carrier-in-scope-again", "shared_reference_ambiguous")]
        [InlineData("examined-unlisted-key-long", "examined_field_unexpected")]
        [InlineData("examined-unlisted-key-long-nonascii", "examined_field_unexpected")]
        [InlineData("examined-unlisted-item-long", "examined_field_unexpected")]
        public void Cases_of_bundle_v5_that_must_be_refused(string id, string code)
        {
            byte[] file = Bundle.Read("negatives/" + id + "/file.ghz");
            Limits limits = Bundle.LimitsFor("contract/limits.json");
            InspectionOutcome outcome = GhzReader.Inspect(new System.IO.MemoryStream(file), Bundle.Table, limits);
            Ghz.AssertRefused(outcome, code);
            // A cause holds at most 512 bytes of the file's text: the template, two numbers, and that.
            Assert.True(Encoding.UTF8.GetByteCount(outcome.Refusal!.Cause) < 512 + 200, "the cause is " + Encoding.UTF8.GetByteCount(outcome.Refusal.Cause) + " bytes long");
            if (code == "examined_field_unexpected") Assert.Matches("…\\([0-9]+ bytes\\)$", outcome.Refusal.Cause);
            // Each is a refusal of phase 8: as a tree the file is printed.
            Ghz.AssertRead(GhzReader.Tree(new System.IO.MemoryStream(file), limits));
        }

        [BundleFact]
        public void The_case_that_was_refused_across_lists_is_read()
        {
            byte[] file = Bundle.Read("boundary/reference-enclosing-earlier/file.ghz");
            string json = Ghz.AssertRead(GhzReader.Inspect(new System.IO.MemoryStream(file), Bundle.Table, Bundle.LimitsFor("contract/limits.json")));
            Assert.Equal(Hex.Of(Bundle.Read("boundary/reference-enclosing-earlier/expected.json")), Hex.Of(Encoding.UTF8.GetBytes(json)));
            // Some object is bound to a document whose path is not below its own document's.
            using JsonDocument parsed = JsonDocument.Parse(json);
            bool enclosing = false;
            foreach (JsonElement o in parsed.RootElement.GetProperty("objects").EnumerateArray())
            {
                JsonElement inner = o.GetProperty("inner");
                if (inner.ValueKind != JsonValueKind.Object || inner.GetProperty("stored").GetBoolean()) continue;
                string own = o.GetProperty("doc").GetString()!;
                string target = inner.GetProperty("doc").GetString()!;
                if (!target.StartsWith(own + "/", StringComparison.Ordinal)) enclosing = true;
            }
            Assert.True(enclosing, "no object of the case is bound to a document of an enclosing list");
        }

        [BundleFact]
        public void An_array_of_64_object_ids_is_listed_by_tree_and_not_digested()
        {
            byte[] file = Bundle.Read("boundary/requirements-64-objects/file.ghz");
            string tree = Ghz.AssertRead(GhzReader.Tree(new System.IO.MemoryStream(file), Bundle.LimitsFor("contract/limits.json")));
            Assert.Contains("\"name\":\"objects\",\"type\":\"Guid128\",\"value\":[\"", tree);
            Assert.DoesNotContain("\"name\":\"objects\",\"type\":\"Guid128\",\"value\":{\"count\":", tree);
        }

        [BundleFact]
        public void The_table_of_bundle_v5_is_revision_3_and_the_templates_are_those_of_the_contract()
        {
            Assert.Equal("3", Bundle.Table.Revision);
            using JsonDocument codes = JsonDocument.Parse(Bundle.Read("contract/refusal-codes.json"));
            Assert.Equal("3", codes.RootElement.GetProperty("revision").GetString());
            var templates = new Dictionary<string, string>();
            foreach (JsonElement code in codes.RootElement.GetProperty("codes").EnumerateArray())
                templates[code.GetProperty("code").GetString()!] = code.GetProperty("cause_template").GetString()!;
            Assert.Equal(templates["shared_reference_unresolved"].Replace("{index}", "4").Replace("{doc}", "/1"), Unresolved(4, "/1"));
            Assert.Equal(templates["shared_reference_ambiguous"].Replace("{index}", "4").Replace("{doc}", "/1"), Ambiguous(4, "/1"));
        }
    }
}
