using System;
using System.Collections.Generic;
using System.Text;

namespace Rook.Gh2.Reader
{
    /// <summary>One key of a keyed bag (format description §6): its text, its Typ, and its value as an item or as a child node.</summary>
    internal struct BagKey
    {
        public int KeyOff;
        public int KeyLen;
        public int Typ;
        public bool HasTyp;
        public bool HasValue;
        public int ValueNode;    // the child node Val[i]; -1 when the value is an item
        public int ValueCode;    // the stored type code of the item Val[i]
        public int ValueCount;
        public int ValueOff;
    }

    /// <summary>Reads a node named CustomValues by rules K-1 to K-3.</summary>
    internal sealed class KeyedBag
    {
        public BagKey[] Keys = new BagKey[8];
        public int Count;

        /// <summary>True when the node follows K-1 to K-3; the keys are then in the order of their index.</summary>
        public bool TryRead(NodeTable t, int node)
        {
            Count = 0;
            ReadOnlySpan<byte> data = t.Data;
            bool hasCount = false;
            int declared = 0;
            int typs = 0;

            ItemReader items = t.Items(node);
            while (items.MoveNext())
            {
                if (items.NameIs("Count"u8))
                {
                    // K-1: one item Count, an Integer32 that is not negative.
                    if (hasCount || items.Index != -1 || items.Code != Wire.Integer32) return false;
                    declared = Wire.Int32(data, items.ValueOff);
                    if (declared < 0) return false;
                    hasCount = true;
                }
                else if (items.NameIs("Key"u8))
                {
                    // K-2: Key[i] is a String, for exactly i = 0 .. Count-1.
                    if (!hasCount || items.Code != Wire.String || items.Index != Count || items.Index >= declared) return false;
                    if (Count == Keys.Length) Array.Resize(ref Keys, Keys.Length * 2);
                    int p = items.ValueOff;
                    int length = Wire.ReadLength(data, ref p);
                    Keys[Count++] = new BagKey { KeyOff = p, KeyLen = length, ValueNode = -1 };
                }
                else if (items.NameIs("Typ"u8))
                {
                    // K-2: Typ[i] is an Integer32, for exactly i = 0 .. Count-1.
                    if (items.Code != Wire.Integer32 || items.Index != typs || items.Index >= Count) return false;
                    Keys[typs].Typ = Wire.Int32(data, items.ValueOff);
                    Keys[typs].HasTyp = true;
                    typs++;
                }
                else if (items.NameIs("Val"u8))
                {
                    // K-3: exactly one Val[i] for each i, and none for any other index.
                    int i = items.Index;
                    if (i < 0 || i >= Count || Keys[i].HasValue) return false;
                    Keys[i].HasValue = true;
                    Keys[i].ValueCode = items.Code;
                    Keys[i].ValueCount = items.Count;
                    Keys[i].ValueOff = items.ValueOff;
                }
                else
                {
                    return false;   // K-1: the other items are named Key, Typ or Val
                }
            }
            if (!hasCount || Count != declared || typs != declared) return false;

            // K-1: children, if any, are named Val. K-3: a value is an item or a child node, not both.
            int end = t.Nodes[node].Next;
            for (int child = node + 1; child < end; child = t.Nodes[child].Next)
            {
                if (!t.NameIs(child, "Val"u8)) return false;
                int i = t.Nodes[child].Index;
                if (i < 0 || i >= Count || Keys[i].HasValue) return false;
                Keys[i].HasValue = true;
                Keys[i].ValueNode = child;
            }
            for (int i = 0; i < Count; i++)
                if (!Keys[i].HasValue) return false;

            // K-2: no key text occurs twice.
            if (Count > 1)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < Count; i++)
                    if (!seen.Add(Encoding.UTF8.GetString(data.Slice(Keys[i].KeyOff, Keys[i].KeyLen)))) return false;
            }
            return true;
        }

        /// <summary>The index of the key with this text whose value is an item; -1 when there is none.</summary>
        public int FindItemKey(ReadOnlySpan<byte> data, ReadOnlySpan<byte> text)
        {
            for (int i = 0; i < Count; i++)
                if (Keys[i].ValueNode < 0 && data.Slice(Keys[i].KeyOff, Keys[i].KeyLen).SequenceEqual(text)) return i;
            return -1;
        }
    }

    /// <summary>A stored document: the root, or the InnerDocument an object carries.</summary>
    internal sealed class StoredDocument
    {
        public string Path = string.Empty;
        public int DocNode;
        public int[] Blobs = Array.Empty<int>();
        public ObjectInfo[] Objects = Array.Empty<ObjectInfo>();
        public int Nesting;
        public long References = 1;
        public int NextObject;
        public readonly Dictionary<Guid, StoredDocument> Carried = new Dictionary<Guid, StoredDocument>();
        public readonly List<StoredDocument> Inner = new List<StoredDocument>();   // in the order of their carriers

        // live(D) of canonical-form.md §4, filled in phase 10.
        public long LiveDocuments, LiveObjects, LiveNodes, LiveItems, LiveElements, LiveBytes;
    }

    internal struct ObjectInfo
    {
        public int Obj;
        public Guid TypeId;
        public Guid InstanceId;
        public ExaminedType? Type;
        public StoredDocument? Inner;
        public bool Stored;
    }

    /// <summary>
    /// Phases 8 to 10 and the inspection result: documents in pre-order and objects by index (format description §4 to §7),
    /// then the manifests (§8), then the work limits (canonical-form.md §4).
    /// </summary>
    internal sealed class Inspector
    {
        private struct Visit
        {
            public int Node;
            public PathNode? Path;
            public PathNode? ParentPath;
        }

        private readonly ExaminedTypesTable _table;
        private readonly Limits _limits;
        private readonly List<ZipEntry> _entries;
        private readonly ZipEntry? _requirements;
        private readonly ZipEntry? _plugins;
        private readonly TreeTotals _totals;
        private readonly NodeTable _t;

        private readonly List<StoredDocument> _documents = new List<StoredDocument>();
        private readonly List<Visit> _visits = new List<Visit>();
        private readonly List<int> _walkNext = new List<int>();
        private readonly List<PathNode?> _walkPath = new List<PathNode?>();
        private readonly KeyedBag _bag = new KeyedBag();
        private readonly Dictionary<ExaminedType, List<int>[]> _occurrences = new Dictionary<ExaminedType, List<int>[]>();

        public Inspector(ExaminedTypesTable table, Limits limits, List<ZipEntry> entries, ZipEntry document, ZipEntry? requirements, ZipEntry? plugins, TreeTotals totals)
        {
            _table = table;
            _limits = limits;
            _entries = entries;
            _requirements = requirements;
            _plugins = plugins;
            _totals = totals;
            _t = document.Tree!;
        }

        private static string Text(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

        private List<int>? _requirementPlugins;
        private List<PluginLine>? _pluginLines;
        private StoredCounts _stored;

        /// <summary>Phases 8, 9 and 10 up to the expanded limits. The size of the output is judged while it is written.</summary>
        public void Check()
        {
            CheckDocuments();                              // phase 8
            _requirementPlugins = CheckRequirements();     // phase 9
            _pluginLines = CheckPluginsTxt();
            CheckWork(out _stored);                        // phase 10
        }

        /// <summary>A first size for the output buffer: it grows if the result is longer.</summary>
        public long OutputGuess => 4096 + _stored.Objects * 260;

        /// <summary>Writes the inspection result. May be called more than once after <see cref="Check"/>: it changes nothing.</summary>
        public void Write(CanonWriter w, byte[] fileHash, int fileLength, byte[] versionBytes) =>
            WriteResult(w, fileHash, fileLength, versionBytes, _requirementPlugins, _pluginLines, _stored);

        // ------------------------------------------------------------------ phase 8: documents and objects

        private void CheckDocuments()
        {
            // D-1: Document.root holds one node named Document.
            if (!_t.NameIs(0, "Document"u8) || _t.Nodes[0].Index != -1) throw Refuse.ObjectMalformed(-1, string.Empty);
            var open = new List<StoredDocument> { OpenDocument(0, string.Empty, 0) };
            while (open.Count > 0)
            {
                StoredDocument doc = open[open.Count - 1];
                if (doc.NextObject == doc.Blobs.Length)
                {
                    open.RemoveAt(open.Count - 1);
                    continue;
                }
                int k = doc.NextObject++;
                // An inner document is checked completely before the next object of its carrier's document.
                StoredDocument? inner = CheckObject(doc, k);
                if (inner != null) open.Add(inner);
            }
        }

        /// <summary>D-2 and D-3 for a document node; the document then joins the list of stored documents, in pre-order.</summary>
        private StoredDocument OpenDocument(int docNode, string path, int nesting)
        {
            // D-2: exactly one child named Objects.
            int objects = -1;
            int named = 0;
            int end = _t.Nodes[docNode].Next;
            for (int child = docNode + 1; child < end; child = _t.Nodes[child].Next)
            {
                if (!_t.NameIs(child, "Objects"u8)) continue;
                named++;
                objects = child;
            }
            if (named != 1 || _t.Nodes[objects].Index != -1) throw Refuse.ObjectMalformed(-1, path);

            // D-3: exactly one item, No, an Integer32 that is not negative; exactly No children, blob[0], blob[1], ...
            NodeRec list = _t.Nodes[objects];
            if (list.ItemCount != 1) throw Refuse.ObjectMalformed(-1, path);
            ItemReader items = _t.Items(objects);
            items.MoveNext();
            if (!items.NameIs("No"u8) || items.Index != -1 || items.Code != Wire.Integer32) throw Refuse.ObjectMalformed(-1, path);
            int no = Wire.Int32(_t.Data, items.ValueOff);
            if (no < 0 || list.ChildCount != no) throw Refuse.ObjectMalformed(-1, path);
            var blobs = new int[no];
            int blob = objects + 1;
            for (int k = 0; k < no; k++)
            {
                // Every breach of D-3 reports object index -1, also a blob that is not the one its position calls for.
                if (!_t.NameIs(blob, "blob"u8) || _t.Nodes[blob].Index != k) throw Refuse.ObjectMalformed(-1, path);
                blobs[k] = blob;
                blob = _t.Nodes[blob].Next;
            }

            var doc = new StoredDocument
            {
                Path = path,
                DocNode = docNode,
                Blobs = blobs,
                Objects = new ObjectInfo[no],
                Nesting = nesting,
            };
            _documents.Add(doc);
            return doc;
        }

        /// <summary>All checks of one object, in the order of format description §5; returns the document it carries, if any.</summary>
        private StoredDocument? CheckObject(StoredDocument doc, int k)
        {
            int blob = doc.Blobs[k];

            // Step 1. D-4: a blob has exactly one child, named obj.
            if (_t.Nodes[blob].ChildCount != 1) throw Refuse.ObjectMalformed(k, doc.Path);
            int obj = blob + 1;
            if (!_t.NameIs(obj, "obj"u8) || _t.Nodes[obj].Index != -1) throw Refuse.ObjectMalformed(k, doc.Path);

            // D-5: exactly one item __ioid and one item id, both Guid128, not arrays.
            int ioids = 0, ids = 0, ioidOff = 0, idOff = 0;
            bool ioidGood = false, idGood = false;
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (items.NameIs("__ioid"u8))
                {
                    ioids++;
                    ioidGood = items.Index == -1 && items.Code == Wire.Guid128;
                    ioidOff = items.ValueOff;
                }
                else if (items.NameIs("id"u8))
                {
                    ids++;
                    idGood = items.Index == -1 && items.Code == Wire.Guid128;
                    idOff = items.ValueOff;
                }
            }
            if (ioids != 1 || ids != 1 || !ioidGood || !idGood) throw Refuse.ObjectMalformed(k, doc.Path);

            var typeId = new Guid(_t.Data.AsSpan(ioidOff, 16));
            var instanceId = new Guid(_t.Data.AsSpan(idOff, 16));
            ExaminedType? type = _table.Find(typeId);
            doc.Objects[k] = new ObjectInfo { Obj = obj, TypeId = typeId, InstanceId = instanceId, Type = type };

            if (type != null)
            {
                WalkObject(type, blob);
                CheckBags(doc, k);            // still step 1: K-1 to K-3 for every bag in it
                CheckPathForms(doc, k);       // step 2
                CheckFieldTypes(doc, k);      // step 3
                CheckListed(doc, k, type);    // step 4
                CheckPresent(doc, k, type);   // step 5
            }
            return CheckCluster(doc, k, obj); // step 6
        }

        /// <summary>
        /// Lists the nodes of an object in file order (the blob, the obj and everything below) with their position in the
        /// type's row, leaving out traversed children and what is below them.
        /// </summary>
        private void WalkObject(ExaminedType type, int blob)
        {
            _visits.Clear();
            _walkNext.Clear();
            _walkPath.Clear();
            int end = _t.Nodes[blob].Next;
            int i = blob;
            while (i < end)
            {
                while (_walkNext.Count > 0 && i >= _walkNext[_walkNext.Count - 1])
                {
                    _walkNext.RemoveAt(_walkNext.Count - 1);
                    _walkPath.RemoveAt(_walkPath.Count - 1);
                }
                PathNode? parentPath = _walkPath.Count > 0 ? _walkPath[_walkPath.Count - 1] : null;
                PathNode? path = null;
                if (i == blob)
                {
                    path = type.Blob;
                }
                else if (parentPath != null)
                {
                    parentPath.Children.TryGetValue((Text(_t.Name(i)), _t.Nodes[i].Index >= 0), out path);
                }
                if (path != null && path.Traversed)
                {
                    i = _t.Nodes[i].Next;
                    continue;
                }
                _visits.Add(new Visit { Node = i, Path = path, ParentPath = parentPath });
                _walkNext.Add(_t.Nodes[i].Next);
                _walkPath.Add(path);
                i++;
            }
        }

        private bool IsBag(int node) => _t.NameIs(node, "CustomValues"u8);

        private void CheckBags(StoredDocument doc, int k)
        {
            foreach (Visit visit in _visits)
                if (IsBag(visit.Node) && !_bag.TryRead(_t, visit.Node)) throw Refuse.ObjectMalformed(k, doc.Path);
        }

        private void CheckPathForms(StoredDocument doc, int k)
        {
            foreach (Visit visit in _visits)
            {
                ItemReader items = _t.Items(visit.Node);
                while (items.MoveNext())
                {
                    if (items.Code != Wire.FilePath) continue;
                    // Supported: both forms, or the relative form only.
                    TreeValue.PathForms(_t.Data, items.ValueOff, out _, out bool relative);
                    if (!relative) throw Refuse.StoredPathFormUnsupported(k, doc.Path);
                }
            }
        }

        private void CheckFieldTypes(StoredDocument doc, int k)
        {
            foreach (Visit visit in _visits)
            {
                PathNode? path = visit.Path;
                if (path == null) continue;
                if (IsBag(visit.Node))
                {
                    _bag.TryRead(_t, visit.Node);
                    for (int i = 0; i < _bag.Count; i++)
                    {
                        BagKey key = _bag.Keys[i];
                        if (key.ValueNode >= 0) continue;   // a node-valued key is an unlisted child, not a field
                        if (!path.BagFields.TryGetValue(Text(_t.Data.AsSpan(key.KeyOff, key.KeyLen)), out FieldSpec? spec)) continue;
                        if (!spec.AllowsTyp(key.Typ) || !spec.AllowsType(key.ValueCode))
                            throw Refuse.ExaminedFieldWrongType(k, doc.Path, spec.Cause);
                    }
                }
                else
                {
                    ItemReader items = _t.Items(visit.Node);
                    while (items.MoveNext())
                    {
                        if (!path.StoreFields.TryGetValue((Text(items.Name), items.Index >= 0), out FieldSpec? spec)) continue;
                        if (!spec.AllowsType(items.Code)) throw Refuse.ExaminedFieldWrongType(k, doc.Path, spec.Cause);
                    }
                }
            }
        }

        private List<int>[] OccurrencesOf(ExaminedType type)
        {
            if (!_occurrences.TryGetValue(type, out List<int>[]? lists))
            {
                lists = new List<int>[type.PathCount];
                for (int i = 0; i < lists.Length; i++) lists[i] = new List<int>();
                _occurrences.Add(type, lists);
            }
            foreach (List<int> list in lists) list.Clear();
            return lists;
        }

        private void CheckListed(StoredDocument doc, int k, ExaminedType type)
        {
            List<int>[] occurrences = OccurrencesOf(type);
            foreach (Visit visit in _visits)
            {
                PathNode? path = visit.Path;
                if (path == null || !path.Listed)
                {
                    // An unlisted child is named once and not descended into.
                    string parent = visit.ParentPath == null ? string.Empty : visit.ParentPath.Text;
                    string field = parent + "/" + Text(_t.Name(visit.Node)) + (_t.Nodes[visit.Node].Index >= 0 ? "[*]" : string.Empty) + " (child)";
                    throw Refuse.ExaminedFieldUnexpected(k, doc.Path, field);
                }
                occurrences[path.Id].Add(visit.Node);

                if (IsBag(visit.Node))
                {
                    _bag.TryRead(_t, visit.Node);
                    for (int i = 0; i < _bag.Count; i++)
                    {
                        BagKey key = _bag.Keys[i];
                        if (key.ValueNode >= 0) continue;   // reported below, as the child node Val[i]
                        string text = Text(_t.Data.AsSpan(key.KeyOff, key.KeyLen));
                        if (!path.BagFields.ContainsKey(text))
                            throw Refuse.ExaminedFieldUnexpected(k, doc.Path, path.Text + " | key:" + text);
                    }
                }
                else
                {
                    ItemReader items = _t.Items(visit.Node);
                    while (items.MoveNext())
                    {
                        string name = Text(items.Name);
                        bool indexed = items.Index >= 0;
                        if (!path.StoreFields.ContainsKey((name, indexed)))
                            throw Refuse.ExaminedFieldUnexpected(k, doc.Path, path.Text + " | " + name + (indexed ? "[*]" : string.Empty));
                    }
                }
            }
        }

        private void CheckPresent(StoredDocument doc, int k, ExaminedType type)
        {
            List<int>[] occurrences = _occurrences[type];
            foreach (PresenceStep step in type.Steps)
            {
                PathNode path = step.Node;
                if (step.Field == null)
                {
                    // A child marked "one" is present in each occurrence of its parent node.
                    if (!path.One || path.Parent == null) continue;
                    foreach (int parent in occurrences[path.Parent.Id])
                        if (!HasChild(parent, path)) throw Refuse.ExaminedFieldMissing(k, doc.Path, path.Text + " (child)");
                    continue;
                }
                FieldSpec field = step.Field;
                if (!field.Always) continue;
                foreach (int node in occurrences[path.Id])
                    if (!HasField(node, field)) throw Refuse.ExaminedFieldMissing(k, doc.Path, field.Cause);
            }
        }

        private bool HasChild(int parent, PathNode child)
        {
            int end = _t.Nodes[parent].Next;
            for (int node = parent + 1; node < end; node = _t.Nodes[node].Next)
                if ((_t.Nodes[node].Index >= 0) == child.SegmentIndexed && _t.NameIs(node, child.SegmentUtf8)) return true;
            return false;
        }

        private bool HasField(int node, FieldSpec field)
        {
            bool bag = IsBag(node);
            if (field.KeyedBag != bag) return false;
            byte[] name = field.NameUtf8;
            if (bag)
            {
                _bag.TryRead(_t, node);
                return _bag.FindItemKey(_t.Data, name) >= 0;
            }
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
                if ((items.Index >= 0) == field.Indexed && items.NameIs(name)) return true;
            return false;
        }

        /// <summary>Step 6: the cluster rules C-1 to C-6, for any object that has InnerDocumentHash or a child InnerDocument.</summary>
        private StoredDocument? CheckCluster(StoredDocument doc, int k, int obj)
        {
            int hashes = 0, hashOff = 0;
            bool hashGood = false;
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (!items.NameIs("InnerDocumentHash"u8)) continue;
                hashes++;
                hashGood = items.Index == -1 && items.Code == Wire.Guid128;
                hashOff = items.ValueOff;
            }
            int inners = 0, innerNode = -1;
            int end = _t.Nodes[obj].Next;
            for (int child = obj + 1; child < end; child = _t.Nodes[child].Next)
            {
                if (!_t.NameIs(child, "InnerDocument"u8)) continue;
                inners++;
                innerNode = child;
            }
            if (hashes == 0 && inners == 0) return null;

            // C-1: a Guid128 hash, and at most one child InnerDocument; never the child without the hash.
            if (hashes != 1 || !hashGood) throw Refuse.ObjectMalformed(k, doc.Path);
            if (inners > 1 || (inners == 1 && _t.Nodes[innerNode].Index != -1)) throw Refuse.ObjectMalformed(k, doc.Path);
            var hash = new Guid(_t.Data.AsSpan(hashOff, 16));

            if (inners == 1)
            {
                // C-2: the object carries a stored inner document. At a carrier: C-5 (nesting), C-4 (the hash already
                // carried in this list), C-6 with the carrier counted as the first reference, and only then its document.
                int nesting = doc.Nesting + 1;
                if (nesting > _limits.ClusterNesting) throw Refuse.ClusterNestingTooDeep(_limits.ClusterNesting);
                if (doc.Carried.ContainsKey(hash)) throw Refuse.SharedReferenceAmbiguous(k, doc.Path);
                if (1 > _limits.SharedReferences) throw Refuse.TooManySharedReferences(_limits.SharedReferences);
                StoredDocument inner = OpenDocument(innerNode, doc.Path + "/" + k.ToString(System.Globalization.CultureInfo.InvariantCulture), nesting);
                doc.Carried.Add(hash, inner);
                doc.Inner.Add(inner);
                doc.Objects[k].Inner = inner;
                doc.Objects[k].Stored = true;
                return inner;
            }

            // At a bound object: C-3, then C-6.
            // C-3: the object is bound to the document an earlier object of the same Objects list carries under this hash.
            if (doc.Carried.TryGetValue(hash, out StoredDocument? target))
            {
                target.References++;
                if (target.References > _limits.SharedReferences) throw Refuse.TooManySharedReferences(_limits.SharedReferences);
                doc.Objects[k].Inner = target;
                doc.Objects[k].Stored = false;
                return null;
            }
            for (int later = k + 1; later < doc.Blobs.Length; later++)
                if (CarriesHash(doc.Blobs[later], hash)) throw Refuse.SharedReferenceFormUnsupported(k, doc.Path);
            throw Refuse.SharedReferenceUnresolved(k, doc.Path);
        }

        /// <summary>True when a later blob of the list holds an obj with this hash and a child InnerDocument.</summary>
        private bool CarriesHash(int blob, Guid hash)
        {
            if (_t.Nodes[blob].ChildCount != 1) return false;
            int obj = blob + 1;
            if (!_t.NameIs(obj, "obj"u8) || _t.Nodes[obj].Index != -1) return false;
            bool same = false;
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (items.NameIs("InnerDocumentHash"u8) && items.Index == -1 && items.Code == Wire.Guid128 &&
                    new Guid(_t.Data.AsSpan(items.ValueOff, 16)) == hash) same = true;
            }
            if (!same) return false;
            int end = _t.Nodes[obj].Next;
            for (int child = obj + 1; child < end; child = _t.Nodes[child].Next)
                if (_t.NameIs(child, "InnerDocument"u8)) return true;
            return false;
        }

        // ------------------------------------------------------------------ phase 9: manifests

        /// <summary>Requirements.root (format description §8); returns its plugin nodes, or null when the entry is absent.</summary>
        private List<int>? CheckRequirements()
        {
            if (_requirements == null) return null;
            NodeTable t = _requirements.Tree!;
            const string entry = "Requirements.root";

            // One node Requirements with exactly one item count and exactly count children plugin[0], plugin[1], ...
            if (!t.NameIs(0, "Requirements"u8) || t.Nodes[0].Index != -1 || t.Nodes[0].ItemCount != 1) throw Refuse.ManifestMalformed(entry);
            ItemReader items = t.Items(0);
            items.MoveNext();
            if (!items.NameIs("count"u8) || items.Index != -1 || items.Code != Wire.Integer32) throw Refuse.ManifestMalformed(entry);
            int count = Wire.Int32(t.Data, items.ValueOff);
            if (count < 0 || t.Nodes[0].ChildCount != count) throw Refuse.ManifestMalformed(entry);

            var plugins = new List<int>();
            int node = 1;
            for (int k = 0; k < count; k++)
            {
                NodeRec plugin = t.Nodes[node];
                if (!t.NameIs(node, "plugin"u8) || plugin.Index != k || plugin.ChildCount != 0 || plugin.ItemCount != 5) throw Refuse.ManifestMalformed(entry);
                // Exactly five items; in the order of the file they are core, id, name, objects, version.
                ItemReader fields = t.Items(node);
                if (!Next(ref fields, "core"u8, Wire.Boolean) ||
                    !Next(ref fields, "id"u8, Wire.Guid128) ||
                    !Next(ref fields, "name"u8, Wire.String) ||
                    !Next(ref fields, "objects"u8, -Wire.Guid128) ||
                    !Next(ref fields, "version"u8, Wire.Version))
                {
                    throw Refuse.ManifestMalformed(entry);
                }
                plugins.Add(node);
                node = plugin.Next;
            }
            return plugins;
        }

        private static bool Next(ref ItemReader items, ReadOnlySpan<byte> name, int code) =>
            items.MoveNext() && items.NameIs(name) && items.Index == -1 && items.Code == code;

        private sealed class PluginLine
        {
            public string Id = string.Empty;
            public string IdText = string.Empty;
            public byte[] Name = Array.Empty<byte>();
            public string Version = string.Empty;
        }

        /// <summary>Plugins.txt (format description §8); returns its lines, or null when the entry is absent.</summary>
        private List<PluginLine>? CheckPluginsTxt()
        {
            if (_plugins == null) return null;
            const string entry = "Plugins.txt";
            ReadOnlySpan<byte> text = _plugins.Bytes!;
            if (!Wire.IsValidUtf8(text)) throw Refuse.ManifestMalformed(entry);

            var lines = new List<PluginLine>();
            int start = 0;
            while (start < text.Length)
            {
                int lf = text.Slice(start).IndexOf((byte)'\n');
                int end = lf < 0 ? text.Length : start + lf;
                ReadOnlySpan<byte> line = text.Slice(start, end - start);
                start = lf < 0 ? text.Length : end + 1;
                // A line ends with CR LF or LF.
                if (lf >= 0 && line.Length > 0 && line[line.Length - 1] == (byte)'\r') line = line.Slice(0, line.Length - 1);
                if (IsBlank(line)) continue;
                PluginLine? parsed = ParsePluginLine(line);
                if (parsed == null) throw Refuse.ManifestMalformed(entry);
                lines.Add(parsed);
            }
            return lines;
        }

        private static bool IsBlank(ReadOnlySpan<byte> line)
        {
            foreach (byte b in line)
                if (b != (byte)' ') return false;
            return true;
        }

        private static bool IsHex(byte b) => (b >= (byte)'0' && b <= (byte)'9') || (b >= (byte)'a' && b <= (byte)'f') || (b >= (byte)'A' && b <= (byte)'F');

        /// <summary>id token, spaces, (version), spaces, "name", then nothing but spaces. Null when the line does not fit.</summary>
        private static PluginLine? ParsePluginLine(ReadOnlySpan<byte> line)
        {
            // A carriage return that does not end the line is not part of any element of a line.
            if (line.IndexOf((byte)'\r') >= 0) return null;

            // The id token: STANDARD or eight hexadecimal digits, then the remaining 27 characters of a GUID's text form.
            if (line.Length < 36) return null;
            ReadOnlySpan<byte> token = line.Slice(0, 36);
            bool standard = token.Slice(0, 8).SequenceEqual("STANDARD"u8);
            for (int i = 0; i < 36; i++)
            {
                byte b = token[i];
                if (i == 8 || i == 13 || i == 18 || i == 23)
                {
                    if (b != (byte)'-') return null;
                }
                else if (i < 8 && standard)
                {
                    continue;
                }
                else if (!IsHex(b))
                {
                    return null;
                }
            }

            int p = 36;
            int spaces = 0;
            while (p < line.Length && line[p] == (byte)' ') { p++; spaces++; }
            if (spaces == 0) return null;

            // ( one to four decimal numbers joined by dots )
            if (p >= line.Length || line[p] != (byte)'(') return null;
            p++;
            int versionStart = p;
            int numbers = 0;
            while (true)
            {
                int digits = 0;
                while (p < line.Length && line[p] >= (byte)'0' && line[p] <= (byte)'9') { p++; digits++; }
                if (digits == 0) return null;
                numbers++;
                if (p < line.Length && line[p] == (byte)'.')
                {
                    p++;
                    continue;
                }
                break;
            }
            if (numbers > 4) return null;
            int versionEnd = p;
            if (p >= line.Length || line[p] != (byte)')') return null;
            p++;

            spaces = 0;
            while (p < line.Length && line[p] == (byte)' ') { p++; spaces++; }
            if (spaces == 0) return null;

            // " a name without " "
            if (p >= line.Length || line[p] != (byte)'"') return null;
            p++;
            int nameStart = p;
            while (p < line.Length && line[p] != (byte)'"') p++;
            if (p >= line.Length) return null;
            int nameEnd = p;
            if (nameEnd == nameStart) return null;
            p++;
            while (p < line.Length)
            {
                if (line[p] != (byte)' ') return null;
                p++;
            }

            string idText = Encoding.ASCII.GetString(token);
            string id = (standard ? "00000000" + idText.Substring(8) : idText).ToLowerInvariant();
            return new PluginLine
            {
                Id = id,
                IdText = idText,
                Name = line.Slice(nameStart, nameEnd - nameStart).ToArray(),
                Version = Encoding.ASCII.GetString(line.Slice(versionStart, versionEnd - versionStart)),
            };
        }

        // ------------------------------------------------------------------ phase 10: work

        private struct StoredCounts
        {
            public long Bytes, Documents, Elements, Items, Nodes, Objects;
        }

        private static long Add(long a, long b)
        {
            long sum = a + b;
            return sum < 0 || sum > long.MaxValue / 2 ? long.MaxValue / 2 : sum;   // stops growing far above any limit
        }

        private static long Times(long a, long b)
        {
            if (a == 0 || b == 0) return 0;
            if (a > (long.MaxValue / 2) / b) return long.MaxValue / 2;
            return a * b;
        }

        private void CheckWork(out StoredCounts stored)
        {
            stored = default;
            stored.Documents = _documents.Count;
            foreach (StoredDocument doc in _documents) stored.Objects += doc.Blobs.Length;
            stored.Nodes = _totals.Nodes;
            stored.Items = _totals.Items;
            stored.Elements = _totals.Elements;
            foreach (ZipEntry entry in _entries)
                if (entry.IsNodeEntry) stored.Bytes += entry.Bytes!.Length;

            if (stored.Nodes + stored.Items + stored.Elements > _limits.TotalWork)
                throw Refuse.WorkLimitExceeded("total_work", _limits.TotalWork);

            // live(D) = own(D) + the sum of live(I) over every object of D bound to a stored inner document I.
            // Documents are in pre-order, so every inner document comes after the one that holds it.
            for (int i = _documents.Count - 1; i >= 0; i--)
            {
                StoredDocument doc = _documents[i];
                NodeRec node = _t.Nodes[doc.DocNode];
                long nodes = node.Next - doc.DocNode;
                long items = _t.ItemsBefore(node.Next) - node.ItemsBefore;
                long elements = _t.ElementsBefore(node.Next) - node.ElementsBefore;
                long bytes = node.End - node.Start;
                if (i == 0)
                {
                    // The root's own part is everything in all node entries except the stored inner documents.
                    nodes = stored.Nodes;
                    items = stored.Items;
                    elements = stored.Elements;
                    bytes = stored.Bytes;
                }
                foreach (StoredDocument inner in doc.Inner)
                {
                    NodeRec innerNode = _t.Nodes[inner.DocNode];
                    nodes -= innerNode.Next - inner.DocNode;
                    items -= _t.ItemsBefore(innerNode.Next) - innerNode.ItemsBefore;
                    elements -= _t.ElementsBefore(innerNode.Next) - innerNode.ElementsBefore;
                    bytes -= innerNode.End - innerNode.Start;
                }
                long documents = 1;
                long objects = doc.Blobs.Length;
                foreach (StoredDocument inner in doc.Inner)
                {
                    documents = Add(documents, Times(inner.References, inner.LiveDocuments));
                    objects = Add(objects, Times(inner.References, inner.LiveObjects));
                    nodes = Add(nodes, Times(inner.References, inner.LiveNodes));
                    items = Add(items, Times(inner.References, inner.LiveItems));
                    elements = Add(elements, Times(inner.References, inner.LiveElements));
                    bytes = Add(bytes, Times(inner.References, inner.LiveBytes));
                }
                doc.LiveDocuments = documents;
                doc.LiveObjects = objects;
                doc.LiveNodes = nodes;
                doc.LiveItems = items;
                doc.LiveElements = elements;
                doc.LiveBytes = bytes;
            }

            StoredDocument root = _documents[0];
            if (root.LiveDocuments > _limits.ExpandedDocuments) throw Refuse.WorkLimitExceeded("expanded_documents", _limits.ExpandedDocuments);
            if (root.LiveObjects > _limits.ExpandedObjects) throw Refuse.WorkLimitExceeded("expanded_objects", _limits.ExpandedObjects);
            if (root.LiveBytes > _limits.ExpandedBytes) throw Refuse.WorkLimitExceeded("expanded_bytes", _limits.ExpandedBytes);
        }

        // ------------------------------------------------------------------ the result

        private void WriteResult(CanonWriter w, byte[] fileHash, int fileLength, byte[] versionBytes, List<int>? requirementPlugins, List<PluginLine>? pluginLines, StoredCounts stored)
        {

            // "archive"
            w.Raw("{\"archive\":{\"entries\":["u8);
            for (int i = 0; i < _entries.Count; i++)
            {
                ZipEntry entry = _entries[i];
                if (i > 0) w.Raw((byte)',');
                w.Raw("{\"kind\":"u8);
                w.Raw(entry.Kind == EntryKind.Node ? "\"node\""u8 : entry.Kind == EntryKind.Text ? "\"text\""u8 : "\"other\""u8);
                w.Raw(",\"name\":"u8);
                w.String(entry.Name);
                w.Raw(",\"sha256\":"u8);
                w.HexString(entry.Sha256);
                w.Raw(",\"uncompressed\":"u8);
                w.Number(entry.UncompressedSize);
                w.Raw((byte)'}');
            }
            w.Raw("],\"format_version\":2,\"sha256\":"u8);
            w.HexString(fileHash);
            w.Raw(",\"size\":"u8);
            w.Number(fileLength);
            w.Raw(",\"version_entry_hex\":"u8);
            w.HexString(versionBytes);
            w.Raw((byte)'}');

            // "declared": one per object of an examined type, in the order of "objects".
            w.Raw(",\"declared\":["u8);
            bool first = true;
            foreach (StoredDocument doc in _documents)
            {
                for (int k = 0; k < doc.Objects.Length; k++)
                {
                    if (doc.Objects[k].Type == null) continue;
                    if (!first) w.Raw((byte)',');
                    first = false;
                    WriteDeclared(w, doc, k);
                }
            }

            // "documents": the stored documents in pre-order.
            w.Raw("],\"documents\":["u8);
            for (int i = 0; i < _documents.Count; i++)
            {
                StoredDocument doc = _documents[i];
                if (i > 0) w.Raw((byte)',');
                w.Raw("{\"doc\":"u8);
                w.String(doc.Path);
                w.Raw(",\"objects\":"u8);
                w.Number(doc.Blobs.Length);
                w.Raw(",\"references\":"u8);
                w.Number(doc.References);
                w.Raw((byte)'}');
            }

            w.Raw("],\"limits_revision\":"u8);
            w.String(_limits.Revision);

            // "manifests"
            w.Raw(",\"manifests\":{\"agree\":"u8);
            bool both = requirementPlugins != null && pluginLines != null;
            if (!both) w.Null(); else w.Bool(SameIds(requirementPlugins!, pluginLines!));
            w.Raw(",\"both_present\":"u8);
            w.Bool(both);
            w.Raw(",\"plugins_txt\":"u8);
            if (pluginLines == null)
            {
                w.Null();
            }
            else
            {
                w.Raw((byte)'[');
                for (int i = 0; i < pluginLines.Count; i++)
                {
                    PluginLine line = pluginLines[i];
                    if (i > 0) w.Raw((byte)',');
                    w.Raw("{\"id\":"u8);
                    w.String(line.Id);
                    w.Raw(",\"id_text\":"u8);
                    w.String(line.IdText);
                    w.Raw(",\"name\":"u8);
                    w.StringUtf8(line.Name);
                    w.Raw(",\"version\":"u8);
                    w.String(line.Version);
                    w.Raw((byte)'}');
                }
                w.Raw((byte)']');
            }
            w.Raw(",\"requirements\":"u8);
            if (requirementPlugins == null)
            {
                w.Null();
            }
            else
            {
                NodeTable t = _requirements!.Tree!;
                w.Raw((byte)'[');
                for (int i = 0; i < requirementPlugins.Count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    ItemReader fields = t.Items(requirementPlugins[i]);
                    fields.MoveNext();
                    w.Raw("{\"core\":"u8);
                    w.Bool(t.Data[fields.ValueOff] != 0);
                    fields.MoveNext();
                    w.Raw(",\"id\":"u8);
                    TreeValue.WriteGuid(w, t.Data.AsSpan(fields.ValueOff, 16));
                    fields.MoveNext();
                    w.Raw(",\"name\":"u8);
                    int p = fields.ValueOff;
                    TreeValue.WriteSingle(w, Wire.String, t.Data, ref p);
                    fields.MoveNext();
                    // "objects" is an array of the result: always listed in full.
                    w.Raw(",\"objects\":["u8);
                    for (int g = 0; g < fields.Count; g++)
                    {
                        if (g > 0) w.Raw((byte)',');
                        TreeValue.WriteGuid(w, t.Data.AsSpan(fields.ValueOff + 16 * g, 16));
                    }
                    fields.MoveNext();
                    w.Raw("],\"version\":"u8);
                    TreeValue.WriteVersion(w, t.Data.AsSpan(fields.ValueOff, 16));
                    w.Raw((byte)'}');
                }
                w.Raw((byte)']');
            }
            w.Raw((byte)'}');

            // "objects": grouped by document in the order of "documents", by index within a document.
            w.Raw(",\"objects\":["u8);
            first = true;
            var unexamined = new Dictionary<Guid, long>();
            foreach (StoredDocument doc in _documents)
            {
                for (int k = 0; k < doc.Objects.Length; k++)
                {
                    ObjectInfo o = doc.Objects[k];
                    if (!first) w.Raw((byte)',');
                    first = false;
                    w.Raw("{\"doc\":"u8);
                    w.String(doc.Path);
                    w.Raw(o.Type != null ? ",\"examined\":true,\"index\":"u8 : ",\"examined\":false,\"index\":"u8);
                    w.Number(k);
                    w.Raw(",\"inner\":"u8);
                    if (o.Inner == null)
                    {
                        w.Null();
                    }
                    else
                    {
                        w.Raw("{\"doc\":"u8);
                        w.String(o.Inner.Path);
                        w.Raw(o.Stored ? ",\"stored\":true}"u8 : ",\"stored\":false}"u8);
                    }
                    w.Raw(",\"instance_id\":"u8);
                    WriteGuid(w, o.InstanceId);
                    w.Raw(",\"type_id\":"u8);
                    WriteGuid(w, o.TypeId);
                    w.Raw((byte)'}');
                    if (o.Type == null)
                    {
                        unexamined.TryGetValue(o.TypeId, out long seen);
                        unexamined[o.TypeId] = seen + 1;
                    }
                }
            }

            w.Raw("],\"schema\":\"rook.gh2.inspection/1\",\"table_revision\":"u8);
            w.String(_table.Revision);

            // "unexamined": sorted by type_id as text.
            var rows = new List<KeyValuePair<string, long>>(unexamined.Count);
            foreach (KeyValuePair<Guid, long> pair in unexamined) rows.Add(new KeyValuePair<string, long>(pair.Key.ToString("D"), pair.Value));
            rows.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            w.Raw(",\"unexamined\":["u8);
            for (int i = 0; i < rows.Count; i++)
            {
                if (i > 0) w.Raw((byte)',');
                w.Raw("{\"count\":"u8);
                w.Number(rows[i].Value);
                w.Raw(",\"type_id\":"u8);
                w.String(rows[i].Key);
                w.Raw((byte)'}');
            }

            // "work"
            StoredDocument root = _documents[0];
            w.Raw("],\"work\":{\"expanded\":"u8);
            WriteCounts(w, root.LiveBytes, root.LiveDocuments, root.LiveElements, root.LiveItems, root.LiveNodes, root.LiveObjects);
            w.Raw(",\"stored\":"u8);
            WriteCounts(w, stored.Bytes, stored.Documents, stored.Elements, stored.Items, stored.Nodes, stored.Objects);
            w.Raw("}}"u8);
        }

        private static void WriteCounts(CanonWriter w, long bytes, long documents, long elements, long items, long nodes, long objects)
        {
            w.Raw("{\"bytes\":"u8);
            w.Number(bytes);
            w.Raw(",\"documents\":"u8);
            w.Number(documents);
            w.Raw(",\"elements\":"u8);
            w.Number(elements);
            w.Raw(",\"items\":"u8);
            w.Number(items);
            w.Raw(",\"nodes\":"u8);
            w.Number(nodes);
            w.Raw(",\"objects\":"u8);
            w.Number(objects);
            w.Raw((byte)'}');
        }

        private static void WriteGuid(CanonWriter w, Guid value)
        {
            Span<byte> stored = stackalloc byte[16];
            value.TryWriteBytes(stored);
            TreeValue.WriteGuid(w, stored);
        }

        /// <summary>True exactly when the set of ids of Requirements.root equals the set of ids of Plugins.txt.</summary>
        private bool SameIds(List<int> requirementPlugins, List<PluginLine> pluginLines)
        {
            NodeTable t = _requirements!.Tree!;
            var a = new HashSet<string>(StringComparer.Ordinal);
            foreach (int node in requirementPlugins)
            {
                ItemReader fields = t.Items(node);
                fields.MoveNext();
                fields.MoveNext();
                a.Add(new Guid(t.Data.AsSpan(fields.ValueOff, 16)).ToString("D"));
            }
            var b = new HashSet<string>(StringComparer.Ordinal);
            foreach (PluginLine line in pluginLines) b.Add(line.Id);
            return a.SetEquals(b);
        }

        // ------------------------------------------------------------------ "declared"

        private void WriteDeclared(CanonWriter w, StoredDocument doc, int k)
        {
            ObjectInfo o = doc.Objects[k];
            string kind = o.Type!.Kind;
            int obj = o.Obj;
            ReadOnlySpan<byte> data = _t.Data;

            w.Raw((byte)'{');
            if (kind == "listen" || kind == "data_from_file")
            {
                w.Raw("\"active_slot\":"u8);
                if (kind == "listen") WriteItemInt32(w, obj, "DependencyIndex"u8);
                else WriteKey(w, obj, "ActiveSlot"u8, Wire.Integer32);
                w.Raw((byte)',');
            }
            w.Raw("\"doc\":"u8);
            w.String(doc.Path);
            if (kind == "data_to_file")
            {
                w.Raw(",\"file_path\":"u8);
                WriteKey(w, obj, "FilePath"u8, Wire.String);
            }
            if (kind == "image")
            {
                w.Raw(",\"image_uri\":"u8);
                WriteKey(w, obj, "ImageUri"u8, Wire.String);
            }
            w.Raw(",\"index\":"u8);
            w.Number(k);
            w.Raw(",\"kind\":"u8);
            w.String(kind);
            if (kind == "data_to_file")
            {
                w.Raw(",\"overwrite\":"u8);
                WriteKey(w, obj, "Overwrite"u8, Wire.Boolean);
            }
            if (kind == "listen")
            {
                // One per stored Dependency[k], by k.
                w.Raw(",\"slots\":["u8);
                bool first = true;
                ItemReader items = _t.Items(obj);
                while (items.MoveNext())
                {
                    if (items.Index < 0 || items.Code != Wire.FilePath || !items.NameIs("Dependency"u8)) continue;
                    if (!first) w.Raw((byte)',');
                    first = false;
                    w.Raw((byte)'{');
                    TreeValue.WritePathMembers(w, data, items.ValueOff);
                    w.Raw(",\"slot\":"u8);
                    w.Number(items.Index);
                    w.Raw((byte)'}');
                }
                w.Raw((byte)']');
            }
            if (kind == "data_from_file")
            {
                // The stored SlotA (0), SlotB (1), SlotC (2), in that order.
                w.Raw(",\"slots\":["u8);
                bool first = true;
                first = WriteSlot(w, obj, "SlotA"u8, 0, first);
                first = WriteSlot(w, obj, "SlotB"u8, 1, first);
                WriteSlot(w, obj, "SlotC"u8, 2, first);
                w.Raw((byte)']');
            }
            if (kind == "shout")
            {
                w.Raw(",\"stream_backup\":"u8);
                WriteKey(w, obj, "StreamBackup"u8, Wire.Boolean);
                w.Raw(",\"stream_data\":"u8);
                WriteKey(w, obj, "StreamData"u8, Wire.Boolean);
                w.Raw(",\"stream_path\":"u8);
                WriteKey(w, obj, "StreamPath"u8, Wire.String);
            }
            w.Raw(",\"type_id\":"u8);
            WriteGuid(w, o.TypeId);
            w.Raw((byte)'}');
        }

        /// <summary>The un-indexed Integer32 item of the obj with this name, or null when it is not stored so.</summary>
        private void WriteItemInt32(CanonWriter w, int obj, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.Integer32 || !items.NameIs(name)) continue;
                w.Number(Wire.Int32(_t.Data, items.ValueOff));
                return;
            }
            w.Null();
        }

        /// <summary>Reads the keyed bag obj/CustomValues; false when the obj has none.</summary>
        private bool ReadObjectBag(int obj)
        {
            int end = _t.Nodes[obj].Next;
            for (int child = obj + 1; child < end; child = _t.Nodes[child].Next)
                if (_t.Nodes[child].Index == -1 && IsBag(child)) return _bag.TryRead(_t, child);
            return false;
        }

        /// <summary>The value of a key of obj/CustomValues stored with the given type, or null when the key is absent.</summary>
        private void WriteKey(CanonWriter w, int obj, ReadOnlySpan<byte> key, int code)
        {
            if (ReadObjectBag(obj))
            {
                int i = _bag.FindItemKey(_t.Data, key);
                if (i >= 0 && _bag.Keys[i].ValueCode == code)
                {
                    int pos = _bag.Keys[i].ValueOff;
                    TreeValue.WriteSingle(w, code, _t.Data, ref pos);
                    return;
                }
            }
            w.Null();
        }

        private bool WriteSlot(CanonWriter w, int obj, ReadOnlySpan<byte> key, int slot, bool first)
        {
            if (!ReadObjectBag(obj)) return first;
            int i = _bag.FindItemKey(_t.Data, key);
            if (i < 0 || _bag.Keys[i].ValueCode != Wire.String) return first;
            if (!first) w.Raw((byte)',');
            w.Raw("{\"path\":"u8);
            int pos = _bag.Keys[i].ValueOff;
            TreeValue.WriteSingle(w, Wire.String, _t.Data, ref pos);
            w.Raw(",\"slot\":"u8);
            w.Number(slot);
            w.Raw((byte)'}');
            return false;
        }
    }
}
