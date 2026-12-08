using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Rook.Gh2.Reader
{
    /// <summary>A limits file or a table file that is missing a member the contract requires, or is not JSON.</summary>
    public sealed class ContractFileException : Exception
    {
        public ContractFileException(string message) : base(message) { }
    }

    /// <summary>A file that was read and refused: one code of the closed list and its cause.</summary>
    public sealed class Refusal
    {
        public Refusal(string code, string cause)
        {
            Code = code ?? throw new ArgumentNullException(nameof(code));
            Cause = cause ?? throw new ArgumentNullException(nameof(cause));
        }

        public string Code { get; }

        public string Cause { get; }

        /// <summary><c>{"refused":{"cause":"…","code":"…"}}</c> in canonical form.</summary>
        public byte[] ToCanonicalJson()
        {
            var w = new CanonWriter(64 + Cause.Length);
            w.Raw("{\"refused\":{\"cause\":"u8);
            w.String(Cause);
            w.Raw(",\"code\":"u8);
            w.String(Code);
            w.Raw("}}"u8);
            return w.ToArray();
        }
    }

    /// <summary>What a reading gives: the canonical JSON of a complete result, or a refusal. Never both, never a part.</summary>
    public sealed class InspectionOutcome
    {
        private InspectionOutcome(byte[]? canonicalJson, Refusal? refusal)
        {
            CanonicalJson = canonicalJson;
            Refusal = refusal;
        }

        /// <summary>The UTF-8 bytes of the result; null when the file was refused.</summary>
        public byte[]? CanonicalJson { get; }

        /// <summary>The refusal; null when the file was read.</summary>
        public Refusal? Refusal { get; }

        internal static InspectionOutcome Read(byte[] canonicalJson) => new InspectionOutcome(canonicalJson, null);

        internal static InspectionOutcome Refused(Refusal refusal) => new InspectionOutcome(null, refusal);
    }

    internal sealed record RefusalCode(string Code, int Phase, string Template, string[] Parameters);

    /// <summary>The closed list of contract/refusal-codes.json, in its order.</summary>
    internal static class RefusalCodes
    {
        private static readonly RefusalCode[] Codes =
        {
            new RefusalCode("archive_too_large", 1, "the file is larger than {limit} bytes", new[] { "limit" }),
            new RefusalCode("not_a_zip", 2, "no zip end record was found", new string[0]),
            new RefusalCode("zip_directory_too_large", 2, "the zip directory is {size} bytes; the limit is {limit}", new[] { "size", "limit" }),
            new RefusalCode("too_many_entries", 2, "the zip declares {count} entries; the limit is {limit}", new[] { "count", "limit" }),
            new RefusalCode("zip_unsupported_feature", 3, "entry {index} uses a zip feature Grasshopper 2 files do not use: {feature}", new[] { "index", "feature" }),
            new RefusalCode("entry_name_unsafe", 3, "entry {index} has a name that is absolute or leaves the archive", new[] { "index" }),
            new RefusalCode("entry_name_duplicate", 3, "entries {first} and {second} have the same name", new[] { "first", "second" }),
            new RefusalCode("version_entry_missing", 4, "the archive has no entry named version", new string[0]),
            new RefusalCode("version_entry_malformed", 4, "the version entry is {size} bytes; {expected} were expected", new[] { "size", "expected" }),
            new RefusalCode("format_version_unsupported", 4, "format version {version} is not supported", new[] { "version" }),
            new RefusalCode("entry_too_large", 5, "entry {index} expands past {limit} bytes", new[] { "index", "limit" }),
            new RefusalCode("archive_expands_too_much", 5, "the entries expand past {limit} bytes in total", new[] { "limit" }),
            new RefusalCode("zip_integrity_failure", 5, "entry {index} does not match its recorded size or checksum", new[] { "index" }),
            new RefusalCode("node_entry_unlisted", 6, "the archive holds a node entry that is not a known one: entry {index}", new[] { "index" }),
            new RefusalCode("document_entry_missing", 6, "the archive has no Document.root entry", new string[0]),
            new RefusalCode("array_too_long", 7, "an array declares {count} elements; the limit is {limit}", new[] { "count", "limit" }),
            new RefusalCode("string_too_long", 7, "a text declares {size} bytes; the limit is {limit}", new[] { "size", "limit" }),
            new RefusalCode("tree_too_many_nodes", 7, "the file holds more than {limit} nodes", new[] { "limit" }),
            new RefusalCode("tree_too_many_items", 7, "the file holds more than {limit} items", new[] { "limit" }),
            new RefusalCode("tree_too_deep", 7, "nodes are nested deeper than {limit}", new[] { "limit" }),
            new RefusalCode("count_out_of_range", 7, "a count of {count} at offset {offset} cannot fit in the bytes that remain", new[] { "count", "offset" }),
            new RefusalCode("tree_truncated", 7, "the entry ends inside a value at offset {offset}", new[] { "offset" }),
            new RefusalCode("string_not_utf8", 7, "a text at offset {offset} is not valid UTF-8", new[] { "offset" }),
            new RefusalCode("value_type_unsupported", 7, "value type {type} at offset {offset} is not supported", new[] { "type", "offset" }),
            new RefusalCode("duplicate_name_index", 7, "a node holds two children or two items with the same name and index at offset {offset}", new[] { "offset" }),
            new RefusalCode("tree_malformed", 7, "the entry does not follow the node layout at offset {offset}", new[] { "offset" }),
            new RefusalCode("tree_trailing_bytes", 7, "{count} bytes follow the end of the tree", new[] { "count" }),
            new RefusalCode("object_malformed", 8, "object {index} of document {doc} is not laid out as an object", new[] { "index", "doc" }),
            new RefusalCode("stored_path_form_unsupported", 8, "object {index} of document {doc} stores a path in a form no known file shows", new[] { "index", "doc" }),
            new RefusalCode("examined_field_wrong_type", 8, "object {index} of document {doc} stores {field} with an unexpected value type", new[] { "index", "doc", "field" }),
            new RefusalCode("examined_field_unexpected", 8, "object {index} of document {doc} stores a field its type is not known to store: {field}", new[] { "index", "doc", "field" }),
            new RefusalCode("examined_field_missing", 8, "object {index} of document {doc} lacks a field its type always stores: {field}", new[] { "index", "doc", "field" }),
            new RefusalCode("cluster_nesting_too_deep", 8, "clusters are nested deeper than {limit}", new[] { "limit" }),
            new RefusalCode("shared_reference_form_unsupported", 8, "object {index} of document {doc} refers to an inner document in an arrangement no known file shows", new[] { "index", "doc" }),
            new RefusalCode("shared_reference_unresolved", 8, "object {index} of document {doc} refers to an inner document that no carrier in scope stores", new[] { "index", "doc" }),
            new RefusalCode("shared_reference_ambiguous", 8, "object {index} of document {doc} stores an inner document under a hash that an earlier object of its list or of an enclosing list already stores one under", new[] { "index", "doc" }),
            new RefusalCode("too_many_shared_references", 8, "an inner document is referred to more than {limit} times", new[] { "limit" }),
            new RefusalCode("manifest_malformed", 9, "the plug-in manifest {entry} is not laid out as a manifest", new[] { "entry" }),
            new RefusalCode("work_limit_exceeded", 10, "the file exceeds the limit {limit_name} of {limit}", new[] { "limit_name", "limit" }),
        };

        private static readonly Dictionary<string, RefusalCode> ByCode = Index();

        public static IReadOnlyList<RefusalCode> All => Codes;

        private static Dictionary<string, RefusalCode> Index()
        {
            var map = new Dictionary<string, RefusalCode>(StringComparer.Ordinal);
            foreach (RefusalCode code in Codes) map.Add(code.Code, code);
            return map;
        }

        /// <summary>The code's template with each {parameter} replaced, in one pass: a filled value is never read again.</summary>
        public static string Fill(string code, params string[] values)
        {
            RefusalCode entry = ByCode[code];
            string template = entry.Template;
            var sb = new StringBuilder(template.Length + 32);
            int i = 0;
            while (i < template.Length)
            {
                char c = template[i];
                if (c != '{')
                {
                    sb.Append(c);
                    i++;
                    continue;
                }
                int close = template.IndexOf('}', i);
                string name = template.Substring(i + 1, close - i - 1);
                int at = Array.IndexOf(entry.Parameters, name);
                sb.Append(values[at]);
                i = close + 1;
            }
            return sb.ToString();
        }
    }

    /// <summary>Carries a refusal from the check that found it to the entry point. Never leaves the library.</summary>
    internal sealed class RefusalException : Exception
    {
        public RefusalException(string code, string cause) : base(code)
        {
            Code = code;
            Cause = cause;
        }

        public string Code { get; }

        public string Cause { get; }
    }

    /// <summary>One method per code. Numbers are written in decimal with the invariant culture.</summary>
    internal static class Refuse
    {
        private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

        private static RefusalException Make(string code, params string[] values) =>
            new RefusalException(code, RefusalCodes.Fill(code, values));

        public static RefusalException ArchiveTooLarge(long limit) => Make("archive_too_large", N(limit));
        public static RefusalException NotAZip() => Make("not_a_zip");
        public static RefusalException ZipDirectoryTooLarge(long size, long limit) => Make("zip_directory_too_large", N(size), N(limit));
        public static RefusalException TooManyEntries(long count, long limit) => Make("too_many_entries", N(count), N(limit));
        public static RefusalException ZipUnsupportedFeature(long index, string feature) => Make("zip_unsupported_feature", N(index), feature);
        public static RefusalException EntryNameUnsafe(long index) => Make("entry_name_unsafe", N(index));
        public static RefusalException EntryNameDuplicate(long first, long second) => Make("entry_name_duplicate", N(first), N(second));
        public static RefusalException VersionEntryMissing() => Make("version_entry_missing");
        public static RefusalException VersionEntryMalformed(long size) => Make("version_entry_malformed", N(size), "25");
        public static RefusalException FormatVersionUnsupported(long version) => Make("format_version_unsupported", N(version));
        public static RefusalException EntryTooLarge(long index, long limit) => Make("entry_too_large", N(index), N(limit));
        public static RefusalException ArchiveExpandsTooMuch(long limit) => Make("archive_expands_too_much", N(limit));
        public static RefusalException ZipIntegrityFailure(long index) => Make("zip_integrity_failure", N(index));
        public static RefusalException NodeEntryUnlisted(long index) => Make("node_entry_unlisted", N(index));
        public static RefusalException DocumentEntryMissing() => Make("document_entry_missing");
        public static RefusalException ArrayTooLong(long count, long limit) => Make("array_too_long", N(count), N(limit));
        public static RefusalException StringTooLong(long size, long limit) => Make("string_too_long", N(size), N(limit));
        public static RefusalException TreeTooManyNodes(long limit) => Make("tree_too_many_nodes", N(limit));
        public static RefusalException TreeTooManyItems(long limit) => Make("tree_too_many_items", N(limit));
        public static RefusalException TreeTooDeep(long limit) => Make("tree_too_deep", N(limit));
        public static RefusalException CountOutOfRange(long count, long offset) => Make("count_out_of_range", N(count), N(offset));
        public static RefusalException TreeTruncated(long offset) => Make("tree_truncated", N(offset));
        public static RefusalException StringNotUtf8(long offset) => Make("string_not_utf8", N(offset));
        public static RefusalException ValueTypeUnsupported(long type, long offset) => Make("value_type_unsupported", N(type), N(offset));
        public static RefusalException DuplicateNameIndex(long offset) => Make("duplicate_name_index", N(offset));
        public static RefusalException TreeMalformed(long offset) => Make("tree_malformed", N(offset));
        public static RefusalException TreeTrailingBytes(long count) => Make("tree_trailing_bytes", N(count));
        public static RefusalException ObjectMalformed(long index, string doc) => Make("object_malformed", N(index), doc);
        public static RefusalException StoredPathFormUnsupported(long index, string doc) => Make("stored_path_form_unsupported", N(index), doc);
        public static RefusalException ExaminedFieldWrongType(long index, string doc, string field) => Make("examined_field_wrong_type", N(index), doc, Field(field));
        public static RefusalException ExaminedFieldUnexpected(long index, string doc, string field) => Make("examined_field_unexpected", N(index), doc, Field(field));
        public static RefusalException ExaminedFieldMissing(long index, string doc, string field) => Make("examined_field_missing", N(index), doc, Field(field));

        /// <summary>The most bytes of UTF-8 that {field} holds of its text (format description §5, revision 4).</summary>
        public const int FieldBytes = 512;

        /// <summary>
        /// {field} as a cause holds it: the text itself when it is at most 512 bytes of UTF-8; otherwise its longest
        /// run of whole characters from the start that is at most 512 bytes, then "…(", the byte length of the whole
        /// text in decimal, and " bytes)". It is the only parameter that holds text from the file.
        /// </summary>
        public static RefusalException ExaminedFieldUnexpectedParts(long index, string doc, string prefix, ReadOnlySpan<byte> nameUtf8, string suffix) =>
            Make("examined_field_unexpected", N(index), doc, FieldParts(prefix, nameUtf8, suffix));

        public static string FieldParts(string prefix, ReadOnlySpan<byte> nameUtf8, string suffix)
        {
            byte[] p1 = Encoding.UTF8.GetBytes(prefix);
            byte[] p3 = Encoding.UTF8.GetBytes(suffix);
            long whole = (long)p1.Length + nameUtf8.Length + p3.Length;
            if (whole <= FieldBytes)
            {
                byte[] all = new byte[(int)whole];
                p1.CopyTo(all, 0);
                nameUtf8.CopyTo(all.AsSpan(p1.Length));
                p3.CopyTo(all.AsSpan(p1.Length + nameUtf8.Length));
                return Encoding.UTF8.GetString(all);
            }

            Span<byte> head = stackalloc byte[FieldBytes + 1];
            int copied = 0;
            CopyInto(p1, head, ref copied);
            CopyInto(nameUtf8, head, ref copied);
            CopyInto(p3, head, ref copied);
            int end = FieldBytes;
            while (end > 0 && (head[end] & 0xC0) == 0x80) end--;
            return string.Concat(Encoding.UTF8.GetString(head.Slice(0, end)), "\u2026(", N(whole), " bytes)");

            static void CopyInto(ReadOnlySpan<byte> part, Span<byte> dest, ref int offset)
            {
                if (offset >= dest.Length) return;
                int take = Math.Min(part.Length, dest.Length - offset);
                part.Slice(0, take).CopyTo(dest.Slice(offset));
                offset += take;
            }
        }

        public static string Field(string text)
        {
            // A character of UTF-16 is at most three bytes of UTF-8: a text this short needs no count.
            if (text.Length <= FieldBytes / 3) return text;
            int whole = Encoding.UTF8.GetByteCount(text);
            if (whole <= FieldBytes) return text;

            int bytes = 0;
            int kept = 0;
            while (kept < text.Length)
            {
                Rune.DecodeFromUtf16(text.AsSpan(kept), out Rune character, out int units);
                if (bytes + character.Utf8SequenceLength > FieldBytes) break;
                bytes += character.Utf8SequenceLength;
                kept += units;
            }
            return string.Concat(text.AsSpan(0, kept), "\u2026(", N(whole), " bytes)");
        }
        public static RefusalException ClusterNestingTooDeep(long limit) => Make("cluster_nesting_too_deep", N(limit));
        public static RefusalException SharedReferenceFormUnsupported(long index, string doc) => Make("shared_reference_form_unsupported", N(index), doc);
        public static RefusalException SharedReferenceUnresolved(long index, string doc) => Make("shared_reference_unresolved", N(index), doc);
        public static RefusalException SharedReferenceAmbiguous(long index, string doc) => Make("shared_reference_ambiguous", N(index), doc);
        public static RefusalException TooManySharedReferences(long limit) => Make("too_many_shared_references", N(limit));
        public static RefusalException ManifestMalformed(string entry) => Make("manifest_malformed", entry);
        public static RefusalException WorkLimitExceeded(string limitName, long limit) => Make("work_limit_exceeded", limitName, N(limit));
    }
}
