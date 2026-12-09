using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace Rook.Gh2.Reader
{
    /// <summary>
    /// Writes the canonical form of contract/canonical-form.md §1 into one growing buffer: UTF-8, no whitespace,
    /// the escapes of RFC 8785, integers only. The caller writes object members in sorted order.
    /// </summary>
    internal sealed class CanonWriter
    {
        private static readonly byte[] HexDigits = "0123456789abcdef"u8.ToArray();

        private readonly System.IO.Stream? _sink;
        private readonly long _limit;   // the output may not be longer than this (the limit result_bytes); long.MaxValue: no limit
        private long _handedOver;       // bytes already given to the stream
        private byte[] _buffer;
        private int _length;

        /// <summary>
        /// A writer that holds its output. With a limit, a byte that would make the output longer than the limit is never
        /// written or held: the write is refused with work_limit_exceeded (limit name result_bytes).
        /// </summary>
        public CanonWriter(int capacity = 256, long limit = long.MaxValue)
        {
            _limit = limit;
            _buffer = new byte[(int)Math.Max(16, Math.Min(capacity, limit))];
        }

        /// <summary>A writer that hands its bytes to a stream as it goes, for an output that need not be held.</summary>
        public CanonWriter(System.IO.Stream sink, long limit = long.MaxValue, int buffer = 1 << 16)
        {
            _sink = sink;
            _limit = limit;
            _buffer = new byte[buffer];
        }

        /// <summary>A writer that keeps nothing: it only finds out whether the output is within the limit.</summary>
        public static CanonWriter Counting(long limit) => new CanonWriter(System.IO.Stream.Null, limit, 4096);

        public int Length => _length;

        /// <summary>The number of bytes written so far, handed over or held.</summary>
        public long Total => _handedOver + _length;

        public ReadOnlySpan<byte> Written => _buffer.AsSpan(0, _length);

        public void Reset() => _length = 0;

        public byte[] ToArray() => _buffer.AsSpan(0, _length).ToArray();

        /// <summary>Ends the output: the bytes, or (for a writer on a stream) an empty array after the last bytes were handed over.</summary>
        public byte[] Finish()
        {
            if (_sink == null) return _length == _buffer.Length ? _buffer : ToArray();
            _sink.Write(_buffer, 0, _length);
            _handedOver += _length;
            _length = 0;
            return Array.Empty<byte>();
        }

        /// <summary>Makes room for exactly <paramref name="more"/> bytes that are about to be written.</summary>
        private void Ensure(int more)
        {
            long need = (long)_length + more;
            if (_handedOver + need > _limit) throw Refuse.WorkLimitExceeded("result_bytes", _limit);
            if (need <= _buffer.Length) return;
            if (_sink != null)
            {
                _sink.Write(_buffer, 0, _length);
                _handedOver += _length;
                _length = 0;
                if (more > _buffer.Length) throw new InvalidOperationException("more bytes at once than the writer's buffer holds");
                return;
            }
            long capacity = Math.Max(need, (long)_buffer.Length * 2);
            if (capacity > _limit) capacity = _limit;   // never more room than the output may take
            if (capacity > Array.MaxLength) capacity = Array.MaxLength;
            if (need > capacity) throw new OutOfMemoryException("the output does not fit in one array");
            Array.Resize(ref _buffer, (int)capacity);
        }

        public void Raw(byte value)
        {
            Ensure(1);
            _buffer[_length++] = value;
        }

        public void Raw(ReadOnlySpan<byte> bytes)
        {
            if (_sink != null && bytes.Length > _buffer.Length - _length)
            {
                // To a stream, a run of bytes that does not fit the buffer goes straight through: the buffer never grows.
                if (Total + bytes.Length > _limit) throw Refuse.WorkLimitExceeded("result_bytes", _limit);
                _sink.Write(_buffer, 0, _length);
                _sink.Write(bytes);
                _handedOver += _length + bytes.Length;
                _length = 0;
                return;
            }
            Ensure(bytes.Length);
            bytes.CopyTo(_buffer.AsSpan(_length));
            _length += bytes.Length;
        }

        public void Number(long value)
        {
            Span<byte> digits = stackalloc byte[20];
            Utf8Formatter.TryFormat(value, digits, out int written);
            Raw(digits.Slice(0, written));
        }

        public void Bool(bool value) => Raw(value ? "true"u8 : "false"u8);

        public void Null() => Raw("null"u8);

        /// <summary>Lower-case hexadecimal of bytes, between quotes.</summary>
        public void HexString(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length > 64) throw new ArgumentException("hexadecimal is written for hashes and stored numbers only", nameof(bytes));
            Ensure(bytes.Length * 2 + 2);
            _buffer[_length++] = (byte)'"';
            foreach (byte b in bytes)
            {
                _buffer[_length++] = HexDigits[b >> 4];
                _buffer[_length++] = HexDigits[b & 15];
            }
            _buffer[_length++] = (byte)'"';
        }

        /// <summary>A string whose UTF-8 bytes are already known to be valid: copied as stored, with the escapes only.</summary>
        public void StringUtf8(ReadOnlySpan<byte> utf8)
        {
            Raw((byte)'"');
            StringUtf8Content(utf8);
            Raw((byte)'"');
        }

        /// <summary>Escaped UTF-8 content of a JSON string, without surrounding quotes.</summary>
        public void StringUtf8Content(ReadOnlySpan<byte> utf8)
        {
            int start = 0;
            for (int i = 0; i < utf8.Length; i++)
            {
                byte b = utf8[i];
                if (b >= 0x20 && b != (byte)'"' && b != (byte)'\\') continue;
                if (i > start) Raw(utf8.Slice(start, i - start));
                Escape(b);
                start = i + 1;
            }
            if (utf8.Length > start) Raw(utf8.Slice(start));
        }

        /// <summary>A string held as UTF-16. A surrogate without its pair cannot be written and is an error of the caller.</summary>
        public void String(string value)
        {
            Raw((byte)'"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < 0x20 || c == '"' || c == '\\')
                {
                    Escape((byte)c);
                }
                else if (c < 0x80)
                {
                    Raw((byte)c);
                }
                else if (c < 0x800)
                {
                    Ensure(2);
                    _buffer[_length++] = (byte)(0xC0 | (c >> 6));
                    _buffer[_length++] = (byte)(0x80 | (c & 0x3F));
                }
                else if (char.IsHighSurrogate(c))
                {
                    if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                        throw new ArgumentException("a string holds a surrogate without its pair", nameof(value));
                    int cp = char.ConvertToUtf32(c, value[i + 1]);
                    i++;
                    Ensure(4);
                    _buffer[_length++] = (byte)(0xF0 | (cp >> 18));
                    _buffer[_length++] = (byte)(0x80 | ((cp >> 12) & 0x3F));
                    _buffer[_length++] = (byte)(0x80 | ((cp >> 6) & 0x3F));
                    _buffer[_length++] = (byte)(0x80 | (cp & 0x3F));
                }
                else if (char.IsLowSurrogate(c))
                {
                    throw new ArgumentException("a string holds a surrogate without its pair", nameof(value));
                }
                else
                {
                    Ensure(3);
                    _buffer[_length++] = (byte)(0xE0 | (c >> 12));
                    _buffer[_length++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                    _buffer[_length++] = (byte)(0x80 | (c & 0x3F));
                }
            }
            Raw((byte)'"');
        }

        private void Escape(byte b)
        {
            switch (b)
            {
                case (byte)'"': Raw("\\\""u8); break;
                case (byte)'\\': Raw("\\\\"u8); break;
                case 0x08: Raw("\\b"u8); break;
                case 0x09: Raw("\\t"u8); break;
                case 0x0A: Raw("\\n"u8); break;
                case 0x0C: Raw("\\f"u8); break;
                case 0x0D: Raw("\\r"u8); break;
                default:
                    Ensure(6);
                    _buffer[_length++] = (byte)'\\';
                    _buffer[_length++] = (byte)'u';
                    _buffer[_length++] = (byte)'0';
                    _buffer[_length++] = (byte)'0';
                    _buffer[_length++] = HexDigits[b >> 4];
                    _buffer[_length++] = HexDigits[b & 15];
                    break;
            }
        }
    }

    /// <summary>A stream that feeds what is written to it into a hash and keeps nothing.</summary>
    internal sealed class HashSink : System.IO.Stream
    {
        private readonly System.Security.Cryptography.IncrementalHash _hash;

        public HashSink(System.Security.Cryptography.IncrementalHash hash)
        {
            _hash = hash;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _hash.AppendData(buffer);
    }

    /// <summary>
    /// A stream that keeps what is written to it, in pieces of a fixed size: growing never copies what is already
    /// held, so holding n bytes never takes more than n bytes and one piece.
    /// </summary>
    internal sealed class ChunkSink : System.IO.Stream
    {
        private const int PieceSize = 1 << 16;
        private readonly List<byte[]> _pieces = new List<byte[]>();
        private int _used = PieceSize;   // bytes used in the last piece

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (buffer.Length > 0)
            {
                if (_used == PieceSize)
                {
                    _pieces.Add(new byte[PieceSize]);
                    _used = 0;
                }
                int take = Math.Min(PieceSize - _used, buffer.Length);
                buffer.Slice(0, take).CopyTo(_pieces[_pieces.Count - 1].AsSpan(_used));
                _used += take;
                buffer = buffer.Slice(take);
            }
        }

        /// <summary>Writes everything held, in order.</summary>
        public void CopyTo(CanonWriter w)
        {
            for (int i = 0; i < _pieces.Count; i++)
                w.Raw(_pieces[i].AsSpan(0, i == _pieces.Count - 1 ? _used : PieceSize));
        }
    }

    internal abstract class JValue
    {
    }

    internal sealed class JObject : JValue
    {
        public readonly List<KeyValuePair<string, JValue>> Members = new List<KeyValuePair<string, JValue>>();

        public JValue? Get(string name)
        {
            foreach (KeyValuePair<string, JValue> member in Members)
                if (string.Equals(member.Key, name, StringComparison.Ordinal)) return member.Value;
            return null;
        }
    }

    internal sealed class JArray : JValue
    {
        public readonly List<JValue> Items = new List<JValue>();
    }

    internal sealed class JString : JValue
    {
        public JString(string value) { Value = value; }
        public string Value { get; }
    }

    internal sealed class JNumber : JValue
    {
        public JNumber(bool isInteger, long value, bool hasSign = false)
        {
            IsInteger = isInteger;
            Value = value;
            HasSign = hasSign;
        }

        /// <summary>True when the token begins with a minus sign (also for -0).</summary>
        public bool HasSign { get; }

        /// <summary>True when the token is an integer literal that fits in 64 bits.</summary>
        public bool IsInteger { get; }

        public long Value { get; }
    }

    internal sealed class JBool : JValue
    {
        public JBool(bool value) { Value = value; }
        public bool Value { get; }
    }

    internal sealed class JNull : JValue
    {
        public static readonly JNull Instance = new JNull();
    }

    /// <summary>Reading JSON into values, and serialising values by RFC 8785 restricted to what a result holds.</summary>
    internal static class CanonicalJson
    {
        /// <summary>
        /// Parses one JSON text. Member names must be unique. With <paramref name="allowOtherNumbers"/> false,
        /// a number that is not an integer of at most 64 bits is an error; with true it is kept as "not an integer".
        /// </summary>
        public static JValue Parse(ReadOnlySpan<byte> utf8Json, bool allowOtherNumbers = false)
        {
            try
            {
                var options = new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                    MaxDepth = 512,
                };
                using JsonDocument document = JsonDocument.Parse(utf8Json.ToArray(), options);
                return Convert(document.RootElement, allowOtherNumbers);
            }
            catch (JsonException e)
            {
                throw new ContractFileException("not valid JSON: " + e.Message);
            }
            catch (InvalidOperationException e)
            {
                throw new ContractFileException("not valid JSON: " + e.Message);
            }
            catch (ArgumentException e)
            {
                throw new ContractFileException("not valid JSON: " + e.Message);
            }
        }

        private static JValue Convert(JsonElement element, bool allowOtherNumbers)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                {
                    var result = new JObject();
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (!seen.Add(property.Name))
                            throw new ContractFileException("a member name occurs twice: " + property.Name);
                        result.Members.Add(new KeyValuePair<string, JValue>(property.Name, Convert(property.Value, allowOtherNumbers)));
                    }
                    return result;
                }
                case JsonValueKind.Array:
                {
                    var result = new JArray();
                    foreach (JsonElement item in element.EnumerateArray()) result.Items.Add(Convert(item, allowOtherNumbers));
                    return result;
                }
                case JsonValueKind.String:
                    return new JString(element.GetString()!);
                case JsonValueKind.Number:
                {
                    string raw = element.GetRawText();
                    if (IsIntegerLiteral(raw) && long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value))
                        return new JNumber(true, value, raw[0] == '-');
                    if (!allowOtherNumbers)
                        throw new ContractFileException("a number is not an integer of at most 64 bits: " + raw);
                    return new JNumber(false, 0);
                }
                case JsonValueKind.True:
                    return new JBool(true);
                case JsonValueKind.False:
                    return new JBool(false);
                case JsonValueKind.Null:
                    return JNull.Instance;
                default:
                    throw new ContractFileException("not a JSON value");
            }
        }

        private static bool IsIntegerLiteral(string raw)
        {
            int i = 0;
            if (raw.Length > 0 && raw[0] == '-') i = 1;
            if (i >= raw.Length) return false;
            for (; i < raw.Length; i++)
                if (raw[i] < '0' || raw[i] > '9') return false;
            return true;
        }

        /// <summary>The canonical bytes of a value: members sorted by UTF-16 code units, no whitespace, integers only.</summary>
        public static byte[] Serialize(JValue value)
        {
            var writer = new CanonWriter();
            Write(writer, value);
            return writer.ToArray();
        }

        private static void Write(CanonWriter w, JValue value)
        {
            switch (value)
            {
                case JObject o:
                {
                    var members = new List<KeyValuePair<string, JValue>>(o.Members);
                    members.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                    w.Raw((byte)'{');
                    for (int i = 0; i < members.Count; i++)
                    {
                        if (i > 0)
                        {
                            if (string.Equals(members[i - 1].Key, members[i].Key, StringComparison.Ordinal))
                                throw new ArgumentException("a member name occurs twice: " + members[i].Key);
                            w.Raw((byte)',');
                        }
                        w.String(members[i].Key);
                        w.Raw((byte)':');
                        Write(w, members[i].Value);
                    }
                    w.Raw((byte)'}');
                    break;
                }
                case JArray a:
                    w.Raw((byte)'[');
                    for (int i = 0; i < a.Items.Count; i++)
                    {
                        if (i > 0) w.Raw((byte)',');
                        Write(w, a.Items[i]);
                    }
                    w.Raw((byte)']');
                    break;
                case JString s:
                    w.String(s.Value);
                    break;
                case JNumber n:
                    if (!n.IsInteger) throw new ArgumentException("a result never holds a non-integer number");
                    w.Number(n.Value);
                    break;
                case JBool b:
                    w.Bool(b.Value);
                    break;
                case JNull:
                    w.Null();
                    break;
                default:
                    throw new ArgumentException("not a JSON value");
            }
        }
    }
}
