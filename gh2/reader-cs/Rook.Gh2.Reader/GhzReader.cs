using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Rook.Gh2.Reader
{
    /// <summary>
    /// Reads a Grasshopper 2 <c>.ghz</c> file without Rhino and without running anything: a complete result or a refusal.
    /// The output is a function of the file's bytes, the table and the limits, and of nothing else.
    /// </summary>
    public static class GhzReader
    {
        /// <summary>
        /// The inspection result of contract/canonical-form.md §4, applying every phase of the refusal list.
        /// The stream is read from its current position to its end (at most <c>archive_bytes + 1</c> bytes are taken);
        /// it need not be seekable and is not disposed. No exception leaves this method for any input bytes.
        /// </summary>
        public static InspectionOutcome Inspect(Stream archive, ExaminedTypesTable table, Limits limits)
        {
            if (archive == null) throw new ArgumentNullException(nameof(archive));
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            return Run(archive, table, limits);
        }

        /// <summary>
        /// The tree form of contract/canonical-form.md §3, applying phases 1 to 7 only: objects, manifests and work are not judged.
        /// </summary>
        public static InspectionOutcome Tree(Stream archive, Limits limits)
        {
            if (archive == null) throw new ArgumentNullException(nameof(archive));
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            return Run(archive, null, limits);
        }

        /// <summary>
        /// As <see cref="Inspect"/> (with a table) or <see cref="Tree"/> (without), but the result is written to
        /// <paramref name="output"/> as it is produced instead of being held in one array. Nothing is written before
        /// every check has passed, so the output is the complete result or nothing. Returns the refusal, or null.
        /// </summary>
        internal static Refusal? WriteTo(Stream archive, ExaminedTypesTable? table, Limits limits, Stream output)
        {
            try
            {
                Execute(archive, table, limits, output);
                return null;
            }
            catch (RefusalException refusal)
            {
                return new Refusal(refusal.Code, refusal.Cause);
            }
        }

        private static InspectionOutcome Run(Stream archive, ExaminedTypesTable? table, Limits limits)
        {
            try
            {
                return InspectionOutcome.Read(Execute(archive, table, limits, null));
            }
            catch (RefusalException refusal)
            {
                return InspectionOutcome.Refused(new Refusal(refusal.Code, refusal.Cause));
            }
        }

        private static byte[] Execute(Stream archive, ExaminedTypesTable? table, Limits limits, Stream? sink)
        {
            // Phase 1 (A-1). One array holds the file, so no more than an array can hold is ever accepted.
            long archiveLimit = Math.Min(limits.ArchiveBytes, (long)Array.MaxLength - 1);
            byte[]? file = ReadStream(archive, archiveLimit, out int length);
            if (length > archiveLimit) throw Refuse.ArchiveTooLarge(archiveLimit);

            // Phases 2 and 3.
            ZipContainer? zip = ZipContainer.Open(file, length, limits);
            List<ZipEntry> entries = zip.Entries;

            // Phase 4: the version entry, found and expanded on its own.
            ZipEntry? version = null;
            foreach (ZipEntry entry in entries)
                if (entry.Name == "version") version = entry;
            if (version == null) throw Refuse.VersionEntryMissing();
            if (version.UncompressedSize != 25) throw Refuse.VersionEntryMalformed(version.UncompressedSize);
            if (!zip.TryExpand(version, out byte[] versionBytes) || versionBytes.Length != 25) throw Refuse.VersionEntryMalformed(25);
            int formatVersion = BinaryPrimitives.ReadInt32LittleEndian(versionBytes);
            if (formatVersion != 2) throw Refuse.FormatVersionUnsupported(formatVersion);

            // Phase 5: every entry in directory order: A-12 from the recorded sizes, then A-10, then A-11.
            long entryLimit = Math.Min(limits.EntryUncompressedBytes, (long)Array.MaxLength);
            long total = 0;
            foreach (ZipEntry entry in entries)
            {
                if (entry.UncompressedSize > entryLimit) throw Refuse.EntryTooLarge(entry.Index, entryLimit);
                total += entry.UncompressedSize;
                if (total > limits.TotalUncompressedBytes) throw Refuse.ArchiveExpandsTooMuch(limits.TotalUncompressedBytes);
                if (!zip.TryExpand(entry, out byte[] bytes)) throw Refuse.ZipIntegrityFailure(entry.Index);
                entry.Sha256 = SHA256.HashData(bytes);
                // Only what later phases read is kept: node entries, the version entry, Plugins.txt.
                if (entry.IsNodeEntry || entry == version || entry.Name == "Plugins.txt") entry.Bytes = bytes;
            }

            byte[] fileHash = SHA256.HashData(file.AsSpan(0, length));
            file = null;
            zip = null;

            // Phase 6: the entry names.
            foreach (ZipEntry entry in entries)
                if (ZipEntry.EndsWithIgnoreCase(entry.Name, ".root") && !entry.IsNodeEntry) throw Refuse.NodeEntryUnlisted(entry.Index);
            ZipEntry? document = null;
            ZipEntry? requirements = null;
            ZipEntry? plugins = null;
            foreach (ZipEntry entry in entries)
            {
                if (entry.Name == "Document.root") document = entry;
                else if (entry.Name == "Requirements.root") requirements = entry;
                else if (entry.Name == "Plugins.txt") plugins = entry;
            }
            if (document == null) throw Refuse.DocumentEntryMissing();

            // Phase 7: each node entry in directory order; the totals run across them.
            var totals = new TreeTotals();
            foreach (ZipEntry entry in entries)
                if (entry.IsNodeEntry) entry.Tree = TreeParser.Parse(entry.Bytes!, limits, totals);

            if (table == null)
            {
                // For tree the size of the output is the one check after the node trees.
                long guess = 64;
                foreach (ZipEntry entry in entries) guess += 160 + (entry.Bytes == null ? 0 : (long)entry.Bytes.Length * 4);
                return Emit(limits, sink, guess, w => WriteTree(w, entries));
            }

            var inspector = new Inspector(table, limits, entries, document, requirements, plugins, totals);
            inspector.Check();
            // For inspect the size of the output is the last check of all.
            return Emit(limits, sink, inspector.OutputGuess, w => inspector.Write(w, fileHash, length, versionBytes));
        }

        /// <summary>
        /// Produces the output under the limit result_bytes. An output that would be longer is refused
        /// (work_limit_exceeded) without ever being held or handed over: into memory it is written through a writer
        /// that stops at the limit; to a stream it is first written through a writer that only counts, then again
        /// to the stream.
        /// </summary>
        private static byte[] Emit(Limits limits, Stream? sink, long guess, Action<CanonWriter> write)
        {
            // One array holds a result, so no output longer than an array is ever accepted, whatever the limit says.
            long limit = Math.Min(limits.ResultBytes, (long)Array.MaxLength);
            if (sink == null)
            {
                var held = new CanonWriter((int)Math.Min(guess, 1 << 24), limit);
                write(held);
                return held.Finish();
            }
            CanonWriter counter = CanonWriter.Counting(limit);
            write(counter);
            counter.Finish();
            var streamed = new CanonWriter(sink);
            write(streamed);
            return streamed.Finish();
        }

        /// <summary>Takes at most <paramref name="limit"/> + 1 bytes from the stream.</summary>
        private static byte[] ReadStream(Stream stream, long limit, out int length)
        {
            int max = (int)(limit + 1);
            long hint = -1;
            if (stream.CanSeek)
            {
                try
                {
                    hint = stream.Length - stream.Position;
                }
                catch (NotSupportedException)
                {
                    hint = -1;
                }
                catch (IOException)
                {
                    hint = -1;
                }
            }

            byte[] buffer = new byte[hint >= 0 ? (int)Math.Min(hint, max) : Math.Min(max, 65536)];
            byte[] one = new byte[1];
            int filled = 0;
            while (true)
            {
                if (filled == buffer.Length)
                {
                    if (filled == max) break;
                    // The buffer is full and more may be taken: ask for one byte before growing.
                    if (stream.Read(one, 0, 1) == 0) break;
                    long larger = Math.Min(max, Math.Max((long)buffer.Length * 2, 4096));
                    Array.Resize(ref buffer, (int)larger);
                    buffer[filled++] = one[0];
                    continue;
                }
                int n = stream.Read(buffer, filled, buffer.Length - filled);
                if (n <= 0) break;
                filled += n;
            }
            length = filled;
            return buffer;
        }

        private static void WriteTree(CanonWriter w, List<ZipEntry> entries)
        {
            w.Raw("{\"entries\":["u8);
            bool first = true;
            foreach (ZipEntry entry in entries)
            {
                if (!first) w.Raw((byte)',');
                first = false;
                if (entry.Kind == EntryKind.Node)
                {
                    w.Raw("{\"kind\":\"node\",\"name\":"u8);
                    w.String(entry.Name);
                    w.Raw(",\"node\":"u8);
                    TreeEmitter.WriteNodeEntry(w, entry.Tree!);
                    w.Raw((byte)'}');
                }
                else
                {
                    w.Raw(entry.Kind == EntryKind.Text ? "{\"kind\":\"text\",\"length\":"u8 : "{\"kind\":\"other\",\"length\":"u8);
                    w.Number(entry.UncompressedSize);
                    w.Raw(",\"name\":"u8);
                    w.String(entry.Name);
                    w.Raw(",\"sha256\":"u8);
                    w.HexString(entry.Sha256);
                    w.Raw((byte)'}');
                }
            }
            w.Raw("]}"u8);
        }
    }
}
