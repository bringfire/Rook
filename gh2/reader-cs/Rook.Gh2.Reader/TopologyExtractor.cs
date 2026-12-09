using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace Rook.Gh2.Reader
{
    /// <summary>
    /// Emits deterministic canonical JSON (<c>schema: "rook.gh2.topology/1"</c>) from a validated
    /// <see cref="Inspector"/> pass (phases 1–10 complete). Reuses stored/bound cluster resolution
    /// cleanly and never mutates or executes anything.
    /// </summary>
    internal sealed class TopologyExtractor
    {
        private const string GroupTypeId = "00000000-a510-4750-84a8-2494cf1a3b17";
        private const string ClusterTypeId = "00000000-5b8c-4ffa-b0d9-38e86ca1f51d";

        private readonly Inspector _inspector;
        private readonly NodeTable _t;
        private readonly ReadOnlyMemory<byte> _data;
        private readonly byte[] _fileHash;
        private readonly int _fileLength;

        public TopologyExtractor(Inspector inspector, byte[] fileHash, int fileLength)
        {
            _inspector = inspector;
            _t = inspector.Table;
            _data = _t.Data;
            _fileHash = fileHash;
            _fileLength = fileLength;
        }

        private sealed class ModifiersModel
        {
            public bool ExpressionEnabled;
            public string? ExpressionText;
            public bool Flatten;
            public bool Graft;
            public bool RemoveEmptyTwigs;
            public bool RemoveInvalidItems;
            public bool RemoveNulls;
            public bool Reverse;
            public bool Simplify;
            public bool Sort;
        }

        private sealed class PortModel
        {
            public string PortId = "";
            public string? Access;
            public string Direction = "";
            public string? Name;
            public string? ClusterMediatorId;
            public List<string> InputIds = new List<string>();
            public List<string> OutputIds = new List<string>();
            public ModifiersModel? Modifiers;
            public List<string> RhinoRefIds = new List<string>();
        }

        private sealed class WireModel
        {
            public string SourcePortId = "";
            public string TargetPortId = "";
            public string? ClusterSourcePortId;
            public string? ClusterTargetPortId;
            public int WireOrder;
        }

        public void Write(CanonWriter w)
        {
            // Top-level sorted keys: archive, documents, plugins, schema
            w.Raw("{\"archive\":{\"format_version\":2,\"sha256\":"u8);
            w.HexString(_fileHash);
            w.Raw(",\"size\":"u8);
            w.Number(_fileLength);

            w.Raw("},\"documents\":["u8);
            IReadOnlyList<StoredDocument> docs = _inspector.StoredDocuments;
            for (int d = 0; d < docs.Count; d++)
            {
                if (d > 0) w.Raw((byte)',');
                WriteDocument(w, docs[d]);
            }

            w.Raw("],\"plugins\":["u8);
            WritePlugins(w);

            w.Raw("],\"schema\":\"rook.gh2.topology/1\"}"u8);
        }

        private void WritePlugins(CanonWriter w)
        {
            List<RequirementPluginRecord>? recs = _inspector.RequirementsPart?.PluginRecords;
            if (recs == null || recs.Count == 0)
            {
                return;
            }

            var sorted = new List<RequirementPluginRecord>(recs);
            sorted.Sort((a, b) => string.CompareOrdinal(a.Id.ToString("D"), b.Id.ToString("D")));

            for (int i = 0; i < sorted.Count; i++)
            {
                if (i > 0) w.Raw((byte)',');
                RequirementPluginRecord p = sorted[i];
                w.Raw(p.Core ? "{\"core\":true,\"id\":"u8 : "{\"core\":false,\"id\":"u8);
                w.String(p.Id.ToString("D"));
                w.Raw(",\"name\":"u8);
                w.String(p.Name);
                w.Raw(",\"object_type_ids\":["u8);

                var typeStrings = new List<string>(p.ObjectTypeIds.Count);
                for (int g = 0; g < p.ObjectTypeIds.Count; g++)
                {
                    typeStrings.Add(p.ObjectTypeIds[g].ToString("D"));
                }
                typeStrings.Sort(StringComparer.Ordinal);
                for (int g = 0; g < typeStrings.Count; g++)
                {
                    if (g > 0) w.Raw((byte)',');
                    w.String(typeStrings[g]);
                }

                w.Raw("],\"version\":"u8);
                w.String(p.Version);
                w.Raw((byte)'}');
            }
        }

        private void WriteDocument(CanonWriter w, StoredDocument doc)
        {
            // Keys: doc, inner_hash, is_nested, objects, wires
            w.Raw("{\"doc\":"u8);
            w.String(doc.Path);
            w.Raw(",\"inner_hash\":"u8);
            if (doc.InnerHash.HasValue) w.String(doc.InnerHash.Value.ToString("D")); else w.Null();
            w.Raw(",\"is_nested\":"u8);
            w.Bool(doc.Path.Length > 0);
            w.Raw(",\"objects\":["u8);

            // First pass per document: collect each object's port models so floating params can compute
            // Both/In/Out from document-wide wire incidence cleanly before emitting objects or wires.
            int objCount = doc.Objects.Length;
            var objPortsList = new List<PortModel>[objCount];
            var objKindList = new string[objCount];
            var objIdList = new string[objCount];
            var validPorts = new HashSet<string>(StringComparer.Ordinal);
            var incomingCounts = new HashSet<string>(StringComparer.Ordinal);
            var outgoingCounts = new HashSet<string>(StringComparer.Ordinal);
            var clusterParamMaps = new List<(int ObjIdx, SortedDictionary<string, string> Map)>();

            for (int k = 0; k < objCount; k++)
            {
                int blob = doc.Blobs[k];
                int obj = doc.Objects[k].Obj;
                string blobKind = ReadItemString(blob, "kind"u8) ?? "";
                string typeName = ReadItemString(blob, "name"u8) ?? "";
                string typeId = doc.Objects[k].TypeId.ToString("D");
                string objId = doc.Objects[k].InstanceId.ToString("D");
                objIdList[k] = objId;

                int paramsNode = FindChild(obj, "Parameters"u8);
                string kind = ClassifyKind(typeId, typeName, blobKind, doc.Objects[k].Inner != null, paramsNode >= 0);
                objKindList[k] = kind;

                var ports = new List<PortModel>();
                if (kind == "Operator" || kind == "Cluster")
                {
                    if (paramsNode >= 0)
                    {
                        var clusterMap = new SortedDictionary<string, string>(StringComparer.Ordinal);
                        CollectComponentPorts(paramsNode, ports, doc.Objects[k].Inner != null ? clusterMap : null);
                        if (doc.Objects[k].Inner != null)
                        {
                            clusterParamMaps.Add((k, clusterMap));
                        }
                    }
                }
                else if (kind == "Parameter")
                {
                    string? nick = ReadItemString(obj, "UserName"u8);
                    string? nom = ReadNomenName(obj);
                    PortModel syn = new PortModel
                    {
                        PortId = objId,
                        Access = MapAccess(ReadItemInt32(obj, "Access"u8)),
                        Direction = "Out",
                        Name = !string.IsNullOrEmpty(nick) ? nick : (!string.IsNullOrEmpty(nom) ? nom : null),
                        ClusterMediatorId = null,
                        InputIds = ReadPortLinkIds(obj, "Inputs"u8),
                        OutputIds = ReadPortLinkIds(obj, "Outputs"u8),
                        Modifiers = ReadModifiers(obj),
                        RhinoRefIds = CollectRhinoRefIds(obj),
                    };
                    ports.Add(syn);
                }

                objPortsList[k] = ports;
                for (int pi = 0; pi < ports.Count; pi++)
                {
                    PortModel pm = ports[pi];
                    if (pm.PortId.Length > 0)
                    {
                        validPorts.Add(pm.PortId);
                        if (pm.InputIds.Count > 0) incomingCounts.Add(pm.PortId);
                        if (pm.OutputIds.Count > 0) outgoingCounts.Add(pm.PortId);
                    }
                    for (int ii = 0; ii < pm.InputIds.Count; ii++) outgoingCounts.Add(pm.InputIds[ii]);
                    for (int oi = 0; oi < pm.OutputIds.Count; oi++) incomingCounts.Add(pm.OutputIds[oi]);
                }
            }

            // Patch floating Parameter synthetic direction from document-wide wire incidence
            for (int k = 0; k < objCount; k++)
            {
                if (objKindList[k] == "Parameter" && objPortsList[k].Count == 1)
                {
                    PortModel pm = objPortsList[k][0];
                    bool hasIn = incomingCounts.Contains(pm.PortId);
                    bool hasOut = outgoingCounts.Contains(pm.PortId);
                    pm.Direction = (hasIn, hasOut) switch
                    {
                        (true, true) => "Both",
                        (true, false) => "In",
                        _ => "Out",
                    };
                }
            }

            var clusterMapByObj = new Dictionary<int, SortedDictionary<string, string>>();
            var globalBoundaryPortMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach ((int objIdx, SortedDictionary<string, string> cmap) in clusterParamMaps)
            {
                clusterMapByObj[objIdx] = cmap;
                foreach (KeyValuePair<string, string> kv in cmap)
                {
                    globalBoundaryPortMap[kv.Key] = kv.Value;
                }
            }

            for (int k = 0; k < objCount; k++)
            {
                if (k > 0) w.Raw((byte)',');
                WriteObject(
                    w,
                    k,
                    doc.Blobs[k],
                    doc.Objects[k],
                    objIdList[k],
                    objKindList[k],
                    objPortsList[k],
                    clusterMapByObj.TryGetValue(k, out var objClusterMap) ? objClusterMap : null);
            }

            w.Raw("],\"wires\":["u8);
            var wires = BuildWires(objPortsList, validPorts, globalBoundaryPortMap);
            for (int wi = 0; wi < wires.Count; wi++)
            {
                if (wi > 0) w.Raw((byte)',');
                WriteWire(w, wires[wi]);
            }
            w.Raw("]}"u8);
        }

        private static string ClassifyKind(string typeId, string typeName, string blobKind, bool isCluster, bool hasParamsNode)
        {
            if (string.Equals(typeId, GroupTypeId, StringComparison.Ordinal) ||
                string.Equals(typeName, "Grasshopper2.SpecialObjects.GroupObject", StringComparison.Ordinal) ||
                blobKind.StartsWith("group:", StringComparison.Ordinal))
            {
                return "Group";
            }
            if (isCluster ||
                string.Equals(typeId, ClusterTypeId, StringComparison.Ordinal) ||
                string.Equals(typeName, "Grasshopper2.Components.Standard.Cluster", StringComparison.Ordinal))
            {
                return "Cluster";
            }
            if (hasParamsNode || blobKind.StartsWith("component:", StringComparison.Ordinal))
            {
                return "Operator";
            }
            if (typeName.Contains("Scribble", StringComparison.Ordinal) ||
                typeName.Contains("Annotation", StringComparison.Ordinal))
            {
                return "Annotation";
            }
            return "Parameter";
        }

        private void WriteObject(
            CanonWriter w,
            int blobIndex,
            int blob,
            ObjectInfo info,
            string objId,
            string kind,
            List<PortModel> ports,
            SortedDictionary<string, string>? clusterParamMap)
        {
            int obj = info.Obj;
            string blobKind = ReadItemString(blob, "kind"u8) ?? "";
            string pluginId = (ReadItemGuid(blob, "pId"u8) ?? Guid.Empty).ToString("D");
            string pluginName = ReadItemString(blob, "pName"u8) ?? "";
            string typeName = ReadItemString(blob, "name"u8) ?? "";
            string typeId = info.TypeId.ToString("D");

            int? activity = ReadItemInt32(obj, "Activity"u8);
            int? display = ReadItemInt32(obj, "Display"u8);
            bool locked = activity.HasValue && activity.Value == 0;
            bool hidden = display.HasValue && display.Value == 0;

            string? nomenName = ReadNomenName(obj);
            string? nickRaw = ReadItemString(obj, "UserName"u8);
            string? nickName = string.IsNullOrEmpty(nickRaw) ? null : nickRaw;
            List<string>? pivotHex = ReadPivotHex(obj);

            // Keys sorted alphabetically:
            // blob_index, blob_kind, cluster, group, hidden, id, kind, listen, locked, name, nick_name,
            // pivot_hex, plugin_id, plugin_name, ports, script, shout, type_id, type_name, widget
            w.Raw("{\"blob_index\":"u8);
            w.Number(blobIndex);
            w.Raw(",\"blob_kind\":"u8);
            w.String(blobKind);

            w.Raw(",\"cluster\":"u8);
            if (info.Inner != null)
            {
                w.Raw("{\"inner_doc\":"u8);
                w.String(info.Inner.Path);
                w.Raw(",\"inner_hash\":"u8);
                if (info.Inner.InnerHash.HasValue) w.String(info.Inner.InnerHash.Value.ToString("D")); else w.Null();
                w.Raw(",\"param_map\":{"u8);
                if (clusterParamMap != null)
                {
                    bool first = true;
                    foreach (KeyValuePair<string, string> kv in clusterParamMap)
                    {
                        if (!first) w.Raw((byte)',');
                        first = false;
                        w.String(kv.Key);
                        w.Raw((byte)':');
                        w.String(kv.Value);
                    }
                }
                w.Raw("},\"stored\":"u8);
                w.Bool(info.Stored);
                w.Raw((byte)'}');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"group\":"u8);
            if (kind == "Group")
            {
                string? colour = ReadItemString(obj, "GroupColour"u8);
                List<string> memberIds = ReadGuidArray(obj, "Content"u8);
                w.Raw("{\"colour\":"u8);
                if (colour != null) w.String(colour); else w.Null();
                w.Raw(",\"member_ids\":["u8);
                for (int i = 0; i < memberIds.Count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    w.String(memberIds[i]);
                }
                w.Raw("]}"u8);
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"hidden\":"u8);
            w.Bool(hidden);
            w.Raw(",\"id\":"u8);
            w.String(objId);
            w.Raw(",\"kind\":"u8);
            w.String(kind);

            w.Raw(",\"listen\":"u8);
            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.Listen", StringComparison.Ordinal))
            {
                int? cb = ReadItemInt32(obj, "ClusterBoundary"u8);
                int? depIdx = ReadItemInt32(obj, "DependencyIndex"u8);
                Guid? shoutGuid = ReadItemGuid(obj, "ShoutId"u8);
                string? shoutId = shoutGuid.HasValue && shoutGuid.Value != Guid.Empty ? shoutGuid.Value.ToString("D") : null;
                w.Raw("{\"cluster_boundary\":"u8);
                if (cb.HasValue) w.Number(cb.Value); else w.Null();
                w.Raw(",\"dependency_index\":"u8);
                if (depIdx.HasValue) w.Number(depIdx.Value); else w.Null();
                w.Raw(",\"shout_id\":"u8);
                if (shoutId != null) w.String(shoutId); else w.Null();
                w.Raw((byte)'}');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"locked\":"u8);
            w.Bool(locked);
            w.Raw(",\"name\":"u8);
            if (nomenName != null) w.String(nomenName); else w.Null();
            w.Raw(",\"nick_name\":"u8);
            if (nickName != null) w.String(nickName); else w.Null();

            w.Raw(",\"pivot_hex\":"u8);
            if (pivotHex != null)
            {
                w.Raw((byte)'[');
                for (int i = 0; i < pivotHex.Count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    w.String(pivotHex[i]);
                }
                w.Raw((byte)']');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"plugin_id\":"u8);
            w.String(pluginId);
            w.Raw(",\"plugin_name\":"u8);
            w.String(pluginName);

            w.Raw(",\"ports\":["u8);
            for (int pi = 0; pi < ports.Count; pi++)
            {
                if (pi > 0) w.Raw((byte)',');
                WritePort(w, ports[pi]);
            }
            w.Raw((byte)']');

            w.Raw(",\"script\":"u8);
            int scriptNode = FindChild(obj, "Script"u8);
            if (scriptNode >= 0)
            {
                string? srcB64 = ReadItemString(scriptNode, "Text"u8);
                int langNode = FindChild(scriptNode, "LanguageSpec"u8);
                string? taxon = langNode >= 0 ? ReadItemString(langNode, "Taxon"u8) : null;
                string? langVer = langNode >= 0 ? ReadItemString(langNode, "Version"u8) : null;
                string language = ((taxon != null && taxon.Contains("python", StringComparison.OrdinalIgnoreCase)) ||
                                   typeName.Contains("Python", StringComparison.OrdinalIgnoreCase))
                    ? "python"
                    : "csharp";
                w.Raw("{\"language\":"u8);
                w.String(language);
                w.Raw(",\"language_taxon\":"u8);
                if (taxon != null) w.String(taxon); else w.Null();
                w.Raw(",\"language_version\":"u8);
                if (langVer != null) w.String(langVer); else w.Null();
                w.Raw(",\"source_base64\":"u8);
                if (srcB64 != null) w.String(srcB64); else w.Null();
                w.Raw((byte)'}');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"shout\":"u8);
            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.Shout", StringComparison.Ordinal))
            {
                int? cb = ReadItemInt32(obj, "ClusterBoundary"u8);
                bool? sBackup = ReadItemBoolOrBag(obj, "StreamBackup"u8);
                bool? sData = ReadItemBoolOrBag(obj, "StreamData"u8);
                bool? sPath = ReadItemBoolOrBag(obj, "StreamPath"u8);
                w.Raw("{\"cluster_boundary\":"u8);
                if (cb.HasValue) w.Number(cb.Value); else w.Null();
                w.Raw(",\"stream_backup\":"u8);
                if (sBackup.HasValue) w.Bool(sBackup.Value); else w.Null();
                w.Raw(",\"stream_data\":"u8);
                if (sData.HasValue) w.Bool(sData.Value); else w.Null();
                w.Raw(",\"stream_path\":"u8);
                if (sPath.HasValue) w.Bool(sPath.Value); else w.Null();
                w.Raw((byte)'}');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"type_id\":"u8);
            w.String(typeId);
            w.Raw(",\"type_name\":"u8);
            w.String(typeName);
            w.Raw(",\"widget\":"u8);
            WriteWidget(w, obj, typeName);
            w.Raw((byte)'}');
        }

        private void WriteWidget(CanonWriter w, int obj, string typeName)
        {
            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.NumberSliderObject", StringComparison.Ordinal))
            {
                int innerNum = FindChild(obj, "InternalNumber"u8);
                int? decimals = innerNum >= 0 ? ReadItemInt32(innerNum, "Decimals"u8) : null;
                string? lowerHex = innerNum >= 0 ? ReadFixedItemHex(innerNum, "Lower"u8, Wire.Decimal96, 16) : null;
                string? upperHex = innerNum >= 0 ? ReadFixedItemHex(innerNum, "Upper"u8, Wire.Decimal96, 16) : null;
                string? valHex = innerNum >= 0 ? ReadFixedItemHex(innerNum, "Value"u8, Wire.Decimal96, 16) : null;
                w.Raw("{\"decimals\":"u8);
                if (decimals.HasValue) w.Number(decimals.Value); else w.Null();
                w.Raw(",\"kind\":\"slider\",\"lower_hex\":"u8);
                if (lowerHex != null) w.String(lowerHex); else w.Null();
                w.Raw(",\"upper_hex\":"u8);
                if (upperHex != null) w.String(upperHex); else w.Null();
                w.Raw(",\"value_hex\":"u8);
                if (valHex != null) w.String(valHex); else w.Null();
                w.Raw((byte)'}');
                return;
            }

            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.DataPanelObject", StringComparison.Ordinal))
            {
                List<string> lines = CollectPanelLines(obj);
                w.Raw("{\"kind\":\"panel\",\"lines\":["u8);
                for (int i = 0; i < lines.Count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    w.String(lines[i]);
                }
                w.Raw("]}"u8);
                return;
            }

            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.ToggleObject", StringComparison.Ordinal))
            {
                bool? val = ReadItemBool(obj, "ToggleState"u8);
                w.Raw("{\"kind\":\"toggle\",\"value\":"u8);
                if (val.HasValue) w.Bool(val.Value); else w.Null();
                w.Raw((byte)'}');
                return;
            }

            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.ColourSwatchObject", StringComparison.Ordinal))
            {
                int colNode = FindChild(obj, "Colour"u8);
                string? alphaHex = colNode >= 0 ? ReadFixedItemHex(colNode, "Alpha"u8, Wire.Float32, 4) : null;
                List<string> channels = colNode >= 0 ? ReadIndexedFixedHex(colNode, "Channel"u8, Wire.Float64, 8) : new List<string>();
                int? space = colNode >= 0 ? ReadItemInt32(colNode, "Space"u8) : null;
                w.Raw("{\"alpha_hex\":"u8);
                if (alphaHex != null) w.String(alphaHex); else w.Null();
                w.Raw(",\"channels_hex\":["u8);
                for (int i = 0; i < channels.Count; i++)
                {
                    if (i > 0) w.Raw((byte)',');
                    w.String(channels[i]);
                }
                w.Raw("],\"kind\":\"colour_swatch\",\"space\":"u8);
                if (space.HasValue) w.Number(space.Value); else w.Null();
                w.Raw((byte)'}');
                return;
            }

            if (string.Equals(typeName, "Grasshopper2.Parameters.Special.ValueListObject", StringComparison.Ordinal))
            {
                List<string> names = ReadStringArray(obj, "ItemNames"u8);
                List<string> texts = ReadStringArray(obj, "ItemTexts"u8);
                int? mode = ReadItemInt32(obj, "Mode"u8);
                List<bool> sels = ReadBoolArray(obj, "ListSelection"u8);
                w.Raw("{\"item_names\":["u8);
                for (int i = 0; i < names.Count; i++) { if (i > 0) w.Raw((byte)','); w.String(names[i]); }
                w.Raw("],\"item_texts\":["u8);
                for (int i = 0; i < texts.Count; i++) { if (i > 0) w.Raw((byte)','); w.String(texts[i]); }
                w.Raw("],\"kind\":\"value_list\",\"mode\":"u8);
                if (mode.HasValue) w.Number(mode.Value); else w.Null();
                w.Raw(",\"selection\":["u8);
                for (int i = 0; i < sels.Count; i++) { if (i > 0) w.Raw((byte)','); w.Bool(sels[i]); }
                w.Raw("]}"u8);
                return;
            }

            w.Null();
        }

        private void WritePort(CanonWriter w, PortModel p)
        {
            // Keys sorted alphabetically:
            // access, cluster_mediator_id, direction, input_ids, modifiers, name, output_ids, port_id, rhino_ref_ids
            w.Raw("{\"access\":"u8);
            if (p.Access != null) w.String(p.Access); else w.Null();
            w.Raw(",\"cluster_mediator_id\":"u8);
            if (p.ClusterMediatorId != null) w.String(p.ClusterMediatorId); else w.Null();
            w.Raw(",\"direction\":"u8);
            w.String(p.Direction);
            w.Raw(",\"input_ids\":["u8);
            for (int i = 0; i < p.InputIds.Count; i++)
            {
                if (i > 0) w.Raw((byte)',');
                w.String(p.InputIds[i]);
            }
            w.Raw("],\"modifiers\":"u8);
            if (p.Modifiers != null)
            {
                ModifiersModel m = p.Modifiers;
                w.Raw("{\"expression_enabled\":"u8);
                w.Bool(m.ExpressionEnabled);
                w.Raw(",\"expression_text\":"u8);
                if (m.ExpressionText != null) w.String(m.ExpressionText); else w.Null();
                w.Raw(",\"flatten\":"u8);
                w.Bool(m.Flatten);
                w.Raw(",\"graft\":"u8);
                w.Bool(m.Graft);
                w.Raw(",\"remove_empty_twigs\":"u8);
                w.Bool(m.RemoveEmptyTwigs);
                w.Raw(",\"remove_invalid_items\":"u8);
                w.Bool(m.RemoveInvalidItems);
                w.Raw(",\"remove_nulls\":"u8);
                w.Bool(m.RemoveNulls);
                w.Raw(",\"reverse\":"u8);
                w.Bool(m.Reverse);
                w.Raw(",\"simplify\":"u8);
                w.Bool(m.Simplify);
                w.Raw(",\"sort\":"u8);
                w.Bool(m.Sort);
                w.Raw((byte)'}');
            }
            else
            {
                w.Null();
            }

            w.Raw(",\"name\":"u8);
            if (p.Name != null) w.String(p.Name); else w.Null();
            w.Raw(",\"output_ids\":["u8);
            for (int i = 0; i < p.OutputIds.Count; i++)
            {
                if (i > 0) w.Raw((byte)',');
                w.String(p.OutputIds[i]);
            }
            w.Raw("],\"port_id\":"u8);
            w.String(p.PortId);
            w.Raw(",\"rhino_ref_ids\":["u8);
            for (int i = 0; i < p.RhinoRefIds.Count; i++)
            {
                if (i > 0) w.Raw((byte)',');
                w.String(p.RhinoRefIds[i]);
            }
            w.Raw("]}"u8);
        }

        private static void WriteWire(CanonWriter w, WireModel wire)
        {
            // Keys: cluster_source_port_id, cluster_target_port_id, source_port_id, target_port_id, wire_order
            w.Raw("{\"cluster_source_port_id\":"u8);
            if (wire.ClusterSourcePortId != null) w.String(wire.ClusterSourcePortId); else w.Null();
            w.Raw(",\"cluster_target_port_id\":"u8);
            if (wire.ClusterTargetPortId != null) w.String(wire.ClusterTargetPortId); else w.Null();
            w.Raw(",\"source_port_id\":"u8);
            w.String(wire.SourcePortId);
            w.Raw(",\"target_port_id\":"u8);
            w.String(wire.TargetPortId);
            w.Raw(",\"wire_order\":"u8);
            w.Number(wire.WireOrder);
            w.Raw((byte)'}');
        }

        private void CollectComponentPorts(
            int paramsNode,
            List<PortModel> ports,
            SortedDictionary<string, string>? clusterMap)
        {
            int inNode = FindChild(paramsNode, "in"u8);
            if (inNode >= 0) CollectParamGroup(inNode, "In", ports, clusterMap);
            int outNode = FindChild(paramsNode, "out"u8);
            if (outNode >= 0) CollectParamGroup(outNode, "Out", ports, clusterMap);
        }

        private void CollectParamGroup(
            int groupNode,
            string direction,
            List<PortModel> ports,
            SortedDictionary<string, string>? clusterMap)
        {
            var children = new List<(int Index, int Node)>();
            int end = _t.Next(groupNode);
            for (int child = groupNode + 1; child < end; child = _t.Next(child))
            {
                if (_t.NameIs(child, "i"u8))
                {
                    children.Add((_t.Index(child), child));
                }
            }
            children.Sort((a, b) => a.Index.CompareTo(b.Index));

            foreach ((_, int pNode) in children)
            {
                string portId = (ReadItemGuid(pNode, "id"u8) ?? Guid.Empty).ToString("D");
                string? userName = ReadItemString(pNode, "UserName"u8);
                string? nomenName = ReadNomenName(pNode);
                string? fallback = ReadItemString(pNode, "FallbackName"u8);
                string? portName = !string.IsNullOrEmpty(userName)
                    ? userName
                    : (!string.IsNullOrEmpty(nomenName) ? nomenName : (!string.IsNullOrEmpty(fallback) ? fallback : null));

                string? mediatorId = ReadClusterMediatorGuid(pNode);
                if (mediatorId != null && clusterMap != null && portId.Length > 0)
                {
                    clusterMap[portId] = mediatorId;
                }

                ports.Add(new PortModel
                {
                    PortId = portId,
                    Access = MapAccess(ReadItemInt32(pNode, "Access"u8)),
                    Direction = direction,
                    Name = portName,
                    ClusterMediatorId = mediatorId,
                    InputIds = ReadPortLinkIds(pNode, "Inputs"u8),
                    OutputIds = ReadPortLinkIds(pNode, "Outputs"u8),
                    Modifiers = ReadModifiers(pNode),
                    RhinoRefIds = CollectRhinoRefIds(pNode),
                });
            }
        }

        private static List<WireModel> BuildWires(
            List<PortModel>[] objPortsList,
            HashSet<string> validPorts,
            Dictionary<string, string> globalBoundaryPortMap)
        {
            var wires = new List<WireModel>();
            var seen = new HashSet<string>(StringComparer.Ordinal);

            for (int k = 0; k < objPortsList.Length; k++)
            {
                List<PortModel> ports = objPortsList[k];
                for (int pi = 0; pi < ports.Count; pi++)
                {
                    PortModel pm = ports[pi];
                    if (pm.PortId.Length == 0 || !validPorts.Contains(pm.PortId)) continue;
                    for (int idx = 0; idx < pm.InputIds.Count; idx++)
                    {
                        string src = pm.InputIds[idx];
                        string dst = pm.PortId;
                        if (src == dst || !validPorts.Contains(src)) continue;
                        if (!seen.Add($"{src}\u001f{dst}")) continue;
                        wires.Add(new WireModel
                        {
                            SourcePortId = src,
                            TargetPortId = dst,
                            ClusterSourcePortId = globalBoundaryPortMap.TryGetValue(src, out var cs) ? cs : null,
                            ClusterTargetPortId = globalBoundaryPortMap.TryGetValue(dst, out var ct) ? ct : null,
                            WireOrder = idx,
                        });
                    }
                }
            }

            // Fallback scan for wires only listed on Outputs/Ids
            for (int k = 0; k < objPortsList.Length; k++)
            {
                List<PortModel> ports = objPortsList[k];
                for (int pi = 0; pi < ports.Count; pi++)
                {
                    PortModel pm = ports[pi];
                    if (pm.PortId.Length == 0 || !validPorts.Contains(pm.PortId)) continue;
                    for (int idx = 0; idx < pm.OutputIds.Count; idx++)
                    {
                        string src = pm.PortId;
                        string dst = pm.OutputIds[idx];
                        if (src == dst || !validPorts.Contains(dst)) continue;
                        if (!seen.Add($"{src}\u001f{dst}")) continue;
                        wires.Add(new WireModel
                        {
                            SourcePortId = src,
                            TargetPortId = dst,
                            ClusterSourcePortId = globalBoundaryPortMap.TryGetValue(src, out var cs) ? cs : null,
                            ClusterTargetPortId = globalBoundaryPortMap.TryGetValue(dst, out var ct) ? ct : null,
                            WireOrder = 0,
                        });
                    }
                }
            }

            return wires;
        }

        private List<string> CollectRhinoRefIds(int ownerNode)
        {
            int pdNode = FindChild(ownerNode, "PersistentData"u8);
            if (pdNode < 0) return new List<string>();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            ReadOnlySpan<byte> data = _data.Span;
            int pdEnd = _t.Next(pdNode);
            for (int desc = pdNode + 1; desc < pdEnd; desc++)
            {
                if (_t.NameIs(desc, "InnerDocument"u8))
                {
                    desc = _t.Next(desc) - 1;
                    continue;
                }
                if (!_t.NameIs(desc, "μ"u8)) continue;

                bool isRhinoId = false;
                Guid refGuid = Guid.Empty;
                ItemReader items = _t.Items(desc);
                while (items.MoveNext())
                {
                    if (items.NameIs("n"u8) && items.Code == -Wire.String && items.Count == 2)
                    {
                        int p = items.ValueOff;
                        int l0 = Wire.ReadLength(data, ref p);
                        bool m0 = data.Slice(p, l0).SequenceEqual("Rhino"u8);
                        p += l0;
                        int l1 = Wire.ReadLength(data, ref p);
                        bool m1 = data.Slice(p, l1).SequenceEqual("Id"u8);
                        isRhinoId = m0 && m1;
                    }
                    else if (items.NameIs("v"u8) && items.Code == Wire.Guid128)
                    {
                        refGuid = new Guid(data.Slice(items.ValueOff, 16));
                    }
                }
                if (isRhinoId && refGuid != Guid.Empty)
                {
                    seen.Add(refGuid.ToString("D"));
                }
            }

            var outList = new List<string>(seen);
            outList.Sort(StringComparer.Ordinal);
            return outList;
        }

        private List<string> CollectPanelLines(int obj)
        {
            var lines = new List<string>();
            int pdNode = FindChild(obj, "PersistentData"u8);
            if (pdNode < 0) return lines;

            var twigs = new List<(int Index, int Node)>();
            int pdEnd = _t.Next(pdNode);
            for (int child = pdNode + 1; child < pdEnd; child = _t.Next(child))
            {
                if (_t.NameIs(child, "β"u8))
                {
                    twigs.Add((_t.Index(child), child));
                }
            }
            twigs.Sort((a, b) => a.Index.CompareTo(b.Index));

            ReadOnlySpan<byte> data = _data.Span;
            foreach ((_, int twigNode) in twigs)
            {
                ItemReader items = _t.Items(twigNode);
                while (items.MoveNext())
                {
                    if (!items.NameIs("ι"u8)) continue;
                    if (items.Code == -Wire.String)
                    {
                        int p = items.ValueOff;
                        for (int i = 0; i < items.Count; i++)
                        {
                            int len = Wire.ReadLength(data, ref p);
                            lines.Add(Encoding.UTF8.GetString(data.Slice(p, len)));
                            p += len;
                        }
                    }
                    else if (items.Code == Wire.String)
                    {
                        int p = items.ValueOff;
                        int len = Wire.ReadLength(data, ref p);
                        lines.Add(Encoding.UTF8.GetString(data.Slice(p, len)));
                    }
                }
            }
            return lines;
        }

        private ModifiersModel? ReadModifiers(int ownerNode)
        {
            string? exprText = ReadItemString(ownerNode, "ExpressionText"u8);
            bool exprEnabled = ReadItemBool(ownerNode, "ExpressionEnabled"u8) ?? false;
            int modsNode = FindChild(ownerNode, "Modifiers"u8);

            bool flatten = modsNode >= 0 && (ReadItemBool(modsNode, "Flatten"u8) ?? false);
            bool graft = modsNode >= 0 && (ReadItemBool(modsNode, "Graft"u8) ?? false);
            bool simplify = modsNode >= 0 && (ReadItemBool(modsNode, "Simplify"u8) ?? false);
            bool reverse = modsNode >= 0 && (ReadItemBool(modsNode, "Reverse"u8) ?? false);
            bool removeNulls = modsNode >= 0 && (ReadItemBool(modsNode, "RemoveNullItems"u8) ?? false);
            bool removeEmptyTwigs = modsNode >= 0 && (ReadItemBool(modsNode, "RemoveEmptyTwigs"u8) ?? false);
            bool removeInvalidItems = modsNode >= 0 && (ReadItemBool(modsNode, "RemoveInvalidItems"u8) ?? false);
            bool sort = modsNode >= 0 && (ReadItemBool(modsNode, "Sort"u8) ?? false);

            bool hasAny = flatten || graft || simplify || reverse || removeNulls || removeEmptyTwigs ||
                          removeInvalidItems || sort || !string.IsNullOrEmpty(exprText);
            if (!hasAny) return null;

            return new ModifiersModel
            {
                ExpressionEnabled = exprEnabled,
                ExpressionText = string.IsNullOrEmpty(exprText) ? null : exprText,
                Flatten = flatten,
                Graft = graft,
                RemoveEmptyTwigs = removeEmptyTwigs,
                RemoveInvalidItems = removeInvalidItems,
                RemoveNulls = removeNulls,
                Reverse = reverse,
                Simplify = simplify,
                Sort = sort,
            };
        }

        private List<string> ReadPortLinkIds(int ownerNode, ReadOnlySpan<byte> childName)
        {
            int child = FindChild(ownerNode, childName);
            return child >= 0 ? ReadGuidArray(child, "Ids"u8) : new List<string>();
        }

        private string? ReadClusterMediatorGuid(int paramNode)
        {
            int cvNode = FindChild(paramNode, "CustomValues"u8);
            if (cvNode < 0) return null;
            var bag = new KeyedBag();
            if (!bag.TryRead(_t, cvNode)) return null;
            int idx = bag.FindItemKey(_data.Span, "__cluster"u8);
            if (idx < 0 || bag.Keys[idx].ValueCode != Wire.Guid128) return null;
            var g = new Guid(_data.Span.Slice(bag.Keys[idx].ValueOff, 16));
            return g == Guid.Empty ? null : g.ToString("D");
        }

        private List<string>? ReadPivotHex(int obj)
        {
            int cvNode = FindChild(obj, "CustomValues"u8);
            if (cvNode < 0) return null;
            var bag = new KeyedBag();
            if (!bag.TryRead(_t, cvNode)) return null;
            int idx = bag.FindItemKey(_data.Span, "Attr.Pivot"u8);
            if (idx < 0 || bag.Keys[idx].ValueCode != -Wire.Float32 || bag.Keys[idx].ValueCount != 2) return null;
            ReadOnlySpan<byte> span = _data.Span.Slice(bag.Keys[idx].ValueOff, 8);
            return new List<string>
            {
                Convert.ToHexString(span.Slice(0, 4)).ToLowerInvariant(),
                Convert.ToHexString(span.Slice(4, 4)).ToLowerInvariant(),
            };
        }

        private bool? ReadItemBoolOrBag(int obj, ReadOnlySpan<byte> name)
        {
            bool? direct = ReadItemBool(obj, name);
            if (direct.HasValue) return direct;
            int cvNode = FindChild(obj, "CustomValues"u8);
            if (cvNode < 0) return null;
            var bag = new KeyedBag();
            if (!bag.TryRead(_t, cvNode)) return null;
            int idx = bag.FindItemKey(_data.Span, name);
            if (idx < 0 || bag.Keys[idx].ValueCode != Wire.Boolean) return null;
            return _data.Span[bag.Keys[idx].ValueOff] != 0;
        }

        private static string? MapAccess(int? access) => access switch
        {
            0 => "item",
            1 => "list",
            2 => "tree",
            _ => null,
        };

        private string? ReadNomenName(int ownerNode)
        {
            int nomenNode = FindChild(ownerNode, "Nomen"u8);
            return nomenNode >= 0 ? ReadItemString(nomenNode, "Name"u8) : null;
        }

        private int FindChild(int parentNode, ReadOnlySpan<byte> childName)
        {
            int end = _t.Next(parentNode);
            for (int child = parentNode + 1; child < end; child = _t.Next(child))
            {
                if (_t.NameIs(child, childName)) return child;
            }
            return -1;
        }

        private string? ReadItemString(int node, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.String || !items.NameIs(name)) continue;
                int p = items.ValueOff;
                int len = Wire.ReadLength(_data.Span, ref p);
                return Encoding.UTF8.GetString(_data.Span.Slice(p, len));
            }
            return null;
        }

        private int? ReadItemInt32(int node, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.Integer32 || !items.NameIs(name)) continue;
                return Wire.Int32(_data.Span, items.ValueOff);
            }
            return null;
        }

        private bool? ReadItemBool(int node, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.Boolean || !items.NameIs(name)) continue;
                return _data.Span[items.ValueOff] != 0;
            }
            return null;
        }

        private Guid? ReadItemGuid(int node, ReadOnlySpan<byte> name)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != Wire.Guid128 || !items.NameIs(name)) continue;
                return new Guid(_data.Span.Slice(items.ValueOff, 16));
            }
            return null;
        }

        private string? ReadFixedItemHex(int node, ReadOnlySpan<byte> name, int code, int byteCount)
        {
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != code || !items.NameIs(name)) continue;
                return Convert.ToHexString(_data.Span.Slice(items.ValueOff, byteCount)).ToLowerInvariant();
            }
            return null;
        }

        private List<string> ReadIndexedFixedHex(int node, ReadOnlySpan<byte> name, int code, int byteCount)
        {
            var found = new List<(int Index, string Hex)>();
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index < 0 || items.Code != code || !items.NameIs(name)) continue;
                found.Add((items.Index, Convert.ToHexString(_data.Span.Slice(items.ValueOff, byteCount)).ToLowerInvariant()));
            }
            found.Sort((a, b) => a.Index.CompareTo(b.Index));
            var outList = new List<string>(found.Count);
            foreach ((_, string h) in found) outList.Add(h);
            return outList;
        }

        private List<string> ReadGuidArray(int node, ReadOnlySpan<byte> name)
        {
            var res = new List<string>();
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != -Wire.Guid128 || !items.NameIs(name)) continue;
                for (int i = 0; i < items.Count; i++)
                {
                    var g = new Guid(_data.Span.Slice(items.ValueOff + 16 * i, 16));
                    if (g != Guid.Empty) res.Add(g.ToString("D"));
                }
                break;
            }
            return res;
        }

        private List<string> ReadStringArray(int node, ReadOnlySpan<byte> name)
        {
            var res = new List<string>();
            ReadOnlySpan<byte> data = _data.Span;
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != -Wire.String || !items.NameIs(name)) continue;
                int p = items.ValueOff;
                for (int i = 0; i < items.Count; i++)
                {
                    int len = Wire.ReadLength(data, ref p);
                    res.Add(Encoding.UTF8.GetString(data.Slice(p, len)));
                    p += len;
                }
                break;
            }
            return res;
        }

        private List<bool> ReadBoolArray(int node, ReadOnlySpan<byte> name)
        {
            var res = new List<bool>();
            ItemReader items = _t.Items(node);
            while (items.MoveNext())
            {
                if (items.Index != -1 || items.Code != -Wire.Boolean || !items.NameIs(name)) continue;
                for (int i = 0; i < items.Count; i++)
                {
                    res.Add(_data.Span[items.ValueOff + i] != 0);
                }
                break;
            }
            return res;
        }
    }
}
