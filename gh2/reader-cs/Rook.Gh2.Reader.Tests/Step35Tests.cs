using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    public class Step35Tests
    {
        private const string ListenType = "22222222-2222-3333-4444-555555555555";
        private const string EmapType = "33333333-2222-3333-4444-555555555555";
        private const string HashA = "0a0a0a0a-0b0b-0c0c-0d0d-0e0e0e0e0e0e";

        private static readonly string ExtendedTableJson = @"{
 ""revision"": ""4"",
 ""types"": [
  {""type_id"": ""11111111-2222-3333-4444-555555555555"", ""kind"": ""shout"",
   ""fields"": [
     {""path"": ""blob"", ""name"": ""kind"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""Access"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""ClusterBoundary"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""FallbackName"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""UserName"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [
     {""path"": ""obj/CustomValues"", ""multiplicity"": ""one"", ""fields"": [
        {""name"": ""StreamPath"", ""indexed"": false, ""channel"": ""keyed-bag"", ""typ"": [10], ""value_types"": [""String""], ""presence"": ""optional""},
        {""name"": ""StreamData"", ""indexed"": false, ""channel"": ""keyed-bag"", ""typ"": [1], ""value_types"": [""Boolean""], ""presence"": ""optional""}]}],
   ""traversed_children"": [""obj/PersistentData""]},
  {""type_id"": ""22222222-2222-3333-4444-555555555555"", ""kind"": ""listen"",
   ""fields"": [
     {""path"": ""obj"", ""name"": ""ClusterBoundary"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""Dependency"", ""indexed"": true, ""channel"": ""store"", ""value_types"": [""FilePath""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""DependencyIndex"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Integer32""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""FallbackName"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""UserName"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [],
   ""traversed_children"": [""obj/PersistentData""]},
  {""type_id"": ""33333333-2222-3333-4444-555555555555"", ""kind"": ""emap_shader"",
   ""fields"": [
     {""path"": ""obj"", ""name"": ""EnvironmentMap"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""optional""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [],
   ""traversed_children"": []},
  {""type_id"": ""aaaaaaaa-2222-3333-4444-555555555555"", ""kind"": ""cluster"",
   ""fields"": [
     {""path"": ""obj"", ""name"": ""InnerDocumentHash"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
     {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}],
   ""children"": [],
   ""traversed_children"": [""obj/InnerDocument""]}
 ]
}";

        private static ExaminedTypesTable ExtendedTable => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(ExtendedTableJson));

        private static N Sort(N node)
        {
            node.Items.Sort((a, b) =>
            {
                int cmp = ByteCmp(a.RawName ?? Encoding.UTF8.GetBytes(a.Name), b.RawName ?? Encoding.UTF8.GetBytes(b.Name));
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
            node.Children.Sort((a, b) =>
            {
                int cmp = ByteCmp(a.RawName ?? Encoding.UTF8.GetBytes(a.Name), b.RawName ?? Encoding.UTF8.GetBytes(b.Name));
                return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
            });
            foreach (N c in node.Children) Sort(c);
            return node;
        }

        private static int ByteCmp(byte[] a, byte[] b)
        {
            int n = Math.Min(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                int d = a[i].CompareTo(b[i]);
                if (d != 0) return d;
            }
            return a.Length.CompareTo(b.Length);
        }

        private static N Bag(params (string Key, int Typ, int Code, byte[] Val)[] entries)
        {
            var bag = new N("CustomValues").Item("Count", 4, W.Int(entries.Length));
            for (int i = 0; i < entries.Length; i++)
            {
                bag.Item("Key", 16384, W.Str(entries[i].Key), i);
                bag.Item("Typ", 4, W.Int(entries[i].Typ), i);
                bag.Item("Val", entries[i].Code, entries[i].Val, i);
            }
            return bag;
        }

        [Fact]
        public void V5_11_zero_shared_references_refuses_carrier()
        {
            N carrier = Ghz.ClusterObj(1, HashA, Ghz.InnerDocument(Ghz.PlainObj(2)));
            byte[] file = Ghz.File(Sort(Ghz.Document(carrier)));
            Limits zeroRefs = TestLimits.With("shared_references", 0);
            InspectionOutcome outcome = GhzReader.Inspect(new MemoryStream(file, false), Ghz.Table, zeroRefs);
            Ghz.AssertRefused(outcome, "too_many_shared_references");
            Assert.Equal("an inner document is referred to more than 0 times", outcome.Refusal!.Cause);
        }

        [Fact]
        public void V5_9_long_unlisted_child_name_is_truncated_to_512_utf8_bytes()
        {
            string longName = new string('a', 506) + new string('\u20AC', 35);
            N shout = new N("obj")
                .Item("Access", 4, W.Int(0))
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid("00000001-0000-0000-0000-000000000000"))
                .Child(Bag())
                .Child(new N(longName));
            N doc = Sort(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(1)).Child(new N("blob", 0).Item("kind", 16384, W.Str("shout")).Child(shout))));
            InspectionOutcome outcome = GhzReader.Inspect(new MemoryStream(Ghz.File(doc), false), Ghz.Table, TestLimits.Default);
            Ghz.AssertRefused(outcome, "examined_field_unexpected");
            Assert.Equal(
                "object 0 of document  stores a field its type is not known to store: obj/" + new string('a', 506) + "…(623 bytes)",
                outcome.Refusal!.Cause);
        }

        [Fact]
        public void Valid_listed_store_field_and_bag_key_longer_than_512_bytes_are_accepted()
        {
            string longStore = new string('s', 600);
            string longBagKey = new string('k', 600);
            string tableJson = @"{
 ""revision"": ""4"",
 ""types"": [{
  ""type_id"": ""11111111-2222-3333-4444-555555555555"",
  ""kind"": ""shout"",
  ""fields"": [
    {""path"": ""blob"", ""name"": ""kind"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""always""},
    {""path"": ""obj"", ""name"": """ + longStore + @""", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""String""], ""presence"": ""always""},
    {""path"": ""obj"", ""name"": ""__ioid"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""},
    {""path"": ""obj"", ""name"": ""id"", ""indexed"": false, ""channel"": ""store"", ""value_types"": [""Guid128""], ""presence"": ""always""}
  ],
  ""children"": [{
    ""path"": ""obj/CustomValues"", ""multiplicity"": ""one"",
    ""fields"": [
      {""name"": """ + longBagKey + @""", ""indexed"": false, ""channel"": ""keyed-bag"", ""typ"": [10], ""value_types"": [""String""], ""presence"": ""always""}
    ]
  }],
  ""traversed_children"": []
 }]
}";
            ExaminedTypesTable tbl = ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(tableJson));
            N shout = new N("obj")
                .Item(longStore, 16384, W.Str("ok"))
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid("00000001-0000-0000-0000-000000000000"))
                .Child(Bag((longBagKey, 10, 16384, W.Str("ok"))));
            N doc = Sort(new N("Document").Child(new N("Objects").Item("No", 4, W.Int(1)).Child(new N("blob", 0).Item("kind", 16384, W.Str("shout")).Child(shout))));
            string json = Ghz.AssertRead(GhzReader.Inspect(new MemoryStream(Ghz.File(doc), false), tbl, TestLimits.Default));
            Assert.Contains("\"schema\":\"rook.gh2.inspection/2\"", json);
        }

        [Fact]
        public void Listen_shout_and_emap_shader_declared_fields_and_persistent_data_emit_canonical_schema_v2()
        {
            N listen = new N("obj")
                .Item("ClusterBoundary", 4, W.Int(1))
                .Item("DependencyIndex", 4, W.Int(0))
                .Item("Dependency", 65536, W.Path(W.PathForm(new[] { "C:", "proj" }, "p", ".ghz"), W.PathForm(new[] { "." }, "p", ".ghz")), 0)
                .Item("FallbackName", 16384, W.Str("fb"))
                .Item("UserName", 16384, W.Str("GridSpacing"))
                .Item("__ioid", 128, W.Guid(ListenType))
                .Item("id", 128, W.Guid("00000002-0000-0000-0000-000000000000"))
                .Child(new N("PersistentData")
                    .Item("τ", 16384, W.Str("System.Double"))
                    .Child(new N("Branch", 0).Item("τ", 16384, W.Str("System.Int32"))));

            N shout = new N("obj")
                .Item("Access", 4, W.Int(0))
                .Item("ClusterBoundary", 4, W.Int(2))
                .Item("UserName", 16384, W.Str("GridSpacing"))
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid("00000003-0000-0000-0000-000000000000"))
                .Child(Bag(("StreamData", 1, 1, W.Bool(false))));

            N emap = new N("obj")
                .Item("EnvironmentMap", 16384, W.Str("C:\\maps\\env.png"))
                .Item("__ioid", 128, W.Guid(EmapType))
                .Item("id", 128, W.Guid("00000004-0000-0000-0000-000000000000"));

            N unexaminedWithMixedTwigs = Ghz.PlainObj(5)
                .Child(new N("Parameters")
                    .Child(new N("in")
                        .Child(new N("i", 1)
                            .Child(new N("PersistentData")
                                .Item("τ", 16384, W.Str("Grasshopper2.Types.Fields.Field"))
                                .Child(new N("b", 0).Item("τ", 16384, W.Str("Grasshopper2.Types.Fields.Standard.ConstantVectorField")))
                                .Child(new N("b", 1).Item("τ", 16384, W.Str("Grasshopper2.Types.Fields.Field")))))));

            N doc = Sort(new N("Document").Child(
                new N("Objects")
                    .Item("No", 4, W.Int(4))
                    .Child(new N("blob", 0).Child(listen))
                    .Child(new N("blob", 1).Item("kind", 16384, W.Str("shout")).Child(shout))
                    .Child(new N("blob", 2).Child(emap))
                    .Child(new N("blob", 3).Child(unexaminedWithMixedTwigs))));

            string json = Ghz.AssertRead(GhzReader.Inspect(new MemoryStream(Ghz.File(doc), false), ExtendedTable, TestLimits.Default));
            using JsonDocument parsed = JsonDocument.Parse(json);
            JsonElement root = parsed.RootElement;
            Assert.Equal("rook.gh2.inspection/2", root.GetProperty("schema").GetString());

            JsonElement declared = root.GetProperty("declared");
            Assert.Equal(3, declared.GetArrayLength());
            Assert.Equal("listen", declared[0].GetProperty("kind").GetString());
            Assert.Equal(1, declared[0].GetProperty("cluster_boundary").GetInt32());
            Assert.Equal("fb", declared[0].GetProperty("fallback_name").GetString());
            Assert.Equal("GridSpacing", declared[0].GetProperty("user_name").GetString());

            Assert.Equal("shout", declared[1].GetProperty("kind").GetString());
            Assert.Equal(2, declared[1].GetProperty("cluster_boundary").GetInt32());
            Assert.Equal(JsonValueKind.Null, declared[1].GetProperty("fallback_name").ValueKind);
            Assert.Equal("GridSpacing", declared[1].GetProperty("user_name").GetString());

            Assert.Equal("emap_shader", declared[2].GetProperty("kind").GetString());
            Assert.Equal("C:\\maps\\env.png", declared[2].GetProperty("environment_map").GetString());

            JsonElement pd = root.GetProperty("persistent_data");
            Assert.Equal(2, pd.GetArrayLength());
            Assert.Equal(0, pd[0].GetProperty("index").GetInt32());
            Assert.Equal("obj/PersistentData", pd[0].GetProperty("path").GetString());
            Assert.Equal("System.Double", pd[0].GetProperty("tree_types")[0].GetString());
            Assert.Equal("System.Int32", pd[0].GetProperty("twig_types")[0].GetString());

            Assert.Equal(3, pd[1].GetProperty("index").GetInt32());
            Assert.Equal("obj/Parameters/in/i[1]/PersistentData", pd[1].GetProperty("path").GetString());
            Assert.Equal("Grasshopper2.Types.Fields.Field", pd[1].GetProperty("tree_types")[0].GetString());
            Assert.Equal(2, pd[1].GetProperty("twig_types").GetArrayLength());
        }
    }
}
