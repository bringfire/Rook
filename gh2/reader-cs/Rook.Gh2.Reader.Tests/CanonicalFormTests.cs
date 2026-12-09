using System;
using System.IO;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>canonical-form.md §1 and §2, with vectors copied from contract/canonical-vectors.json so they run without the bundle.</summary>
    public class CanonicalFormTests
    {
        [Theory]
        // jcs-sorting-rfc
        [InlineData(@"{""\u20ac"":""Euro Sign"",""\r"":""Carriage Return"",""\ufb33"":""Hebrew Letter Dalet With Dagesh"",""1"":""One"",""\ud83d\ude00"":""Emoji: Grinning Face"",""\u0080"":""Control"",""\u00f6"":""Latin Small Letter O With Diaeresis""}",
            "7b225c72223a2243617272696167652052657475726e222c2231223a224f6e65222c22c280223a22436f6e74726f6c222c22c3b6223a224c6174696e20536d616c6c204c6574746572204f205769746820446961657265736973222c22e282ac223a224575726f205369676e222c22f09f9880223a22456d6f6a693a204772696e6e696e672046616365222c22efacb3223a22486562726577204c65747465722044616c6574205769746820446167657368227d")]
        // jcs-string-rfc
        [InlineData(@"{""string"":""\u20ac$\u000F\u000aA'\u0042\u0022\u005c\\\""\/"",""literals"":[null,true,false]}",
            "7b226c69746572616c73223a5b6e756c6c2c747275652c66616c73655d2c22737472696e67223a22e282ac245c75303030665c6e4127425c225c5c5c5c5c222f227d")]
        // jcs-supplementary-added
        [InlineData(@"{""\uff5e"":1,""\ud800\udc00"":2}", "7b22f0908080223a322c22efbd9e223a317d")]
        // jcs-controls
        [InlineData(@"{""t"":""a\u0000b\u0008\u0009\u000a\u000c\u000d\u001f\u007f\u00a0/""}",
            "7b2274223a22615c7530303030625c625c745c6e5c665c725c75303031667fc2a02f227d")]
        // jcs-integers
        [InlineData(@"{""zero"":0,""neg"":-1,""max32"":2147483647,""min32"":-2147483648,""big"":9007199254740991,""ticks"":""638991288000000000""}",
            "7b22626967223a393030373139393235343734303939312c226d61783332223a323134373438333634372c226d696e3332223a2d323134373438333634382c226e6567223a2d312c227469636b73223a22363338393931323838303030303030303030222c227a65726f223a307d")]
        public void Json_vector_serialises_to_the_canonical_bytes(string input, string expectedHex)
        {
            byte[] canonical = CanonicalJson.Serialize(CanonicalJson.Parse(Encoding.UTF8.GetBytes(input)));
            Assert.Equal(expectedHex, Hex.Of(canonical));
        }

        [Fact]
        public void Serialiser_has_no_whitespace_and_no_trailing_newline()
        {
            byte[] canonical = CanonicalJson.Serialize(CanonicalJson.Parse(Encoding.UTF8.GetBytes(" { \"b\" : [ 1 , 2 ] ,\n \"a\" : { } } \n")));
            Assert.Equal("{\"a\":{},\"b\":[1,2]}", Encoding.UTF8.GetString(canonical));
        }

        [Theory]
        [InlineData("{\"a\":1.5}")]
        [InlineData("{\"a\":1e3}")]
        [InlineData("{\"a\":1.0}")]
        [InlineData("{\"a\":1,\"a\":2}")]
        [InlineData("{\"a\":")]
        [InlineData("")]
        public void Parser_rejects_what_a_result_cannot_hold(string input)
        {
            Assert.Throws<ContractFileException>(() => CanonicalJson.Parse(Encoding.UTF8.GetBytes(input)));
        }

        [Theory]
        // value-float64, value-float32, value-decimal96, value-complex128
        [InlineData("Float64", false, 0, "0000000000000440", "\"0000000000000440\"")]
        [InlineData("Float32", false, 0, "dddc5c3f", "\"dddc5c3f\"")]
        [InlineData("Decimal96", false, 0, "0a000000000000000000000000000000", "\"0a000000000000000000000000000000\"")]
        [InlineData("Complex128", false, 0, "0000000000000040000000000000f03f", "\"0000000000000040000000000000f03f\"")]
        // value-guid, value-guid-order
        [InlineData("Guid128", false, 0, "000000000c39f54d8778eca7227dc7cb", "\"00000000-390c-4df5-8778-eca7227dc7cb\"")]
        [InlineData("Guid128", false, 0, "11111111222233334444555555555555", "\"11111111-2222-3333-4444-555555555555\"")]
        // value-version, value-datetime, value-int32-negative, value-boolean, value-byte
        [InlineData("Version", false, 0, "0900000001000000cb660000c9320000", "\"9.1.26315.13001\"")]
        [InlineData("DateTime64", false, 0, "8096980000000000", "\"10000000\"")]
        [InlineData("DateTime64", false, 0, "ffffffffffffffff", "\"-1\"")]
        [InlineData("Integer32", false, 0, "ffffffff", "-1")]
        [InlineData("Boolean", false, 0, "01", "true")]
        [InlineData("Boolean", false, 0, "00", "false")]
        [InlineData("Byte", false, 0, "ff", "255")]
        // value-string
        [InlineData("String", false, 0, "086ec3a96720e5908d", "\"nég 名\"")]
        // value-path-relative-only, value-path-both
        [InlineData("FilePath", false, 0, "000101000000012e027031042e67687a",
            "{\"absolute\":null,\"relative\":{\"extension\":\".ghz\",\"file\":\"p1\",\"folders\":[\".\"]}}")]
        [InlineData("FilePath", false, 0, "010200000002433a0161027031042e67687a0101000000012e027031042e67687a",
            "{\"absolute\":{\"extension\":\".ghz\",\"file\":\"p1\",\"folders\":[\"C:\",\"a\"]},\"relative\":{\"extension\":\".ghz\",\"file\":\"p1\",\"folders\":[\".\"]}}")]
        // bytes-3, bytes-0, array-empty
        [InlineData("Byte", true, 3, "010203", "{\"length\":3,\"sha256\":\"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"}")]
        [InlineData("Byte", true, 0, "", "{\"length\":0,\"sha256\":\"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\"}")]
        [InlineData("Guid128", true, 0, "", "[]")]
        [InlineData("Boolean", true, 3, "010001", "[true,false,true]")]
        [InlineData("String", true, 2, "0161026263", "[\"a\",\"bc\"]")]
        public void Stored_bytes_become_the_tree_value(string type, bool array, int count, string storedHex, string expected)
        {
            byte[] canonical = TreeValue.ToCanonical(type, array, count, Hex.Bytes(storedHex));
            Assert.Equal(expected, Encoding.UTF8.GetString(canonical));
        }

        private static byte[] Int32Elements(int count)
        {
            var ms = new MemoryStream();
            for (int i = 0; i < count; i++) W.Int(ms, i);
            return ms.ToArray();
        }

        [Fact]
        public void Array_of_64_is_listed_in_full()
        {
            var expected = new StringBuilder("[");
            for (int i = 0; i < 64; i++) expected.Append(i == 0 ? "" : ",").Append(i);
            expected.Append(']');
            Assert.Equal(expected.ToString(), Encoding.UTF8.GetString(TreeValue.ToCanonical("Integer32", true, 64, Int32Elements(64))));
        }

        [Fact]
        public void Array_of_65_is_a_digest()
        {
            // array-65-digest: SHA-256 of the text 0<LF>1<LF>...<LF>64.
            Assert.Equal(
                "{\"count\":65,\"sha256\":\"4e34d7f63c81397d345061b877ba2f8c259cb722bc841694e529743afd2e7b9c\"}",
                Encoding.UTF8.GetString(TreeValue.ToCanonical("Integer32", true, 65, Int32Elements(65))));
        }

        [Fact]
        public void Byte_array_of_65_is_length_and_hash_of_the_stored_bytes()
        {
            byte[] bytes = new byte[65];
            for (int i = 0; i < 65; i++) bytes[i] = (byte)i;
            Assert.Equal(
                "{\"length\":65,\"sha256\":\"4bfd2c8b6f1eec7a2afeb48b934ee4b2694182027e6d0fc075074f2fabb31781\"}",
                Encoding.UTF8.GetString(TreeValue.ToCanonical("Byte", true, 65, bytes)));
        }

        [Fact]
        public void Digest_is_over_the_canonical_texts_joined_by_line_feeds()
        {
            // digest-input-toy: "a"<LF>"b\"c"<LF>"é"<LF>""<LF>"e"
            byte[] stored = W.Concat(W.Str("a"), W.Str("b\"c"), W.Str("é"), W.Str(""), W.Str("e"));
            Assert.Equal("4ff539bca6ec56f7bbced07a4d5057ca4e2ea205aa85806ea68dee377fd0e3b3", TreeValue.DigestHex(16384, 5, stored));
        }

        [Fact]
        public void Refusal_is_serialised_with_cause_before_code()
        {
            var refusal = new Refusal("not_a_zip", "no zip end record was found");
            Assert.Equal("{\"refused\":{\"cause\":\"no zip end record was found\",\"code\":\"not_a_zip\"}}",
                Encoding.UTF8.GetString(refusal.ToCanonicalJson()));
        }

        [Fact]
        public void Closed_list_has_the_thirty_nine_codes_in_phase_order()
        {
            Assert.Equal(39, RefusalCodes.All.Count);
            int phase = 0;
            foreach (RefusalCode code in RefusalCodes.All)
            {
                Assert.True(code.Phase >= phase, code.Code);
                phase = code.Phase;
            }
            Assert.Equal("archive_too_large", RefusalCodes.All[0].Code);
            Assert.Equal("work_limit_exceeded", RefusalCodes.All[38].Code);
        }

        [Fact]
        public void Crc32_of_the_check_string()
        {
            Assert.Equal(0xCBF43926u, Crc32.Compute(Encoding.ASCII.GetBytes("123456789")));
        }
    }

    public class LimitsAndTableTests
    {
        [Fact]
        public void Limits_file_gives_the_eighteen_values_and_the_revision()
        {
            Limits limits = Limits.Parse(Encoding.UTF8.GetBytes(TestLimits.Json(TestLimits.DefaultValues(), "1+x")));
            Assert.Equal("1+x", limits.Revision);
            Assert.Equal(18, Limits.Names.Count);
            Assert.Equal("result_bytes", Limits.Names[17]);
            Assert.Equal(16777216, limits.ResultBytes);
            foreach (var pair in TestLimits.DefaultValues()) Assert.Equal(pair.Value, limits[pair.Key]);
        }

        [Fact]
        public void Limits_file_without_one_name_is_not_valid()
        {
            foreach (string name in TestLimits.DefaultValues().Keys)
            {
                var values = TestLimits.DefaultValues();
                values.Remove(name);
                Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(TestLimits.Json(values))));
            }
        }

        [Theory]
        [InlineData("-1")]
        [InlineData("1.5")]
        [InlineData("1.0")]
        [InlineData("1e2")]
        [InlineData("\"64\"")]
        [InlineData("null")]
        [InlineData("true")]
        [InlineData("9007199254740992")]
        [InlineData("-0")]
        [InlineData("[64]")]
        [InlineData("{\"value\":64}")]
        public void Limits_value_that_is_not_a_non_negative_integer_is_not_valid(string value)
        {
            string json = TestLimits.Json(TestLimits.DefaultValues()).Replace("\"node_depth\":{\"value\":64", "\"node_depth\":{\"value\":" + value);
            Assert.Contains("\"value\":" + value, json);
            Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(json)));
        }

        [Theory]
        [InlineData("[]")]
        [InlineData("{}")]
        [InlineData("{\"revision\":1,\"limits\":{}}")]
        [InlineData("{\"revision\":\"1\"}")]
        [InlineData("not json")]
        public void Limits_file_of_another_shape_is_not_valid(string json)
        {
            Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(json)));
        }

        [Theory]
        [InlineData("0")]
        [InlineData("9007199254740991")]
        public void Limits_value_at_either_end_of_the_range_is_valid(string value)
        {
            string json = TestLimits.Json(TestLimits.DefaultValues()).Replace("\"node_depth\":{\"value\":64", "\"node_depth\":{\"value\":" + value);
            Assert.Equal(long.Parse(value), Limits.Parse(Encoding.UTF8.GetBytes(json)).NodeDepth);
        }

        [Fact]
        public void Limits_file_with_a_name_that_is_not_one_of_the_eighteen_is_not_valid()
        {
            string json = TestLimits.Json(TestLimits.DefaultValues()).Replace("\"limits\":{", "\"limits\":{\"node_width\":{\"value\":1},");
            Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(json)));
        }

        [Theory]
        [InlineData("{\"revision\":\"1\",\"rule\":\"x\",", "{\"revision\":\"1\",\"revision\":\"1\",\"rule\":\"x\",")]
        [InlineData("\"node_depth\":{\"value\":64,", "\"node_depth\":{\"value\":64,\"value\":64,")]
        [InlineData("\"node_depth\":{\"value\":64,", "\"node_depth\":{\"value\":64,\"note\":{\"a\":1,\"a\":2},")]
        [InlineData("\"rule\":\"x\",", "\"rule\":\"x\",\"counting\":{\"a\":1,\"a\":2},")]
        public void Limits_file_with_a_member_name_twice_in_one_object_is_not_valid(string find, string replace)
        {
            string good = TestLimits.Json(TestLimits.DefaultValues());
            Assert.Contains(find, good);
            Limits.Parse(Encoding.UTF8.GetBytes(good));
            Assert.Throws<ContractFileException>(() => Limits.Parse(Encoding.UTF8.GetBytes(good.Replace(find, replace))));
        }

        [Fact]
        public void Limits_file_ignores_other_members_whatever_their_values()
        {
            string json = TestLimits.Json(TestLimits.DefaultValues()).Replace("\"rule\":\"x\",", "\"rule\":1.5,\"counting\":{\"a\":1e9,\"b\":[true,null,-0.5]},");
            Assert.Equal(64, Limits.Parse(Encoding.UTF8.GetBytes(json)).NodeDepth);
        }

        [Theory]
        [InlineData("obj/Kids/k[*]", "one")]
        [InlineData("obj/Kids/k[*]", "optional")]
        [InlineData("obj/Kids/k", "indexed")]
        public void Table_child_whose_multiplicity_does_not_go_with_its_path_is_not_valid(string path, string multiplicity)
        {
            string head = "{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"shout\",\"fields\":[],\"children\":[" +
                "{\"path\":\"obj/Kids\",\"multiplicity\":\"one\",\"fields\":[]},";
            string tail = "],\"traversed_children\":[]}]}";
            string bad = head + "{\"path\":\"" + path + "\",\"multiplicity\":\"" + multiplicity + "\",\"fields\":[]}" + tail;
            string good = head + "{\"path\":\"obj/Kids/k[*]\",\"multiplicity\":\"indexed\",\"fields\":[]}" + tail;
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(good));
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(bad)));
        }

        // Bundle v3, CHANGES D2: what else makes a table file not valid.
        private const string TableHead = "{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"shout\",\"fields\":[";
        private const string TableMiddle = "],\"children\":[{\"path\":\"obj/CustomValues\",\"multiplicity\":\"one\",\"fields\":[";
        private const string TableTail = "]}],\"traversed_children\":[]}]}";
        private const string GoodStore = "{\"path\":\"obj\",\"name\":\"a\",\"indexed\":false,\"channel\":\"store\",\"value_types\":[\"Integer32\"],\"presence\":\"always\"}";
        private const string GoodKey = "{\"name\":\"k\",\"indexed\":false,\"channel\":\"keyed-bag\",\"typ\":[10],\"value_types\":[\"String\"],\"presence\":\"optional\"}";

        private static string TableWith(string store, string key) => TableHead + store + TableMiddle + key + TableTail;

        [Fact]
        public void Table_file_of_the_shape_these_tests_vary_is_valid()
        {
            Assert.Equal("1", ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWith(GoodStore, GoodKey))).Revision);
        }

        [Theory]
        [InlineData("\"indexed\":false,\"channel\":\"keyed-bag\"", "\"indexed\":true,\"channel\":\"keyed-bag\"")]   // a keyed-bag field with indexed true
        [InlineData("\"value_types\":[\"String\"]", "\"value_types\":[]")]                                             // an empty value_types (keyed-bag field)
        [InlineData("\"value_types\":[\"Integer32\"]", "\"value_types\":[]")]                                          // an empty value_types (store field)
        [InlineData("\"typ\":[10]", "\"typ\":[]")]                                                                    // an empty typ of a keyed-bag field
        [InlineData("\"typ\":[10],", "")]                                                                             // no typ at all
        [InlineData("\"typ\":[10]", "\"typ\":[10.5]")]
        [InlineData("\"typ\":[10]", "\"typ\":[\"10\"]")]
        // Not named by cli.md; the reading that refuses more: a value type, a typ or a traversed child listed twice,
        // and a path that is both a child and a traversed child.
        [InlineData("\"value_types\":[\"String\"]", "\"value_types\":[\"String\",\"String\"]")]
        [InlineData("\"typ\":[10]", "\"typ\":[10,10]")]
        [InlineData("\"traversed_children\":[]", "\"traversed_children\":[\"obj/InnerDocument\",\"obj/InnerDocument\"]")]
        [InlineData("\"traversed_children\":[]", "\"traversed_children\":[\"obj/CustomValues\"]")]
        [InlineData("\"traversed_children\":[]", "\"traversed_children\":[\"obj/InnerDocument\",\"obj/InnerDocument/Sub\"]")]
        [InlineData("\"path\":\"obj/CustomValues\"", "\"path\":\"obj/Label[*]suffix\"")]
        public void Table_field_that_cli_md_names_as_not_valid(string find, string replace)
        {
            string good = TableWith(GoodStore, GoodKey);
            Assert.Contains(find, good);
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(good.Replace(find, replace))));
        }

        [Theory]
        [InlineData("{\"revision\":\"1\",", "{\"revision\":\"1\",\"revision\":\"1\",")]                                  // in the file's own object
        [InlineData("\"kind\":\"shout\",", "\"kind\":\"shout\",\"kind\":\"shout\",")]                                  // in a type
        [InlineData("\"presence\":\"always\"}", "\"presence\":\"always\",\"presence\":\"always\"}")]                   // in a field
        [InlineData("\"multiplicity\":\"one\",", "\"multiplicity\":\"one\",\"multiplicity\":\"one\",")]                // in a child
        [InlineData("\"kind\":\"shout\",", "\"kind\":\"shout\",\"variation\":{\"pairs\":1,\"pairs\":2},")]             // in a member a reader does not use
        [InlineData("{\"revision\":\"1\",", "{\"revision\":\"1\",\"rules\":[{\"id\":\"E-1\",\"id\":\"E-2\"}],")]       // in a member a reader does not use
        public void Table_file_with_a_member_name_twice_in_one_object_is_not_valid(string find, string replace)
        {
            string good = TableWith(GoodStore, GoodKey);
            Assert.Contains(find, good);
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(good.Replace(find, replace))));
        }

        [Fact]
        public void Table_file_ignores_members_a_reader_does_not_use()
        {
            string json = TableWith(GoodStore, GoodKey)
                .Replace("{\"revision\":\"1\",", "{\"revision\":\"1\",\"rules\":[{\"id\":\"E-1\"}],\"gh2_build\":9.1,")
                .Replace("\"kind\":\"shout\",", "\"kind\":\"shout\",\"effect_class\":2,\"left_out\":[],\"variation\":{\"pairs\":1.5},")
                .Replace("\"typ\":[10],", "\"typ\":[10],\"witness\":null,");
            Assert.Equal("1", ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(json)).Revision);
            // One traversed child, and several value types and typ values, are valid.
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWith(GoodStore, GoodKey)
                .Replace("\"traversed_children\":[]", "\"traversed_children\":[\"obj/InnerDocument\"]")
                .Replace("\"value_types\":[\"String\"]", "\"value_types\":[\"String\",\"String[]\"]")
                .Replace("\"typ\":[10]", "\"typ\":[10,11]")));
            // A store field may carry a typ; it is not used.
            ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(TableWith(GoodStore.Replace("\"presence\"", "\"typ\":[],\"presence\""), GoodKey)));
        }

        [Fact]
        public void Table_file_gives_its_revision()
        {
            Assert.Equal("t1", Ghz.Table.Revision);
        }

        [Theory]
        [InlineData("[]")]
        [InlineData("{\"revision\":\"1\"}")]
        [InlineData("{\"revision\":1,\"types\":[]}")]
        [InlineData("{\"revision\":\"1\",\"types\":[{}]}")]
        [InlineData("{\"revision\":\"1\",\"types\":[{\"type_id\":\"x\",\"kind\":\"shout\",\"fields\":[],\"children\":[],\"traversed_children\":[]}]}")]
        [InlineData("{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"other\",\"fields\":[],\"children\":[],\"traversed_children\":[]}]}")]
        [InlineData("{\"revision\":\"1\",\"types\":[{\"type_id\":\"11111111-2222-3333-4444-555555555555\",\"kind\":\"shout\",\"fields\":[{\"path\":\"obj\",\"name\":\"a\",\"indexed\":false,\"channel\":\"store\",\"value_types\":[\"Int\"],\"presence\":\"always\"}],\"children\":[],\"traversed_children\":[]}]}")]
        public void Table_file_of_another_shape_is_not_valid(string json)
        {
            Assert.Throws<ContractFileException>(() => ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes(json)));
        }

        [Fact]
        public void Table_file_with_no_types_is_valid()
        {
            Assert.Equal("r", ExaminedTypesTable.Parse(Encoding.UTF8.GetBytes("{\"revision\":\"r\",\"types\":[]}")).Revision);
        }
    }
}
