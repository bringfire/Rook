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
            return Run(archive, table, limits, null);
        }

        /// <summary>
        /// Inspection overload with an optional aggregate expanded-work cap (<c>nodes + elements + items + objects</c>).
        /// </summary>
        public static InspectionOutcome Inspect(Stream archive, ExaminedTypesTable table, Limits limits, long? maxExpandedWork)
        {
            if (archive == null) throw new ArgumentNullException(nameof(archive));
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            return Run(archive, table, limits, maxExpandedWork);
        }

        /// <summary>
        /// Runs every R1 phase (1–10 + manifests) and returns deterministic canonical topology JSON
        /// (<c>schema: "rook.gh2.topology/1"</c>) without executing any plugin code.
        /// </summary>
        public static InspectionOutcome ExtractTopology(Stream archive, ExaminedTypesTable table, Limits limits)
        {
            if (archive == null) throw new ArgumentNullException(nameof(archive));
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            return RunTopology(archive, table, limits, null);
        }

        /// <summary>
        /// Topology extraction overload with an optional aggregate expanded-work cap.
        /// </summary>
        public static InspectionOutcome ExtractTopology(Stream archive, ExaminedTypesTable table, Limits limits, long? maxExpandedWork)
        {
            if (archive == null) throw new ArgumentNullException(nameof(archive));
            if (table == null) throw new ArgumentNullException(nameof(table));
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            return RunTopology(archive, table, limits, maxExpandedWork);
        }

        internal static Refusal? WriteTopologyTo(Stream archive, ExaminedTypesTable table, Limits limits, Stream output)
        {
            try
            {
                ExecuteTopology(archive, table, limits, output);
                return null;
            }
            catch (RefusalException refusal)
            {
                return new Refusal(refusal.Code, refusal.Cause);
            }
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

        private static InspectionOutcome Run(Stream archive, ExaminedTypesTable? table, Limits limits, long? maxExpandedWork = null)
        {
            try
            {
                return InspectionOutcome.Read(Execute(archive, table, limits, null, maxExpandedWork));
            }
            catch (RefusalException refusal)
            {
                return InspectionOutcome.Refused(new Refusal(refusal.Code, refusal.Cause));
            }
        }

        /// <summary>
        /// All phases, in the order of the format description. What is held at any time is bounded by the limits and
        /// not by what the file makes of them: the file's bytes (taken once), one buffer as long as the largest entry
        /// in which every entry is expanded in its turn, the table of one node entry, and the output or the parts
        /// of it that are already made, never more than the output may be long.
        ///
        /// An entry's expanded bytes are at hand only while that buffer holds them, so what later phases have to say
        /// about an entry is found out then, ahead of its turn: a refusal found that way is kept and raised when its
        /// phase is reached, if no earlier check has refused the file by then. The order of refusals is therefore
        /// that of the format description, whatever the order of the work.
        /// </summary>
        private static InspectionOutcome RunTopology(Stream archive, ExaminedTypesTable table, Limits limits, long? maxExpandedWork = null)
        {
            try
            {
                return InspectionOutcome.Read(ExecuteTopology(archive, table, limits, null, maxExpandedWork));
            }
            catch (RefusalException refusal)
            {
                return InspectionOutcome.Refused(new Refusal(refusal.Code, refusal.Cause));
            }
        }

        private static byte[] ExecuteTopology(Stream archive, ExaminedTypesTable table, Limits limits, Stream? sink, long? maxExpandedWork = null)
        {
            long resultLimit = Math.Min(limits.ResultBytes, (long)Array.MaxLength);

            ReadArchive(archive, inspect: true, limits, sink, resultLimit, out ArchiveRead? read);
            if (read!.FileLength >= LargeArchive) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            NodeTable document = TreeParser.Parse(read.Buffer, (int)read.Document.UncompressedSize, limits, new TreeTotals(), read.Document.NodeCount);
            var inspector = new Inspector(table, limits, read.Entries, document, read.Totals, read.Requirements, read.Plugins, maxExpandedWork);
            inspector.CheckDocuments();
            if (read.Requirements?.Refusal != null) throw read.Requirements.Refusal;
            if (read.Plugins?.Refusal != null) throw read.Plugins.Refusal;
            inspector.CheckWork();
            if (read.ResultTooLong) throw Refuse.WorkLimitExceeded("result_bytes", resultLimit);

            var extractor = new TopologyExtractor(inspector, read.FileHash, read.FileLength);
            return Emit(resultLimit, sink, w => extractor.Write(w));
        }

        private static byte[] Execute(Stream archive, ExaminedTypesTable? table, Limits limits, Stream? sink, long? maxExpandedWork = null)
        {
            // One array holds a result, so no output longer than an array is ever accepted, whatever the limit says.
            long resultLimit = Math.Min(limits.ResultBytes, (long)Array.MaxLength);

            // The file's bytes live in ReadArchive and nowhere else: when it returns they can be let go, whatever
            // the runtime keeps reachable from a method that is still running.
            byte[]? tree = ReadArchive(archive, table != null, limits, sink, resultLimit, out ArchiveRead? read);
            if (read == null) return tree!;

            // A large file's bytes are given back before the document's table is made, not whenever the runtime
            // would get to it: under a memory ceiling the two together may be more than there is.
            if (read.FileLength >= LargeArchive) GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            NodeTable document = TreeParser.Parse(read.Buffer, (int)read.Document.UncompressedSize, limits, new TreeTotals(), read.Document.NodeCount);
            var inspector = new Inspector(table!, limits, read.Entries, document, read.Totals, read.Requirements, read.Plugins, maxExpandedWork);
            inspector.CheckDocuments();                                                   // phase 8
            if (read.Requirements?.Refusal != null) throw read.Requirements.Refusal;      // phase 9
            if (read.Plugins?.Refusal != null) throw read.Plugins.Refusal;
            inspector.CheckWork();                                                        // phase 10
            // For inspect the size of the output is the last check of all.
            if (read.ResultTooLong) throw Refuse.WorkLimitExceeded("result_bytes", resultLimit);
            return Emit(resultLimit, sink, w => inspector.Write(w, read.FileHash, read.FileLength, read.VersionBytes));
        }

        /// <summary>From this length on, a file's bytes are collected as soon as they are no longer needed (16 MiB).</summary>
        private const int LargeArchive = 16 * 1024 * 1024;

        /// <summary>What phases 1 to 7 leave for the inspection: no byte of the file itself.</summary>
        private sealed class ArchiveRead
        {
            public List<ZipEntry> Entries = new List<ZipEntry>();
            public byte[] Buffer = Array.Empty<byte>();     // holds Document.root, expanded
            public ZipEntry Document = new ZipEntry();
            public TreeTotals Totals = new TreeTotals();    // of all node entries
            public ManifestPart? Requirements;              // phase 9, done ahead of its turn
            public ManifestPart? Plugins;
            public bool ResultTooLong;                      // the manifests' arrays alone pass result_bytes
            public byte[] FileHash = Array.Empty<byte>();
            public int FileLength;
            public byte[] VersionBytes = Array.Empty<byte>();
        }

        /// <summary>
        /// Phases 1 to 7. For tree (<paramref name="inspect"/> false) also the output, which is returned. For inspect
        /// the document's bytes are left in the buffer and <paramref name="read"/> says what was found.
        /// </summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static byte[]? ReadArchive(Stream archive, bool inspect, Limits limits, Stream? sink, long resultLimit, out ArchiveRead? read)
        {
            read = null;

            // Phase 1 (A-1). One array holds the file, so no more than an array can hold is ever accepted.
            // The file's bytes are taken here, once; everything below, the file's hash included, is of these bytes.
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
            byte[] versionBytes = new byte[25];
            if (!zip.TryExpand(version, versionBytes)) throw Refuse.VersionEntryMalformed(25);
            int formatVersion = BinaryPrimitives.ReadInt32LittleEndian(versionBytes);
            if (formatVersion != 2) throw Refuse.FormatVersionUnsupported(formatVersion);

            // Phase 5: every entry in directory order: A-12 from the recorded sizes, then A-10, then A-11.
            long entryLimit = Math.Min(limits.EntryUncompressedBytes, (long)Array.MaxLength);
            int largest = 0;
            foreach (ZipEntry entry in entries)
                if (entry.UncompressedSize <= entryLimit) largest = Math.Max(largest, (int)entry.UncompressedSize);
            byte[]? buffer = null;      // every entry is expanded into this one buffer
            ZipEntry? held = null;      // the entry whose bytes the buffer holds

            var totals = new TreeTotals();
            RefusalException? treeRefusal = null;       // phase 7, found ahead of its turn
            RefusalException? outputRefusal = null;     // tree: result_bytes, found ahead of its turn
            CanonWriter? counter = inspect ? null : CanonWriter.Counting(resultLimit);
            ManifestPart? requirements = null;          // inspect: phase 9, done ahead of its turn
            ManifestPart? plugins = null;
            bool resultTooLong = false;                 // inspect: the manifests' arrays alone pass result_bytes

            long total = 0;
            foreach (ZipEntry entry in entries)
            {
                if (entry.UncompressedSize > entryLimit) throw Refuse.EntryTooLarge(entry.Index, entryLimit);
                total += entry.UncompressedSize;
                if (total > limits.TotalUncompressedBytes) throw Refuse.ArchiveExpandsTooMuch(limits.TotalUncompressedBytes);
                buffer ??= new byte[largest];
                held = null;
                if (!zip.TryExpand(entry, buffer)) throw Refuse.ZipIntegrityFailure(entry.Index);
                held = entry;
                int size = (int)entry.UncompressedSize;
                entry.Sha256 = SHA256.HashData(buffer.AsSpan(0, size));

                // Ahead of their turn, while the entry's bytes are at hand. Phase 7 goes entry by entry in directory
                // order and its totals run across the node entries: once it has refused, nothing after it is looked at.
                if (treeRefusal != null) continue;
                if (entry.IsNodeEntry)
                {
                    try
                    {
                        entry.NodeCount = TreeParser.Validate(buffer, size, limits, totals);
                    }
                    catch (RefusalException refusal)
                    {
                        treeRefusal = refusal;
                        continue;
                    }
                }

                if (!inspect)
                {
                    // tree: the length of the output is the one check after the node trees. It is counted here.
                    if (counter == null) continue;
                    try
                    {
                        WriteTreeEntry(counter, entry, buffer, size);
                    }
                    catch (RefusalException refusal)
                    {
                        outputRefusal = refusal;
                        counter = null;
                    }
                }
                else if (entry.Name == "Requirements.root" || entry.Name == "Plugins.txt")
                {
                    // inspect: phase 9. The two arrays together may not be longer than the result may be.
                    long room = resultTooLong ? -1 : resultLimit - (requirements?.Length ?? 0) - (plugins?.Length ?? 0);
                    ManifestPart part = entry.Name == "Plugins.txt"
                        ? Manifests.PluginsTxt(buffer.AsSpan(0, size), room)
                        : Manifests.Requirements(buffer, size, room);
                    if (entry.Name == "Plugins.txt") plugins = part; else requirements = part;
                    if (part.TooLong && !resultTooLong)
                    {
                        resultTooLong = true;
                        requirements?.Drop();
                        plugins?.Drop();
                    }
                }
            }
            if (counter != null)
            {
                try
                {
                    counter.Raw("]}"u8);
                }
                catch (RefusalException refusal)
                {
                    outputRefusal = refusal;
                    counter = null;
                }
            }

            // Phase 6: the entry names.
            foreach (ZipEntry entry in entries)
                if (entry.IsUnlistedNodeEntry) throw Refuse.NodeEntryUnlisted(entry.Index);
            ZipEntry? document = null;
            foreach (ZipEntry entry in entries)
                if (entry.Name == "Document.root") document = entry;
            if (document == null) throw Refuse.DocumentEntryMissing();

            // Phase 7: each node entry in directory order; the totals run across them.
            if (treeRefusal != null) throw treeRefusal;

            if (!inspect)
            {
                // For tree the size of the output is the one check after the node trees.
                if (outputRefusal != null) throw outputRefusal;
                var w = sink == null ? new CanonWriter((int)counter!.Total, resultLimit) : new CanonWriter(sink);
                foreach (ZipEntry entry in entries)
                {
                    if (entry.IsNodeEntry && held != entry)
                    {
                        held = null;
                        if (!zip.TryExpand(entry, buffer!)) throw Refuse.ZipIntegrityFailure(entry.Index);
                        held = entry;
                    }
                    WriteTreeEntry(w, entry, buffer!, (int)entry.UncompressedSize);
                }
                w.Raw("]}"u8);
                return w.Finish();
            }

            // Phase 8 reads the document: its bytes once more, and then the file's own bytes are not needed again.
            // The file's hash is of the bytes that were read above, and of no others.
            if (held != document && !zip.TryExpand(document, buffer!)) throw Refuse.ZipIntegrityFailure(document.Index);
            read = new ArchiveRead
            {
                Entries = entries,
                Buffer = buffer!,
                Document = document,
                Totals = totals,
                Requirements = requirements,
                Plugins = plugins,
                ResultTooLong = resultTooLong,
                FileHash = SHA256.HashData(file.AsSpan(0, length)),
                FileLength = length,
                VersionBytes = versionBytes,
            };
            return null;
        }

        /// <summary>
        /// Produces the output under the limit result_bytes. An output that would be longer is refused
        /// (work_limit_exceeded) without ever being held or handed over: it is first written through a writer that
        /// only counts, then again into an array of exactly its length, or to the stream.
        /// </summary>
        private static byte[] Emit(long limit, Stream? sink, Action<CanonWriter> write)
        {
            CanonWriter counter = CanonWriter.Counting(limit);
            write(counter);
            var output = sink == null ? new CanonWriter((int)counter.Total, limit) : new CanonWriter(sink);
            write(output);
            return output.Finish();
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

        /// <summary>
        /// One element of the tree form's "entries", preceded by what stands before it: the opening of the output
        /// for the first entry, a comma for the others. For a node entry the buffer holds its bytes.
        /// </summary>
        private static void WriteTreeEntry(CanonWriter w, ZipEntry entry, byte[] buffer, int size)
        {
            if (entry.Index == 0) w.Raw("{\"entries\":["u8); else w.Raw((byte)',');
            if (entry.Kind == EntryKind.Node)
            {
                w.Raw("{\"kind\":\"node\",\"name\":"u8);
                w.String(entry.Name);
                w.Raw(",\"node\":"u8);
                TreeEmitter.WriteNodeEntry(w, buffer, size);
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
        }    }
}
