using System;
using System.Buffers.Binary;

namespace Rook.Gh2.Reader
{
    /// <summary>
    /// One node of a parsed node entry: where it is in the entry's bytes, and where its subtree ends in the table.
    /// Twenty bytes a node: what the entry's bytes say themselves (the name, the index, the counts) is read from them.
    /// </summary>
    internal struct NodeRec
    {
        public int Start;        // offset of the marker
        public int NameEnd;      // offset after the name: the index (4 bytes), the flag, the item count, the child count
        public int Next;         // table index after this node's subtree; the first child, if any, is at this node's index + 1
        public int ItemsBefore;  // items of the nodes before this one in the entry
        public int ElementsBefore; // array elements of the nodes before this one in the entry
    }

    /// <summary>Running totals across all node entries of a file, in directory order (format description §3.6).</summary>
    internal sealed class TreeTotals
    {
        public long Nodes;
        public long Items;
        public long Elements;
    }

    /// <summary>
    /// A node entry that passed phase 7: its bytes and its nodes in file order (a node, then its children).
    /// The bytes are the first <see cref="Length"/> of <see cref="Data"/>, which may be a longer buffer.
    /// </summary>
    internal sealed class NodeTable
    {
        public readonly byte[] Data;
        public readonly int Length;
        public NodeRec[] Nodes;
        public int Count;
        public int TotalItems;
        public int TotalElements;

        /// <param name="nodes">The number of nodes the entry holds when it is known, so that the table is made once.</param>
        public NodeTable(byte[] data, int length, int nodes = 16)
        {
            Data = data;
            Length = length;
            Nodes = new NodeRec[Math.Max(nodes, 1)];
        }

        public int Add()
        {
            if (Count == Nodes.Length) Array.Resize(ref Nodes, Nodes.Length * 2);
            return Count++;
        }

        public ReadOnlySpan<byte> Name(int node)
        {
            int pos = Nodes[node].Start + 1;
            int length = Wire.ReadLength(Data, ref pos);
            return Data.AsSpan(pos, length);
        }

        /// <summary>The node's index; -1 when it has none.</summary>
        public int Index(int node) => Wire.Int32(Data, Nodes[node].NameEnd);

        public int ItemCount(int node) => Wire.Int32(Data, Nodes[node].NameEnd + 5);

        public int ChildCount(int node) => Wire.Int32(Data, Nodes[node].NameEnd + 9);

        /// <summary>The table index after the node's subtree.</summary>
        public int Next(int node) => Nodes[node].Next;

        /// <summary>The offset of the node's marker.</summary>
        public int Start(int node) => Nodes[node].Start;

        /// <summary>The offset after the node's last child: where the node after its subtree begins, or the entry ends.</summary>
        public int End(int node)
        {
            int next = Nodes[node].Next;
            return next == Count ? Length : Nodes[next].Start;
        }

        public bool NameIs(int node, ReadOnlySpan<byte> name) => Name(node).SequenceEqual(name);

        public int ItemsBefore(int node) => node == Count ? TotalItems : Nodes[node].ItemsBefore;

        public int ElementsBefore(int node) => node == Count ? TotalElements : Nodes[node].ElementsBefore;

        public ItemReader Items(int node) => new ItemReader(Data, Nodes[node].NameEnd + 13, ItemCount(node));
    }

    /// <summary>The stored forms shared by the parser and by the code that reads a parsed entry again.</summary>
    internal static class Wire
    {
        public const int Boolean = 1;
        public const int Byte = 2;
        public const int Integer32 = 4;
        public const int DateTime64 = 64;
        public const int Guid128 = 128;
        public const int Float32 = 512;
        public const int Float64 = 1024;
        public const int Decimal96 = 2048;
        public const int Complex128 = 4096;
        public const int Version = 8192;
        public const int String = 16384;
        public const int FilePath = 65536;

        /// <summary>The stored size of a single value of a fixed-size type; 0 for String, FilePath and unknown codes.</summary>
        public static int FixedSize(int code)
        {
            switch (code)
            {
                case Boolean:
                case Byte:
                    return 1;
                case Integer32:
                case Float32:
                    return 4;
                case DateTime64:
                case Float64:
                    return 8;
                case Guid128:
                case Decimal96:
                case Complex128:
                case Version:
                    return 16;
                default:
                    return 0;
            }
        }

        /// <summary>True for the codes a file of Grasshopper 2 shows, single or as an array (format description §3.4).</summary>
        public static bool IsSupported(int storedCode)
        {
            switch (storedCode)
            {
                case Boolean:
                case Byte:
                case Integer32:
                case DateTime64:
                case Guid128:
                case Float32:
                case Float64:
                case Decimal96:
                case Complex128:
                case Version:
                case String:
                case FilePath:
                case -Boolean:
                case -Byte:
                case -Integer32:
                case -Guid128:
                case -Float32:
                case -Float64:
                case -String:
                    return true;
                default:
                    return false;
            }
        }

        public static int Int32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset, 4));

        /// <summary>Reads a length of an entry that already passed phase 7.</summary>
        public static int ReadLength(ReadOnlySpan<byte> data, ref int pos)
        {
            uint value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = data[pos++];
                value |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return (int)value;
            }
        }

        /// <summary>Skips a text of an entry that already passed phase 7.</summary>
        public static void SkipText(ReadOnlySpan<byte> data, ref int pos)
        {
            int length = ReadLength(data, ref pos);
            pos += length;
        }

        /// <summary>The offset after a single value that begins at <paramref name="pos"/>, in an entry that already passed phase 7.</summary>
        public static int SkipSingle(ReadOnlySpan<byte> data, int pos, int code)
        {
            int size = FixedSize(code);
            if (size != 0) return pos + size;
            if (code == String)
            {
                SkipText(data, ref pos);
                return pos;
            }
            // FilePath: two forms, each a flag and, when present, folders, file name and extension.
            for (int form = 0; form < 2; form++)
            {
                if (data[pos++] == 0) continue;
                int folders = Int32(data, pos);
                pos += 4;
                for (int i = 0; i < folders + 2; i++) SkipText(data, ref pos);
            }
            return pos;
        }

        /// <summary>The offset after the elements of an array that begin at <paramref name="pos"/>.</summary>
        public static int SkipElements(ReadOnlySpan<byte> data, int pos, int code, int count)
        {
            int size = FixedSize(code);
            if (size != 0) return pos + count * size;
            for (int i = 0; i < count; i++) SkipText(data, ref pos);
            return pos;
        }

        public static bool IsValidUtf8(ReadOnlySpan<byte> s)
        {
            int i = 0;
            int n = s.Length;
            while (i < n)
            {
                byte b = s[i];
                if (b < 0x80)
                {
                    i++;
                }
                else if (b < 0xC2)
                {
                    return false;
                }
                else if (b < 0xE0)
                {
                    if (n - i < 2 || (s[i + 1] & 0xC0) != 0x80) return false;
                    i += 2;
                }
                else if (b < 0xF0)
                {
                    if (n - i < 3) return false;
                    byte b1 = s[i + 1];
                    if ((b1 & 0xC0) != 0x80 || (s[i + 2] & 0xC0) != 0x80) return false;
                    if (b == 0xE0 && b1 < 0xA0) return false;   // overlong
                    if (b == 0xED && b1 >= 0xA0) return false;  // surrogates
                    i += 3;
                }
                else if (b < 0xF5)
                {
                    if (n - i < 4) return false;
                    byte b1 = s[i + 1];
                    if ((b1 & 0xC0) != 0x80 || (s[i + 2] & 0xC0) != 0x80 || (s[i + 3] & 0xC0) != 0x80) return false;
                    if (b == 0xF0 && b1 < 0x90) return false;   // overlong
                    if (b == 0xF4 && b1 >= 0x90) return false;  // above U+10FFFF
                    i += 4;
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>Order of names: byte for byte, a shorter name before a longer one that begins with it; then the index.</summary>
        public static int CompareNameIndex(ReadOnlySpan<byte> nameA, int indexA, ReadOnlySpan<byte> nameB, int indexB)
        {
            int c = nameA.SequenceCompareTo(nameB);
            if (c != 0) return c;
            return indexA.CompareTo(indexB);
        }
    }

    /// <summary>The head of a node of an entry that already passed phase 7, for code that walks the entry without a table.</summary>
    internal struct NodeHead
    {
        public int NameOff;
        public int NameLen;
        public int Index;
        public int ItemCount;
        public int ChildCount;

        /// <summary>Reads the head of the node at <paramref name="pos"/> and moves to its first item.</summary>
        public static NodeHead Read(ReadOnlySpan<byte> data, ref int pos)
        {
            NodeHead head = default;
            pos++;                                   // the marker
            head.NameLen = Wire.ReadLength(data, ref pos);
            head.NameOff = pos;
            pos += head.NameLen;
            head.Index = Wire.Int32(data, pos);
            pos += 5;                                // the index and the flag
            head.ItemCount = Wire.Int32(data, pos);
            head.ChildCount = Wire.Int32(data, pos + 4);
            pos += 8;
            return head;
        }
    }

    /// <summary>Walks the items of one node of an entry that already passed phase 7. Nothing is checked here again.</summary>
    internal ref struct ItemReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private int _pos;
        private int _left;

        public int NameOff;
        public int NameLen;
        public int Index;

        /// <summary>The type code as stored: negative for an array.</summary>
        public int Code;

        /// <summary>The element count of an array; -1 for a single value.</summary>
        public int Count;

        /// <summary>Where the value begins; for an array, where its elements begin (after the count).</summary>
        public int ValueOff;

        public int ValueEnd;

        public ItemReader(byte[] data, int itemsStart, int itemCount)
        {
            _data = data;
            _pos = itemsStart;
            _left = itemCount;
            NameOff = 0;
            NameLen = 0;
            Index = -1;
            Code = 0;
            Count = -1;
            ValueOff = 0;
            ValueEnd = 0;
        }

        /// <summary>The offset after the items read so far: after the last one, where the node's first child begins.</summary>
        public int Position => _pos;

        public ReadOnlySpan<byte> Name => _data.Slice(NameOff, NameLen);

        public ReadOnlySpan<byte> Value => _data.Slice(ValueOff, ValueEnd - ValueOff);

        public bool NameIs(ReadOnlySpan<byte> name) => Name.SequenceEqual(name);

        public bool MoveNext()
        {
            if (_left == 0) return false;
            _left--;
            NameLen = Wire.ReadLength(_data, ref _pos);
            NameOff = _pos;
            _pos += NameLen;
            Index = Wire.Int32(_data, _pos);
            Code = Wire.Int32(_data, _pos + 4);
            _pos += 8;
            if (Code >= 0)
            {
                Count = -1;
                ValueOff = _pos;
                ValueEnd = Wire.SkipSingle(_data, _pos, Code);
            }
            else
            {
                Count = Wire.Int32(_data, _pos);
                _pos += 4;
                ValueOff = _pos;
                ValueEnd = Wire.SkipElements(_data, _pos, -Code, Count);
            }
            _pos = ValueEnd;
            return true;
        }
    }

    /// <summary>
    /// Phase 7: reads one node entry in byte order with the checks of format description §3.6, in that order,
    /// and, when a table is asked for, records where each node is. It keeps no more than one small frame per level
    /// of nesting; without a table it keeps nothing else, whatever the entry holds.
    /// </summary>
    internal sealed class TreeParser
    {
        private struct Frame
        {
            public int Node;         // the node's place in the table; -1 without a table
            public int ChildrenLeft;
            public bool HasPrevious;
            public int PreviousNameOff;
            public int PreviousNameLen;
            public int PreviousIndex;
        }

        private readonly byte[] _d;
        private readonly int _len;
        private readonly Limits _limits;
        private readonly TreeTotals _totals;
        private readonly NodeTable? _table;
        private int _pos;
        private int _nodes;
        private int _entryItems;
        private int _entryElements;

        private TreeParser(byte[] data, int length, Limits limits, TreeTotals totals, NodeTable? table)
        {
            _d = data;
            _len = length;
            _limits = limits;
            _totals = totals;
            _table = table;
        }

        /// <summary>Phase 7 for the first <paramref name="length"/> bytes of <paramref name="data"/>, with a table of its nodes.</summary>
        public static NodeTable Parse(byte[] data, int length, Limits limits, TreeTotals totals, int nodes = 16)
        {
            var table = new NodeTable(data, length, nodes);
            new TreeParser(data, length, limits, totals, table).Run();
            return table;
        }

        public static NodeTable Parse(byte[] data, Limits limits, TreeTotals totals) => Parse(data, data.Length, limits, totals);

        /// <summary>Phase 7 for the first <paramref name="length"/> bytes of <paramref name="data"/>; returns the number of nodes and keeps nothing.</summary>
        public static int Validate(byte[] data, int length, Limits limits, TreeTotals totals)
        {
            var parser = new TreeParser(data, length, limits, totals, null);
            parser.Run();
            return parser._nodes;
        }

        private void Run()
        {
            var stack = new Frame[16];
            int depth = 0;

            // The root is depth 1 and counts as one node.
            if (1 > _limits.NodeDepth) throw Refuse.TreeTooDeep(_limits.NodeDepth);
            _totals.Nodes += 1;
            var none = default(Frame);
            int root = ReadNode(ref none, isChild: false, out int rootChildren);
            stack[depth++] = new Frame { Node = root, ChildrenLeft = rootChildren };

            while (depth > 0)
            {
                ref Frame top = ref stack[depth - 1];
                if (top.ChildrenLeft == 0)
                {
                    if (_table != null) _table.Nodes[top.Node].Next = _table.Count;
                    depth--;
                    continue;
                }
                top.ChildrenLeft--;
                // A child of a node at depth d is at depth d + 1: refused before any of its bytes is read.
                if ((long)depth + 1 > _limits.NodeDepth) throw Refuse.TreeTooDeep(_limits.NodeDepth);
                int child = ReadNode(ref top, isChild: true, out int children);
                if (depth == stack.Length) Array.Resize(ref stack, stack.Length * 2);
                stack[depth++] = new Frame { Node = child, ChildrenLeft = children };
            }

            if (_pos < _len) throw Refuse.TreeTrailingBytes(_len - _pos);
            if (_table != null)
            {
                _table.TotalItems = _entryItems;
                _table.TotalElements = _entryElements;
            }
        }

        private int ReadNode(ref Frame parent, bool isChild, out int childCount)
        {
            int start = _pos;
            if (_pos >= _len) throw Refuse.TreeTruncated(_pos);
            if (_d[_pos] != 0x02) throw Refuse.TreeMalformed(_pos);
            _pos++;

            ReadText(out int nameOff, out int nameLen);

            int indexOff = _pos;
            int index = ReadInt32();
            if (index < -1) throw Refuse.TreeMalformed(indexOff);

            if (isChild)
            {
                if (parent.HasPrevious)
                {
                    int order = Wire.CompareNameIndex(
                        _d.AsSpan(parent.PreviousNameOff, parent.PreviousNameLen), parent.PreviousIndex,
                        _d.AsSpan(nameOff, nameLen), index);
                    if (order == 0) throw Refuse.DuplicateNameIndex(start);
                    if (order > 0) throw Refuse.TreeMalformed(start);
                }
                parent.HasPrevious = true;
                parent.PreviousNameOff = nameOff;
                parent.PreviousNameLen = nameLen;
                parent.PreviousIndex = index;
            }

            if (_pos >= _len) throw Refuse.TreeTruncated(_pos);
            if (_d[_pos] != 0x00) throw Refuse.TreeMalformed(_pos);
            _pos++;

            int itemCountOff = _pos;
            int itemCount = ReadInt32();
            if (itemCount < 0) throw Refuse.TreeMalformed(itemCountOff);
            if (_totals.Items + itemCount > _limits.TotalItems) throw Refuse.TreeTooManyItems(_limits.TotalItems);
            if (itemCount > _len - _pos) throw Refuse.CountOutOfRange(itemCount, itemCountOff);
            _totals.Items += itemCount;

            int childCountOff = _pos;
            childCount = ReadInt32();
            if (childCount < 0) throw Refuse.TreeMalformed(childCountOff);
            if (_totals.Nodes + childCount > _limits.TotalNodes) throw Refuse.TreeTooManyNodes(_limits.TotalNodes);
            if (childCount > _len - _pos) throw Refuse.CountOutOfRange(childCount, childCountOff);
            _totals.Nodes += childCount;

            _nodes++;
            int node = -1;
            if (_table != null)
            {
                node = _table.Add();
                ref NodeRec rec = ref _table.Nodes[node];
                rec.Start = start;
                rec.NameEnd = indexOff;
                rec.Next = 0;
                rec.ItemsBefore = _entryItems;
                rec.ElementsBefore = _entryElements;
            }

            bool hasPrevious = false;
            int previousOff = 0, previousLen = 0, previousIndex = 0;
            for (int i = 0; i < itemCount; i++)
            {
                int itemStart = _pos;
                ReadText(out int itemNameOff, out int itemNameLen);
                int itemIndexOff = _pos;
                int itemIndex = ReadInt32();
                if (itemIndex < -1) throw Refuse.TreeMalformed(itemIndexOff);
                if (hasPrevious)
                {
                    int order = Wire.CompareNameIndex(
                        _d.AsSpan(previousOff, previousLen), previousIndex,
                        _d.AsSpan(itemNameOff, itemNameLen), itemIndex);
                    if (order == 0) throw Refuse.DuplicateNameIndex(itemStart);
                    if (order > 0) throw Refuse.TreeMalformed(itemStart);
                }
                hasPrevious = true;
                previousOff = itemNameOff;
                previousLen = itemNameLen;
                previousIndex = itemIndex;

                int codeOff = _pos;
                int code = ReadInt32();
                if (!Wire.IsSupported(code)) throw Refuse.ValueTypeUnsupported(code, codeOff);
                if (code >= 0) ReadSingle(code);
                else ReadArray(-code);
            }
            _entryItems += itemCount;
            return node;
        }

        private int ReadInt32()
        {
            if (_len - _pos < 4) throw Refuse.TreeTruncated(_pos);
            int value = BinaryPrimitives.ReadInt32LittleEndian(_d.AsSpan(_pos, 4));
            _pos += 4;
            return value;
        }

        /// <summary>A text: its length, the limit, the bytes that remain, then UTF-8 (format description §3.6, point 3).</summary>
        private void ReadText(out int offset, out int length)
        {
            int lengthOff = _pos;
            uint value = 0;
            for (int i = 0; ; i++)
            {
                if (_pos >= _len) throw Refuse.TreeTruncated(lengthOff);
                byte b = _d[_pos++];
                // At most five bytes; the fifth is at most 07.
                if (i == 4 && b > 0x07) throw Refuse.TreeMalformed(lengthOff);
                value |= (uint)(b & 0x7F) << (7 * i);
                if ((b & 0x80) == 0) break;
            }
            long declared = value;
            if (declared > _limits.StringBytes) throw Refuse.StringTooLong(declared, _limits.StringBytes);
            if (declared > _len - _pos) throw Refuse.CountOutOfRange(declared, lengthOff);
            length = (int)declared;
            offset = _pos;
            if (!Wire.IsValidUtf8(_d.AsSpan(offset, length))) throw Refuse.StringNotUtf8(lengthOff);
            _pos += length;
        }

        private void ReadSingle(int code)
        {
            switch (code)
            {
                case Wire.Boolean:
                    if (_pos >= _len) throw Refuse.TreeTruncated(_pos);
                    if (_d[_pos] > 1) throw Refuse.TreeMalformed(_pos);
                    _pos++;
                    break;
                case Wire.Version:
                    if (_len - _pos < 16) throw Refuse.TreeTruncated(_pos);
                    for (int i = 0; i < 4; i++)
                        if (Wire.Int32(_d, _pos + 4 * i) < 0) throw Refuse.TreeMalformed(_pos + 4 * i);
                    _pos += 16;
                    break;
                case Wire.String:
                    ReadText(out _, out _);
                    break;
                case Wire.FilePath:
                    ReadPath();
                    break;
                default:
                    int size = Wire.FixedSize(code);
                    if (_len - _pos < size) throw Refuse.TreeTruncated(_pos);
                    _pos += size;
                    break;
            }
        }

        /// <summary>A stored path (format description §3.5): two forms, each a flag and, when 01, folders, file name, extension.</summary>
        private void ReadPath()
        {
            for (int form = 0; form < 2; form++)
            {
                if (_pos >= _len) throw Refuse.TreeTruncated(_pos);
                byte flag = _d[_pos];
                if (flag > 1) throw Refuse.TreeMalformed(_pos);
                _pos++;
                if (flag == 0) continue;
                // The folder count is checked like an array count (§3.6 rule 5), and the folders are counted as elements;
                // the file name and the extension are not.
                int countOff = _pos;
                int folders = ReadInt32();
                if (folders < 0) throw Refuse.TreeMalformed(countOff);
                if (folders > _limits.ArrayElements) throw Refuse.ArrayTooLong(folders, _limits.ArrayElements);
                if (folders > _len - _pos) throw Refuse.CountOutOfRange(folders, countOff);
                for (int i = 0; i < folders; i++) ReadText(out _, out _);
                _entryElements += folders;
                _totals.Elements += folders;
                ReadText(out _, out _);
                ReadText(out _, out _);
            }
        }

        /// <summary>An array: its count against zero, the limit and the bytes that remain; then its elements (§3.6, point 5).</summary>
        private void ReadArray(int code)
        {
            int countOff = _pos;
            int count = ReadInt32();
            if (count < 0) throw Refuse.TreeMalformed(countOff);
            if (count > _limits.ArrayElements) throw Refuse.ArrayTooLong(count, _limits.ArrayElements);
            if (count > _len - _pos) throw Refuse.CountOutOfRange(count, countOff);

            switch (code)
            {
                case Wire.Boolean:
                    for (int i = 0; i < count; i++)
                    {
                        if (_d[_pos] > 1) throw Refuse.TreeMalformed(_pos);
                        _pos++;
                    }
                    break;
                case Wire.String:
                    for (int i = 0; i < count; i++) ReadText(out _, out _);
                    break;
                default:
                    int size = Wire.FixedSize(code);
                    long need = (long)count * size;
                    int remain = _len - _pos;
                    if (need > remain) throw Refuse.TreeTruncated(_pos + (remain / size) * size);
                    _pos += (int)need;
                    break;
            }

            _entryElements += count;
            _totals.Elements += count;
        }
    }
}
