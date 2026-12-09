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
            int end = t.Next(node);
            for (int child = node + 1; child < end; child = t.Next(child))
            {
                if (!t.NameIs(child, "Val"u8)) return false;
                int i = t.Index(child);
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
        public Dictionary<Guid, StoredDocument>? Carried;   // the documents its objects carry, by hash; made when the first is found
        public List<StoredDocument>? Inner;                 // the same, in the order of their carriers
        public List<StoredDocument>? BoundTo;               // for each object that is bound without carrying: the document it is bound to
        public Guid? InnerHash;                             // InnerDocumentHash of the carrier, null on root

        /// <summary>Its place in the list of stored documents (pre-order).</summary>
        public int Order;

        /// <summary>
        /// C-5: 1 when none of its objects carries or is bound to a document, otherwise 1 + the greatest height among
        /// those documents. Complete when all its objects are checked.
        /// </summary>
        public long Height = 1;

        /// <summary>
        /// Lets go of everything but the count of references. For a document all of whose objects are checked, once
        /// the file holds more stored documents than may be expanded: the file will be refused, so no result and no
        /// count is made from this document, but a later object of its carrier's list may still be bound to it.
        /// </summary>
        public void Release()
        {
            Path = string.Empty;
            Blobs = Array.Empty<int>();
            Objects = Array.Empty<ObjectInfo>();
            Carried = null;
            Inner = null;
            BoundTo = null;
        }
    }

    /// <summary>live(D) of canonical-form.md §4 for one stored document, filled in phase 10.</summary>
    internal struct LiveCounts
    {
        public long Documents, Objects, Nodes, Items, Elements, Bytes;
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
        private readonly ManifestPart? _requirements;
        private readonly ManifestPart? _plugins;
        private readonly TreeTotals _totals;
        private readonly NodeTable _t;
        private long _documentCount;
        private bool _tooManyDocuments;   // more stored documents than expanded_documents: the file will be refused in phase 10

        private readonly List<StoredDocument> _documents = new List<StoredDocument>();
        private readonly List<StoredDocument> _open = new List<StoredDocument>();   // the lists on the way down to the object being checked: the root's first
        private readonly List<StoredDocument> _closed = new List<StoredDocument>(); // the stored documents in the order their last object was checked
        private LiveCounts _live;                                                    // live(root), filled in phase 10
        private readonly List<Visit> _visits = new List<Visit>();
        private readonly List<int> _walkNext = new List<int>();
        private readonly List<PathNode?> _walkPath = new List<PathNode?>();
        private readonly List<int> _pdStack = new List<int>();
        private readonly KeyedBag _bag = new KeyedBag();
        private readonly Dictionary<ExaminedType, List<int>[]> _occurrences = new Dictionary<ExaminedType, List<int>[]>();

        private readonly long? _maxExpandedWork;

        /// <param name="document">Document.root, parsed; the totals are those of all node entries.</param>
        /// <param name="requirements">What phase 9 made of Requirements.root; null when the archive has none.</param>
        /// <param name="plugins">What phase 9 made of Plugins.txt; null when the archive has none.</param>
        public Inspector(ExaminedTypesTable table, Limits limits, List<ZipEntry> entries, NodeTable document, TreeTotals totals, ManifestPart? requirements, ManifestPart? plugins, long? maxExpandedWork = null)
        {
            _table = table;
            _limits = limits;
            _entries = entries;
            _requirements = requirements;
            _plugins = plugins;
            _totals = totals;
            _t = document;
            _maxExpandedWork = maxExpandedWork;
        }

        private static string Text(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

        private static readonly List<StoredDocument> NoDocuments = new List<StoredDocument>();

        internal IReadOnlyList<StoredDocument> StoredDocuments => _documents;
        internal NodeTable Table => _t;
        internal ManifestPart? RequirementsPart => _requirements;

        private StoredCounts _stored;

        /// <summary>Phase 10 up to the expanded limits. The size of the output is judged while it is written.</summary>
        public void CheckWork() => CheckWork(out _stored);

        /// <summary>
        /// Writes the inspection result. May be called more than once after <see cref="CheckDocuments"/> and
        /// <see cref="CheckWork()"/>: it changes nothing.
        /// </summary>
        public void Write(CanonWriter w, byte[] fileHash, int fileLength, byte[] versionBytes) =>
            WriteResult(w, fileHash, fileLength, versionBytes, _stored);

        // ------------------------------------------------------------------ phase 8: documents and objects

        public void CheckDocuments()
        {
            // D-1: Document.root holds one node named Document.
            if (!_t.NameIs(0, "Document"u8) || _t.Index(0) != -1) throw Refuse.ObjectMalformed(-1, string.Empty);
            _open.Add(OpenDocument(0, string.Empty, 0));
            while (_open.Count > 0)
            {
                StoredDocument doc = _open[_open.Count - 1];
                if (doc.NextObject == doc.Blobs.Length)
                {
                    _open.RemoveAt(_open.Count - 1);
                    // The document is read completely: its height is known, and it counts in the height of the one that carries it.
                    if (_open.Count > 0)
                    {
                        StoredDocument holder = _open[_open.Count - 1];
                        holder.Height = Math.Max(holder.Height, doc.Height + 1);
                    }
                    if (_tooManyDocuments) doc.Release(); else _closed.Add(doc);
                    continue;
                }
                int k = doc.NextObject++;
                // An inner document is checked completely before the next object of its carrier's document.
                StoredDocument? inner = CheckObject(doc, k);
                if (inner != null) _open.Add(inner);
            }
        }

        /// <summary>D-2 and D-3 for a document node; the document then joins the list of stored documents, in pre-order.</summary>
        private StoredDocument OpenDocument(int docNode, string path, int nesting)
        {
            // D-2: exactly one child named Objects.
            int objects = -1;
            int named = 0;
            int end = _t.Next(docNode);
            for (int child = docNode + 1; child < end; child = _t.Next(child))
            {
                if (!_t.NameIs(child, "Objects"u8)) continue;
                named++;
                objects = child;
            }
            if (named != 1 || _t.Index(objects) != -1) throw Refuse.ObjectMalformed(-1, path);

            // D-3: exactly one item, No, an Integer32 that is not negative; exactly No children, blob[0], blob[1], ...
            if (_t.ItemCount(objects) != 1) throw Refuse.ObjectMalformed(-1, path);
            ItemReader items = _t.Items(objects);
            items.MoveNext();
            if (!items.NameIs("No"u8) || items.Index != -1 || items.Code != Wire.Integer32) throw Refuse.ObjectMalformed(-1, path);
            int no = Wire.Int32(_t.Data, items.ValueOff);
            if (no < 0 || _t.ChildCount(objects) != no) throw Refuse.ObjectMalformed(-1, path);
            var blobs = new int[no];
            int blob = objects + 1;
            for (int k = 0; k < no; k++)
            {
                // Every breach of D-3 reports object index -1, also a blob that is not the one its position calls for.
                if (!_t.NameIs(blob, "blob"u8) || _t.Index(blob) != k) throw Refuse.ObjectMalformed(-1, path);
                blobs[k] = blob;
                blob = _t.Next(blob);
            }

            // Every stored document is expanded at least once, so a file with more of them than expanded_documents
            // will be refused in phase 10 (if nothing refuses it before). From then on nothing is kept for a result
            // that will not be made: no list of the documents, and no record of their objects.
            _documentCount++;
            if (_documentCount > _limits.ExpandedDocuments && !_tooManyDocuments)
            {
                _tooManyDocuments = true;
                foreach (StoredDocument above in _open) above.Objects = Array.Empty<ObjectInfo>();
            }
            var doc = new StoredDocument
            {
                Path = path,
                DocNode = docNode,
                Blobs = blobs,
                Objects = _tooManyDocuments ? Array.Empty<ObjectInfo>() : new ObjectInfo[no],
                Nesting = nesting,
                Order = _documents.Count,
            };
            if (!_tooManyDocuments) _documents.Add(doc);
            return doc;
        }

        /// <summary>All checks of one object, in the order of format description §5; returns the document it carries, if any.</summary>
        private StoredDocument? CheckObject(StoredDocument doc, int k)
        {
            int blob = doc.Blobs[k];

            // Step 1. D-4: a blob has exactly one child, named obj.
            if (_t.ChildCount(blob) != 1) throw Refuse.ObjectMalformed(k, doc.Path);
            int obj = blob + 1;
            if (!_t.NameIs(obj, "obj"u8) || _t.Index(obj) != -1) throw Refuse.ObjectMalformed(k, doc.Path);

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
            if (!_tooManyDocuments) doc.Objects[k] = new ObjectInfo { Obj = obj, TypeId = typeId, InstanceId = instanceId, Type = type };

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
            int end = _t.Next(blob);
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
                    ReadOnlySpan<byte> childName = _t.Name(i);
                    if (childName.Length <= parentPath.MaxChildNameUtf8Bytes)
                        parentPath.Children.TryGetValue((Text(childName), _t.Index(i) >= 0), out path);
                }
                if (path != null && path.Traversed)
                {
                    i = _t.Next(i);
                    continue;
                }
                _visits.Add(new Visit { Node = i, Path = path, ParentPath = parentPath });
                _walkNext.Add(_t.Next(i));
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
                        ReadOnlySpan<byte> keySpan = _t.Data.AsSpan(key.KeyOff, key.KeyLen);
                        if (keySpan.Length > path.MaxBagKeyUtf8Bytes || !path.BagFields.TryGetValue(Text(keySpan), out FieldSpec? spec)) continue;
                        if (!spec.AllowsTyp(key.Typ) || !spec.AllowsType(key.ValueCode))
                            throw Refuse.ExaminedFieldWrongType(k, doc.Path, spec.Cause);
                    }
                }
                else
                {
                    ItemReader items = _t.Items(visit.Node);
                    while (items.MoveNext())
                    {
                        ReadOnlySpan<byte> itemSpan = items.Name;
                        if (itemSpan.Length > path.MaxStoreNameUtf8Bytes || !path.StoreFields.TryGetValue((Text(itemSpan), items.Index >= 0), out FieldSpec? spec)) continue;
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
                    // An unlisted child is named once and not descended into; bounded without full string allocation (V5-9).
                    string parent = visit.ParentPath == null ? string.Empty : visit.ParentPath.Text;
                    string suffix = _t.Index(visit.Node) >= 0 ? "[*] (child)" : " (child)";
                    throw Refuse.ExaminedFieldUnexpectedParts(k, doc.Path, parent + "/", _t.Name(visit.Node), suffix);
                }
                occurrences[path.Id].Add(visit.Node);

                if (IsBag(visit.Node))
                {
                    _bag.TryRead(_t, visit.Node);
                    for (int i = 0; i < _bag.Count; i++)
                    {
                        BagKey key = _bag.Keys[i];
                        if (key.ValueNode >= 0) continue;   // reported below, as the child node Val[i]
                        ReadOnlySpan<byte> keySpan = _t.Data.AsSpan(key.KeyOff, key.KeyLen);
                        string? text = keySpan.Length <= path.MaxBagKeyUtf8Bytes ? Text(keySpan) : null;
                        if (text == null || !path.BagFields.ContainsKey(text))
                            throw Refuse.ExaminedFieldUnexpectedParts(k, doc.Path, path.Text + " | key:", keySpan, string.Empty);
                    }
                }
                else
                {
                    ItemReader items = _t.Items(visit.Node);
                    while (items.MoveNext())
                    {
                        ReadOnlySpan<byte> itemSpan = items.Name;
                        bool indexed = items.Index >= 0;
                        string? name = itemSpan.Length <= path.MaxStoreNameUtf8Bytes ? Text(itemSpan) : null;
                        if (name == null || !path.StoreFields.ContainsKey((name, indexed)))
                            throw Refuse.ExaminedFieldUnexpectedParts(k, doc.Path, path.Text + " | ", itemSpan, indexed ? "[*]" : string.Empty);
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
            int end = _t.Next(parent);
            for (int node = parent + 1; node < end; node = _t.Next(node))
                if ((_t.Index(node) >= 0) == child.SegmentIndexed && _t.NameIs(node, child.SegmentUtf8)) return true;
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
            int end = _t.Next(obj);
            for (int child = obj + 1; child < end; child = _t.Next(child))
            {
                if (!_t.NameIs(child, "InnerDocument"u8)) continue;
                inners++;
                innerNode = child;
            }
            if (hashes == 0 && inners == 0) return null;

            // C-1: a Guid128 hash, and at most one child InnerDocument; never the child without the hash.
            if (hashes != 1 || !hashGood) throw Refuse.ObjectMalformed(k, doc.Path);
            if (inners > 1 || (inners == 1 && _t.Index(innerNode) != -1)) throw Refuse.ObjectMalformed(k, doc.Path);
            var hash = new Guid(_t.Data.AsSpan(hashOff, 16));

            if (inners == 1)
            {
                // C-2: the object carries a stored inner document. At a carrier: C-5 (nesting), C-4 (a carrier in scope
                // already carries under the hash), C-6 with the carrier counted as the first reference, and only then its document.
                int nesting = doc.Nesting + 1;
                if (nesting > _limits.ClusterNesting) throw Refuse.ClusterNestingTooDeep(_limits.ClusterNesting);
                if (CarrierInScope(hash) != null) throw Refuse.SharedReferenceAmbiguous(k, doc.Path);
                if (1 > _limits.SharedReferences) throw Refuse.TooManySharedReferences(_limits.SharedReferences);
                StoredDocument inner = OpenDocument(innerNode, doc.Path + "/" + k.ToString(System.Globalization.CultureInfo.InvariantCulture), nesting);
                inner.InnerHash = hash;
                (doc.Carried ??= new Dictionary<Guid, StoredDocument>()).Add(hash, inner);
                if (!_tooManyDocuments)
                {
                    (doc.Inner ??= new List<StoredDocument>()).Add(inner);
                    doc.Objects[k].Inner = inner;
                    doc.Objects[k].Stored = true;
                }
                return inner;
            }

            // At a bound object: C-3, then C-5, then C-6.
            // C-3: the object is bound to the document of the carrier in scope with this hash.
            StoredDocument? target = CarrierInScope(hash);
            if (target == null)
            {
                // No carrier in scope. Only the object's own list is looked at for a later carrier.
                for (int later = k + 1; later < doc.Blobs.Length; later++)
                    if (CarriesHash(doc.Blobs[later], hash)) throw Refuse.SharedReferenceFormUnsupported(k, doc.Path);
                throw Refuse.SharedReferenceUnresolved(k, doc.Path);
            }

            // C-5: the document counts at the depth it is used. It was read completely before this object, so its height is known.
            if (doc.Nesting + target.Height > _limits.ClusterNesting) throw Refuse.ClusterNestingTooDeep(_limits.ClusterNesting);
            doc.Height = Math.Max(doc.Height, target.Height + 1);

            // C-6: the objects bound to one stored document, in whatever lists they are.
            target.References++;
            if (target.References > _limits.SharedReferences) throw Refuse.TooManySharedReferences(_limits.SharedReferences);
            if (!_tooManyDocuments)
            {
                (doc.BoundTo ??= new List<StoredDocument>()).Add(target);
                doc.Objects[k].Inner = target;
                doc.Objects[k].Stored = false;
            }
            return null;
        }

        /// <summary>
        /// The document of the carrier in scope with this hash at the object being checked, or null (format
        /// description §7, "The carriers in scope"): in the object's own list and in every enclosing list, the
        /// objects that come before the way down to it and carry a document. Not the object that carries the list
        /// the way down goes through: its document is the next list on that way.
        /// </summary>
        private StoredDocument? CarrierInScope(Guid hash)
        {
            for (int i = _open.Count - 1; i >= 0; i--)
            {
                Dictionary<Guid, StoredDocument>? carried = _open[i].Carried;
                if (carried == null || !carried.TryGetValue(hash, out StoredDocument? found)) continue;
                if (i + 1 < _open.Count && ReferenceEquals(found, _open[i + 1])) continue;
                return found;
            }
            return null;
        }

        /// <summary>
        /// True when the blob is a later carrier of the hash (format description §7, revision 3): among its children
        /// exactly one is named obj, without an index; that obj has exactly one item named InnerDocumentHash, without
        /// an index, a Guid128 that is not an array, equal to the hash; and exactly one child named InnerDocument,
        /// without an index. An indexed namesake of any of the three makes the blob no carrier; the blob's other
        /// children do not matter, and nothing else about the object is judged here.
        /// </summary>
        private bool CarriesHash(int blob, Guid hash)
        {
            int obj = -1;
            int end = _t.Next(blob);
            for (int child = blob + 1; child < end; child = _t.Next(child))
            {
                if (!_t.NameIs(child, "obj"u8)) continue;
                if (_t.Index(child) != -1 || obj >= 0) return false;
                obj = child;
            }
            if (obj < 0) return false;

            bool found = false;
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (!items.NameIs("InnerDocumentHash"u8)) continue;
                if (items.Index != -1 || found) return false;
                if (items.Code != Wire.Guid128 || new Guid(_t.Data.AsSpan(items.ValueOff, 16)) != hash) return false;
                found = true;
            }
            if (!found) return false;

            bool carried = false;
            end = _t.Next(obj);
            for (int child = obj + 1; child < end; child = _t.Next(child))
            {
                if (!_t.NameIs(child, "InnerDocument"u8)) continue;
                if (_t.Index(child) != -1 || carried) return false;
                carried = true;
            }
            return carried;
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


        private void CheckWork(out StoredCounts stored)
        {
            stored = default;
            stored.Documents = _documents.Count;
            foreach (StoredDocument doc in _documents) stored.Objects += doc.Blobs.Length;
            stored.Nodes = _totals.Nodes;
            stored.Items = _totals.Items;
            stored.Elements = _totals.Elements;
            foreach (ZipEntry entry in _entries)
                if (entry.IsNodeEntry) stored.Bytes += entry.UncompressedSize;

            if (stored.Nodes + stored.Items + stored.Elements > _limits.TotalWork)
                throw Refuse.WorkLimitExceeded("total_work", _limits.TotalWork);

            // live(root) counts every stored document at least once: more of them than the limit is more than the limit.
            if (_tooManyDocuments) throw Refuse.WorkLimitExceeded("expanded_documents", _limits.ExpandedDocuments);

            // live(D) = own(D) + the sum of live(I) over every object of D bound to a stored inner document I.
            // A document is read completely before anything is bound to it and before the document that carries it
            // is: in the order the documents were finished, each one's sum needs only sums already made.
            var live = new LiveCounts[_documents.Count];
            foreach (StoredDocument doc in _closed)
            {
                int i = doc.Order;
                int after = _t.Next(doc.DocNode);
                long nodes = after - doc.DocNode;
                long items = _t.ItemsBefore(after) - _t.ItemsBefore(doc.DocNode);
                long elements = _t.ElementsBefore(after) - _t.ElementsBefore(doc.DocNode);
                long bytes = _t.End(doc.DocNode) - _t.Start(doc.DocNode);
                if (i == 0)
                {
                    // The root's own part is everything in all node entries except the stored inner documents.
                    nodes = stored.Nodes;
                    items = stored.Items;
                    elements = stored.Elements;
                    bytes = stored.Bytes;
                }
                foreach (StoredDocument inner in doc.Inner ?? NoDocuments)
                {
                    int afterInner = _t.Next(inner.DocNode);
                    nodes -= afterInner - inner.DocNode;
                    items -= _t.ItemsBefore(afterInner) - _t.ItemsBefore(inner.DocNode);
                    elements -= _t.ElementsBefore(afterInner) - _t.ElementsBefore(inner.DocNode);
                    bytes -= _t.End(inner.DocNode) - _t.Start(inner.DocNode);
                }
                // One more of live(I) for every object of this document that is bound to I: the one that carries it, if
                // it is one of this document's, and each that is bound to it from here, wherever I is carried.
                long documents = 1;
                long objects = doc.Blobs.Length;
                for (int pass = 0; pass < 2; pass++)
                {
                    foreach (StoredDocument used in (pass == 0 ? doc.Inner : doc.BoundTo) ?? NoDocuments)
                    {
                        LiveCounts of = live[used.Order];
                        documents = Add(documents, of.Documents);
                        objects = Add(objects, of.Objects);
                        nodes = Add(nodes, of.Nodes);
                        items = Add(items, of.Items);
                        elements = Add(elements, of.Elements);
                        bytes = Add(bytes, of.Bytes);
                    }
                }
                live[i] = new LiveCounts { Documents = documents, Objects = objects, Nodes = nodes, Items = items, Elements = elements, Bytes = bytes };
            }

            _live = live[0];
            if (_live.Documents > _limits.ExpandedDocuments) throw Refuse.WorkLimitExceeded("expanded_documents", _limits.ExpandedDocuments);
            if (_live.Objects > _limits.ExpandedObjects) throw Refuse.WorkLimitExceeded("expanded_objects", _limits.ExpandedObjects);
            if (_live.Bytes > _limits.ExpandedBytes) throw Refuse.WorkLimitExceeded("expanded_bytes", _limits.ExpandedBytes);
            if (_maxExpandedWork.HasValue)
            {
                long expandedWork = Add(Add(Add(_live.Nodes, _live.Elements), _live.Items), _live.Objects);
                if (expandedWork > _maxExpandedWork.Value)
                    throw Refuse.WorkLimitExceeded("expanded_work", _maxExpandedWork.Value);
            }
        }

        // ------------------------------------------------------------------ the result

        private void WriteResult(CanonWriter w, byte[] fileHash, int fileLength, byte[] versionBytes, StoredCounts stored)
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
            // Each manifest's array was made when the manifest was read (phase 9); here it is copied.
            bool both = _requirements != null && _plugins != null;
            if (!both) w.Null(); else w.Bool(_requirements!.Ids!.SetEquals(_plugins!.Ids!));
            w.Raw(",\"both_present\":"u8);
            w.Bool(both);
            w.Raw(",\"plugins_txt\":"u8);
            if (_plugins == null) w.Null(); else _plugins.WriteTo(w);
            w.Raw(",\"requirements\":"u8);
            if (_requirements == null) w.Null(); else _requirements.WriteTo(w);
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

            // "persistent_data": every PersistentData node below obj, for all objects, in object order then pre-order.
            w.Raw("],\"persistent_data\":["u8);
            bool firstPd = true;
            foreach (StoredDocument doc in _documents)
            {
                for (int k = 0; k < doc.Objects.Length; k++)
                    WriteObjectPersistentData(w, doc.Path, k, doc.Objects[k].Obj, ref firstPd);
            }

            w.Raw("],\"schema\":\"rook.gh2.inspection/2\",\"table_revision\":"u8);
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
            w.Raw("],\"work\":{\"expanded\":"u8);
            WriteCounts(w, _live.Bytes, _live.Documents, _live.Elements, _live.Items, _live.Nodes, _live.Objects);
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
            if (kind == "listen" || kind == "shout")
            {
                w.Raw("\"cluster_boundary\":"u8);
                WriteItemInt32(w, obj, "ClusterBoundary"u8);
                w.Raw((byte)',');
            }
            w.Raw("\"doc\":"u8);
            w.String(doc.Path);
            if (kind == "emap_shader")
            {
                w.Raw(",\"environment_map\":"u8);
                WriteItemString(w, obj, "EnvironmentMap"u8);
            }
            if (kind == "listen" || kind == "shout")
            {
                w.Raw(",\"fallback_name\":"u8);
                WriteItemString(w, obj, "FallbackName"u8);
            }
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
                // The stored SlotA/SourceA (0), SlotB/SourceB (1), SlotC/SourceC (2), in that order.
                w.Raw(",\"slots\":["u8);
                bool first = true;
                if (!TryWriteSlot(w, obj, "SlotA"u8, 0, ref first)) TryWriteSlot(w, obj, "SourceA"u8, 0, ref first);
                if (!TryWriteSlot(w, obj, "SlotB"u8, 1, ref first)) TryWriteSlot(w, obj, "SourceB"u8, 1, ref first);
                if (!TryWriteSlot(w, obj, "SlotC"u8, 2, ref first)) TryWriteSlot(w, obj, "SourceC"u8, 2, ref first);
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
            if (kind == "listen" || kind == "shout")
            {
                w.Raw(",\"user_name\":"u8);
                WriteItemString(w, obj, "UserName"u8);
            }
            w.Raw((byte)'}');
        }

        /// <summary>The un-indexed String item of the obj with this name, or null when it is not stored so.</summary>
        private void WriteItemString(CanonWriter w, int obj, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(obj);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.String || !items.NameIs(name)) continue;
                int pos = items.ValueOff;
                TreeValue.WriteSingle(w, Wire.String, _t.Data, ref pos);
                return;
            }
            w.Null();
        }

        private void WritePathSegment(CanonWriter w, int node)
        {
            w.Raw((byte)'/');
            w.StringUtf8Content(_t.Name(node));
            int idx = _t.Index(node);
            if (idx >= 0)
            {
                w.Raw((byte)'[');
                w.Number(idx);
                w.Raw((byte)']');
            }
        }

        private void WriteObjectPersistentData(CanonWriter w, string docPath, int objIndex, int objNode, ref bool first)
        {
            int objEnd = _t.Next(objNode);
            _pdStack.Clear();
            int node = objNode + 1;
            while (node < objEnd)
            {
                while (_pdStack.Count > 0 && node >= _t.Next(_pdStack[_pdStack.Count - 1]))
                    _pdStack.RemoveAt(_pdStack.Count - 1);

                if (_t.NameIs(node, "InnerDocument"u8))
                {
                    node = _t.Next(node);
                    continue;
                }

                if (_t.NameIs(node, "PersistentData"u8))
                {
                    var treeSet = new HashSet<string>(StringComparer.Ordinal);
                    CollectTauStrings(node, treeSet);
                    var twigSet = new HashSet<string>(StringComparer.Ordinal);
                    int pdEnd = _t.Next(node);
                    for (int desc = node + 1; desc < pdEnd; desc++)
                    {
                        if (_t.NameIs(desc, "InnerDocument"u8))
                        {
                            desc = _t.Next(desc) - 1;
                            continue;
                        }
                        CollectTauStrings(desc, twigSet);
                    }
                    var treeList = new List<string>(treeSet);
                    treeList.Sort(StringComparer.Ordinal);
                    var twigList = new List<string>(twigSet);
                    twigList.Sort(StringComparer.Ordinal);

                    if (!first) w.Raw((byte)',');
                    first = false;
                    w.Raw("{\"doc\":"u8);
                    w.String(docPath);
                    w.Raw(",\"index\":"u8);
                    w.Number(objIndex);
                    w.Raw(",\"path\":\"obj"u8);
                    for (int s = 0; s < _pdStack.Count; s++)
                        WritePathSegment(w, _pdStack[s]);
                    WritePathSegment(w, node);
                    w.Raw("\",\"tree_types\":["u8);
                    for (int i = 0; i < treeList.Count; i++)
                    {
                        if (i > 0) w.Raw((byte)',');
                        w.String(treeList[i]);
                    }
                    w.Raw("],\"twig_types\":["u8);
                    for (int i = 0; i < twigList.Count; i++)
                    {
                        if (i > 0) w.Raw((byte)',');
                        w.String(twigList[i]);
                    }
                    w.Raw("]}"u8);

                    node = pdEnd;
                    continue;
                }

                _pdStack.Add(node);
                node++;
            }
        }

        private void CollectTauStrings(int node, HashSet<string> target)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Code != Wire.String || !items.NameIs("τ"u8)) continue;
                int pos = items.ValueOff;
                int len = Wire.ReadLength(_t.Data, ref pos);
                target.Add(Text(_t.Data.AsSpan(pos, len)));
            }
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
            int end = _t.Next(obj);
            for (int child = obj + 1; child < end; child = _t.Next(child))
                if (_t.Index(child) == -1 && IsBag(child)) return _bag.TryRead(_t, child);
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

        private bool TryWriteSlot(CanonWriter w, int obj, ReadOnlySpan<byte> key, int slot, ref bool first)
        {
            if (!ReadObjectBag(obj)) return false;
            int i = _bag.FindItemKey(_t.Data, key);
            if (i < 0 || _bag.Keys[i].ValueCode != Wire.String) return false;
            if (!first) w.Raw((byte)',');
            w.Raw("{\"path\":"u8);
            int pos = _bag.Keys[i].ValueOff;
            TreeValue.WriteSingle(w, Wire.String, _t.Data, ref pos);
            w.Raw(",\"slot\":"u8);
            w.Number(slot);
            w.Raw((byte)'}');
            first = false;
            return true;
        }
    }
}
