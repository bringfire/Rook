using System;
using System.IO;
using System.IO.Compression;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>A-11: expanding an entry yields its bytes and says exactly how many compressed bytes it used.</summary>
    public class InflaterTests
    {
        private static byte[] Sample(int length, int seed, int alphabet)
        {
            var random = new Random(seed);
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++) data[i] = (byte)random.Next(alphabet);
            // Repeats, so that matches of every length and distance occur.
            for (int i = length / 3; i + 300 < length; i += 977)
                Array.Copy(data, i - length / 4, data, i, 1 + (i % 290));
            return data;
        }

        [Theory]
        [InlineData(0, 1, 256, CompressionLevel.Optimal)]
        [InlineData(1, 2, 256, CompressionLevel.Optimal)]
        [InlineData(100, 3, 4, CompressionLevel.Optimal)]
        [InlineData(5000, 4, 256, CompressionLevel.Optimal)]
        [InlineData(70000, 5, 3, CompressionLevel.Optimal)]
        [InlineData(200000, 6, 16, CompressionLevel.Fastest)]
        [InlineData(200000, 7, 256, CompressionLevel.NoCompression)]
        [InlineData(300000, 8, 2, CompressionLevel.SmallestSize)]
        [InlineData(1000000, 9, 64, CompressionLevel.Optimal)]
        public void Inflates_what_deflate_wrote_and_uses_every_byte(int length, int seed, int alphabet, CompressionLevel level)
        {
            byte[] data = Sample(length, seed, alphabet);
            byte[] compressed = ZipBuilder.Deflate(data, level);
            byte[] output = new byte[data.Length];
            Assert.True(Inflater.TryInflate(compressed, output, out int consumed, out int produced));
            Assert.Equal(compressed.Length, consumed);
            Assert.Equal(data.Length, produced);
            Assert.True(data.AsSpan().SequenceEqual(output));
        }

        [Fact]
        public void Fixed_block_with_a_literal()
        {
            // 'a' in a final block with the fixed codes: 4b 04 00.
            byte[] output = new byte[1];
            Assert.True(Inflater.TryInflate(new byte[] { 0x4b, 0x04, 0x00 }, output, out int consumed, out int produced));
            Assert.Equal(3, consumed);
            Assert.Equal(1, produced);
            Assert.Equal((byte)'a', output[0]);
        }

        [Fact]
        public void Bytes_after_the_final_block_are_not_consumed()
        {
            byte[] data = Sample(4000, 11, 32);
            byte[] compressed = ZipBuilder.Deflate(data);
            byte[] padded = new byte[compressed.Length + 5];
            compressed.CopyTo(padded, 0);
            byte[] output = new byte[data.Length];
            Assert.True(Inflater.TryInflate(padded, output, out int consumed, out int produced));
            Assert.Equal(compressed.Length, consumed);
            Assert.Equal(data.Length, produced);
        }

        [Fact]
        public void A_stream_cut_short_fails()
        {
            byte[] data = Sample(4000, 12, 32);
            byte[] compressed = ZipBuilder.Deflate(data);
            byte[] output = new byte[data.Length];
            for (int cut = 0; cut < compressed.Length; cut += Math.Max(1, compressed.Length / 61))
                Assert.False(Inflater.TryInflate(compressed.AsSpan(0, cut), output, out _, out _), "cut at " + cut);
            Assert.False(Inflater.TryInflate(compressed.AsSpan(0, compressed.Length - 1), output, out _, out _));
        }

        [Fact]
        public void Output_larger_than_the_destination_fails_without_writing_past_it()
        {
            byte[] data = Sample(4000, 13, 32);
            byte[] compressed = ZipBuilder.Deflate(data);
            byte[] output = new byte[data.Length - 1];
            Assert.False(Inflater.TryInflate(compressed, output, out _, out _));
        }

        [Fact]
        public void Output_smaller_than_the_destination_is_reported()
        {
            byte[] data = Sample(4000, 14, 32);
            byte[] compressed = ZipBuilder.Deflate(data);
            byte[] output = new byte[data.Length + 10];
            Assert.True(Inflater.TryInflate(compressed, output, out _, out int produced));
            Assert.Equal(data.Length, produced);
        }

        [Theory]
        [InlineData("07")]                 // block type 3
        [InlineData("010100feff")]         // stored: LEN 1 and no data byte
        [InlineData("0101000000")]         // stored: NLEN is not the complement of LEN
        [InlineData("01050000ff61")]       // stored: NLEN is not the complement of LEN
        [InlineData("030200")]             // fixed codes: a match at distance 1 before any output
        [InlineData("05")]                 // dynamic codes: the header is cut short
        [InlineData("")]
        public void Invalid_streams_fail(string hex)
        {
            byte[] output = new byte[64];
            Assert.False(Inflater.TryInflate(Hex.Bytes(hex), output, out _, out _), hex);
        }

        [Fact]
        public void Stored_block_is_copied()
        {
            byte[] output = new byte[3];
            Assert.True(Inflater.TryInflate(Hex.Bytes("010300fcff616263"), output, out int consumed, out int produced));
            Assert.Equal(8, consumed);
            Assert.Equal(3, produced);
            Assert.Equal("616263", Hex.Of(output));
        }

        [Fact]
        public void Random_bytes_never_throw()
        {
            var random = new Random(77);
            byte[] output = new byte[5000];
            for (int round = 0; round < 3000; round++)
            {
                byte[] junk = new byte[random.Next(1, 200)];
                random.NextBytes(junk);
                Inflater.TryInflate(junk, output, out int consumed, out int produced);
                Assert.InRange(consumed, 0, junk.Length);
                Assert.InRange(produced, 0, output.Length);
            }
        }

        [Fact]
        public void A_valid_stream_with_one_byte_changed_never_throws()
        {
            byte[] data = Sample(3000, 15, 8);
            byte[] compressed = ZipBuilder.Deflate(data);
            byte[] output = new byte[data.Length];
            for (int i = 0; i < compressed.Length; i++)
            {
                byte[] copy = (byte[])compressed.Clone();
                copy[i] ^= (byte)(1 << (i % 8));
                Inflater.TryInflate(copy, output, out _, out _);
            }
        }

        [Fact]
        public void Agrees_with_the_platform_inflater_on_dynamic_blocks()
        {
            // The platform's own DeflateStream is used here only as a second opinion on the output bytes.
            byte[] data = Sample(150000, 16, 200);
            byte[] compressed = ZipBuilder.Deflate(data, CompressionLevel.SmallestSize);
            var reference = new MemoryStream();
            using (var ds = new DeflateStream(new MemoryStream(compressed), CompressionMode.Decompress))
                ds.CopyTo(reference);
            byte[] output = new byte[data.Length];
            Assert.True(Inflater.TryInflate(compressed, output, out _, out _));
            Assert.True(reference.ToArray().AsSpan().SequenceEqual(output));
        }
    }
}
