using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>Phases 8 to 10 on documents the tests build themselves, against the small table of <see cref="Ghz.TableJson"/>.</summary>
    public class ObjectTests
    {
        private const string HashA = "0000000a-0000-0000-0000-000000000000";
        private const string HashB = "0000000b-0000-0000-0000-000000000000";

        private static N Sort(N node)
        {
            Comparison<(byte[] Name, int Index)> order = (a, b) =>
            {
                int c = a.Name.AsSpan().SequenceCompareTo(b.Name);
                return c != 0 ? c : a.Index.CompareTo(b.Index);
            };
            node.Items.Sort((a, b) => order((Encoding.UTF8.GetBytes(a.Name), a.Index), (Encoding.UTF8.GetBytes(b.Name), b.Index)));
            node.Children.Sort((a, b) => order((Encoding.UTF8.GetBytes(a.Name), a.Index), (Encoding.UTF8.GetBytes(b.Name), b.Index)));
            foreach (N child in node.Children) Sort(child);
            return node;
        }

        private static N Bag(params (string Key, int Typ, int Code, byte[] Value)[] keys)
        {
            var bag = new N("CustomValues").Item("Count", 4, W.Int(keys.Length));
            for (int i = 0; i < keys.Length; i++) bag.Item("Key", 16384, W.Str(keys[i].Key), i);
            for (int i = 0; i < keys.Length; i++) bag.Item("Typ", 4, W.Int(keys[i].Typ), i);
            for (int i = 0; i < keys.Length; i++) bag.Item("Val", keys[i].Code, keys[i].Value, i);
            return bag;
        }

        /// <summary>A valid object of the examined type of the test table.</summary>
        private static N Ex(int serial = 1)
        {
            return new N("obj")
                .Item("Access", 4, W.Int(1))
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid(new Guid(serial, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))
                .Child(Bag());
        }

        private static N Doc(string name, params N[] objs)
        {
            var objects = new N("Objects").Item("No", 4, W.Int(objs.Length));
            for (int k = 0; k < objs.Length; k++)
                objects.Child(new N("blob", k).Item("kind", 16384, W.Str("k")).Child(objs[k]));
            return new N(name).Child(objects);
        }

        private static N Doc(params N[] objs) => Doc("Document", objs);

        private static InspectionOutcome Inspect(N document, Limits? limits = null) => Ghz.Inspect(Ghz.File(Sort(document)), limits);

        private static void AssertCause(InspectionOutcome outcome, string code, string cause)
        {
            Ghz.AssertRefused(outcome, code);
            Assert.Equal(cause, outcome.Refusal!.Cause);
        }

        [Fact]
        public void Examined_and_unexamined_objects_are_listed()
        {
            N ex = Ex(1);
            ex.Children[0] = Bag(("StreamData", 1, 1, W.Bool(true)), ("StreamPath", 10, 16384, W.Str("C:\\out\\s.txt")));
            string json = Ghz.AssertRead(Inspect(Doc(Ghz.PlainObj(7), ex, Ghz.PlainObj(8))));
            Assert.Contains("\"declared\":[{\"cluster_boundary\":null,\"doc\":\"\",\"fallback_name\":null,\"index\":1,\"kind\":\"shout\",\"stream_backup\":null,\"stream_data\":true,\"stream_path\":\"C:\\\\out\\\\s.txt\",\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"user_name\":null}]", json);
            Assert.Contains("\"documents\":[{\"doc\":\"\",\"objects\":3,\"references\":1}]", json);
            Assert.Contains("\"objects\":[{\"doc\":\"\",\"examined\":false,\"index\":0,\"inner\":null,\"instance_id\":\"00000007-0000-0000-0000-000000000000\",\"type_id\":\"99999999-2222-3333-4444-555555555555\"},{\"doc\":\"\",\"examined\":true,\"index\":1,\"inner\":null,\"instance_id\":\"00000001-0000-0000-0000-000000000000\",\"type_id\":\"11111111-2222-3333-4444-555555555555\"},", json);
            Assert.Contains("\"unexamined\":[{\"count\":2,\"type_id\":\"99999999-2222-3333-4444-555555555555\"}]", json);
        }

        [Fact]
        public void D1_D2_document_rules_name_object_minus_one()
        {
            const string cause = "object -1 of document  is not laid out as an object";
            AssertCause(Inspect(Doc("Documents")), "object_malformed", cause);
            AssertCause(Inspect(new N("Document")), "object_malformed", cause);
            AssertCause(Inspect(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(0))).Child(new N("Objects", 0).Item("No", 4, W.Int(0)))), "object_malformed", cause);
            AssertCause(Inspect(new N("Document").Child(new N("objects").Item("No", 4, W.Int(0)))), "object_malformed", cause);
        }

        [Fact]
        public void D3_objects_list_rules()
        {
            const string code = "object_malformed";
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects"))), code);
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects").Item("No", 16384, W.Str("0")))), code);
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(-1)))), code);
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(1)))), code);
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects").Item("No", -4, W.Array(1, W.Int(0))))), code);
            Ghz.AssertRefused(Inspect(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(0)).Item("Zz", 4, W.Int(0)))), code);
            N gap = Doc(Ghz.PlainObj(1), Ghz.PlainObj(2));
            gap.Children[0].Children[1].Index = 2;
            Ghz.AssertRefused(Inspect(gap), code);
            N named = Doc(Ghz.PlainObj(1));
            named.Children[0].Children[0].Name = "blub";
            Ghz.AssertRefused(Inspect(named), code);
            N extra = Doc(Ghz.PlainObj(1));
            extra.Children[0].Children[0].Index = -1;
            Ghz.AssertRefused(Inspect(extra), code);
        }

        [Fact]
        public void D4_D5_object_rules_name_the_object()
        {
            N noObj = Doc(Ghz.PlainObj(1), Ghz.PlainObj(2));
            noObj.Children[0].Children[1].Children.Clear();
            AssertCause(Inspect(noObj), "object_malformed", "object 1 of document  is not laid out as an object");

            N renamed = Doc(Ghz.PlainObj(1));
            renamed.Children[0].Children[0].Children[0].Name = "object";
            Ghz.AssertRefused(Inspect(renamed), "object_malformed");

            N two = Doc(Ghz.PlainObj(1));
            two.Children[0].Children[0].Child(new N("other"));
            Ghz.AssertRefused(Inspect(two), "object_malformed");

            N noId = Doc(new N("obj").Item("__ioid", 128, W.Guid(Ghz.PlainType)));
            Ghz.AssertRefused(Inspect(noId), "object_malformed");

            N stringIoid = Doc(new N("obj").Item("__ioid", 16384, W.Str("x")).Item("id", 128, W.Guid(Ghz.PlainType)));
            Ghz.AssertRefused(Inspect(stringIoid), "object_malformed");

            N arrayId = Doc(new N("obj").Item("__ioid", 128, W.Guid(Ghz.PlainType)).Item("id", -128, W.Array(1, W.Guid(Ghz.PlainType))));
            Ghz.AssertRefused(Inspect(arrayId), "object_malformed");

            N twoIds = Doc(Ghz.PlainObj(1).Item("id", 128, W.Guid(Ghz.PlainType), 0));
            Ghz.AssertRefused(Inspect(twoIds), "object_malformed");
        }

        [Fact]
        public void Unexamined_objects_are_not_judged_beyond_D4_and_D5()
        {
            N odd = Ghz.PlainObj(1)
                .Item("Whatever", 65536, W.Path(W.PathForm(new[] { "C:" }, "a", ".b"), null))
                .Child(new N("CustomValues").Item("Count", 4, W.Int(9)))
                .Child(new N("PersistentData"));
            string json = Ghz.AssertRead(Inspect(Doc(odd)));
            Assert.Contains("\"declared\":[]", json);
        }

        [Fact]
        public void K_rules_of_a_bag_in_an_examined_object()
        {
            const string code = "object_malformed";
            Func<N, InspectionOutcome> with = bag =>
            {
                N ex = Ex();
                ex.Children[0] = bag;
                return Inspect(Doc(ex));
            };
            Ghz.AssertRead(with(Bag(("StreamPath", 10, 16384, W.Str("p")))));
            // K-1
            Ghz.AssertRefused(with(new N("CustomValues")), code);
            Ghz.AssertRefused(with(new N("CustomValues").Item("Count", 16384, W.Str("0"))), code);
            Ghz.AssertRefused(with(new N("CustomValues").Item("Count", 4, W.Int(-1))), code);
            Ghz.AssertRefused(with(Bag().Item("Other", 4, W.Int(0))), code);
            Ghz.AssertRefused(with(Bag().Child(new N("Other"))), code);
            // K-2
            N countWrong = Bag(("StreamPath", 10, 16384, W.Str("p")));
            countWrong.Items[0].Value = W.Int(2);
            AssertCause(with(countWrong), code, "object 0 of document  is not laid out as an object");
            N keyNotString = Bag(("StreamPath", 10, 16384, W.Str("p")));
            keyNotString.Items[1].Code = 4;
            keyNotString.Items[1].Value = W.Int(1);
            Ghz.AssertRefused(with(keyNotString), code);
            N typNotInt = Bag(("StreamPath", 10, 16384, W.Str("p")));
            typNotInt.Items[2].Code = 16384;
            typNotInt.Items[2].Value = W.Str("10");
            Ghz.AssertRefused(with(typNotInt), code);
            Ghz.AssertRefused(with(Bag(("StreamPath", 10, 16384, W.Str("p")), ("StreamPath", 10, 16384, W.Str("q")))), code);
            N keyGap = Bag(("StreamPath", 10, 16384, W.Str("p")));
            keyGap.Items[1].Index = 1;
            Ghz.AssertRefused(with(keyGap), code);
            // K-3
            N noVal = Bag(("StreamPath", 10, 16384, W.Str("p")));
            noVal.Items.RemoveAt(3);
            Ghz.AssertRefused(with(noVal), code);
            N twoVals = Bag(("StreamPath", 10, 16384, W.Str("p")));
            twoVals.Child(new N("Val", 0));
            Ghz.AssertRefused(with(twoVals), code);
            N strayVal = Bag(("StreamPath", 10, 16384, W.Str("p")));
            strayVal.Item("Val", 4, W.Int(0), 5);
            Ghz.AssertRefused(with(strayVal), code);
        }

        [Fact]
        public void Field_texts_of_the_examined_refusals()
        {
            AssertCause(Inspect(Doc(Ex().Item("Zzz", 4, W.Int(0)))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj | Zzz");
            AssertCause(Inspect(Doc(Ex().Item("Zzz", 4, W.Int(0), 3))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj | Zzz[*]");
            AssertCause(Inspect(Doc(Ex().Item("Access", 4, W.Int(0), 0))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj | Access[*]");
            AssertCause(Inspect(Doc(Ex().Child(new N("Extra")))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj/Extra (child)");
            AssertCause(Inspect(Doc(Ex().Child(new N("Kids", 2)))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj/Kids[*] (child)");
            AssertCause(Inspect(Doc(Ex().Child(new N("Kids").Child(new N("k"))))), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj/Kids/k (child)");

            N surprise = Ex();
            surprise.Children[0] = Bag(("Surprise", 10, 16384, W.Str("p")));
            AssertCause(Inspect(Doc(surprise)), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj/CustomValues | key:Surprise");

            N nodeKey = Ex();
            N bag = Bag(("StreamPath", 10, 16384, W.Str("p")));
            bag.Items.RemoveAt(3);
            bag.Child(new N("Val", 0));
            nodeKey.Children[0] = bag;
            AssertCause(Inspect(Doc(nodeKey)), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: obj/CustomValues/Val[*] (child)");

            N wrong = Ex();
            wrong.Items[0].Code = 512;
            AssertCause(Inspect(Doc(Ghz.PlainObj(3), wrong)), "examined_field_wrong_type",
                "object 1 of document  stores obj | Access with an unexpected value type");

            N wrongTyp = Ex();
            wrongTyp.Children[0] = Bag(("StreamPath", 11, 16384, W.Str("p")));
            AssertCause(Inspect(Doc(wrongTyp)), "examined_field_wrong_type",
                "object 0 of document  stores obj/CustomValues | key:StreamPath with an unexpected value type");

            N wrongKeyValue = Ex();
            wrongKeyValue.Children[0] = Bag(("StreamPath", 10, 4, W.Int(1)));
            Ghz.AssertRefused(Inspect(Doc(wrongKeyValue)), "examined_field_wrong_type");

            N missingItem = Ex();
            missingItem.Items.RemoveAt(0);
            AssertCause(Inspect(Doc(missingItem)), "examined_field_missing",
                "object 0 of document  lacks a field its type always stores: obj | Access");

            N missingChild = Ex();
            missingChild.Children.Clear();
            AssertCause(Inspect(Doc(missingChild)), "examined_field_missing",
                "object 0 of document  lacks a field its type always stores: obj/CustomValues (child)");

            N missingInIndexed = Ex().Child(new N("Kids").Child(new N("k", 0).Item("v", 4, W.Int(1))).Child(new N("k", 1)));
            AssertCause(Inspect(Doc(missingInIndexed)), "examined_field_missing",
                "object 0 of document  lacks a field its type always stores: obj/Kids/k[*] | v");

            N missingBlobField = Doc(Ex());
            missingBlobField.Children[0].Children[0].Items.Clear();
            AssertCause(Inspect(missingBlobField), "examined_field_missing",
                "object 0 of document  lacks a field its type always stores: blob | kind");

            N blobExtra = Doc(Ex());
            blobExtra.Children[0].Children[0].Item("name", 16384, W.Str("n"));
            AssertCause(Inspect(blobExtra), "examined_field_unexpected",
                "object 0 of document  stores a field its type is not known to store: blob | name");
        }

        [Fact]
        public void Steps_of_one_object_in_their_order()
        {
            byte[] absoluteOnly = W.Path(W.PathForm(new[] { "C:" }, "a", ".b"), null);
            byte[] both = W.Path(W.PathForm(new[] { "C:" }, "a", ".b"), W.PathForm(new[] { "." }, "a", ".b"));
            byte[] neither = W.Path(null, null);

            // Step 1 (bag) before step 2 (path form).
            N s1 = Ex().Item("Slot", 65536, absoluteOnly, 0);
            s1.Children[0].Items[0].Value = W.Int(3);
            Ghz.AssertRefused(Inspect(Doc(s1)), "object_malformed");

            // Step 2 before step 3: a path of an unsupported form, in an unlisted item, and Access of a wrong type.
            N s2 = Ex().Item("Zzz", 65536, neither);
            s2.Items[0].Code = 512;
            AssertCause(Inspect(Doc(s2)), "stored_path_form_unsupported", "object 0 of document  stores a path in a form no known file shows");

            // Step 3 before step 4, although the unlisted item comes first in the file.
            N s3 = Ex().Item("Aaa", 4, W.Int(0));
            s3.Items.First(i => i.Name == "id").Code = 16384;
            s3.Items.First(i => i.Name == "id").Value = W.Str("x");
            // (id as a String breaks D-5, step 1.)
            Ghz.AssertRefused(Inspect(Doc(s3)), "object_malformed");
            N s3b = Ex().Item("Aaa", 4, W.Int(0)).Item("Slot", 16384, W.Str("x"), 0);
            Ghz.AssertRefused(Inspect(Doc(s3b)), "examined_field_wrong_type");

            // Step 4 before step 5.
            N s4 = Ex().Item("Zzz", 4, W.Int(0));
            s4.Children.Clear();
            Ghz.AssertRefused(Inspect(Doc(s4)), "examined_field_unexpected");

            // Supported path forms.
            Ghz.AssertRead(Inspect(Doc(Ex().Item("Slot", 65536, both, 0).Item("Slot", 65536, W.Path(null, W.PathForm(new[] { "." }, "a", ".b")), 1))));
            Ghz.AssertRefused(Inspect(Doc(Ex().Item("Slot", 65536, absoluteOnly, 0))), "stored_path_form_unsupported");
            Ghz.AssertRefused(Inspect(Doc(Ex().Item("Slot", 65536, neither, 0))), "stored_path_form_unsupported");
        }

        [Fact]
        public void Objects_are_judged_by_index_and_an_inner_document_before_the_next_object()
        {
            // Object 0 lacks a field (step 5); object 1 is not an object at all (step 1): object 0 comes first.
            N lacks = Ex();
            lacks.Items.RemoveAt(0);
            Ghz.AssertRefused(Inspect(Doc(lacks, new N("obj"))), "examined_field_missing");

            // Object 0 carries a document whose object 0 is malformed; object 1 of the root is malformed too.
            N carrier = Ghz.ClusterObj(1, HashA, Doc("InnerDocument", new N("obj")));
            AssertCause(Inspect(Doc(carrier, new N("obj"))), "object_malformed", "object 0 of document /0 is not laid out as an object");

            // An inner document that is not a document.
            N notDoc = Ghz.ClusterObj(1, HashA, new N("InnerDocument"));
            AssertCause(Inspect(Doc(Ghz.PlainObj(5), notDoc)), "object_malformed", "object -1 of document /1 is not laid out as an object");
        }

        [Fact]
        public void Clusters_carried_and_bound()
        {
            N inner = Doc("InnerDocument", Ghz.PlainObj(10), Ghz.PlainObj(11));
            N nested = Doc("InnerDocument", Ghz.ClusterObj(20, HashB, Doc("InnerDocument", Ghz.PlainObj(21))));
            N doc = Doc(
                Ghz.ClusterObj(1, HashA, inner),
                Ghz.ClusterObj(2, HashA),
                Ghz.PlainObj(3),
                Ghz.ClusterObj(4, HashB, nested));
            string json = Ghz.AssertRead(Inspect(doc));
            Assert.Contains("\"documents\":[{\"doc\":\"\",\"objects\":4,\"references\":1},{\"doc\":\"/0\",\"objects\":2,\"references\":2},{\"doc\":\"/3\",\"objects\":1,\"references\":1},{\"doc\":\"/3/0\",\"objects\":1,\"references\":1}]", json);
            Assert.Contains("{\"doc\":\"\",\"examined\":true,\"index\":0,\"inner\":{\"doc\":\"/0\",\"stored\":true},", json);
            Assert.Contains("{\"doc\":\"\",\"examined\":true,\"index\":1,\"inner\":{\"doc\":\"/0\",\"stored\":false},", json);
            Assert.Contains("{\"doc\":\"\",\"examined\":true,\"index\":3,\"inner\":{\"doc\":\"/3\",\"stored\":true},", json);
            Assert.Contains("{\"doc\":\"/3\",\"examined\":true,\"index\":0,\"inner\":{\"doc\":\"/3/0\",\"stored\":true},", json);
            Assert.Contains("\"declared\":[{\"doc\":\"\",\"index\":0,\"kind\":\"cluster\",\"type_id\":\"aaaaaaaa-2222-3333-4444-555555555555\"},", json);
            // Objects are grouped by document in the order of documents.
            int root3 = json.IndexOf("{\"doc\":\"\",\"examined\":true,\"index\":3,", StringComparison.Ordinal);
            int inner0 = json.IndexOf("{\"doc\":\"/0\",\"examined\":false,\"index\":0,", StringComparison.Ordinal);
            int deep0 = json.IndexOf("{\"doc\":\"/3/0\",\"examined\":false,\"index\":0,", StringComparison.Ordinal);
            Assert.True(root3 > 0 && inner0 > root3 && deep0 > inner0);
            // 8 stored objects; the bound cluster counts document /0 (2 objects) again: 10 expanded objects, 5 documents.
            Assert.Contains("\"stored\":{\"bytes\":" + Sort(doc).ToBytes().Length + ",\"documents\":4,", json);
            Assert.Contains("\"objects\":8}}", json);
            Assert.Contains("\"expanded\":{\"bytes\":" + (Sort(doc).ToBytes().Length + Sort(inner).ToBytes().Length) + ",\"documents\":5,", json);
            Assert.Contains("\"objects\":10},\"stored\"", json);
        }

        [Fact]
        public void Cluster_rules()
        {
            N inner() => Doc("InnerDocument", Ghz.PlainObj(10));

            AssertCause(Inspect(Doc(Ghz.PlainObj(1), Ghz.ClusterObj(2, HashA))), "shared_reference_unresolved",
                "object 1 of document  refers to an inner document that no carrier in scope stores");
            AssertCause(Inspect(Doc(Ghz.ClusterObj(1, HashA), Ghz.ClusterObj(2, HashA, inner()))), "shared_reference_form_unsupported",
                "object 0 of document  refers to an inner document in an arrangement no known file shows");
            AssertCause(Inspect(Doc(Ghz.ClusterObj(1, HashA, inner()), Ghz.ClusterObj(2, HashA, inner()))), "shared_reference_ambiguous",
                "object 1 of document  stores an inner document under a hash that an earlier object of its list or of an enclosing list already stores one under");

            // Bundle v5 (description revision 4): an earlier carrier of an enclosing list is in scope. Under v4 the first
            // of these two was refused (shared_reference_unresolved) and the second was read as two documents.
            N other = Doc("InnerDocument", Ghz.ClusterObj(30, HashA));
            string bound = Ghz.AssertRead(Inspect(Doc(Ghz.ClusterObj(1, HashA, inner()), Ghz.ClusterObj(2, HashB, other))));
            Assert.Contains("{\"doc\":\"/1\",\"examined\":true,\"index\":0,\"inner\":{\"doc\":\"/0\",\"stored\":false}", bound);
            N twice = Doc("InnerDocument", Ghz.ClusterObj(30, HashA, inner()));
            AssertCause(Inspect(Doc(Ghz.ClusterObj(1, HashA, inner()), Ghz.ClusterObj(2, HashB, twice))), "shared_reference_ambiguous",
                "object 0 of document /1 stores an inner document under a hash that an earlier object of its list or of an enclosing list already stores one under");
            // A carrier that is not in scope does not count: the deeper list first, then the list around it.
            N first = Doc("InnerDocument", Ghz.ClusterObj(30, HashA, inner()));
            Ghz.AssertRead(Inspect(Doc(Ghz.ClusterObj(1, HashB, first), Ghz.ClusterObj(2, HashA, inner()))));

            // C-1, on any object.
            N plainWithDoc = Ghz.PlainObj(1).Child(inner());
            Ghz.AssertRefused(Inspect(Doc(plainWithDoc)), "object_malformed");
            N plainWithStringHash = Ghz.PlainObj(1).Item("InnerDocumentHash", 16384, W.Str("x"));
            Ghz.AssertRefused(Inspect(Doc(plainWithStringHash)), "object_malformed");
            N plainCluster = Ghz.PlainObj(1).Item("InnerDocumentHash", 128, W.Guid(HashA)).Child(inner());
            string json = Ghz.AssertRead(Inspect(Doc(plainCluster)));
            Assert.Contains("\"examined\":false,\"index\":0,\"inner\":{\"doc\":\"/0\",\"stored\":true}", json);
            N twoDocs = Ghz.PlainObj(1).Item("InnerDocumentHash", 128, W.Guid(HashA)).Child(inner()).Child(Doc("InnerDocument").With(n => n.Index = 0));
            Ghz.AssertRefused(Inspect(Doc(twoDocs)), "object_malformed");

            // On the examined cluster type the missing hash is the table's always-field (step 5), before the cluster rules (step 6).
            N noHash = Ghz.ClusterObj(1, HashA, inner());
            noHash.Items.RemoveAt(0);
            Ghz.AssertRefused(Inspect(Doc(noHash)), "examined_field_missing");
        }

        [Fact]
        public void Cluster_limits()
        {
            N level2 = Doc("InnerDocument", Ghz.PlainObj(30));
            N level1 = Doc("InnerDocument", Ghz.ClusterObj(20, HashB, level2));
            N doc = Doc(Ghz.ClusterObj(1, HashA, level1), Ghz.ClusterObj(2, HashA), Ghz.ClusterObj(3, HashA));
            Ghz.AssertRead(Inspect(doc, TestLimits.With(("cluster_nesting", 2), ("shared_references", 3))));
            AssertCause(Inspect(doc, TestLimits.With("cluster_nesting", 1)), "cluster_nesting_too_deep", "clusters are nested deeper than 1");
            Ghz.AssertRefused(Inspect(doc, TestLimits.With("cluster_nesting", 0)), "cluster_nesting_too_deep");
            AssertCause(Inspect(doc, TestLimits.With("shared_references", 2)), "too_many_shared_references", "an inner document is referred to more than 2 times");
            // The nesting is met inside object 0's document, before object 2 passes the reference limit.
            Ghz.AssertRefused(Inspect(doc, TestLimits.With(("cluster_nesting", 1), ("shared_references", 2))), "cluster_nesting_too_deep");
        }

        [Fact]
        public void Work_limits_in_their_order()
        {
            N inner = Doc("InnerDocument", Ghz.PlainObj(10), Ghz.PlainObj(11));
            N doc = Sort(Doc(Ghz.ClusterObj(1, HashA, inner), Ghz.ClusterObj(2, HashA)));
            string json = Ghz.AssertRead(Ghz.Inspect(Ghz.File(doc)));
            // stored: 2 documents, 4 objects; expanded: 3 documents, 6 objects.
            Assert.Contains("\"documents\":3,", json);
            int innerBytes = Sort(inner).ToBytes().Length;
            int bytes = doc.ToBytes().Length;
            long work = Count(json, "\"stored\":{", "nodes") + Count(json, "\"stored\":{", "items") + Count(json, "\"stored\":{", "elements");
            byte[] file = Ghz.File(doc);

            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With(("total_work", work), ("expanded_documents", 3), ("expanded_objects", 6), ("expanded_bytes", bytes + innerBytes))));
            AssertCause(Ghz.Inspect(file, TestLimits.With(("total_work", work - 1), ("expanded_documents", 2), ("expanded_objects", 5), ("expanded_bytes", 1))),
                "work_limit_exceeded", "the file exceeds the limit total_work of " + (work - 1));
            AssertCause(Ghz.Inspect(file, TestLimits.With(("expanded_documents", 2), ("expanded_objects", 5), ("expanded_bytes", 1))),
                "work_limit_exceeded", "the file exceeds the limit expanded_documents of 2");
            AssertCause(Ghz.Inspect(file, TestLimits.With(("expanded_objects", 5), ("expanded_bytes", 1))),
                "work_limit_exceeded", "the file exceeds the limit expanded_objects of 5");
            AssertCause(Ghz.Inspect(file, TestLimits.With("expanded_bytes", bytes + innerBytes - 1)),
                "work_limit_exceeded", "the file exceeds the limit expanded_bytes of " + (bytes + innerBytes - 1));
            // M1: combined expanded_work overload caps nodes + elements + items + objects inside the reader.
            long expWork = Count(json, "\"expanded\":{", "nodes") + Count(json, "\"expanded\":{", "elements") +
                           Count(json, "\"expanded\":{", "items") + Count(json, "\"expanded\":{", "objects");
            Ghz.AssertRead(Rook.Gh2.Reader.GhzReader.Inspect(new System.IO.MemoryStream(file), Ghz.Table, TestLimits.Default, expWork));
            AssertCause(Rook.Gh2.Reader.GhzReader.Inspect(new System.IO.MemoryStream(file), Ghz.Table, TestLimits.Default, expWork - 1),
                "work_limit_exceeded", "the file exceeds the limit expanded_work of " + (expWork - 1));
            // The tree form does not judge work.
            Ghz.AssertRead(Ghz.Tree(file, TestLimits.With("total_work", 0)));
        }

        private static long Count(string json, string section, string member)
        {
            int start = json.IndexOf(section, StringComparison.Ordinal);
            int at = json.IndexOf("\"" + member + "\":", start, StringComparison.Ordinal) + member.Length + 3;
            int end = at;
            while (char.IsDigit(json[end])) end++;
            return long.Parse(json.Substring(at, end - at));
        }

        [Fact]
        public void Expanded_counts_grow_with_every_binding_and_stop_at_the_limit()
        {
            // Twelve levels; at each level three clusters are bound to one stored document: 3^12 documents expanded.
            N level = Doc("InnerDocument", Ghz.PlainObj(1));
            for (int i = 0; i < 12; i++)
                level = Doc(i == 11 ? "Document" : "InnerDocument", Ghz.ClusterObj(1, HashA, level), Ghz.ClusterObj(2, HashA), Ghz.ClusterObj(3, HashA));
            byte[] file = Ghz.File(Sort(level));
            AssertCause(Ghz.Inspect(file), "work_limit_exceeded", "the file exceeds the limit expanded_documents of 1024");
            string json = Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With(("expanded_documents", 10000000), ("expanded_objects", 10000000), ("expanded_bytes", 9007199254740991))));
            // 1 + 3 + 9 + ... + 3^12 = (3^13 - 1) / 2 = 797161 documents.
            Assert.Contains("\"expanded\":{\"bytes\":", json);
            Assert.Contains(",\"documents\":797161,", json);
        }

        [Fact]
        public void Requirements_manifest()
        {
            N plugin(int k, bool core = true) => new N("plugin", k)
                .Item("core", 1, W.Bool(core))
                .Item("id", 128, W.Guid("00000000-390c-4df5-8778-eca7227dc7cb"))
                .Item("name", 16384, W.Str("Grasshopper"))
                .Item("objects", -128, W.Array(2, W.Guid(Ghz.PlainType), W.Guid(Ghz.ExaminedType)))
                .Item("version", 8192, Hex.Bytes("0900000001000000cb660000c9320000"));
            Func<N, InspectionOutcome> with = requirements =>
            {
                var entries = Ghz.Entries(Ghz.Document());
                entries.Add(new ZipEntrySpec("Requirements.root", requirements.ToBytes(), 8));
                return Ghz.Inspect(ZipBuilder.Build(entries));
            };
            N good = new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin(0));
            string json = Ghz.AssertRead(with(good));
            Assert.Contains("\"manifests\":{\"agree\":null,\"both_present\":false,\"plugins_txt\":null,\"requirements\":[{\"core\":true,\"id\":\"00000000-390c-4df5-8778-eca7227dc7cb\",\"name\":\"Grasshopper\",\"objects\":[\"99999999-2222-3333-4444-555555555555\",\"11111111-2222-3333-4444-555555555555\"],\"version\":\"9.1.26315.13001\"}]}", json);
            Assert.Contains("\"requirements\":[]", Ghz.AssertRead(with(new N("Requirements").Item("count", 4, W.Int(0)))));

            const string cause = "the plug-in manifest Requirements.root is not laid out as a manifest";
            AssertCause(with(new N("Requirement").Item("count", 4, W.Int(0))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(2)).Child(plugin(0))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin(1))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin(0).Item("zzz", 4, W.Int(0)))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin(0).Child(new N("x")))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Item("more", 4, W.Int(1)).Child(plugin(0))), "manifest_malformed", cause);
            AssertCause(with(new N("Requirements")), "manifest_malformed", cause);
            N wrongType = plugin(0);
            wrongType.Items[0].Code = 4;
            wrongType.Items[0].Value = W.Int(1);
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Child(wrongType)), "manifest_malformed", cause);
            N renamed = plugin(0);
            renamed.Name = "plugins";
            AssertCause(with(new N("Requirements").Item("count", 4, W.Int(1)).Child(renamed)), "manifest_malformed", cause);
        }

        private static InspectionOutcome WithPlugins(byte[] pluginsTxt, bool requirements = false, string requirementId = "00000000-390c-4df5-8778-eca7227dc7cb")
        {
            var entries = Ghz.Entries(Ghz.Document());
            if (requirements)
            {
                N plugin = new N("plugin", 0)
                    .Item("core", 1, W.Bool(true))
                    .Item("id", 128, W.Guid(requirementId))
                    .Item("name", 16384, W.Str("Grasshopper"))
                    .Item("objects", -128, W.Array(0))
                    .Item("version", 8192, Hex.Bytes("0900000001000000cb660000c9320000"));
                entries.Add(new ZipEntrySpec("Requirements.root", new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin).ToBytes(), 8));
            }
            entries.Add(new ZipEntrySpec("Plugins.txt", pluginsTxt, 8));
            return Ghz.Inspect(ZipBuilder.Build(entries));
        }

        [Fact]
        public void Plugins_txt_manifest()
        {
            const string line = "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0.0.0)                \"Grasshopper\"";
            string json = Ghz.AssertRead(WithPlugins(Encoding.UTF8.GetBytes(line + "\r\n\r\n   \r\nABCDEF01-390C-4df5-8778-eca7227dc7cb (7) \"Näme (x)\"   \n")));
            Assert.Contains("\"manifests\":{\"agree\":null,\"both_present\":false,\"plugins_txt\":[" +
                "{\"id\":\"00000000-390c-4df5-8778-eca7227dc7cb\",\"id_text\":\"STANDARD-390c-4df5-8778-eca7227dc7cb\",\"name\":\"Grasshopper\",\"version\":\"2.0.0.0\"}," +
                "{\"id\":\"abcdef01-390c-4df5-8778-eca7227dc7cb\",\"id_text\":\"ABCDEF01-390C-4df5-8778-eca7227dc7cb\",\"name\":\"Näme (x)\",\"version\":\"7\"}],\"requirements\":null}", json);
            Assert.Contains("\"plugins_txt\":[]", Ghz.AssertRead(WithPlugins(new byte[0])));
            Assert.Contains("\"plugins_txt\":[]", Ghz.AssertRead(WithPlugins(Encoding.ASCII.GetBytes("\n  \n\r\n"))));

            string[] bad =
            {
                "not a plug-in line",
                " " + line,
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0.0.0.1) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb () \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0)\"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb(2.0) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0) \"Grasshopper",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0) \"Grass\"hopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0) \"Grasshopper\" x",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0)\t\"Grasshopper\"",
                "standard-390c-4df5-8778-eca7227dc7cb (2.0) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7c (2.0) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778_eca7227dc7cb (2.0) \"Grasshopper\"",
                "0000000g-390c-4df5-8778-eca7227dc7cb (2.0) \"Grasshopper\"",
                "STANDARD-390c-4df5-8778-eca7227dc7cb (-2.0) \"Grasshopper\"",
                "\ufeff" + line,
            };
            foreach (string text in bad)
            {
                InspectionOutcome outcome = WithPlugins(Encoding.UTF8.GetBytes(line + "\n" + text + "\n"));
                Ghz.AssertRefused(outcome, "manifest_malformed");
                Assert.Equal("the plug-in manifest Plugins.txt is not laid out as a manifest", outcome.Refusal!.Cause);
            }
            Ghz.AssertRefused(WithPlugins(Encoding.ASCII.GetBytes(line).Concat(new byte[] { 0xff }).ToArray()), "manifest_malformed");
        }

        [Fact]
        public void Both_manifests_are_compared_as_sets_of_ids()
        {
            const string line = "STANDARD-390c-4df5-8778-eca7227dc7cb (2.0.0.0) \"Grasshopper\"\n";
            string agree = Ghz.AssertRead(WithPlugins(Encoding.ASCII.GetBytes(line), requirements: true));
            Assert.Contains("\"manifests\":{\"agree\":true,\"both_present\":true,", agree);
            string differ = Ghz.AssertRead(WithPlugins(Encoding.ASCII.GetBytes(line), requirements: true, requirementId: "00000001-390c-4df5-8778-eca7227dc7cb"));
            Assert.Contains("\"manifests\":{\"agree\":false,\"both_present\":true,", differ);
            // The Requirements manifest is judged before Plugins.txt.
            var entries = Ghz.Entries(Ghz.Document());
            entries.Add(new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes("bad"), 8));
            entries.Add(new ZipEntrySpec("Requirements.root", new N("Requirement").ToBytes(), 8));
            InspectionOutcome outcome = Ghz.Inspect(ZipBuilder.Build(entries));
            Ghz.AssertRefused(outcome, "manifest_malformed");
            Assert.Contains("Requirements.root", outcome.Refusal!.Cause);
        }

        [Fact]
        public void Phases_8_9_10_in_their_order()
        {
            // A malformed object (8), a malformed manifest (9) and a work limit (10).
            var entries = Ghz.Entries(Sort(Doc(new N("obj"))));
            entries.Add(new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes("bad"), 8));
            byte[] file = ZipBuilder.Build(entries);
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("total_work", 0)), "object_malformed");
            var entries2 = Ghz.Entries(Ghz.Document());
            entries2.Add(new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes("bad"), 8));
            Ghz.AssertRefused(Ghz.Inspect(ZipBuilder.Build(entries2), TestLimits.With("total_work", 0)), "manifest_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Ghz.File(Ghz.Document()), TestLimits.With("total_work", 0)), "work_limit_exceeded");
            // A tree fault (7) in Requirements.root comes before a malformed object (8) in Document.root.
            var entries3 = Ghz.Entries(Sort(Doc(new N("obj"))));
            entries3.Add(new ZipEntrySpec("Requirements.root", new byte[] { 1 }, 8));
            Ghz.AssertRefused(Ghz.Inspect(ZipBuilder.Build(entries3)), "tree_malformed");
        }

        [Fact]
        public void Data_from_file_falls_back_to_legacy_source_keys_when_slot_keys_absent()
        {
            const string dffType = "00000000-304f-4153-94ac-221a9195c40e";
            var curDir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
            string? shippedTablePath = null;
            while (curDir != null)
            {
                var cand = System.IO.Path.Combine(curDir.FullName, "gh2", "contracts", "examined-types-table.json");
                if (System.IO.File.Exists(cand))
                {
                    shippedTablePath = cand;
                    break;
                }
                curDir = curDir.Parent;
            }
            Assert.NotNull(shippedTablePath);
            var table = ExaminedTypesTable.Parse(System.IO.File.ReadAllBytes(shippedTablePath!));

            N customValues = new N("CustomValues")
                .Item("Count", 4, W.Int(5))
                .Item("Key", 16384, W.Str("ActiveSlot"), 0)
                .Item("Key", 16384, W.Str("Attr.Bounds"), 1)
                .Item("Key", 16384, W.Str("Attr.Pivot"), 2)
                .Item("Key", 16384, W.Str("SourceA"), 3)
                .Item("Key", 16384, W.Str("SourceB"), 4)
                .Item("Typ", 4, W.Int(2), 0)
                .Item("Typ", 4, W.Int(106), 1)
                .Item("Typ", 4, W.Int(102), 2)
                .Item("Typ", 4, W.Int(10), 3)
                .Item("Typ", 4, W.Int(10), 4)
                .Item("Val", 4, W.Int(1), 0)
                .Item("Val", -512, W.Array(4, new byte[4], new byte[4], new byte[4], new byte[4]), 1)
                .Item("Val", -512, W.Array(2, new byte[4], new byte[4]), 2)
                .Item("Val", 16384, W.Str(@"C:\legacy\a.ghdata"), 3)
                .Item("Val", 16384, W.Str("relative_b.ghdata"), 4);

            N nomen = Sort(new N("Nomen")
                .Item("Chapter", 16384, W.Str("Params"))
                .Item("Info", 16384, W.Str("Load the contents of a Grasshopper data file."))
                .Item("Name", 16384, W.Str("Data From File"))
                .Item("Rank", 4, W.Int(0))
                .Item("Section", 16384, W.Str("Util"))
                .Item("Slot", 4, W.Int(0))
                .Item("__ioid", 128, W.Guid(Guid.Empty)));

            N parameters = Sort(new N("Parameters")
                .Item("MetaMixingBehaviour", 4, W.Int(0))
                .Item("__ioid", 128, W.Guid(Guid.Empty))
                .Child(new N("in").Item("n", 4, W.Int(0)))
                .Child(new N("out").Item("n", 4, W.Int(0))));

            N dffObj = Sort(new N("obj")
                .Item("Threading", 4, W.Int(0))
                .Item("__ioid", 128, W.Guid(dffType))
                .Item("id", 128, W.Guid(new Guid(7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))
                .Child(customValues)
                .Child(nomen)
                .Child(parameters));
            N doc = new N("Document").Child(
                new N("Objects").Item("No", 4, W.Int(1)).Child(
                    new N("blob", 0)
                        .Item("kind", 16384, W.Str("Grasshopper2.Components.Standard.DataFromFile"))
                        .Item("name", 16384, W.Str("Data From File"))
                        .Item("pId", 128, W.Guid("00000000-390c-4df5-8778-eca7227dc7cb"))
                        .Item("pName", 16384, W.Str("Grasshopper"))
                        .Child(dffObj)));
            byte[] file = Ghz.File(doc);
            string json = Ghz.AssertRead(Ghz.Inspect(file, table: table));
            Assert.Contains("\"kind\":\"data_from_file\"", json);
            Assert.Contains("\"active_slot\":1", json);
            Assert.Contains("\"path\":\"C:\\\\legacy\\\\a.ghdata\",\"slot\":0", json);
            Assert.Contains("\"path\":\"relative_b.ghdata\",\"slot\":1", json);
        }
    }

    internal static class NExtensions
    {
        public static N With(this N node, Action<N> change)
        {
            change(node);
            return node;
        }
    }
}
