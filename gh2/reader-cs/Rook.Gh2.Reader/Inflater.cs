using System;

namespace Rook.Gh2.Reader
{
    /// <summary>CRC-32 as zip records it (polynomial edb88320, reflected).</summary>
    internal static class Crc32
    {
        private static readonly uint[] Table = MakeTable();

        private static uint[] MakeTable()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                uint c = n;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }

        public static uint Compute(ReadOnlySpan<byte> data)
        {
            uint[] table = Table;
            uint c = 0xFFFFFFFFu;
            foreach (byte b in data) c = table[(c ^ b) & 0xFF] ^ (c >> 8);
            return c ^ 0xFFFFFFFFu;
        }
    }

    /// <summary>
    /// Expands one raw deflate stream (RFC 1951) into a destination of known size, and says exactly how many source
    /// bytes the stream used: rule A-11 needs that number, and the platform's inflater does not give it.
    /// It never writes past the destination and never reads past the source; any stream that is not valid fails.
    /// </summary>
    internal static class Inflater
    {
        private const int PrimaryBits = 9;
        private const int MaxBits = 15;

        private static readonly ushort[] LengthBase =
        {
            3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258,
        };

        private static readonly byte[] LengthExtra =
        {
            0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0,
        };

        private static readonly ushort[] DistanceBase =
        {
            1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145,
            8193, 12289, 16385, 24577,
        };

        private static readonly byte[] DistanceExtra =
        {
            0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13,
        };

        private static readonly byte[] CodeLengthOrder = { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };

        /// <summary>Reversed[v]: the nine low bits of v in the opposite order. A code is looked up by its bits as they arrive.</summary>
        private static readonly ushort[] Reversed = MakeReversed();

        private static ushort[] MakeReversed()
        {
            var reversed = new ushort[1 << PrimaryBits];
            for (int v = 0; v < reversed.Length; v++)
            {
                int r = 0;
                for (int bit = 0; bit < PrimaryBits; bit++)
                    if ((v & (1 << bit)) != 0) r |= 1 << (PrimaryBits - 1 - bit);
                reversed[v] = (ushort)r;
            }
            return reversed;
        }

        private static readonly Huffman FixedLiterals = MakeFixedLiterals();
        private static readonly Huffman FixedDistances = MakeFixedDistances();

        /// <summary>A canonical Huffman code: counts per length and symbols in code order, with a table for the short codes.</summary>
        private sealed class Huffman
        {
            public readonly ushort[] Count = new ushort[MaxBits + 1];
            public readonly ushort[] Symbol;
            public readonly ushort[] Table = new ushort[1 << PrimaryBits];   // (symbol << 4) | length; 0: not a short code
            public int TableBits;

            public Huffman(int symbols)
            {
                Symbol = new ushort[symbols];
            }

            /// <summary>Returns 0 for a complete code, a negative number for an over-subscribed one, a positive for an incomplete one.</summary>
            public int Build(ReadOnlySpan<byte> lengths)
            {
                int n = lengths.Length;
                Array.Clear(Count);
                for (int symbol = 0; symbol < n; symbol++) Count[lengths[symbol]]++;

                int longest = 0;
                for (int len = MaxBits; len >= 1; len--)
                {
                    if (Count[len] != 0)
                    {
                        longest = len;
                        break;
                    }
                }
                TableBits = Math.Min(longest, PrimaryBits);
                int size = 1 << TableBits;
                Array.Clear(Table, 0, size);
                if (Count[0] == n) return 0;   // no codes: complete, and every decode fails

                int left = 1;
                for (int len = 1; len <= MaxBits; len++)
                {
                    left <<= 1;
                    left -= Count[len];
                    if (left < 0) return left;
                }

                Span<ushort> offsets = stackalloc ushort[MaxBits + 2];
                offsets[1] = 0;
                for (int len = 1; len <= MaxBits; len++) offsets[len + 1] = (ushort)(offsets[len] + Count[len]);
                for (int symbol = 0; symbol < n; symbol++)
                {
                    int len = lengths[symbol];
                    if (len != 0) Symbol[offsets[len]++] = (ushort)symbol;
                }

                int code = 0;
                int index = 0;
                // A code that is not over-subscribed has, for each length, codes below 2^length: the table of nine bits holds them.
                ushort[] table = Table;
                for (int len = 1; len <= TableBits; len++)
                {
                    int count = Count[len];
                    int step = 1 << len;
                    for (int k = 0; k < count; k++, index++, code++)
                    {
                        int reversed = Reversed[code] >> (PrimaryBits - len);
                        ushort entry = (ushort)((Symbol[index] << 4) | len);
                        for (int slot = reversed; slot < size; slot += step) table[slot] = entry;
                    }
                    code <<= 1;
                }
                return left;
            }
        }

        private static Huffman MakeFixedLiterals()
        {
            Span<byte> lengths = stackalloc byte[288];
            for (int i = 0; i < 144; i++) lengths[i] = 8;
            for (int i = 144; i < 256; i++) lengths[i] = 9;
            for (int i = 256; i < 280; i++) lengths[i] = 7;
            for (int i = 280; i < 288; i++) lengths[i] = 8;
            var h = new Huffman(288);
            h.Build(lengths);
            return h;
        }

        private static Huffman MakeFixedDistances()
        {
            Span<byte> lengths = stackalloc byte[30];
            lengths.Fill(5);
            var h = new Huffman(30);
            h.Build(lengths);
            return h;
        }

        private ref struct BitReader
        {
            public ReadOnlySpan<byte> Source;
            public int Position;
            public ulong Buffer;
            public int Count;

            public void Refill()
            {
                while (Count <= 56 && Position < Source.Length)
                {
                    Buffer |= (ulong)Source[Position++] << Count;
                    Count += 8;
                }
            }

            public bool TryRead(int bits, out int value)
            {
                if (Count < bits)
                {
                    Refill();
                    if (Count < bits)
                    {
                        value = 0;
                        return false;
                    }
                }
                value = (int)(Buffer & ((1UL << bits) - 1));
                Buffer >>= bits;
                Count -= bits;
                return true;
            }
        }

        /// <summary>Decodes one symbol; -1 when the bits are no code of this set or the source ends inside a code.</summary>
        private static int Decode(ref BitReader b, Huffman h)
        {
            if (b.Count < MaxBits) b.Refill();
            int entry = h.Table[(int)(b.Buffer & (ulong)((1 << h.TableBits) - 1))];
            if (entry != 0)
            {
                int length = entry & 15;
                if (length > b.Count) return -1;
                b.Buffer >>= length;
                b.Count -= length;
                return entry >> 4;
            }

            int code = 0;
            int first = 0;
            int index = 0;
            ulong bits = b.Buffer;
            for (int len = 1; len <= MaxBits; len++)
            {
                if (len > b.Count) return -1;
                code |= (int)(bits & 1);
                bits >>= 1;
                int count = h.Count[len];
                if (code - count < first)
                {
                    b.Buffer >>= len;
                    b.Count -= len;
                    return h.Symbol[index + (code - first)];
                }
                index += count;
                first += count;
                first <<= 1;
                code <<= 1;
            }
            return -1;
        }

        /// <summary>
        /// True when <paramref name="source"/> begins with one complete deflate stream whose output fits
        /// <paramref name="destination"/>. <paramref name="consumed"/> is the number of source bytes the stream used
        /// (its last byte counted whole); <paramref name="produced"/> the number of bytes written.
        /// </summary>
        public static bool TryInflate(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int produced)
        {
            consumed = 0;
            produced = 0;

            var b = new BitReader { Source = source, Position = 0, Buffer = 0, Count = 0 };
            int op = 0;
            Huffman? dynamicLiterals = null;
            Huffman? dynamicDistances = null;
            Huffman? codeLengths = null;
            Span<byte> lengths = stackalloc byte[320];
            Span<byte> codeLengthLengths = stackalloc byte[19];

            while (true)
            {
                if (!b.TryRead(1, out int final)) return false;
                if (!b.TryRead(2, out int type)) return false;

                if (type == 0)
                {
                    // Stored: skip to a byte boundary, give back the whole bytes still in the bit buffer, then LEN and its complement.
                    int partial = b.Count & 7;
                    b.Buffer >>= partial;
                    b.Count -= partial;
                    b.Position -= b.Count >> 3;
                    b.Buffer = 0;
                    b.Count = 0;
                    if (source.Length - b.Position < 4) return false;
                    int len = source[b.Position] | (source[b.Position + 1] << 8);
                    int complement = source[b.Position + 2] | (source[b.Position + 3] << 8);
                    b.Position += 4;
                    if (len != (~complement & 0xFFFF)) return false;
                    if (source.Length - b.Position < len) return false;
                    if (destination.Length - op < len) return false;
                    source.Slice(b.Position, len).CopyTo(destination.Slice(op));
                    b.Position += len;
                    op += len;
                }
                else if (type == 1 || type == 2)
                {
                    Huffman literals;
                    Huffman distances;
                    if (type == 1)
                    {
                        literals = FixedLiterals;
                        distances = FixedDistances;
                    }
                    else
                    {
                        if (!b.TryRead(5, out int nlen)) return false;
                        if (!b.TryRead(5, out int ndist)) return false;
                        if (!b.TryRead(4, out int ncode)) return false;
                        nlen += 257;
                        ndist += 1;
                        ncode += 4;
                        if (nlen > 286 || ndist > 30) return false;

                        codeLengthLengths.Clear();
                        for (int i = 0; i < ncode; i++)
                        {
                            if (!b.TryRead(3, out int v)) return false;
                            codeLengthLengths[CodeLengthOrder[i]] = (byte)v;
                        }
                        codeLengths ??= new Huffman(19);
                        if (codeLengths.Build(codeLengthLengths) != 0) return false;   // the code-length code must be complete

                        int total = nlen + ndist;
                        int index = 0;
                        while (index < total)
                        {
                            int symbol = Decode(ref b, codeLengths);
                            if (symbol < 0) return false;
                            if (symbol < 16)
                            {
                                lengths[index++] = (byte)symbol;
                                continue;
                            }
                            byte repeated = 0;
                            int repeat;
                            if (symbol == 16)
                            {
                                if (index == 0) return false;
                                repeated = lengths[index - 1];
                                if (!b.TryRead(2, out repeat)) return false;
                                repeat += 3;
                            }
                            else if (symbol == 17)
                            {
                                if (!b.TryRead(3, out repeat)) return false;
                                repeat += 3;
                            }
                            else
                            {
                                if (!b.TryRead(7, out repeat)) return false;
                                repeat += 11;
                            }
                            if (index + repeat > total) return false;
                            lengths.Slice(index, repeat).Fill(repeated);
                            index += repeat;
                        }

                        if (lengths[256] == 0) return false;   // no end-of-block code

                        // An incomplete code is allowed only when it is one code of length 1.
                        dynamicLiterals ??= new Huffman(288);
                        int state = dynamicLiterals.Build(lengths.Slice(0, nlen));
                        if (state != 0 && (state < 0 || nlen != dynamicLiterals.Count[0] + dynamicLiterals.Count[1])) return false;
                        dynamicDistances ??= new Huffman(30);
                        state = dynamicDistances.Build(lengths.Slice(nlen, ndist));
                        if (state != 0 && (state < 0 || ndist != dynamicDistances.Count[0] + dynamicDistances.Count[1])) return false;

                        literals = dynamicLiterals;
                        distances = dynamicDistances;
                    }

                    while (true)
                    {
                        int symbol = Decode(ref b, literals);
                        if (symbol < 0) return false;
                        if (symbol < 256)
                        {
                            if (op >= destination.Length) return false;
                            destination[op++] = (byte)symbol;
                            continue;
                        }
                        if (symbol == 256) break;

                        symbol -= 257;
                        if (symbol >= 29) return false;
                        if (!b.TryRead(LengthExtra[symbol], out int extra)) return false;
                        int length = LengthBase[symbol] + extra;

                        int distanceSymbol = Decode(ref b, distances);
                        if (distanceSymbol < 0 || distanceSymbol >= 30) return false;
                        if (!b.TryRead(DistanceExtra[distanceSymbol], out extra)) return false;
                        int distance = DistanceBase[distanceSymbol] + extra;

                        if (distance > op) return false;                       // before the start of the output
                        if (length > destination.Length - op) return false;    // past the recorded size
                        if (distance >= length)
                        {
                            destination.Slice(op - distance, length).CopyTo(destination.Slice(op));
                            op += length;
                        }
                        else
                        {
                            for (int k = 0; k < length; k++, op++) destination[op] = destination[op - distance];
                        }
                    }
                }
                else
                {
                    return false;
                }

                if (final != 0) break;
            }

            consumed = b.Position - (b.Count >> 3);
            produced = op;
            return true;
        }
    }
}
