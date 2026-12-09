using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>No input bytes make Inspect or Tree throw: archives the tests build, cut and damaged in every place.</summary>
    public class NoThrowTests
    {
        private static N RichDocument()
        {
            N bag = new N("CustomValues")
                .Item("Count", 4, W.Int(2))
                .Item("Key", 16384, W.Str("StreamData"), 0).Item("Key", 16384, W.Str("StreamPath"), 1)
                .Item("Typ", 4, W.Int(1), 0).Item("Typ", 4, W.Int(10), 1)
                .Item("Val", 1, W.Bool(true), 0).Item("Val", 16384, W.Str("out.txt"), 1);
            N examined = new N("obj")
                .Item("Access", 4, W.Int(1))
                .Item("Slot", 65536, W.Path(W.PathForm(new[] { "C:", "a" }, "p", ".ghz"), W.PathForm(new[] { "." }, "p", ".ghz")), 0)
                .Item("__ioid", 128, W.Guid(Ghz.ExaminedType))
                .Item("id", 128, W.Guid(new Guid(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)))
                .Child(bag)
                .Child(new N("Kids").Child(new N("k", 0).Item("v", 4, W.Int(5))));
            N plain = Ghz.PlainObj(2)
                .Item("values", -1024, W.Array(3, new byte[24]));
            N inner = Ghz.InnerDocument(Ghz.PlainObj(9));
            var objects = new N("Objects").Item("No", 4, W.Int(4));
            objects.Child(new N("blob", 0).Item("kind", 16384, W.Str("k")).Child(examined));
            objects.Child(new N("blob", 1).Child(plain));
            objects.Child(new N("blob", 2).Child(Ghz.ClusterObj(3, "0000000a-0000-0000-0000-000000000000", inner)));
            objects.Child(new N("blob", 3).Child(Ghz.ClusterObj(4, "0000000a-0000-0000-0000-000000000000")));
            return new N("Document").Item("ViewportDragging", 1, W.Bool(false)).Child(objects);
        }

        private static List<ZipEntrySpec> RichEntries()
        {
            N plugin = new N("plugin", 0)
                .Item("core", 1, W.Bool(true))
                .Item("id", 128, W.Guid("00000000-390c-4df5-8778-eca7227dc7cb"))
                .Item("name", 16384, W.Str("Grasshopper"))
                .Item("objects", -128, W.Array(1, W.Guid(Ghz.PlainType)))
                .Item("version", 8192, Hex.Bytes("0900000001000000cb660000c9320000"));
            return new List<ZipEntrySpec>
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                new ZipEntrySpec("Document.root", RichDocument().ToBytes(), 8),
                new ZipEntrySpec("Requirements.root", new N("Requirements").Item("count", 4, W.Int(1)).Child(plugin).ToBytes(), 8),
                new ZipEntrySpec("Plugins.txt", Encoding.ASCII.GetBytes("STANDARD-390c-4df5-8778-eca7227dc7cb (2.0.0.0) \"Grasshopper\"\r\n"), 8),
                new ZipEntrySpec("canvas.png", new byte[] { 1, 2, 3, 4 }, 0),
            };
        }

        private static void Run(byte[] file)
        {
            foreach (InspectionOutcome outcome in new[] { Ghz.Inspect(file), Ghz.Tree(file) })
            {
                Assert.True((outcome.Refusal == null) != (outcome.CanonicalJson == null));
                if (outcome.Refusal != null) Templates.AssertEmbedded(outcome.Refusal);
            }
        }

        [Fact]
        public void The_rich_test_file_is_read()
        {
            byte[] file = ZipBuilder.Build(RichEntries());
            string json = Ghz.AssertRead(Ghz.Inspect(file));
            Assert.Contains("\"manifests\":{\"agree\":true,\"both_present\":true,", json);
            Assert.Contains("\"documents\":[{\"doc\":\"\",\"objects\":4,\"references\":1},{\"doc\":\"/2\",\"objects\":1,\"references\":2}]", json);
            Ghz.AssertRead(Ghz.Tree(file));
        }

        [Fact]
        public void The_archive_cut_at_every_byte()
        {
            byte[] file = ZipBuilder.Build(RichEntries());
            for (int cut = 0; cut < file.Length; cut++) Run(file.AsSpan(0, cut).ToArray());
        }

        [Fact]
        public void The_archive_with_every_byte_changed()
        {
            byte[] file = ZipBuilder.Build(RichEntries());
            foreach (byte mask in new byte[] { 0x01, 0x80, 0xff })
            {
                for (int i = 0; i < file.Length; i++)
                {
                    byte[] copy = (byte[])file.Clone();
                    copy[i] ^= mask;
                    Run(copy);
                }
            }
        }

        [Fact]
        public void The_document_tree_cut_at_every_byte()
        {
            byte[] tree = RichDocument().ToBytes();
            for (int cut = 0; cut < tree.Length; cut++)
            {
                List<ZipEntrySpec> entries = RichEntries();
                entries[1] = new ZipEntrySpec("Document.root", tree.AsSpan(0, cut).ToArray(), 8);
                byte[] file = ZipBuilder.Build(entries);
                InspectionOutcome outcome = Ghz.Inspect(file);
                Assert.NotNull(outcome.Refusal);
                Assert.Contains(outcome.Refusal!.Code, new[] { "tree_truncated", "count_out_of_range" });
                Run(file);
            }
        }

        [Fact]
        public void The_document_tree_with_every_byte_changed()
        {
            byte[] tree = RichDocument().ToBytes();
            foreach (byte mask in new byte[] { 0x01, 0x02, 0x10, 0x80, 0xff })
            {
                for (int i = 0; i < tree.Length; i++)
                {
                    byte[] copy = (byte[])tree.Clone();
                    copy[i] ^= mask;
                    List<ZipEntrySpec> entries = RichEntries();
                    entries[1] = new ZipEntrySpec("Document.root", copy, 0);
                    Run(ZipBuilder.Build(entries));
                }
            }
        }

        [Fact]
        public void The_manifests_with_every_byte_changed()
        {
            List<ZipEntrySpec> original = RichEntries();
            foreach (int which in new[] { 0, 2, 3 })
            {
                byte[] data = original[which].Data;
                for (int i = 0; i < data.Length; i++)
                {
                    byte[] copy = (byte[])data.Clone();
                    copy[i] ^= 0x41;
                    List<ZipEntrySpec> entries = RichEntries();
                    entries[which] = new ZipEntrySpec(original[which].Name, copy, 0);
                    Run(ZipBuilder.Build(entries));
                }
            }
        }

        [Fact]
        public void Random_bytes_and_random_tails()
        {
            var random = new Random(4242);
            byte[] file = ZipBuilder.Build(RichEntries());
            for (int round = 0; round < 2000; round++)
            {
                byte[] junk = new byte[random.Next(0, 300)];
                random.NextBytes(junk);
                Run(junk);
                // A valid end record in front of random bytes, and random bytes in front of a valid tail.
                byte[] copy = (byte[])file.Clone();
                int at = random.Next(file.Length);
                int length = Math.Min(random.Next(1, 40), file.Length - at);
                for (int i = 0; i < length; i++) copy[at + i] = (byte)random.Next(256);
                Run(copy);
            }
        }

        [Fact]
        public void An_entry_that_claims_a_gibibyte_is_refused_without_expanding_it()
        {
            List<ZipEntrySpec> entries = RichEntries();
            entries.Add(new ZipEntrySpec("big.bin", new byte[100], 8) { USize = 1u << 30 });
            long before = GC.GetTotalAllocatedBytes(precise: true);
            InspectionOutcome outcome = Ghz.Inspect(ZipBuilder.Build(entries));
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            Ghz.AssertRefused(outcome, "entry_too_large");
            Assert.True(allocated < 64 * 1024 * 1024, "allocated " + allocated + " bytes");
        }

        [Fact]
        public void The_outcome_does_not_depend_on_how_the_stream_hands_out_its_bytes()
        {
            byte[] file = ZipBuilder.Build(RichEntries());
            string whole = Hex.Of(Ghz.Inspect(file).CanonicalJson!);
            foreach (int chunk in new[] { 1, 7, 4096 })
            {
                InspectionOutcome outcome = GhzReader.Inspect(new ChunkedStream(file, chunk), Ghz.Table, TestLimits.Default);
                Assert.Equal(whole, Hex.Of(outcome.CanonicalJson!));
            }
        }

        [Fact]
        public void At_most_archive_bytes_plus_one_are_taken_from_the_stream()
        {
            var endless = new ChunkedStream(new byte[1 << 20], 4096);
            InspectionOutcome outcome = GhzReader.Inspect(endless, Ghz.Table, TestLimits.With("archive_bytes", 1000));
            Ghz.AssertRefused(outcome, "archive_too_large");
            Assert.True(endless.Taken <= 1001, "took " + endless.Taken);
        }

        private sealed class ChunkedStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _chunk;
            private int _position;

            public ChunkedStream(byte[] data, int chunk)
            {
                _data = data;
                _chunk = chunk;
            }

            public int Taken => _position;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = Math.Min(Math.Min(count, _chunk), _data.Length - _position);
                Array.Copy(_data, _position, buffer, offset, n);
                _position += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
