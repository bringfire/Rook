using System;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>Phase 7 (format description §3.6) on node entries the tests write byte by byte.</summary>
    public class TreeTests
    {
        private static InspectionOutcome Read(N document, Limits? limits = null) => Ghz.Tree(Ghz.File(document), limits);

        private static InspectionOutcome ReadBytes(byte[] documentRoot, Limits? limits = null) => Ghz.Tree(Ghz.FileWithDocumentBytes(documentRoot), limits);

        private static N Doc(params I[] items)
        {
            var doc = Ghz.Document();
            foreach (I item in items) doc.Item(item);
            return doc;
        }

        private static I Item(string name, int code, byte[] value, int index = -1) => new I { Name = name, Code = code, Value = value, Index = index };

        [Fact]
        public void Every_value_type_is_read()
        {
            N doc = Doc(
                Item("a-bool", 1, W.Bool(true)),
                Item("b-byte", 2, new byte[] { 7 }),
                Item("c-int", 4, W.Int(70000)),
                Item("d-date", 64, BitConverter.GetBytes(10000000L)),
                Item("e-guid", 128, W.Guid("00000000-390c-4df5-8778-eca7227dc7cb")),
                Item("f-f32", 512, Hex.Bytes("dddc5c3f")),
                Item("g-f64", 1024, Hex.Bytes("0000000000000440")),
                Item("h-dec", 2048, Hex.Bytes("07000000000000000000000000000000")),
                Item("i-cpx", 4096, Hex.Bytes("0000000000000040000000000000f03f")),
                Item("j-ver", 8192, Hex.Bytes("0900000001000000cb660000c9320000")),
                Item("k-str", 16384, W.Str("nég 名")),
                Item("l-path", 65536, W.Path(null, W.PathForm(new[] { "." }, "p1", ".ghz"))),
                Item("m-bools", -1, W.Array(2, W.Bool(true), W.Bool(false))),
                Item("n-bytes", -2, W.Array(3, new byte[] { 1, 2, 3 })),
                Item("o-ints", -4, W.Array(2, W.Int(1), W.Int(-1))),
                Item("p-guids", -128, W.Array(1, W.Guid("11111111-2222-3333-4444-555555555555"))),
                Item("q-f32s", -512, W.Array(1, Hex.Bytes("dddc5c3f"))),
                Item("r-f64s", -1024, W.Array(1, Hex.Bytes("0000000000000440"))),
                Item("s-strs", -16384, W.Array(2, W.Str("x"), W.Str(""))),
                Item("t-nan", 1024, Hex.Bytes("010000000000f87f")));
            string json = Ghz.AssertRead(Read(doc));
            Assert.Contains("{\"array\":false,\"index\":-1,\"name\":\"a-bool\",\"type\":\"Boolean\",\"value\":true}", json);
            Assert.Contains("\"name\":\"b-byte\",\"type\":\"Byte\",\"value\":7}", json);
            Assert.Contains("\"name\":\"c-int\",\"type\":\"Integer32\",\"value\":70000}", json);
            Assert.Contains("\"name\":\"d-date\",\"type\":\"DateTime64\",\"value\":\"10000000\"}", json);
            Assert.Contains("\"name\":\"e-guid\",\"type\":\"Guid128\",\"value\":\"00000000-390c-4df5-8778-eca7227dc7cb\"}", json);
            Assert.Contains("\"name\":\"f-f32\",\"type\":\"Float32\",\"value\":\"dddc5c3f\"}", json);
            Assert.Contains("\"name\":\"g-f64\",\"type\":\"Float64\",\"value\":\"0000000000000440\"}", json);
            Assert.Contains("\"name\":\"h-dec\",\"type\":\"Decimal96\",\"value\":\"07000000000000000000000000000000\"}", json);
            Assert.Contains("\"name\":\"i-cpx\",\"type\":\"Complex128\",\"value\":\"0000000000000040000000000000f03f\"}", json);
            Assert.Contains("\"name\":\"j-ver\",\"type\":\"Version\",\"value\":\"9.1.26315.13001\"}", json);
            Assert.Contains("\"name\":\"k-str\",\"type\":\"String\",\"value\":\"nég 名\"}", json);
            Assert.Contains("\"name\":\"l-path\",\"type\":\"FilePath\",\"value\":{\"absolute\":null,\"relative\":{\"extension\":\".ghz\",\"file\":\"p1\",\"folders\":[\".\"]}}}", json);
            Assert.Contains("{\"array\":true,\"index\":-1,\"name\":\"m-bools\",\"type\":\"Boolean\",\"value\":[true,false]}", json);
            Assert.Contains("\"name\":\"n-bytes\",\"type\":\"Byte\",\"value\":{\"length\":3,\"sha256\":\"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"}}", json);
            Assert.Contains("\"name\":\"o-ints\",\"type\":\"Integer32\",\"value\":[1,-1]}", json);
            Assert.Contains("\"name\":\"p-guids\",\"type\":\"Guid128\",\"value\":[\"11111111-2222-3333-4444-555555555555\"]}", json);
            Assert.Contains("\"name\":\"q-f32s\",\"type\":\"Float32\",\"value\":[\"dddc5c3f\"]}", json);
            Assert.Contains("\"name\":\"r-f64s\",\"type\":\"Float64\",\"value\":[\"0000000000000440\"]}", json);
            Assert.Contains("\"name\":\"s-strs\",\"type\":\"String\",\"value\":[\"x\",\"\"]}", json);
            Assert.Contains("\"name\":\"t-nan\",\"type\":\"Float64\",\"value\":\"010000000000f87f\"}", json);
        }

        [Fact]
        public void Indexed_items_and_children_keep_their_index_and_order()
        {
            N doc = Ghz.Document();
            doc.Item("A", 4, W.Int(1), 0).Item("A", 4, W.Int(2), 1).Item("B", 4, W.Int(3));
            string json = Ghz.AssertRead(Read(doc));
            Assert.Contains("\"items\":[{\"array\":false,\"index\":0,\"name\":\"A\",\"type\":\"Integer32\",\"value\":1},{\"array\":false,\"index\":1,\"name\":\"A\",\"type\":\"Integer32\",\"value\":2},{\"array\":false,\"index\":-1,\"name\":\"B\",", json);
        }

        [Theory]
        [InlineData(8)]
        [InlineData(16)]
        [InlineData(32)]
        [InlineData(256)]
        [InlineData(32768)]
        [InlineData(0)]
        [InlineData(3)]
        [InlineData(131072)]
        [InlineData(-8)]
        [InlineData(-64)]
        [InlineData(-2048)]
        [InlineData(-4096)]
        [InlineData(-8192)]
        [InlineData(-65536)]
        [InlineData(-3)]
        [InlineData(int.MinValue)]
        [InlineData(int.MaxValue)]
        public void Type_codes_without_a_witness_are_refused(int code)
        {
            InspectionOutcome outcome = Read(Doc(Item("x", code, new byte[4])));
            Ghz.AssertRefused(outcome, "value_type_unsupported");
            Assert.StartsWith("value type " + code + " at offset ", outcome.Refusal!.Cause);
        }

        [Fact]
        public void Node_header_rules()
        {
            Ghz.AssertRefused(ReadBytes(new byte[0]), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(new byte[] { 2 }), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(new byte[] { 1 }), "tree_malformed");
            Ghz.AssertRefused(ReadBytes(new byte[] { 2, 8, (byte)'D', (byte)'o', (byte)'c' }), "count_out_of_range");
            byte[] good = Ghz.Document().ToBytes();
            // "Document" then index, flag, counts: cut inside each.
            Ghz.AssertRefused(ReadBytes(good.Take(10).ToArray()), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(good.Take(12).ToArray()), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(good.Take(14).ToArray()), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(good.Take(17).ToArray()), "tree_truncated");
            Ghz.AssertRefused(ReadBytes(good.Take(22).ToArray()), "tree_truncated");
            Ghz.AssertRefused(Read(new N("Document", -2)), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document") { Flag = 1 }), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document") { DeclaredItems = -1 }), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document") { DeclaredChildren = -1 }), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document") { DeclaredItems = 5 }), "count_out_of_range");
            Ghz.AssertRefused(Read(new N("Document") { DeclaredChildren = 1 }), "count_out_of_range");
            InspectionOutcome trailing = ReadBytes(good.Concat(new byte[] { 0, 0 }).ToArray());
            Ghz.AssertRefused(trailing, "tree_trailing_bytes");
            Assert.Equal("2 bytes follow the end of the tree", trailing.Refusal!.Cause);
        }

        [Fact]
        public void Item_count_is_checked_against_the_total_then_against_the_bytes_then_the_child_count()
        {
            // 4,000,001 items and 2,000,000 children declared in a short entry.
            var node = new N("Document") { DeclaredItems = 4000001, DeclaredChildren = 2000000 };
            Ghz.AssertRefused(Read(node), "tree_too_many_items");
            node.DeclaredItems = 4000000;
            Ghz.AssertRefused(Read(node), "count_out_of_range");
            node.DeclaredItems = 0;
            Ghz.AssertRefused(Read(node), "tree_too_many_nodes");
            node.DeclaredChildren = 999999;
            Ghz.AssertRefused(Read(node), "count_out_of_range");
            // A negative item count comes before a child count over the total.
            Ghz.AssertRefused(Read(new N("Document") { DeclaredItems = -1, DeclaredChildren = 2000000 }), "tree_malformed");
        }

        [Fact]
        public void Totals_run_across_the_node_entries()
        {
            // Document.root holds 2 nodes and 1 item; Requirements.root 1 node and 1 item.
            var entries = Ghz.Entries(Ghz.Document());
            entries.Add(new ZipEntrySpec("Requirements.root", new N("Requirements").Item("count", 4, W.Int(0)).ToBytes(), 8));
            byte[] file = ZipBuilder.Build(entries);
            Ghz.AssertRead(Ghz.Tree(file, TestLimits.With(("total_nodes", 3), ("total_items", 2))));
            Ghz.AssertRefused(Ghz.Tree(file, TestLimits.With("total_nodes", 2)), "tree_too_many_nodes");
            InspectionOutcome items = Ghz.Tree(file, TestLimits.With("total_items", 1));
            Ghz.AssertRefused(items, "tree_too_many_items");
            Assert.Equal("the file holds more than 1 items", items.Refusal!.Cause);
        }

        [Fact]
        public void Depth_is_refused_before_the_node_is_read()
        {
            N doc = Ghz.Document();   // Document > Objects: depth 2
            Ghz.AssertRead(Read(doc, TestLimits.With("node_depth", 2)));
            InspectionOutcome outcome = Read(doc, TestLimits.With("node_depth", 1));
            Ghz.AssertRefused(outcome, "tree_too_deep");
            Assert.Equal("nodes are nested deeper than 1", outcome.Refusal!.Cause);
            Ghz.AssertRefused(Read(doc, TestLimits.With("node_depth", 0)), "tree_too_deep");
            // The child's marker is wrong too, but its depth is judged first.
            N bad = new N("Document").Child(new N("Objects") { Marker = 1 });
            Ghz.AssertRefused(Read(bad, TestLimits.With("node_depth", 1)), "tree_too_deep");
            Ghz.AssertRefused(Read(bad), "tree_malformed");
        }

        [Fact]
        public void Children_and_items_are_in_ascending_order_of_name_bytes_then_index()
        {
            Ghz.AssertRefused(Read(new N("Document").Child(new N("b")).Child(new N("a"))), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document").Child(new N("a")).Child(new N("a"))), "duplicate_name_index");
            Ghz.AssertRefused(Read(new N("Document").Child(new N("a", 1)).Child(new N("a", 0))), "tree_malformed");
            Ghz.AssertRefused(Read(new N("Document").Child(new N("a", 3)).Child(new N("a", 3))), "duplicate_name_index");
            Ghz.AssertRefused(Read(Doc(Item("b", 4, W.Int(0)), Item("a", 4, W.Int(0)))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("a", 4, W.Int(0)), Item("a", 1, W.Bool(true)))), "duplicate_name_index");
            Ghz.AssertRefused(Read(Doc(Item("a", 4, W.Int(0), 2), Item("a", 4, W.Int(0), 1))), "tree_malformed");
            // A shorter name is lower than a longer one that begins with it; upper case is lower than lower case.
            Ghz.AssertRead(Read(Doc(Item("Z", 4, W.Int(0)), Item("a", 4, W.Int(0)), Item("ab", 4, W.Int(0)))));
            Ghz.AssertRefused(Read(Doc(Item("ab", 4, W.Int(0)), Item("a", 4, W.Int(0)))), "tree_malformed");
            // Bytes, not UTF-16 units: U+FF5E (ef bd 9e) is lower than U+10000 (f0 90 80 80).
            Ghz.AssertRead(Read(Doc(Item("～", 4, W.Int(0)), Item("𐀀", 4, W.Int(0)))));
            Ghz.AssertRefused(Read(Doc(Item("𐀀", 4, W.Int(0)), Item("～", 4, W.Int(0)))), "tree_malformed");
            // No index (-1) comes before index 0.
            Ghz.AssertRead(Read(Doc(Item("a", 4, W.Int(0)), Item("a", 4, W.Int(0), 0))));
            // The order is judged before the type code.
            Ghz.AssertRefused(Read(Doc(Item("b", 4, W.Int(0)), Item("a", 8, new byte[4]))), "tree_malformed");
            // An index below -1 is judged before the order.
            Ghz.AssertRefused(Read(Doc(Item("a", 4, W.Int(0)), Item("a", 4, W.Int(0), -2))), "tree_malformed");
        }

        [Fact]
        public void Text_rules()
        {
            // 8b 80 00 spells 11.
            byte[] nonMinimal = new byte[] { 0x8b, 0x80, 0x00 }.Concat(Encoding.ASCII.GetBytes("hello world")).ToArray();
            string json = Ghz.AssertRead(Read(Doc(Item("s", 16384, nonMinimal))));
            Assert.Contains("\"value\":\"hello world\"", json);
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x82, 0x80, 0x80, 0x80, 0x80, 0x00 }))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x80, 0x80, 0x80, 0x80, 0x08 }))), "tree_malformed");
            // ff ff ff ff 07 is 2^31-1: longer than string_bytes.
            InspectionOutcome longest = Read(Doc(Item("s", 16384, new byte[] { 0xff, 0xff, 0xff, 0xff, 0x07 })));
            Ghz.AssertRefused(longest, "string_too_long");
            Assert.Equal("a text declares 2147483647 bytes; the limit is 4194304", longest.Refusal!.Cause);
            // Too long for the limit and for the bytes: the limit is judged first.
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x05, (byte)'a' })), TestLimits.With("string_bytes", 4)), "string_too_long");
            // The length byte is at offset 33; cut at 36, two bytes follow it where five are declared.
            Ghz.AssertRefused(ReadBytes(Doc(Item("s", 16384, new byte[] { 0x05, (byte)'a' })).ToBytes().Take(36).ToArray()), "count_out_of_range");
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x02, 0xff, 0xfe }))), "string_not_utf8");
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x02, 0xc0, 0x80 }))), "string_not_utf8");        // overlong
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x03, 0xed, 0xa0, 0x80 }))), "string_not_utf8");  // surrogate
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x04, 0xf4, 0x90, 0x80, 0x80 }))), "string_not_utf8"); // above U+10FFFF
            Ghz.AssertRefused(Read(Doc(Item("s", 16384, new byte[] { 0x01, 0xc3 }))), "string_not_utf8");              // cut short
            Ghz.AssertRefused(Read(Doc(new I { RawName = new byte[] { 0x4d, 0xff, 0xfe }, Code = 4, Value = W.Int(0) })), "string_not_utf8");
            Ghz.AssertRefused(Read(new N("x") { RawName = new byte[] { 0x80 } }), "string_not_utf8");
            Ghz.AssertRead(Read(Doc(Item("s", 16384, new byte[] { 0x04, 0xf4, 0x8f, 0xbf, 0xbf }))));
            Ghz.AssertRead(Read(Doc(Item("s", 16384, new byte[] { 0x01, 0x00 }))));
        }

        [Fact]
        public void Value_rules()
        {
            Ghz.AssertRefused(Read(Doc(Item("b", 1, new byte[] { 2 }))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("v", 8192, Hex.Bytes("09000000ffffffff0000000000000000")))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("b", -1, W.Array(2, new byte[] { 1, 2 })))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("p", 65536, new byte[] { 2, 0 }))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("p", 65536, new byte[] { 0, 2 }))), "tree_malformed");
            Ghz.AssertRefused(Read(Doc(Item("p", 65536, W.Concat(new byte[] { 1 }, W.Int(-1), new byte[] { 0 })))), "tree_malformed");
            Ghz.AssertRead(Read(Doc(Item("p", 65536, new byte[] { 0, 0 }))));
            // A fixed-size value that runs past the end of the entry.
            byte[] bytes = new N("Document").Item("z", 1024, new byte[8]).ToBytes();
            Assert.Equal(41, bytes.Length);
            Ghz.AssertRefused(ReadBytes(bytes.Take(bytes.Length - 3).ToArray()), "tree_truncated");
        }

        [Fact]
        public void Array_rules()
        {
            Ghz.AssertRefused(Read(Doc(Item("a", -4, W.Int(-1)))), "tree_malformed");
            InspectionOutcome tooLong = Read(Doc(Item("a", -4, W.Int(4000001))));
            Ghz.AssertRefused(tooLong, "array_too_long");
            Assert.Equal("an array declares 4000001 elements; the limit is 4000000", tooLong.Refusal!.Cause);
            Ghz.AssertRefused(Read(Doc(Item("a", -4, W.Int(4000000)))), "count_out_of_range");
            // Four Int32 declared, 7 bytes of elements present and nothing after them: the count fits, the elements do not.
            byte[] bytes = new N("Document").Item("a", -4, W.Array(4, new byte[16])).ToBytes();
            Ghz.AssertRefused(ReadBytes(bytes.Take(bytes.Length - 9).ToArray()), "tree_truncated");
            Ghz.AssertRead(Read(Doc(Item("a", -4, W.Array(3, new byte[12]))), TestLimits.With("array_elements", 3)));
            Ghz.AssertRefused(Read(Doc(Item("a", -4, W.Array(3, new byte[12]))), TestLimits.With("array_elements", 2)), "array_too_long");
            Ghz.AssertRead(Read(Doc(Item("a", -16384, W.Int(0)))));
            Ghz.AssertRefused(Read(Doc(Item("a", -16384, W.Array(1, new byte[] { 1, 0xff })))), "string_not_utf8");
        }

        [Fact]
        public void A_digest_stands_for_a_long_array_in_the_tree()
        {
            var ms = new MemoryStream();
            for (int i = 0; i < 65; i++) W.Int(ms, i);
            string json = Ghz.AssertRead(Read(Doc(Item("a", -4, W.Array(65, ms.ToArray())))));
            Assert.Contains("\"name\":\"a\",\"type\":\"Integer32\",\"value\":{\"count\":65,\"sha256\":\"4e34d7f63c81397d345061b877ba2f8c259cb722bc841694e529743afd2e7b9c\"}}", json);
        }

        [Fact]
        public void Names_are_written_as_stored()
        {
            string json = Ghz.AssertRead(Read(Doc(Item("q\"\\\u0001\n/é\u007f", 4, W.Int(0)))));
            Assert.Contains("\"name\":\"q\\\"\\\\\\u0001\\n/é\u007f\"", json);
        }

        [Fact]
        public void A_tree_as_deep_as_a_large_limit_allows_is_read_without_recursion_trouble()
        {
            // 20,000 nodes nested one inside the other: under node_depth 64 it is refused, under 20,000 it is read.
            var ms = new MemoryStream();
            const int depth = 20000;
            for (int i = 0; i < depth; i++)
            {
                ms.WriteByte(2);
                W.Text(ms, Encoding.ASCII.GetBytes(i == 0 ? "Document" : "n"));
                W.Int(ms, -1);
                ms.WriteByte(0);
                W.Int(ms, 0);
                W.Int(ms, i == depth - 1 ? 0 : 1);
            }
            byte[] file = Ghz.FileWithDocumentBytes(ms.ToArray());
            Ghz.AssertRefused(Ghz.Tree(file), "tree_too_deep");
            InspectionOutcome tree = Ghz.Tree(file, TestLimits.With("node_depth", depth));
            Assert.Null(tree.Refusal);
            Assert.EndsWith("\"nodes\":[]" + string.Concat(Enumerable.Repeat("}]", depth - 1)) + "}}]}", Encoding.UTF8.GetString(tree.CanonicalJson!));
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("node_depth", depth)), "object_malformed");
        }
    }
}
