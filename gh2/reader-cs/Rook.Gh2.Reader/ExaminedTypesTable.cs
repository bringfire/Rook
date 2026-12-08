using System;
using System.Collections.Generic;

namespace Rook.Gh2.Reader
{
    /// <summary>The examined types and their allowed fields (contract/examined-types-table.json, format description §5).</summary>
    public sealed class ExaminedTypesTable
    {
        private readonly Dictionary<Guid, ExaminedType> _types;

        private ExaminedTypesTable(string revision, Dictionary<Guid, ExaminedType> types)
        {
            Revision = revision;
            _types = types;
        }

        public string Revision { get; }

        internal ExaminedType? Find(Guid typeId) => _types.TryGetValue(typeId, out ExaminedType? type) ? type : null;

        /// <summary>
        /// Reads a table file: a JSON object with a string <c>revision</c> and an array <c>types</c> whose members have the
        /// members a reader uses: <c>type_id</c>, <c>kind</c>, <c>fields</c>, <c>children</c>, <c>traversed_children</c>.
        /// </summary>
        /// <exception cref="ContractFileException">The file is not valid.</exception>
        public static ExaminedTypesTable Parse(ReadOnlySpan<byte> utf8Json)
        {
            JValue root = CanonicalJson.Parse(utf8Json, allowOtherNumbers: true);
            if (root is not JObject file) throw Invalid("a table file is a JSON object");
            if (file.Get("revision") is not JString revision) throw Invalid("a table file has a string revision");
            if (file.Get("types") is not JArray types) throw Invalid("a table file has an array types");

            var map = new Dictionary<Guid, ExaminedType>();
            foreach (JValue item in types.Items)
            {
                ExaminedType type = ParseType(item);
                if (!map.TryAdd(type.Id, type)) throw Invalid("a type id is listed twice: " + type.IdText);
            }
            return new ExaminedTypesTable(revision.Value, map);
        }

        private static ContractFileException Invalid(string message) => new ContractFileException("the table file is not valid: " + message);

        private static ExaminedType ParseType(JValue value)
        {
            if (value is not JObject o) throw Invalid("a type is an object");
            if (o.Get("type_id") is not JString id || !IsLowerGuid(id.Value)) throw Invalid("a type has a type_id in lower-case GUID text");
            if (o.Get("kind") is not JString kind || Array.IndexOf(ExaminedType.Kinds, kind.Value) < 0) throw Invalid("a type has a kind this reader knows");
            if (o.Get("fields") is not JArray fields) throw Invalid("a type has an array fields");
            if (o.Get("children") is not JArray children) throw Invalid("a type has an array children");
            if (o.Get("traversed_children") is not JArray traversed) throw Invalid("a type has an array traversed_children");

            var type = new ExaminedType(Guid.ParseExact(id.Value, "D"), id.Value, kind.Value);

            foreach (JValue f in fields.Items)
            {
                if (f is not JObject fo) throw Invalid("a field is an object");
                if (fo.Get("path") is not JString path) throw Invalid("a field of a type has a path");
                PathNode node = path.Value == "blob" ? type.Blob : path.Value == "obj" ? type.Obj : throw Invalid("a field of a type has the path blob or obj");
                FieldSpec spec = ParseField(fo, node);
                type.Steps.Add(new PresenceStep(node, spec));
            }

            var named = new List<(PathNode Node, string Path)>();   // every child path and traversed path of the type
            foreach (JValue c in children.Items)
            {
                if (c is not JObject co) throw Invalid("a child is an object");
                if (co.Get("path") is not JString path) throw Invalid("a child has a path");
                if (co.Get("multiplicity") is not JString multiplicity) throw Invalid("a child has a multiplicity");
                bool one = multiplicity.Value == "one";
                if (!one && multiplicity.Value != "optional" && multiplicity.Value != "indexed") throw Invalid("a multiplicity is one, optional or indexed");
                // A path that ends in [*] is always indexed, and only such a path is.
                if (path.Value.EndsWith("[*]", StringComparison.Ordinal) != (multiplicity.Value == "indexed"))
                    throw Invalid("a child is indexed exactly when its path ends in [*]: " + path.Value);
                if (co.Get("fields") is not JArray childFields) throw Invalid("a child has an array fields");
                PathNode node = type.NodeAt(path.Value) ?? throw Invalid("a child path begins with obj/ and names one node per segment");
                if (node.Listed) throw Invalid("a child path is listed twice: " + path.Value);
                named.Add((node, path.Value));
                node.Listed = true;
                node.One = one;
                type.Steps.Add(new PresenceStep(node, null));
                foreach (JValue f in childFields.Items)
                {
                    if (f is not JObject fo) throw Invalid("a field is an object");
                    FieldSpec spec = ParseField(fo, node);
                    type.Steps.Add(new PresenceStep(node, spec));
                }
            }

            foreach (JValue t in traversed.Items)
            {
                if (t is not JString path) throw Invalid("a traversed child is a path");
                PathNode node = type.NodeAt(path.Value) ?? throw Invalid("a traversed child path begins with obj/ and names one node per segment");
                // Not named by cli.md; the reading that refuses more: a traversed child listed twice, or listed as a child too.
                if (node.Traversed) throw Invalid("a traversed child is listed twice: " + path.Value);
                if (node.Listed) throw Invalid("a path is both a child and a traversed child: " + path.Value);
                node.Traversed = true;
                named.Add((node, path.Value));
            }

            // What lies below a traversed child is not judged by the row, so the row names no path there: no child
            // path (cli.md) and, by the reading that refuses more, no further traversed path.
            foreach ((PathNode node, string path) in named)
                for (PathNode? above = node.Parent; above != null; above = above.Parent)
                    if (above.Traversed) throw Invalid("a path lies below a traversed child: " + path);

            return type;
        }

        private static FieldSpec ParseField(JObject fo, PathNode node)
        {
            if (fo.Get("name") is not JString name) throw Invalid("a field has a name");
            if (fo.Get("indexed") is not JBool indexed) throw Invalid("a field has a Boolean indexed");
            if (fo.Get("channel") is not JString channel) throw Invalid("a field has a channel");
            bool bag = channel.Value == "keyed-bag";
            if (!bag && channel.Value != "store") throw Invalid("a channel is store or keyed-bag");
            if (fo.Get("value_types") is not JArray valueTypes) throw Invalid("a field has an array value_types");
            if (fo.Get("presence") is not JString presence) throw Invalid("a field has a presence");
            bool always = presence.Value == "always";
            if (!always && presence.Value != "optional") throw Invalid("a presence is always or optional");

            var codes = new List<int>();
            foreach (JValue v in valueTypes.Items)
            {
                if (v is not JString typeName) throw Invalid("a value type is a type name");
                string text = typeName.Value;
                bool array = text.EndsWith("[]", StringComparison.Ordinal);
                int code = TreeValue.CodeOf(array ? text.Substring(0, text.Length - 2) : text);
                if (code == 0) throw Invalid("a value type is not a type name of the format: " + text);
                // Not named by cli.md; the reading that refuses more: a value type listed twice in one field.
                if (codes.Contains(array ? -code : code)) throw Invalid("a value type is listed twice: " + text);
                codes.Add(array ? -code : code);
            }

            if (codes.Count == 0) throw Invalid("a field has at least one value type");

            var typ = new List<int>();
            if (bag)
            {
                // A key carries no index of its own: a keyed-bag field with indexed true is not valid.
                if (indexed.Value) throw Invalid("a keyed-bag field is not indexed");
                if (fo.Get("typ") is not JArray typValues) throw Invalid("a keyed-bag field has an array typ");
                if (typValues.Items.Count == 0) throw Invalid("a keyed-bag field has at least one typ");
                foreach (JValue v in typValues.Items)
                {
                    if (v is not JNumber n || !n.IsInteger || n.Value < int.MinValue || n.Value > int.MaxValue) throw Invalid("a typ is an integer of 32 bits");
                    if (typ.Contains((int)n.Value)) throw Invalid("a typ is listed twice in one field");
                    typ.Add((int)n.Value);
                }
            }

            string cause = bag
                ? node.Text + " | key:" + name.Value
                : node.Text + " | " + name.Value + (indexed.Value ? "[*]" : string.Empty);
            var spec = new FieldSpec(name.Value, indexed.Value, bag, typ.ToArray(), codes.ToArray(), always, cause);
            if (bag)
            {
                if (!node.BagFields.TryAdd(name.Value, spec)) throw Invalid("a key is listed twice: " + cause);
                node.RecordBagMax(spec.NameUtf8.Length);
            }
            else
            {
                if (!node.StoreFields.TryAdd((name.Value, indexed.Value), spec)) throw Invalid("a field is listed twice: " + cause);
                node.RecordStoreMax(spec.NameUtf8.Length);
            }
            return spec;
        }

        private static bool IsLowerGuid(string text)
        {
            if (text.Length != 36) return false;
            for (int i = 0; i < 36; i++)
            {
                char c = text[i];
                if (i == 8 || i == 13 || i == 18 || i == 23)
                {
                    if (c != '-') return false;
                }
                else if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }
    }

    /// <summary>One listed field: an item of a node, or a key of a keyed bag.</summary>
    internal sealed class FieldSpec
    {
        public FieldSpec(string name, bool indexed, bool keyedBag, int[] typ, int[] valueTypes, bool always, string cause)
        {
            Name = name;
            Indexed = indexed;
            KeyedBag = keyedBag;
            Typ = typ;
            ValueTypes = valueTypes;
            Always = always;
            Cause = cause;
            NameUtf8 = System.Text.Encoding.UTF8.GetBytes(name);
        }

        public string Name { get; }
        public byte[] NameUtf8 { get; }
        public bool Indexed { get; }
        public bool KeyedBag { get; }
        public int[] Typ { get; }

        /// <summary>The allowed stored type codes; an array is the negative code, as stored.</summary>
        public int[] ValueTypes { get; }

        public bool Always { get; }

        /// <summary>The field as a cause writes it: <c>obj | Access</c>, <c>obj | Dependency[*]</c>, <c>obj/CustomValues | key:FilePath</c>.</summary>
        public string Cause { get; }

        public bool AllowsType(int storedCode) => Array.IndexOf(ValueTypes, storedCode) >= 0;

        public bool AllowsTyp(int typ) => Array.IndexOf(Typ, typ) >= 0;
    }

    /// <summary>A node position inside an object of one type: <c>blob</c>, <c>obj</c>, or a path below <c>obj</c>.</summary>
    internal sealed class PathNode
    {
        public PathNode(string text, int id, PathNode? parent)
        {
            Text = text;
            Id = id;
            Parent = parent;
        }

        public string Text { get; }
        public int Id { get; }
        public PathNode? Parent { get; }

        /// <summary>True for blob, obj and every path the table lists as a child.</summary>
        public bool Listed { get; set; }

        public bool One { get; set; }
        public bool Traversed { get; set; }

        /// <summary>The last segment of the path: the node's name and whether it carries an index.</summary>
        public byte[] SegmentUtf8 { get; set; } = Array.Empty<byte>();
        public bool SegmentIndexed { get; set; }

        public int MaxChildNameUtf8Bytes { get; private set; }
        public int MaxStoreNameUtf8Bytes { get; private set; }
        public int MaxBagKeyUtf8Bytes { get; private set; }

        public void RecordChildMax(int bytes) { if (bytes > MaxChildNameUtf8Bytes) MaxChildNameUtf8Bytes = bytes; }
        public void RecordStoreMax(int bytes) { if (bytes > MaxStoreNameUtf8Bytes) MaxStoreNameUtf8Bytes = bytes; }
        public void RecordBagMax(int bytes) { if (bytes > MaxBagKeyUtf8Bytes) MaxBagKeyUtf8Bytes = bytes; }

        public Dictionary<(string Name, bool Indexed), PathNode> Children { get; } = new Dictionary<(string, bool), PathNode>();
        public Dictionary<(string Name, bool Indexed), FieldSpec> StoreFields { get; } = new Dictionary<(string, bool), FieldSpec>();
        public Dictionary<string, FieldSpec> BagFields { get; } = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
    }

    /// <summary>One check of step 5, in the table's order: a child that must be present (Field null), or a field of a node.</summary>
    internal sealed class PresenceStep
    {
        public PresenceStep(PathNode node, FieldSpec? field)
        {
            Node = node;
            Field = field;
        }

        public PathNode Node { get; }
        public FieldSpec? Field { get; }
    }

    internal sealed class ExaminedType
    {
        public static readonly string[] Kinds = { "listen", "shout", "data_to_file", "data_from_file", "image", "cluster", "emap_shader" };

        private int _nextId;

        public ExaminedType(Guid id, string idText, string kind)
        {
            Id = id;
            IdText = idText;
            Kind = kind;
            Blob = new PathNode("blob", _nextId++, null) { Listed = true };
            Obj = new PathNode("obj", _nextId++, Blob) { Listed = true, SegmentUtf8 = "obj"u8.ToArray() };
            Blob.Children.Add(("obj", false), Obj);
            Blob.RecordChildMax(Obj.SegmentUtf8.Length);
        }

        public Guid Id { get; }
        public string IdText { get; }
        public string Kind { get; }
        public PathNode Blob { get; }
        public PathNode Obj { get; }

        /// <summary>The fields and children of the row in the order the table lists them (step 5).</summary>
        public List<PresenceStep> Steps { get; } = new List<PresenceStep>();

        public int PathCount => _nextId;

        /// <summary>The position a path names (<c>obj/Parameters/in/i[*]</c>), made if it is new; null when the text is not a path.</summary>
        public PathNode? NodeAt(string path)
        {
            string[] segments = path.Split('/');
            if (segments.Length < 2 || segments[0] != "obj") return null;
            PathNode node = Obj;
            for (int i = 1; i < segments.Length; i++)
            {
                string segment = segments[i];
                bool indexed = segment.EndsWith("[*]", StringComparison.Ordinal);
                string name = indexed ? segment.Substring(0, segment.Length - 3) : segment;
                if (name.Length == 0 || name.Contains("[*]", StringComparison.Ordinal)) return null;
                if (!node.Children.TryGetValue((name, indexed), out PathNode? child))
                {
                    child = new PathNode(node.Text + "/" + segment, _nextId++, node)
                    {
                        SegmentUtf8 = System.Text.Encoding.UTF8.GetBytes(name),
                        SegmentIndexed = indexed,
                    };
                    node.Children.Add((name, indexed), child);
                    node.RecordChildMax(child.SegmentUtf8.Length);
                }
                node = child;
            }
            return node;
        }
    }
}
