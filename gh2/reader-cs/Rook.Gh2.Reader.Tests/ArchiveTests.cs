using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>Phases 1 to 6 on archives the tests build themselves: each rule, and which rule wins.</summary>
    public class ArchiveTests
    {
        private static List<ZipEntrySpec> Minimal() => Ghz.Entries(Ghz.Document());

        private static byte[] Build(Action<List<ZipEntrySpec>>? change = null, Action<ZipEndSpec>? end = null)
        {
            List<ZipEntrySpec> entries = Minimal();
            change?.Invoke(entries);
            return ZipBuilder.Build(entries, end);
        }

        [Fact]
        public void Smallest_valid_file_is_read()
        {
            byte[] file = Build();
            string json = Ghz.AssertRead(Ghz.Inspect(file));
            Assert.StartsWith("{\"archive\":{\"entries\":[{\"kind\":\"other\",\"name\":\"version\",", json);
            Assert.Contains("\"format_version\":2", json);
            Assert.Contains("\"size\":" + file.Length + ",", json);
            Assert.Contains("\"documents\":[{\"doc\":\"\",\"objects\":0,\"references\":1}]", json);
            Assert.Contains("\"limits_revision\":\"2\"", json);
            Assert.Contains("\"table_revision\":\"t1\"", json);
            Assert.Contains("\"manifests\":{\"agree\":null,\"both_present\":false,\"plugins_txt\":null,\"requirements\":null}", json);
            // Document: 23 bytes of header; Objects: 22; its item No: 15.
            Assert.Contains("\"work\":{\"expanded\":{\"bytes\":60,\"documents\":1,\"elements\":0,\"items\":1,\"nodes\":2,\"objects\":0},\"stored\":{\"bytes\":60,\"documents\":1,\"elements\":0,\"items\":1,\"nodes\":2,\"objects\":0}}", json);
            Assert.EndsWith("}", json);
        }

        [Fact]
        public void Smallest_valid_file_as_a_tree()
        {
            string json = Ghz.AssertRead(Ghz.Tree(Build()));
            Assert.Equal(
                "{\"entries\":[{\"kind\":\"other\",\"length\":25,\"name\":\"version\",\"sha256\":\"" +
                Hex.Of(System.Security.Cryptography.SHA256.HashData(Ghz.VersionBytes())) + "\"}," +
                "{\"kind\":\"node\",\"name\":\"Document.root\",\"node\":{\"index\":-1,\"items\":[],\"name\":\"Document\",\"nodes\":[" +
                "{\"index\":-1,\"items\":[{\"array\":false,\"index\":-1,\"name\":\"No\",\"type\":\"Integer32\",\"value\":0}],\"name\":\"Objects\",\"nodes\":[]}]}}]}",
                json);
        }

        [Fact]
        public void The_stream_is_read_from_its_position_and_not_disposed()
        {
            byte[] file = Build();
            byte[] padded = new byte[file.Length + 7];
            file.CopyTo(padded, 7);
            var stream = new MemoryStream(padded);
            stream.Position = 7;
            Ghz.AssertRead(GhzReader.Inspect(stream, Ghz.Table, TestLimits.Default));
            Assert.True(stream.CanRead);
        }

        [Fact]
        public void A_stream_that_cannot_seek_gives_the_same_bytes()
        {
            byte[] file = Build();
            InspectionOutcome a = Ghz.Inspect(file);
            InspectionOutcome b = GhzReader.Inspect(new ForwardOnlyStream(file, 3), Ghz.Table, TestLimits.Default);
            Assert.Equal(Hex.Of(a.CanonicalJson!), Hex.Of(b.CanonicalJson!));
        }

        // ---- phase 1

        [Fact]
        public void A1_file_longer_than_archive_bytes()
        {
            byte[] file = Build();
            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With("archive_bytes", file.Length)));
            InspectionOutcome outcome = Ghz.Inspect(file, TestLimits.With("archive_bytes", file.Length - 1));
            Ghz.AssertRefused(outcome, "archive_too_large");
            Assert.Equal("the file is larger than " + (file.Length - 1) + " bytes", outcome.Refusal!.Cause);
        }

        [Fact]
        public void A1_comes_before_everything_else()
        {
            byte[] junk = Encoding.ASCII.GetBytes("this is not a zip file at all, it is a line of text");
            Ghz.AssertRefused(Ghz.Inspect(junk, TestLimits.With("archive_bytes", 10)), "archive_too_large");
            Ghz.AssertRefused(Ghz.Inspect(junk), "not_a_zip");
        }

        // ---- phase 2

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(21)]
        public void A2_fewer_than_22_bytes(int length)
        {
            Ghz.AssertRefused(Ghz.Inspect(new byte[length]), "not_a_zip");
            Ghz.AssertRefused(Ghz.Tree(new byte[length]), "not_a_zip");
        }

        [Fact]
        public void A2_end_record_rules()
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.Signature = 0x07054b50)), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => { e.CommentLength = 3; e.Comment = new byte[3]; })), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.CommentLength = 1)), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.GapBeforeEnd = new byte[4])), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.DirectorySize = 1)), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.DirectoryOffset = 0xFFFFFFFF)), "not_a_zip");
        }

        [Fact]
        public void An_empty_archive_has_no_version_entry()
        {
            byte[] file = ZipBuilder.Build(new ZipEntrySpec[0]);
            Assert.Equal(22, file.Length);
            Ghz.AssertRefused(Ghz.Inspect(file), "version_entry_missing");
        }

        [Fact]
        public void A3_directory_larger_than_directory_bytes_comes_before_the_entry_count()
        {
            byte[] file = Build();
            int directory = 46 + 7 + 46 + 13;
            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With("directory_bytes", directory)));
            InspectionOutcome outcome = Ghz.Inspect(file, TestLimits.With(("directory_bytes", directory - 1), ("declared_entries", 1)));
            Ghz.AssertRefused(outcome, "zip_directory_too_large");
            Assert.Equal("the zip directory is " + directory + " bytes; the limit is " + (directory - 1), outcome.Refusal!.Cause);
        }

        [Fact]
        public void A4_both_entry_limits_are_checked_at_the_end_record()
        {
            byte[] file = Build();
            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With(("declared_entries", 2), ("actual_entries", 2))));
            InspectionOutcome declared = Ghz.Inspect(file, TestLimits.With("declared_entries", 1));
            Ghz.AssertRefused(declared, "too_many_entries");
            Assert.Equal("the zip declares 2 entries; the limit is 1", declared.Refusal!.Cause);
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("actual_entries", 1)), "too_many_entries");
            // The count comes before the disk numbers (A-5) and before the directory records (A-6).
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => { e.Disk = 1; e.EntriesTotal = 9; }), TestLimits.With("declared_entries", 8)), "too_many_entries");
        }

        [Fact]
        public void A5_disks_and_zip64()
        {
            InspectionOutcome disk = Ghz.Inspect(Build(end: e => e.Disk = 1));
            Ghz.AssertRefused(disk, "zip_unsupported_feature");
            Assert.Equal("entry -1 uses a zip feature Grasshopper 2 files do not use: multiple disks", disk.Refusal!.Cause);
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => e.DirectoryDisk = 1)), "zip_unsupported_feature");
            InspectionOutcome onDisk = Ghz.Inspect(Build(end: e => e.EntriesOnDisk = 1));
            Ghz.AssertRefused(onDisk, "zip_unsupported_feature");
            Assert.EndsWith(": multiple disks", onDisk.Refusal!.Cause);

            // The 20 bytes before the end record begin with the zip64 locator's signature: here they are the last record's comment.
            byte[] locator = new byte[20];
            locator[0] = 0x50; locator[1] = 0x4b; locator[2] = 0x06; locator[3] = 0x07;
            InspectionOutcome zip64 = Ghz.Inspect(Build(entries => entries[1].Comment = locator));
            Ghz.AssertRefused(zip64, "zip_unsupported_feature");
            Assert.Equal("entry -1 uses a zip feature Grasshopper 2 files do not use: zip64", zip64.Refusal!.Cause);
        }

        [Fact]
        public void A6_directory_that_is_not_exactly_its_records_comes_after_A5()
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].DirectorySignature = 0x02014b51)), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => { e.EntriesTotal = 3; e.EntriesOnDisk = 3; })), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(end: e => { e.EntriesTotal = 1; e.EntriesOnDisk = 1; })), "not_a_zip");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].DirectorySignature = 0x02014b51, e => e.Disk = 1)), "zip_unsupported_feature");
        }

        // ---- phase 3

        [Theory]
        [InlineData(0x0001, 0, 20, "encryption")]
        [InlineData(0x0009, 12, 45, "encryption")]
        [InlineData(0x0008, 12, 45, "data descriptor")]
        [InlineData(0x0800, 12, 45, "flags")]
        [InlineData(0x0020, 0, 20, "flags")]
        [InlineData(0x0006, 12, 45, "compression method")]
        [InlineData(0x0002, 8, 45, "version needed")]
        [InlineData(0x0000, 8, 0x0315, "version needed")]
        public void A7_features_in_the_order_listed(int flags, int method, int versionNeeded, string feature)
        {
            byte[] file = Build(entries =>
            {
                entries[1].Flags = (ushort)flags;
                entries[1].Method = (ushort)method;
                entries[1].VersionNeeded = (ushort)versionNeeded;
                entries[1].Extra = new byte[4];
                entries[1].Comment = new byte[2];
                entries[1].DiskStart = 1;
            });
            InspectionOutcome outcome = Ghz.Inspect(file);
            Ghz.AssertRefused(outcome, "zip_unsupported_feature");
            Assert.Equal("entry 1 uses a zip feature Grasshopper 2 files do not use: " + feature, outcome.Refusal!.Cause);
        }

        [Fact]
        public void A7_version_needed_is_judged_by_its_low_byte()
        {
            Ghz.AssertRead(Ghz.Inspect(Build(entries => entries[1].VersionNeeded = 0x0314)));
            Ghz.AssertRead(Ghz.Inspect(Build(entries => entries[1].Flags = 0x0006)));
        }

        [Fact]
        public void A7_extra_field_then_comment_then_disk()
        {
            InspectionOutcome extra = Ghz.Inspect(Build(entries => { entries[0].Extra = new byte[4]; entries[0].Comment = new byte[2]; entries[0].DiskStart = 1; }));
            Assert.EndsWith("entry 0 uses a zip feature Grasshopper 2 files do not use: extra field", extra.Refusal!.Cause);
            InspectionOutcome comment = Ghz.Inspect(Build(entries => { entries[0].Comment = new byte[2]; entries[0].DiskStart = 1; }));
            Assert.EndsWith(": entry comment", comment.Refusal!.Cause);
            InspectionOutcome disk = Ghz.Inspect(Build(entries => entries[0].DiskStart = 1));
            Assert.EndsWith(": multiple disks", disk.Refusal!.Cause);
        }

        [Theory]
        [InlineData("/abs.txt")]
        [InlineData("\\abs.txt")]
        [InlineData("C:x.txt")]
        [InlineData("a/../b.txt")]
        [InlineData("..\\b.txt")]
        [InlineData("..")]
        [InlineData("a/..")]
        [InlineData("")]
        public void A8_unsafe_names(string name)
        {
            InspectionOutcome outcome = Ghz.Inspect(Build(entries => entries.Add(new ZipEntrySpec(name, new byte[1]))));
            Ghz.AssertRefused(outcome, "entry_name_unsafe");
            Assert.Equal("entry 2 has a name that is absolute or leaves the archive", outcome.Refusal!.Cause);
        }

        [Theory]
        [InlineData(0x1f)]
        [InlineData(0x7f)]
        [InlineData(0xe9)]
        [InlineData(0x00)]
        public void A8_bytes_outside_20_to_7e(int value)
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries.Add(new ZipEntrySpec { NameBytes = new byte[] { (byte)'a', (byte)value, (byte)'b' }, Data = new byte[1] }))), "entry_name_unsafe");
        }

        [Theory]
        [InlineData("a..b.txt")]
        [InlineData("...")]
        [InlineData("a/.../b")]
        [InlineData(" ~")]
        public void A8_names_that_are_safe(string name)
        {
            Ghz.AssertRead(Ghz.Inspect(Build(entries => entries.Add(new ZipEntrySpec(name, new byte[1])))));
        }

        [Theory]
        [InlineData("Notes.txt", "notes.TXT")]
        [InlineData("a\\b.txt", "a/b.txt")]
        [InlineData("Document.root", "document.root")]
        public void A9_duplicate_names(string first, string second)
        {
            byte[] file = ZipBuilder.Build(new[]
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                new ZipEntrySpec(first, new byte[1]),
                new ZipEntrySpec("x.bin", new byte[1]),
                new ZipEntrySpec(second, new byte[1]),
            });
            InspectionOutcome outcome = Ghz.Inspect(file);
            Ghz.AssertRefused(outcome, "entry_name_duplicate");
            Assert.Equal("entries 1 and 3 have the same name", outcome.Refusal!.Cause);
        }

        [Fact]
        public void Phase_3_goes_record_by_record()
        {
            // Record 1 has an unsafe name; record 2 uses encryption: the earlier record is the refusal.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries =>
            {
                entries.Insert(1, new ZipEntrySpec("../x", new byte[1]));
                entries.Add(new ZipEntrySpec("enc", new byte[1]) { Flags = 1 });
            })), "entry_name_unsafe");
            // In one record the feature comes before the name.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries.Add(new ZipEntrySpec("../x", new byte[1]) { Method = 12 }))), "zip_unsupported_feature");
            // A duplicate (phase 3) comes before the missing version entry (phase 4) and the missing document (phase 6).
            Ghz.AssertRefused(Ghz.Inspect(ZipBuilder.Build(new[] { new ZipEntrySpec("a", new byte[1]), new ZipEntrySpec("A", new byte[1]) })), "entry_name_duplicate");
        }

        // ---- phase 4

        [Fact]
        public void V1_no_version_entry()
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries.RemoveAt(0))), "version_entry_missing");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[0].Name = "Version")), "version_entry_missing");
        }

        [Theory]
        [InlineData(24)]
        [InlineData(26)]
        [InlineData(0)]
        public void V2_version_entry_of_another_size(int size)
        {
            InspectionOutcome outcome = Ghz.Inspect(Build(entries => entries[0].Data = new byte[size]));
            Ghz.AssertRefused(outcome, "version_entry_malformed");
            Assert.Equal("the version entry is " + size + " bytes; 25 were expected", outcome.Refusal!.Cause);
        }

        [Fact]
        public void V2_anything_that_prevents_getting_the_25_bytes()
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[0].Crc = 1)), "version_entry_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[0].LocalNameBytes = Encoding.ASCII.GetBytes("versioN"))), "version_entry_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[0].LocalSignature = 0)), "version_entry_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[0].LocalExtra = new byte[2])), "version_entry_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => { entries[0].Method = 8; entries[0].Compressed = new byte[] { 0xff, 0xff, 0xff }; })), "version_entry_malformed");
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => { entries[0].CSize = 24; })), "version_entry_malformed");
        }

        [Fact]
        public void V2_a_deflated_version_entry_is_read()
        {
            Ghz.AssertRead(Ghz.Inspect(Build(entries => entries[0].Method = 8)));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(0)]
        [InlineData(-2)]
        public void V3_another_format_version(int version)
        {
            InspectionOutcome outcome = Ghz.Inspect(Build(entries => entries[0].Data = Ghz.VersionBytes(version)));
            Ghz.AssertRefused(outcome, "format_version_unsupported");
            Assert.Equal("format version " + version + " is not supported", outcome.Refusal!.Cause);
        }

        [Fact]
        public void Phase_4_comes_before_phase_5()
        {
            // Entry 0 claims 1 GiB; the version entry says format version 3: phase 4 wins.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries =>
            {
                entries.Insert(0, new ZipEntrySpec("big.bin", new byte[10], 8) { USize = 1u << 30 });
                entries[1].Data = Ghz.VersionBytes(3);
            })), "format_version_unsupported");
        }

        // ---- phase 5

        [Fact]
        public void A12_recorded_size_is_refused_before_anything_is_expanded()
        {
            InspectionOutcome outcome = Ghz.Inspect(Build(entries => entries.Add(new ZipEntrySpec("big.bin", new byte[10], 8) { USize = 1u << 30 })));
            Ghz.AssertRefused(outcome, "entry_too_large");
            Assert.Equal("entry 2 expands past 67108864 bytes", outcome.Refusal!.Cause);
        }

        [Fact]
        public void A12_entry_limit_and_total_limit()
        {
            byte[] file = Build(entries => entries.Add(new ZipEntrySpec("x.bin", new byte[100], 8)));
            int document = Ghz.Document().ToBytes().Length;
            Ghz.AssertRead(Ghz.Inspect(file, TestLimits.With(("entry_uncompressed_bytes", 100), ("total_uncompressed_bytes", 125 + document))));
            Ghz.AssertRefused(Ghz.Inspect(file, TestLimits.With("entry_uncompressed_bytes", 99)), "entry_too_large");
            InspectionOutcome total = Ghz.Inspect(file, TestLimits.With("total_uncompressed_bytes", 124 + document));
            Ghz.AssertRefused(total, "archive_expands_too_much");
            Assert.Equal("the entries expand past " + (124 + document) + " bytes in total", total.Refusal!.Cause);
            // The version entry is subject to the entry limit too, in phase 5.
            InspectionOutcome version = Ghz.Inspect(file, TestLimits.With("entry_uncompressed_bytes", 24));
            Ghz.AssertRefused(version, "entry_too_large");
            Assert.StartsWith("entry 0 ", version.Refusal!.Cause);
        }

        [Fact]
        public void A10_local_record_must_match()
        {
            string code = "zip_integrity_failure";
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalNameBytes = Encoding.ASCII.GetBytes("Document.rooT"))), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalSignature = 0x04034b51)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalFlags = 2)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalMethod = 0)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalCrc = 5)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalUSize = 5)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalCSize = 5)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalExtra = new byte[4])), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalOffset = 0x7fffffff)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].LocalOffset = 0xffffffff)), code);
            InspectionOutcome outcome = Ghz.Inspect(Build(entries => entries[1].CSize = 60000));
            Ghz.AssertRefused(outcome, code);
            Assert.Equal("entry 1 does not match its recorded size or checksum", outcome.Refusal!.Cause);
        }

        [Fact]
        public void A11_expansion_must_match()
        {
            string code = "zip_integrity_failure";
            byte[] document = Ghz.Document().ToBytes();
            byte[] deflated = ZipBuilder.Deflate(document);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].Crc = 7)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].USize = (uint)document.Length + 1)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].USize = (uint)document.Length - 1)), code);
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].Compressed = new byte[] { 0xff, 0xfe, 0xfd, 0xfc })), code);
            // The deflate stream ends before the recorded compressed size: not exactly used.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].Compressed = deflated.Concat(new byte[] { 0 }).ToArray())), code);
            // The deflate stream is cut short.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries[1].Compressed = deflated.Take(deflated.Length - 1).ToArray())), code);
            // A stored entry has equal sizes.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => { entries[1].Method = 0; entries[1].USize = (uint)document.Length - 1; })), code);
            Ghz.AssertRead(Ghz.Inspect(Build(entries => entries[1].Method = 0)));
        }

        [Fact]
        public void Phase_5_goes_entry_by_entry_and_comes_before_phase_6()
        {
            // Entry 2 is an unlisted node entry (phase 6); entry 3 has a wrong checksum (phase 5).
            Ghz.AssertRefused(Ghz.Inspect(Build(entries =>
            {
                entries.Add(new ZipEntrySpec("Other.root", new N("x").ToBytes(), 8));
                entries.Add(new ZipEntrySpec("x.bin", new byte[3]) { Crc = 1 });
            })), "zip_integrity_failure");
            // Entry 1 fails its checksum; entry 2 is too large: entry 1 comes first.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries =>
            {
                entries[1].Crc = 1;
                entries.Add(new ZipEntrySpec("big.bin", new byte[10], 8) { USize = 1u << 30 });
            })), "zip_integrity_failure");
            // Entry 1 too large; entry 2 fails its checksum.
            Ghz.AssertRefused(Ghz.Inspect(Build(entries =>
            {
                entries.Insert(1, new ZipEntrySpec("big.bin", new byte[10], 8) { USize = 1u << 30 });
                entries[2].Crc = 1;
            })), "entry_too_large");
        }

        // ---- phase 6

        [Theory]
        [InlineData("Other.root")]
        [InlineData("document.root")]
        [InlineData("DOCUMENT.ROOT")]
        [InlineData("sub/Document.root")]
        [InlineData(".root")]
        [InlineData("Requirements.Root")]
        public void Node_entry_that_is_not_a_known_one(string name)
        {
            // Without a Document.root as well: the unlisted entry is reported first.
            byte[] file = ZipBuilder.Build(new[]
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                new ZipEntrySpec("a.txt", new byte[2]),
                new ZipEntrySpec(name, new N("x").ToBytes(), 8),
                new ZipEntrySpec("Second.root", new N("x").ToBytes(), 8),
            });
            InspectionOutcome outcome = Ghz.Inspect(file);
            Ghz.AssertRefused(outcome, "node_entry_unlisted");
            Assert.Equal("the archive holds a node entry that is not a known one: entry 2", outcome.Refusal!.Cause);
        }

        [Fact]
        public void No_document_entry()
        {
            Ghz.AssertRefused(Ghz.Inspect(Build(entries => entries.RemoveAt(1))), "document_entry_missing");
            Ghz.AssertRefused(Ghz.Tree(Build(entries => entries.RemoveAt(1))), "document_entry_missing");
        }

        [Fact]
        public void Entry_kinds_follow_the_name()
        {
            string json = Ghz.AssertRead(Ghz.Tree(Build(entries =>
            {
                entries.Add(new ZipEntrySpec("Notes.TXT", new byte[] { 1, 2, 3 }));
                entries.Add(new ZipEntrySpec("canvas.png", new byte[] { 4 }, 8));
                entries.Add(new ZipEntrySpec("root", new byte[0]));
            })));
            Assert.Contains("{\"kind\":\"text\",\"length\":3,\"name\":\"Notes.TXT\",\"sha256\":\"039058c6f2c0cb492c533b0a4d14ef77cc0f78abccced5287d84a1a2011cfb81\"}", json);
            Assert.Contains("{\"kind\":\"other\",\"length\":1,\"name\":\"canvas.png\",", json);
            Assert.Contains("{\"kind\":\"other\",\"length\":0,\"name\":\"root\",\"sha256\":\"e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855\"}", json);
        }

        private sealed class ForwardOnlyStream : Stream
        {
            private readonly byte[] _data;
            private readonly int _chunk;
            private int _position;

            public ForwardOnlyStream(byte[] data, int chunk)
            {
                _data = data;
                _chunk = chunk;
            }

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
