using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Maps offline <c>rook.gh2.topology/1</c> canonical JSON (from <c>GhzReader.ExtractTopology</c>
/// or <c>rook_gh2_reader.extract_topology</c>) into a validated GraphRoots Schema v2 <see cref="ImportSnapshot"/>.
/// </summary>
public static class Gh2TopologySnapshotMapper
{
    private const string ZeroGuid = "00000000-0000-0000-0000-000000000000";

    private sealed record PluginInfo(string Id, string Name, string Version);
    private sealed record ResolvedDocInfo(string Path, string DocumentId, Guid VersionId, bool IsNested, string? InnerHash);

    public static ImportSnapshot MapToImportSnapshot(
        ReadOnlySpan<byte> topologyJsonBytes,
        ReadOnlySpan<byte> rawFileBytes,
        string? filePath = null,
        DateTime? fileCreationTimeUtc = null,
        DateTime? fileLastWriteTimeUtc = null,
        bool includeExtensions = true,
        string? documentIdOverride = null)
    {
        using var doc = JsonDocument.Parse(topologyJsonBytes.ToArray());
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw GraphRootsValidationException.InvalidArgument("Topology payload must be a JSON object.");

        var schema = GetOptString(root, "schema");
        if (!string.Equals(schema, "rook.gh2.topology/1", StringComparison.Ordinal))
            throw GraphRootsValidationException.InvalidArgument($"Unsupported topology schema '{schema}'.");

        var archiveEl = root.GetProperty("archive");
        var archiveSha256 = GetOptString(archiveEl, "sha256") ?? CanonicalVersionHasher.Sha256Hex(rawFileBytes);
        var rootVersionId = rawFileBytes.Length > 0
            ? CanonicalVersionHasher.FromFileBytes(rawFileBytes)
            : Uuid5.Generate(GraphRootsConstants.DocumentVersionNamespace, Encoding.UTF8.GetBytes(archiveSha256));
        var rootDocId = string.IsNullOrWhiteSpace(documentIdOverride) ? rootVersionId.ToString("D") : documentIdOverride.Trim();

        var pluginsById = new Dictionary<string, PluginInfo>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("plugins", out var pluginsEl) && pluginsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var pEl in pluginsEl.EnumerateArray())
            {
                var pid = GetOptString(pEl, "id");
                var pname = GetOptString(pEl, "name") ?? "";
                var pver = GetOptString(pEl, "version") ?? "";
                if (!string.IsNullOrWhiteSpace(pid) && !string.IsNullOrWhiteSpace(pver))
                {
                    pluginsById[pid] = new PluginInfo(pid, pname, pver);
                }
            }
        }

        if (!root.TryGetProperty("documents", out var docsEl) || docsEl.ValueKind != JsonValueKind.Array || docsEl.GetArrayLength() == 0)
            throw GraphRootsValidationException.InvalidArgument("Topology payload must include at least one document.");

        // Pass 1: assign deterministic (DocumentId, VersionId) depth-first using portable cluster hashing
        var docResolutions = new Dictionary<string, ResolvedDocInfo>(StringComparer.Ordinal);
        var docElements = new List<JsonElement>(docsEl.GetArrayLength());
        var docElementsByPath = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var dEl in docsEl.EnumerateArray())
        {
            docElements.Add(dEl);
            var docPath = GetOptString(dEl, "doc") ?? "";
            docElementsByPath[docPath] = dEl;
        }

        ResolvedDocInfo ResolveDocument(string docPath, HashSet<string> visiting)
        {
            if (docResolutions.TryGetValue(docPath, out var existing))
                return existing;

            if (!docElementsByPath.TryGetValue(docPath, out var dEl))
                throw GraphRootsValidationException.InvalidArgument($"Cluster target document path '{docPath}' not found.");

            var isNested = dEl.TryGetProperty("is_nested", out var nEl) && nEl.ValueKind == JsonValueKind.True;
            var innerHash = GetOptString(dEl, "inner_hash");
            if (!isNested && docPath == "")
            {
                var info = new ResolvedDocInfo(docPath, rootDocId, rootVersionId, false, null);
                docResolutions[docPath] = info;
                return info;
            }

            if (!visiting.Add(docPath))
                throw GraphRootsValidationException.InvalidArgument($"Cycle detected in nested cluster hierarchy at '{docPath}'.");

            try
            {
                var cNodes = new List<CanonicalVersionHasher.PortableClusterNode>();
                var cPorts = new List<CanonicalVersionHasher.PortableClusterPort>();
                var cEdges = new List<CanonicalVersionHasher.PortableClusterEdge>();
                var cGroups = new List<CanonicalVersionHasher.PortableClusterGroup>();
                var docObjIds = new HashSet<string>(StringComparer.Ordinal);

                if (dEl.TryGetProperty("objects", out var objsEl) && objsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var objEl in objsEl.EnumerateArray())
                    {
                        var nodeId = GetOptString(objEl, "id") ?? "";
                        docObjIds.Add(nodeId);
                        var typeId = GetOptString(objEl, "type_id") ?? "";
                        var kind = GetOptString(objEl, "kind") ?? NodeKinds.Operator;
                        var nodeName = GetOptString(objEl, "name");
                        var rawNick = GetOptString(objEl, "nick_name");
                        var nodeNick = string.IsNullOrWhiteSpace(rawNick) ? null : rawNick;
                        var locked = objEl.TryGetProperty("locked", out var lkEl) && lkEl.ValueKind == JsonValueKind.True;
                        var hidden = objEl.TryGetProperty("hidden", out var hdEl) && hdEl.ValueKind == JsonValueKind.True;
                        var widgetStateSha = ComputePortableWidgetStateSha256(objEl);

                        string? scriptSource = null;
                        string? scriptLang = null;
                        if (objEl.TryGetProperty("script", out var scEl) && scEl.ValueKind == JsonValueKind.Object)
                        {
                            scriptLang = GetOptString(scEl, "language");
                            var srcB64 = GetOptString(scEl, "source_base64");
                            if (srcB64 != null)
                            {
                                try
                                {
                                    scriptSource = Encoding.UTF8.GetString(Convert.FromBase64String(srcB64));
                                }
                                catch (FormatException)
                                {
                                    scriptSource = srcB64;
                                }
                            }
                        }

                        string? childClusterVer = null;
                        if (objEl.TryGetProperty("cluster", out var clEl) && clEl.ValueKind == JsonValueKind.Object)
                        {
                            var innerPath = GetOptString(clEl, "inner_doc");
                            if (!string.IsNullOrEmpty(innerPath) && docElementsByPath.ContainsKey(innerPath))
                            {
                                var targetChild = ResolveDocument(innerPath, visiting);
                                childClusterVer = targetChild.VersionId.ToString("D");
                            }
                        }

                        if (objEl.TryGetProperty("group", out var grEl) && grEl.ValueKind == JsonValueKind.Object &&
                            grEl.TryGetProperty("member_ids", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
                        {
                            var mids = new List<string>();
                            foreach (var idEl in mEl.EnumerateArray())
                            {
                                if (idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                                    mids.Add(idEl.GetString()!);
                            }
                            cGroups.Add(new CanonicalVersionHasher.PortableClusterGroup(nodeId, mids));
                        }

                        if (objEl.TryGetProperty("ports", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var pEl in portsEl.EnumerateArray())
                            {
                                var pid = GetOptString(pEl, "port_id") ?? "";
                                var dir = GetOptString(pEl, "direction") ?? PortDirections.In;
                                var access = GetOptString(pEl, "access");
                                var portName = GetOptString(pEl, "name");
                                string? modifiersSha = null;
                                if (pEl.TryGetProperty("modifiers", out var modEl) && modEl.ValueKind == JsonValueKind.Object)
                                {
                                    modifiersSha = CanonicalVersionHasher.HashPortableModifiers(
                                        GetOptBool(modEl, "graft") ?? false,
                                        GetOptBool(modEl, "flatten") ?? false,
                                        GetOptBool(modEl, "simplify") ?? false,
                                        GetOptBool(modEl, "reverse") ?? false,
                                        GetOptBool(modEl, "remove_nulls") ?? false,
                                        GetOptBool(modEl, "remove_empty_twigs") ?? false,
                                        GetOptBool(modEl, "remove_invalid_items") ?? false,
                                        GetOptBool(modEl, "sort") ?? false,
                                        GetOptBool(modEl, "expression_enabled") ?? false,
                                        GetOptString(modEl, "expression_text"));
                                }
                                IReadOnlyList<string>? refIds = null;
                                if (pEl.TryGetProperty("rhino_ref_ids", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array && refsEl.GetArrayLength() > 0)
                                {
                                    var list = new List<string>(refsEl.GetArrayLength());
                                    foreach (var r in refsEl.EnumerateArray())
                                    {
                                        if (r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                                            list.Add(r.GetString()!);
                                    }
                                    if (list.Count > 0)
                                        refIds = list;
                                }
                                cPorts.Add(new CanonicalVersionHasher.PortableClusterPort(
                                    pid, nodeId, dir, access, portName, modifiersSha, refIds));
                            }
                        }

                        cNodes.Add(new CanonicalVersionHasher.PortableClusterNode(
                            nodeId, typeId, kind, locked, hidden, childClusterVer, scriptSource, scriptLang,
                            nodeName, nodeNick, widgetStateSha));
                    }
                }

                // Normalize group memberships against present docObjIds (same filter as emitted snapshot)
                for (var gi = 0; gi < cGroups.Count; gi++)
                {
                    var g = cGroups[gi];
                    var filtered = g.MemberNodeIds
                        .Where(m => !string.Equals(m, g.GroupNodeId, StringComparison.Ordinal) && docObjIds.Contains(m))
                        .ToList();
                    cGroups[gi] = new CanonicalVersionHasher.PortableClusterGroup(g.GroupNodeId, filtered);
                }

                if (dEl.TryGetProperty("wires", out var wiresEl) && wiresEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var wEl in wiresEl.EnumerateArray())
                    {
                        var sId = GetOptString(wEl, "source_port_id") ?? "";
                        var tId = GetOptString(wEl, "target_port_id") ?? "";
                        var csId = GetOptString(wEl, "cluster_source_port_id");
                        var ctId = GetOptString(wEl, "cluster_target_port_id");
                        var wireOrder = GetOptInt(wEl, "wire_order") ?? 0;
                        cEdges.Add(new CanonicalVersionHasher.PortableClusterEdge(sId, tId, wireOrder, csId, ctId));
                    }
                }

                var childVer = CanonicalVersionHasher.ComputePortableClusterVersionId(cNodes, cPorts, cEdges, cGroups);
                var info = new ResolvedDocInfo(docPath, childVer.ToString("D"), childVer, true, innerHash);
                docResolutions[docPath] = info;
                return info;
            }
            finally
            {
                visiting.Remove(docPath);
            }
        }

        foreach (var dEl in docElements)
        {
            var docPath = GetOptString(dEl, "doc") ?? "";
            ResolveDocument(docPath, new HashSet<string>(StringComparer.Ordinal));
        }
        var emittedDocKeys = new HashSet<string>(StringComparer.Ordinal);

        var documents = new List<ImportDocument>();
        var nodes = new List<ImportNode>();
        var ports = new List<ImportPort>();
        var edges = new List<ImportEdge>();
        var groupMemberships = new List<ImportGroupMembership>();
        var nests = new List<ImportNest>();
        var libraries = new Dictionary<string, ImportLibrary>(StringComparer.Ordinal);
        var libraryVersions = new Dictionary<string, ImportLibraryVersion>(StringComparer.Ordinal);
        var nodeTypes = new Dictionary<string, ImportNodeType>(StringComparer.Ordinal);
        var usedBy = new Dictionary<string, ImportUsedBy>(StringComparer.Ordinal);
        var seenNestKeys = new HashSet<string>(StringComparer.Ordinal);

        void RegisterTypeAndLibrary(string typeId, string? typeName, string? pluginId, string? pluginName, ResolvedDocInfo currentDoc)
        {
            var hasLib = !string.IsNullOrWhiteSpace(pluginId) && !string.Equals(pluginId, ZeroGuid, StringComparison.OrdinalIgnoreCase);
            string? libId = null;
            string? libName = null;
            string? libVer = null;
            if (hasLib)
            {
                libId = pluginId!.ToLowerInvariant();
                if (pluginsById.TryGetValue(libId, out var pInfo))
                {
                    libVer = pInfo.Version;
                    libName = string.IsNullOrWhiteSpace(pInfo.Name) ? (string.IsNullOrWhiteSpace(pluginName) ? null : pluginName) : pInfo.Name;
                }
                else
                {
                    libVer = "0.0.0.0";
                    libName = string.IsNullOrWhiteSpace(pluginName) ? null : pluginName;
                }

                if (!libraries.ContainsKey(libId))
                {
                    libraries[libId] = new ImportLibrary
                    {
                        Origin = GraphOrigins.Grasshopper,
                        LibraryId = libId,
                        Name = libName,
                    };
                }

                var lvKey = $"{libId}\u001f{libVer}";
                if (!libraryVersions.ContainsKey(lvKey))
                {
                    libraryVersions[lvKey] = new ImportLibraryVersion
                    {
                        Origin = GraphOrigins.Grasshopper,
                        LibraryId = libId,
                        Version = libVer,
                        AssemblyVersion = libVer,
                        Name = libName,
                    };
                }

                var ubKey = $"{libId}\u001f{libVer}\u001f{currentDoc.DocumentId}\u001f{currentDoc.VersionId:D}";
                if (!usedBy.ContainsKey(ubKey))
                {
                    usedBy[ubKey] = new ImportUsedBy
                    {
                        Origin = GraphOrigins.Grasshopper,
                        LibraryId = libId,
                        Version = libVer,
                        AssemblyVersion = libVer,
                        DocumentId = currentDoc.DocumentId,
                        VersionId = currentDoc.VersionId,
                    };
                }
            }

            if (!nodeTypes.ContainsKey(typeId))
            {
                nodeTypes[typeId] = new ImportNodeType
                {
                    Origin = GraphOrigins.Grasshopper,
                    TypeId = typeId,
                    Name = typeName,
                    LibraryId = libId,
                    Version = libVer,
                    AssemblyVersion = libVer,
                };
            }
        }

        // Pass 2: emit ImportSnapshot entities per stored document (deduplicating identical nested documents)
        foreach (var dEl in docElements)
        {
            var docPath = GetOptString(dEl, "doc") ?? "";
            var resolvedDoc = docResolutions[docPath];
            var docDedupKey = $"{resolvedDoc.DocumentId}\u001f{resolvedDoc.VersionId:D}";
            if (!emittedDocKeys.Add(docDedupKey))
                continue;

            var docExts = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (includeExtensions)
            {
                docExts["gh2.majorVersion"] = (double)GraphRootsConstants.MajorVersion;
                docExts["gh2.extractionSource"] = "offline_ghz";
                docExts["gh2.formatVersion"] = 2.0;
                if (!resolvedDoc.IsNested)
                {
                    docExts["gh2.versionBasis"] = "file_bytes";
                    docExts["gh2.fileSha256"] = archiveSha256;
                }
                else
                {
                    docExts["gh2.versionBasis"] = "canonical_live_graph";
                    if (!string.IsNullOrWhiteSpace(resolvedDoc.InnerHash))
                        docExts["gh2.innerHash"] = resolvedDoc.InnerHash;
                }
            }

            var rootFileName = !resolvedDoc.IsNested && !string.IsNullOrWhiteSpace(filePath)
                ? Path.GetFileName(filePath)
                : null;

            documents.Add(new ImportDocument
            {
                DocumentId = resolvedDoc.DocumentId,
                VersionId = resolvedDoc.VersionId,
                Origin = GraphOrigins.Grasshopper,
                FileName = rootFileName,
                FilePath = !resolvedDoc.IsNested ? filePath : null,
                IsNested = resolvedDoc.IsNested,
                FileCreationTimeUtc = !resolvedDoc.IsNested ? fileCreationTimeUtc : null,
                FileLastWriteTimeUtc = !resolvedDoc.IsNested ? fileLastWriteTimeUtc : null,
                Extensions = docExts.Count > 0 ? docExts : null,
            });

            var docObjIds = new HashSet<string>(StringComparer.Ordinal);
            var portNamesById = new Dictionary<string, string>(StringComparer.Ordinal);
            var pendingGroups = new List<(string GroupId, List<string> MemberIds)>();

            if (dEl.TryGetProperty("objects", out var objsEl) && objsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var objEl in objsEl.EnumerateArray())
                {
                    var nodeId = GetOptString(objEl, "id") ?? "";
                    var typeId = GetOptString(objEl, "type_id") ?? "";
                    var typeName = GetOptString(objEl, "type_name");
                    var objName = GetOptString(objEl, "name");
                    var nickName = GetOptString(objEl, "nick_name");
                    var kind = GetOptString(objEl, "kind") ?? NodeKinds.Operator;
                    var locked = objEl.TryGetProperty("locked", out var lkEl) && lkEl.ValueKind == JsonValueKind.True;
                    var hidden = objEl.TryGetProperty("hidden", out var hdEl) && hdEl.ValueKind == JsonValueKind.True;
                    var pluginId = GetOptString(objEl, "plugin_id");
                    var pluginName = GetOptString(objEl, "plugin_name");

                    docObjIds.Add(nodeId);
                    RegisterTypeAndLibrary(typeId, objName ?? typeName, pluginId, pluginName, resolvedDoc);

                    (float? px, float? py) = DecodePivotHex(objEl);

                    string? scriptSource = null;
                    string? scriptLang = null;
                    var nodeExts = new Dictionary<string, object?>(StringComparer.Ordinal);

                    if (objEl.TryGetProperty("script", out var scEl) && scEl.ValueKind == JsonValueKind.Object)
                    {
                        scriptLang = GetOptString(scEl, "language");
                        var srcB64 = GetOptString(scEl, "source_base64");
                        if (srcB64 != null)
                        {
                            try
                            {
                                scriptSource = Encoding.UTF8.GetString(Convert.FromBase64String(srcB64));
                            }
                            catch (FormatException)
                            {
                                scriptSource = srcB64;
                            }
                        }

                        if (includeExtensions)
                        {
                            var taxon = GetOptString(scEl, "language_taxon");
                            if (!string.IsNullOrWhiteSpace(taxon))
                            {
                                nodeExts["gh2.scriptSignatureJson"] = JsonSerializer.Serialize(new { languageSpec = taxon }, GraphRootsJson.Portable);
                            }
                        }
                    }

                    if (objEl.TryGetProperty("cluster", out var clEl) && clEl.ValueKind == JsonValueKind.Object)
                    {
                        var innerPath = GetOptString(clEl, "inner_doc") ?? "";
                        if (docResolutions.TryGetValue(innerPath, out var targetDoc))
                        {
                            // WellKnownExtensionKeys.ClusterVersionId is always preserved even when includeExtensions=false
                            nodeExts[WellKnownExtensionKeys.ClusterVersionId] = targetDoc.VersionId.ToString("D");
                            var nestKey = $"{resolvedDoc.DocumentId}\u001f{resolvedDoc.VersionId:D}\u001f{targetDoc.DocumentId}\u001f{targetDoc.VersionId:D}";
                            if (seenNestKeys.Add(nestKey))
                            {
                                nests.Add(new ImportNest
                                {
                                    ParentDocumentId = resolvedDoc.DocumentId,
                                    ParentVersionId = resolvedDoc.VersionId,
                                    ChildDocumentId = targetDoc.DocumentId,
                                    ChildVersionId = targetDoc.VersionId,
                                });
                            }
                        }

                        if (includeExtensions && clEl.TryGetProperty("param_map", out var pmEl) && pmEl.ValueKind == JsonValueKind.Object)
                        {
                            var pairs = new List<string>();
                            foreach (var prop in pmEl.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                            {
                                var innerMed = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(innerMed))
                                    pairs.Add($"{prop.Name}={innerMed}");
                            }
                            if (pairs.Count > 0)
                                nodeExts[WellKnownExtensionKeys.ClusterParamMap] = string.Join(";", pairs);
                        }
                    }

                    if (objEl.TryGetProperty("group", out var grEl) && grEl.ValueKind == JsonValueKind.Object)
                    {
                        if (includeExtensions)
                        {
                            var col = GetOptString(grEl, "colour");
                            if (!string.IsNullOrEmpty(col))
                                nodeExts["gh2.groupColour"] = col;
                        }
                        if (grEl.TryGetProperty("member_ids", out var mEl) && mEl.ValueKind == JsonValueKind.Array)
                        {
                            var mids = new List<string>();
                            foreach (var idEl in mEl.EnumerateArray())
                            {
                                if (idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString()))
                                    mids.Add(idEl.GetString()!);
                            }
                            pendingGroups.Add((nodeId, mids));
                        }
                    }

                    if (includeExtensions)
                    {
                        if (hidden)
                            nodeExts["gh2.hidden"] = true;

                        if (objEl.TryGetProperty("listen", out var lsEl) && lsEl.ValueKind == JsonValueKind.Object)
                        {
                            nodeExts["gh2.listenSlotsJson"] = JsonSerializer.Serialize(new
                            {
                                clusterBoundary = GetOptInt(lsEl, "cluster_boundary"),
                                dependencyIndex = GetOptInt(lsEl, "dependency_index"),
                                shoutId = GetOptString(lsEl, "shout_id"),
                            }, GraphRootsJson.Portable);
                        }
                        else if (objEl.TryGetProperty("shout", out var shEl) && shEl.ValueKind == JsonValueKind.Object)
                        {
                            nodeExts["gh2.shoutConfigJson"] = JsonSerializer.Serialize(new
                            {
                                clusterBoundary = GetOptInt(shEl, "cluster_boundary"),
                                streamData = GetOptBool(shEl, "stream_data"),
                                streamPath = GetOptBool(shEl, "stream_path"),
                                streamBackup = GetOptBool(shEl, "stream_backup"),
                            }, GraphRootsJson.Portable);
                        }

                        ApplyWidgetExtensions(objEl, nodeExts);
                    }

                    if (objEl.TryGetProperty("ports", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var portEl in portsEl.EnumerateArray())
                        {
                            var portId = GetOptString(portEl, "port_id") ?? "";
                            var portName = GetOptString(portEl, "name");
                            var dir = GetOptString(portEl, "direction") ?? PortDirections.In;
                            var access = GetOptString(portEl, "access");
                            if (!string.IsNullOrEmpty(portName))
                                portNamesById[portId] = portName;

                            if (kind == NodeKinds.Parameter)
                            {
                                if (includeExtensions)
                                {
                                    ApplyPortModifiersAndRefs(portEl, nodeExts);
                                }
                                ports.Add(new ImportPort
                                {
                                    DocumentId = resolvedDoc.DocumentId,
                                    VersionId = resolvedDoc.VersionId,
                                    NodeId = nodeId,
                                    PortId = portId,
                                    Name = portName,
                                    Direction = dir,
                                    Access = access,
                                });
                            }
                            else
                            {
                                var pExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                                if (includeExtensions)
                                {
                                    ApplyPortModifiersAndRefs(portEl, pExts);
                                }
                                ports.Add(new ImportPort
                                {
                                    DocumentId = resolvedDoc.DocumentId,
                                    VersionId = resolvedDoc.VersionId,
                                    NodeId = nodeId,
                                    PortId = portId,
                                    Name = portName,
                                    Direction = dir,
                                    Access = access,
                                    Extensions = pExts.Count > 0 ? pExts : null,
                                });
                            }
                        }
                    }

                    nodes.Add(new ImportNode
                    {
                        DocumentId = resolvedDoc.DocumentId,
                        VersionId = resolvedDoc.VersionId,
                        NodeId = nodeId,
                        Origin = GraphOrigins.Grasshopper,
                        TypeId = typeId,
                        Name = objName,
                        NickName = nickName,
                        Kind = kind,
                        Locked = locked,
                        X = px,
                        Y = py,
                        Source = scriptSource,
                        Language = scriptLang,
                        Extensions = nodeExts.Count > 0 ? nodeExts : null,
                    });
                }
            }

            foreach (var (grpId, memberIds) in pendingGroups)
            {
                foreach (var mid in memberIds)
                {
                    if (!string.Equals(mid, grpId, StringComparison.Ordinal) && docObjIds.Contains(mid))
                    {
                        groupMemberships.Add(new ImportGroupMembership
                        {
                            VersionId = resolvedDoc.VersionId,
                            MemberNodeId = mid,
                            GroupNodeId = grpId,
                        });
                    }
                }
            }

            if (dEl.TryGetProperty("wires", out var wiresEl) && wiresEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var wEl in wiresEl.EnumerateArray())
                {
                    var sId = GetOptString(wEl, "source_port_id") ?? "";
                    var tId = GetOptString(wEl, "target_port_id") ?? "";
                    var csId = GetOptString(wEl, "cluster_source_port_id");
                    var ctId = GetOptString(wEl, "cluster_target_port_id");
                    var wireOrder = GetOptInt(wEl, "wire_order") ?? 0;

                    var eExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (!string.IsNullOrEmpty(csId))
                        eExts[WellKnownExtensionKeys.ClusterSourcePortId] = csId;
                    if (!string.IsNullOrEmpty(ctId))
                        eExts[WellKnownExtensionKeys.ClusterTargetPortId] = ctId;
                    if (includeExtensions)
                        eExts["gh2.wireOrder"] = (double)wireOrder;

                    portNamesById.TryGetValue(sId, out var sName);
                    portNamesById.TryGetValue(tId, out var tName);

                    edges.Add(new ImportEdge
                    {
                        DocumentId = resolvedDoc.DocumentId,
                        VersionId = resolvedDoc.VersionId,
                        SourcePortId = sId,
                        TargetPortId = tId,
                        SourceName = sName,
                        TargetName = tName,
                        Extensions = eExts.Count > 0 ? eExts : null,
                    });
                }
            }
        }

        var snapshot = new ImportSnapshot
        {
            Documents = documents,
            Nodes = nodes,
            Ports = ports,
            Edges = edges,
            GroupMemberships = groupMemberships,
            Nests = nests,
            Libraries = libraries.Values.OrderBy(l => l.LibraryId, StringComparer.Ordinal).ToList(),
            LibraryVersions = libraryVersions.Values.OrderBy(lv => lv.LibraryId, StringComparer.Ordinal).ThenBy(lv => lv.Version, StringComparer.Ordinal).ToList(),
            NodeTypes = nodeTypes.Values.OrderBy(nt => nt.TypeId, StringComparer.Ordinal).ToList(),
            UsedBy = usedBy.Values.OrderBy(ub => ub.LibraryId, StringComparer.Ordinal).ThenBy(ub => ub.DocumentId, StringComparer.Ordinal).ToList(),
        };

        ImportSnapshotValidator.Validate(snapshot);
        return snapshot;
    }

    private static void ApplyPortModifiersAndRefs(JsonElement portEl, Dictionary<string, object?> targetExts)
    {
        if (portEl.TryGetProperty("modifiers", out var mEl) && mEl.ValueKind == JsonValueKind.Object)
        {
            var mods = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["graft"] = GetOptBool(mEl, "graft") ?? false,
                ["flatten"] = GetOptBool(mEl, "flatten") ?? false,
                ["simplify"] = GetOptBool(mEl, "simplify") ?? false,
                ["reverse"] = GetOptBool(mEl, "reverse") ?? false,
                ["removeNulls"] = GetOptBool(mEl, "remove_nulls") ?? false,
                ["removeEmptyTwigs"] = GetOptBool(mEl, "remove_empty_twigs") ?? false,
                ["removeInvalidItems"] = GetOptBool(mEl, "remove_invalid_items") ?? false,
                ["sort"] = GetOptBool(mEl, "sort") ?? false,
                ["expressionEnabled"] = GetOptBool(mEl, "expression_enabled") ?? false,
                ["expressionText"] = GetOptString(mEl, "expression_text"),
            };
            targetExts["gh2.modifiersJson"] = JsonSerializer.Serialize(mods, GraphRootsJson.Portable);
        }

        if (portEl.TryGetProperty("rhino_ref_ids", out var refsEl) && refsEl.ValueKind == JsonValueKind.Array && refsEl.GetArrayLength() > 0)
        {
            var list = new List<string>(refsEl.GetArrayLength());
            foreach (var r in refsEl.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(r.GetString()))
                    list.Add(r.GetString()!);
            }
            if (list.Count > 0)
                targetExts["gh2.rhinoReferenceIds"] = list.ToArray();
        }
    }

    private static void ApplyWidgetExtensions(JsonElement objEl, Dictionary<string, object?> nodeExts)
    {
        if (!objEl.TryGetProperty("widget", out var wEl) || wEl.ValueKind != JsonValueKind.Object)
            return;

        var kind = GetOptString(wEl, "kind");
        switch (kind)
        {
            case "slider":
            {
                var decimals = GetOptInt(wEl, "decimals");
                var lower = DecodeDecimal96Hex(GetOptString(wEl, "lower_hex"));
                var upper = DecodeDecimal96Hex(GetOptString(wEl, "upper_hex"));
                var value = DecodeDecimal96Hex(GetOptString(wEl, "value_hex"));
                nodeExts["gh2.sliderConfigJson"] = JsonSerializer.Serialize(new
                {
                    kind = "slider",
                    decimals,
                    lower,
                    upper,
                    value,
                }, GraphRootsJson.Portable);
                break;
            }
            case "panel":
            {
                var lines = new List<string>();
                if (wEl.TryGetProperty("lines", out var lEl) && lEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in lEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            lines.Add(item.GetString() ?? "");
                    }
                }
                nodeExts["gh2.panelText"] = string.Join("\n", lines);
                break;
            }
            case "toggle":
            {
                var val = GetOptBool(wEl, "value");
                if (val.HasValue)
                    nodeExts["gh2.toggleValue"] = val.Value;
                break;
            }
            case "colour_swatch":
            {
                var hex = DecodeColourPortableRgbaHex(GetOptString(wEl, "alpha_hex"), wEl);
                if (!string.IsNullOrEmpty(hex))
                    nodeExts["gh2.colourHex"] = hex;
                break;
            }
            case "value_list":
            {
                var names = ReadStringArray(wEl, "item_names");
                var texts = ReadStringArray(wEl, "item_texts");
                var sel = ReadBoolArray(wEl, "selection");
                var mode = GetOptInt(wEl, "mode");
                nodeExts["gh2.sliderConfigJson"] = JsonSerializer.Serialize(new
                {
                    kind = "value_list",
                    mode,
                    itemNames = names,
                    itemTexts = texts,
                    selection = sel,
                }, GraphRootsJson.Portable);
                break;
            }
        }
    }

    private static string? ComputePortableWidgetStateSha256(JsonElement objEl)
    {
        if (!objEl.TryGetProperty("widget", out var wEl) || wEl.ValueKind != JsonValueKind.Object)
            return null;

        var kind = GetOptString(wEl, "kind");
        return kind switch
        {
            "slider" => CanonicalVersionHasher.HashPortableSlider(
                DecodeDecimal96Hex(GetOptString(wEl, "lower_hex")),
                DecodeDecimal96Hex(GetOptString(wEl, "upper_hex")),
                DecodeDecimal96Hex(GetOptString(wEl, "value_hex"))),
            "panel" => CanonicalVersionHasher.HashPortablePanel(
                wEl.TryGetProperty("lines", out var lEl) && lEl.ValueKind == JsonValueKind.Array
                    ? string.Join("\n", lEl.EnumerateArray()
                        .Where(i => i.ValueKind == JsonValueKind.String)
                        .Select(i => i.GetString() ?? ""))
                    : ""),
            "toggle" => wEl.TryGetProperty("value", out var tv) && (tv.ValueKind == JsonValueKind.True || tv.ValueKind == JsonValueKind.False)
                ? CanonicalVersionHasher.HashPortableToggle(tv.GetBoolean())
                : null,
            "colour_swatch" => CanonicalVersionHasher.HashPortableColour(
                DecodeColourPortableRgbaHex(GetOptString(wEl, "alpha_hex"), wEl)),
            _ => null,
        };
    }

    private static string? DecodeColourPortableRgbaHex(string? alphaHex, JsonElement wEl)
    {
        var channels = new List<double>();
        if (wEl.TryGetProperty("channels_hex", out var chEl) && chEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in chEl.EnumerateArray())
            {
                var d = DecodeFloat64Hex(c.GetString());
                if (d.HasValue) channels.Add(d.Value);
            }
        }
        if (channels.Count < 3)
            return null;

        byte ToByte(double v) => (byte)Math.Clamp((int)Math.Round(v * 255.0, MidpointRounding.AwayFromZero), 0, 255);
        var r = ToByte(channels[0]);
        var g = ToByte(channels[1]);
        var b = ToByte(channels[2]);
        var aFloat = DecodeFloat32Hex(alphaHex);
        var a = aFloat.HasValue ? ToByte(aFloat.Value) : (byte)255;
        return $"#{r:X2}{g:X2}{b:X2}{a:X2}";
    }

    private static (float? X, float? Y) DecodePivotHex(JsonElement objEl)
    {
        if (!objEl.TryGetProperty("pivot_hex", out var pvEl) || pvEl.ValueKind != JsonValueKind.Array || pvEl.GetArrayLength() != 2)
            return (null, null);
        var x = DecodeFloat32Hex(pvEl[0].GetString());
        var y = DecodeFloat32Hex(pvEl[1].GetString());
        return (x, y);
    }

    private static float? DecodeFloat32Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 8)
            return null;
        try
        {
            var bytes = Convert.FromHexString(hex);
            var f = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            return float.IsFinite(f) ? f : null;
        }
        catch
        {
            return null;
        }
    }

    private static double? DecodeFloat64Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 16)
            return null;
        try
        {
            var bytes = Convert.FromHexString(hex);
            var d = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
            return double.IsFinite(d) ? d : null;
        }
        catch
        {
            return null;
        }
    }

    private static double? DecodeDecimal96Hex(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 32)
            return null;
        try
        {
            var b = Convert.FromHexString(hex);
            var bits = new int[4];
            bits[0] = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(0, 4));
            bits[1] = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4, 4));
            bits[2] = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(8, 4));
            bits[3] = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(12, 4));
            return (double)new decimal(bits);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetOptString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int? GetOptInt(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v) ? v : null;

    private static bool? GetOptBool(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False) ? el.GetBoolean() : null;

    private static List<string> ReadStringArray(JsonElement obj, string prop)
    {
        var outList = new List<string>();
        if (obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.String)
                    outList.Add(el.GetString() ?? "");
            }
        }
        return outList;
    }

    private static List<bool> ReadBoolArray(JsonElement obj, string prop)
    {
        var outList = new List<bool>();
        if (obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
            {
                if (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
                    outList.Add(el.GetBoolean());
            }
        }
        return outList;
    }
}
