using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Rook.Gh2.Reader
{
    internal enum EntryKind
    {
        Other,
        Node,
        Text,
    }

    /// <summary>One record of the zip directory, as recorded there.</summary>
    internal sealed class ZipEntry
    {
        public int Index;
        public byte[] NameBytes = Array.Empty<byte>();
        public string Name = string.Empty;
        public ushort Flags;
        public ushort Method;
        public uint Crc;
        public uint CompressedSize;
        public uint UncompressedSize;
        public uint LocalOffset;

        // Filled in phase 5. The expanded bytes themselves are not kept: an entry is expanded again when it is needed.
        public byte[] Sha256 = Array.Empty<byte>();

        // Filled in phase 7, for node entries: the number of nodes in the entry.
        public int NodeCount;

        public bool IsNodeEntry => Name == "Document.root" || Name == "Requirements.root";

        /// <summary>
        /// A name reserved for node entries that is not one of the two known ones (format description §1, "Entries"):
        /// it ends in .root or in .data, ASCII case-insensitive. Such an entry is refused whatever it holds.
        /// </summary>
        public bool IsUnlistedNodeEntry =>
            (EndsWithIgnoreCase(Name, ".root") && !IsNodeEntry) || EndsWithIgnoreCase(Name, ".data");

        /// <summary>The kind is decided by the name alone (format description §1, "Entries").</summary>
        public EntryKind Kind
        {
            get
            {
                if (Name == "version") return EntryKind.Other;
                if (IsNodeEntry) return EntryKind.Node;
                if (EndsWithIgnoreCase(Name, ".txt")) return EntryKind.Text;
                return EntryKind.Other;
            }
        }

        public static bool EndsWithIgnoreCase(string name, string lowerSuffix)
        {
            if (name.Length < lowerSuffix.Length) return false;
            int start = name.Length - lowerSuffix.Length;
            for (int i = 0; i < lowerSuffix.Length; i++)
            {
                char c = name[start + i];
                if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                if (c != lowerSuffix[i]) return false;
            }
            return true;
        }
    }

    /// <summary>
    /// The zip container read by the reader's own code: the end record and the directory are checked against the limits
    /// before anything is expanded (format description §1, rules A-2 to A-12).
    /// </summary>
    internal sealed class ZipContainer
    {
        private const int EndRecordSize = 22;
        private const int DirectoryRecordSize = 46;
        private const int LocalRecordSize = 30;

        private readonly byte[] _file;
        private readonly int _length;
        private readonly long _directoryOffset;

        private ZipContainer(byte[] file, int length, long directoryOffset, List<ZipEntry> entries)
        {
            _file = file;
            _length = length;
            _directoryOffset = directoryOffset;
            Entries = entries;
        }

        public List<ZipEntry> Entries { get; }

        private static ushort U16(ReadOnlySpan<byte> d, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(d.Slice(offset, 2));

        private static uint U32(ReadOnlySpan<byte> d, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(d.Slice(offset, 4));

        /// <summary>Phases 2 and 3: the end record, the directory, and each directory record in order.</summary>
        public static ZipContainer Open(byte[] file, int length, Limits limits)
        {
            ReadOnlySpan<byte> d = file.AsSpan(0, length);

            // A-2: the last 22 bytes are the end record; no comment; the directory ends where the end record begins.
            if (length < EndRecordSize) throw Refuse.NotAZip();
            int end = length - EndRecordSize;
            if (U32(d, end) != 0x06054b50u) throw Refuse.NotAZip();
            ushort disk = U16(d, end + 4);
            ushort directoryDisk = U16(d, end + 6);
            ushort entriesOnDisk = U16(d, end + 8);
            ushort entriesTotal = U16(d, end + 10);
            long directorySize = U32(d, end + 12);
            long directoryOffset = U32(d, end + 16);
            ushort commentLength = U16(d, end + 20);
            if (commentLength != 0) throw Refuse.NotAZip();
            if (directoryOffset + directorySize != end) throw Refuse.NotAZip();

            // A-3, A-4: the sizes the end record declares, against the limits.
            if (directorySize > limits.DirectoryBytes) throw Refuse.ZipDirectoryTooLarge(directorySize, limits.DirectoryBytes);
            if (entriesTotal > limits.DeclaredEntries) throw Refuse.TooManyEntries(entriesTotal, limits.DeclaredEntries);
            if (entriesTotal > limits.ActualEntries) throw Refuse.TooManyEntries(entriesTotal, limits.ActualEntries);

            // A-5: one disk, no zip64.
            if (disk != 0 || directoryDisk != 0) throw Refuse.ZipUnsupportedFeature(-1, "multiple disks");
            if (entriesOnDisk != entriesTotal) throw Refuse.ZipUnsupportedFeature(-1, "multiple disks");
            if (end >= 20 && U32(d, end - 20) == 0x07064b50u) throw Refuse.ZipUnsupportedFeature(-1, "zip64");

            // A-6: the directory is exactly that many records.
            var entries = new List<ZipEntry>(entriesTotal);
            int pos = (int)directoryOffset;
            for (int i = 0; i < entriesTotal; i++)
            {
                if (end - pos < DirectoryRecordSize) throw Refuse.NotAZip();
                if (U32(d, pos) != 0x02014b50u) throw Refuse.NotAZip();
                int nameLength = U16(d, pos + 28);
                int extraLength = U16(d, pos + 30);
                int commentLen = U16(d, pos + 32);
                long recordEnd = (long)pos + DirectoryRecordSize + nameLength + extraLength + commentLen;
                if (recordEnd > end) throw Refuse.NotAZip();
                pos = (int)recordEnd;
            }
            if (pos != end) throw Refuse.NotAZip();

            // Phase 3: each record in order: A-7 (features in their order), A-8 (the name), A-9 (against the records before it).
            var seen = new Dictionary<string, int>(StringComparer.Ordinal);
            pos = (int)directoryOffset;
            for (int i = 0; i < entriesTotal; i++)
            {
                ushort versionNeeded = U16(d, pos + 6);
                ushort flags = U16(d, pos + 8);
                ushort method = U16(d, pos + 10);
                uint crc = U32(d, pos + 16);
                uint compressedSize = U32(d, pos + 20);
                uint uncompressedSize = U32(d, pos + 24);
                int nameLength = U16(d, pos + 28);
                int extraLength = U16(d, pos + 30);
                int commentLen = U16(d, pos + 32);
                ushort diskStart = U16(d, pos + 34);
                uint localOffset = U32(d, pos + 42);
                ReadOnlySpan<byte> name = d.Slice(pos + DirectoryRecordSize, nameLength);

                if ((flags & 0x0001) != 0) throw Refuse.ZipUnsupportedFeature(i, "encryption");
                if ((flags & 0x0008) != 0) throw Refuse.ZipUnsupportedFeature(i, "data descriptor");
                if ((flags & ~0x0006) != 0) throw Refuse.ZipUnsupportedFeature(i, "flags");
                if (method != 0 && method != 8) throw Refuse.ZipUnsupportedFeature(i, "compression method");
                if ((versionNeeded & 0xFF) > 20) throw Refuse.ZipUnsupportedFeature(i, "version needed");
                if (extraLength != 0) throw Refuse.ZipUnsupportedFeature(i, "extra field");
                if (commentLen != 0) throw Refuse.ZipUnsupportedFeature(i, "entry comment");
                if (diskStart != 0) throw Refuse.ZipUnsupportedFeature(i, "multiple disks");

                if (!IsSafeName(name)) throw Refuse.EntryNameUnsafe(i);

                string text = Encoding.ASCII.GetString(name);
                string folded = Fold(text);
                if (seen.TryGetValue(folded, out int earlier)) throw Refuse.EntryNameDuplicate(earlier, i);
                seen.Add(folded, i);

                entries.Add(new ZipEntry
                {
                    Index = i,
                    NameBytes = name.ToArray(),
                    Name = text,
                    Flags = flags,
                    Method = method,
                    Crc = crc,
                    CompressedSize = compressedSize,
                    UncompressedSize = uncompressedSize,
                    LocalOffset = localOffset,
                });
                pos += DirectoryRecordSize + nameLength + extraLength + commentLen;
            }

            return new ZipContainer(file, length, directoryOffset, entries);
        }

        /// <summary>A-8: one or more bytes 20 to 7e; not absolute, no drive, no segment "..".</summary>
        private static bool IsSafeName(ReadOnlySpan<byte> name)
        {
            if (name.Length == 0) return false;
            foreach (byte b in name)
                if (b < 0x20 || b > 0x7e) return false;
            if (name[0] == (byte)'/' || name[0] == (byte)'\\') return false;
            if (name.Length >= 2 && name[1] == (byte)':') return false;
            int segmentStart = 0;
            for (int i = 0; i <= name.Length; i++)
            {
                if (i < name.Length && name[i] != (byte)'/' && name[i] != (byte)'\\') continue;
                if (i - segmentStart == 2 && name[segmentStart] == (byte)'.' && name[segmentStart + 1] == (byte)'.') return false;
                segmentStart = i + 1;
            }
            return true;
        }

        /// <summary>A-9: names are compared after replacing \ by / and ASCII-lower-casing.</summary>
        private static string Fold(string name)
        {
            var chars = new char[name.Length];
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '\\') c = '/';
                else if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
                chars[i] = c;
            }
            return new string(chars);
        }

        /// <summary>
        /// A-10 and A-11 for one entry: the local record matches the directory record and lies before the directory;
        /// expanding yields exactly the recorded size, uses exactly the recorded compressed size and has the recorded CRC.
        /// The recorded uncompressed size must already have been checked against the limits. The bytes are written
        /// to the beginning of <paramref name="buffer"/>, which is at least as long as the recorded uncompressed size.
        /// </summary>
        public bool TryExpand(ZipEntry entry, byte[] buffer)
        {
            ReadOnlySpan<byte> d = _file.AsSpan(0, _length);

            // A-10
            long local = entry.LocalOffset;
            if (local + LocalRecordSize > _length) return false;
            int at = (int)local;
            if (U32(d, at) != 0x04034b50u) return false;
            if (U16(d, at + 6) != entry.Flags) return false;
            if (U16(d, at + 8) != entry.Method) return false;
            if (U32(d, at + 14) != entry.Crc) return false;
            if (U32(d, at + 18) != entry.CompressedSize) return false;
            if (U32(d, at + 22) != entry.UncompressedSize) return false;
            int nameLength = U16(d, at + 26);
            int extraLength = U16(d, at + 28);
            if (extraLength != 0) return false;
            if (nameLength != entry.NameBytes.Length) return false;
            long dataStart = local + LocalRecordSize + nameLength;
            if (dataStart > _length) return false;
            if (!d.Slice(at + LocalRecordSize, nameLength).SequenceEqual(entry.NameBytes)) return false;
            long dataEnd = dataStart + entry.CompressedSize;
            if (dataEnd > _directoryOffset) return false;

            // A-11
            ReadOnlySpan<byte> compressed = d.Slice((int)dataStart, (int)entry.CompressedSize);
            if (entry.UncompressedSize > (uint)Array.MaxLength) return false;
            int size = (int)entry.UncompressedSize;
            if (buffer.Length < size) throw new ArgumentException("the buffer is shorter than the entry", nameof(buffer));
            Span<byte> result = buffer.AsSpan(0, size);
            if (entry.Method == 0)
            {
                if (entry.CompressedSize != entry.UncompressedSize) return false;
                compressed.CopyTo(result);
            }
            else
            {
                if (!Inflater.TryInflate(compressed, result, out int consumed, out int produced)) return false;
                if (consumed != compressed.Length || produced != size) return false;
            }
            return Crc32.Compute(result) == entry.Crc;
        }
    }
}
