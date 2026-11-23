using System;
using System.Collections.Generic;

namespace Rook.Gh2.Reader
{
    /// <summary>The eighteen limits of a limits file (contract/cli.md, contract/limits.json) and its revision.</summary>
    public sealed class Limits
    {
        /// <summary>The largest value a limit may have: a result holds no number of 2^53 or more.</summary>
        public const long LargestValue = 9007199254740991;

        private static readonly string[] NameList =
        {
            "archive_bytes",
            "declared_entries",
            "actual_entries",
            "directory_bytes",
            "entry_uncompressed_bytes",
            "total_uncompressed_bytes",
            "node_depth",
            "total_nodes",
            "total_items",
            "string_bytes",
            "array_elements",
            "cluster_nesting",
            "shared_references",
            "expanded_documents",
            "expanded_objects",
            "expanded_bytes",
            "total_work",
            "result_bytes",
        };

        private readonly Dictionary<string, long> _values = new Dictionary<string, long>(StringComparer.Ordinal);

        /// <summary>The eighteen names, in the order of contract/limits.json.</summary>
        public static IReadOnlyList<string> Names => NameList;

        /// <param name="revision">The revision string of the limits.</param>
        /// <param name="values">A value from 0 to 2^53 - 1 for each of the eighteen names, and no other name.</param>
        public Limits(string revision, IReadOnlyDictionary<string, long> values)
        {
            Revision = revision ?? throw new ArgumentNullException(nameof(revision));
            if (values == null) throw new ArgumentNullException(nameof(values));
            if (values.Count != NameList.Length) throw new ArgumentException("a limits set holds exactly the eighteen names", nameof(values));
            foreach (string name in NameList)
            {
                if (!values.TryGetValue(name, out long value)) throw new ArgumentException("the limit " + name + " is missing", nameof(values));
                if (value < 0 || value > LargestValue) throw new ArgumentException("the limit " + name + " is not from 0 to 2^53 - 1", nameof(values));
                _values[name] = value;
            }
            ArchiveBytes = _values["archive_bytes"];
            DeclaredEntries = _values["declared_entries"];
            ActualEntries = _values["actual_entries"];
            DirectoryBytes = _values["directory_bytes"];
            EntryUncompressedBytes = _values["entry_uncompressed_bytes"];
            TotalUncompressedBytes = _values["total_uncompressed_bytes"];
            NodeDepth = _values["node_depth"];
            TotalNodes = _values["total_nodes"];
            TotalItems = _values["total_items"];
            StringBytes = _values["string_bytes"];
            ArrayElements = _values["array_elements"];
            ClusterNesting = _values["cluster_nesting"];
            SharedReferences = _values["shared_references"];
            ExpandedDocuments = _values["expanded_documents"];
            ExpandedObjects = _values["expanded_objects"];
            ExpandedBytes = _values["expanded_bytes"];
            TotalWork = _values["total_work"];
            ResultBytes = _values["result_bytes"];
        }

        public string Revision { get; }

        public long ArchiveBytes { get; }
        public long DeclaredEntries { get; }
        public long ActualEntries { get; }
        public long DirectoryBytes { get; }
        public long EntryUncompressedBytes { get; }
        public long TotalUncompressedBytes { get; }
        public long NodeDepth { get; }
        public long TotalNodes { get; }
        public long TotalItems { get; }
        public long StringBytes { get; }
        public long ArrayElements { get; }
        public long ClusterNesting { get; }
        public long SharedReferences { get; }
        public long ExpandedDocuments { get; }
        public long ExpandedObjects { get; }
        public long ExpandedBytes { get; }
        public long TotalWork { get; }

        /// <summary>The largest canonical output, of <c>inspect</c> or of <c>tree</c>, in bytes.</summary>
        public long ResultBytes { get; }

        /// <summary>The value of a limit by its name in the limits file.</summary>
        public long this[string name] => _values[name];

        /// <summary>
        /// Reads a limits file: a JSON object with a string <c>revision</c> and an object <c>limits</c> holding, for each of the
        /// eighteen names, an object whose <c>value</c> is a non-negative integer. Other members of the file and of a limit
        /// are ignored. Anything else is not valid.
        /// </summary>
        /// <exception cref="ContractFileException">The file is not valid.</exception>
        public static Limits Parse(ReadOnlySpan<byte> utf8Json)
        {
            JValue root = CanonicalJson.Parse(utf8Json, allowOtherNumbers: true);
            if (root is not JObject file) throw new ContractFileException("a limits file is a JSON object");
            if (file.Get("revision") is not JString revision) throw new ContractFileException("a limits file has a string revision");
            if (file.Get("limits") is not JObject limits) throw new ContractFileException("a limits file has an object limits");

            var values = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, JValue> member in limits.Members)
            {
                if (Array.IndexOf(NameList, member.Key) < 0)
                    throw new ContractFileException("the limits file names a limit this reader does not know: " + member.Key);
                if (member.Value is not JObject limit)
                    throw new ContractFileException("the limit " + member.Key + " is not an object");
                if (limit.Get("value") is not JNumber number || !number.IsInteger || number.HasSign || number.Value < 0 || number.Value > LargestValue)
                    throw new ContractFileException("the value of the limit " + member.Key + " is not a non-negative integer below 2^53");
                values[member.Key] = number.Value;
            }
            foreach (string name in NameList)
                if (!values.ContainsKey(name)) throw new ContractFileException("the limits file lacks the limit " + name);
            return new Limits(revision.Value, values);
        }
    }
}
