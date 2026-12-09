namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Encodes portable ImportSnapshot into GraphRootsApi GraphQL ImportSnapshotInput variables.
/// </summary>
public static class GraphQlSnapshotEncoder
{
    public static Dictionary<string, object?> Encode(ImportSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return new Dictionary<string, object?>
        {
            ["documents"] = EncodeList(snapshot.Documents, EncodeDocument),
            ["nodes"] = EncodeList(snapshot.Nodes, EncodeNode),
            ["ports"] = EncodeList(snapshot.Ports, EncodePort),
            ["edges"] = EncodeList(snapshot.Edges, EncodeEdge),
            ["groupMemberships"] = EncodeList(snapshot.GroupMemberships, EncodeMembership),
            ["nests"] = EncodeList(snapshot.Nests, EncodeNest),
            ["libraries"] = EncodeList(snapshot.Libraries, EncodeLibrary),
            ["libraryVersions"] = EncodeList(snapshot.LibraryVersions, EncodeLibraryVersion),
            ["nodeTypes"] = EncodeList(snapshot.NodeTypes, EncodeNodeType),
            ["usedBy"] = EncodeList(snapshot.UsedBy, EncodeUsedBy),
        };
    }

    private static List<Dictionary<string, object?>> EncodeList<T>(IReadOnlyList<T> items, Func<T, Dictionary<string, object?>> map)
    {
        var list = new List<Dictionary<string, object?>>(items.Count);
        foreach (var item in items)
            list.Add(map(item));
        return list;
    }

    private static Dictionary<string, object?> EncodeDocument(ImportDocument document)
    {
        var map = new Dictionary<string, object?>
        {
            ["documentId"] = document.DocumentId,
            ["versionId"] = document.VersionId.ToString("D"),
            ["origin"] = EncodeOrigin(document.Origin),
        };
        Set(map, "fileName", document.FileName);
        Set(map, "filePath", document.FilePath);
        if (document.IsNested.HasValue)
            map["isNested"] = document.IsNested.Value;
        if (document.FileCreationTimeUtc.HasValue)
            map["fileCreationTimeUtc"] = document.FileCreationTimeUtc.Value.ToUniversalTime().ToString("o");
        if (document.FileLastWriteTimeUtc.HasValue)
            map["fileLastWriteTimeUtc"] = document.FileLastWriteTimeUtc.Value.ToUniversalTime().ToString("o");
        SetExtensions(map, document.Extensions, "Document");
        return map;
    }

    private static Dictionary<string, object?> EncodeNode(ImportNode node)
    {
        var map = new Dictionary<string, object?>
        {
            ["documentId"] = node.DocumentId,
            ["versionId"] = node.VersionId.ToString("D"),
            ["nodeId"] = node.NodeId,
            ["origin"] = EncodeOrigin(node.Origin),
        };
        Set(map, "typeId", node.TypeId);
        Set(map, "name", node.Name);
        Set(map, "nickName", node.NickName);
        if (!string.IsNullOrEmpty(node.Kind))
            map["kind"] = EncodeKind(node.Kind);
        if (node.Locked.HasValue)
            map["locked"] = node.Locked.Value;
        if (node.X.HasValue)
            map["x"] = node.X.Value;
        if (node.Y.HasValue)
            map["y"] = node.Y.Value;
        Set(map, "source", node.Source);
        Set(map, "language", node.Language);
        Set(map, "text", node.Text);
        SetExtensions(map, node.Extensions, "Node");
        return map;
    }

    private static Dictionary<string, object?> EncodePort(ImportPort port)
    {
        var map = new Dictionary<string, object?>
        {
            ["documentId"] = port.DocumentId,
            ["versionId"] = port.VersionId.ToString("D"),
            ["nodeId"] = port.NodeId,
            ["portId"] = port.PortId,
        };
        Set(map, "name", port.Name);
        if (!string.IsNullOrEmpty(port.Direction))
            map["direction"] = EncodeDirection(port.Direction);
        Set(map, "access", port.Access);
        SetExtensions(map, port.Extensions, "Port");
        return map;
    }

    private static Dictionary<string, object?> EncodeEdge(ImportEdge edge)
    {
        var map = new Dictionary<string, object?>
        {
            ["documentId"] = edge.DocumentId,
            ["versionId"] = edge.VersionId.ToString("D"),
            ["sourcePortId"] = edge.SourcePortId,
            ["targetPortId"] = edge.TargetPortId,
        };
        Set(map, "sourceName", edge.SourceName);
        Set(map, "targetName", edge.TargetName);
        SetExtensions(map, edge.Extensions, "Edge");
        return map;
    }

    private static Dictionary<string, object?> EncodeMembership(ImportGroupMembership m) => new()
    {
        ["versionId"] = m.VersionId.ToString("D"),
        ["memberNodeId"] = m.MemberNodeId,
        ["groupNodeId"] = m.GroupNodeId,
    };

    private static Dictionary<string, object?> EncodeNest(ImportNest n) => new()
    {
        ["parentDocumentId"] = n.ParentDocumentId,
        ["parentVersionId"] = n.ParentVersionId.ToString("D"),
        ["childDocumentId"] = n.ChildDocumentId,
        ["childVersionId"] = n.ChildVersionId.ToString("D"),
    };

    private static Dictionary<string, object?> EncodeLibrary(ImportLibrary lib)
    {
        var map = new Dictionary<string, object?>
        {
            ["origin"] = EncodeOrigin(lib.Origin),
            ["libraryId"] = lib.LibraryId,
        };
        Set(map, "name", lib.Name);
        Set(map, "author", lib.Author);
        SetExtensions(map, lib.Extensions, "Library");
        return map;
    }

    private static Dictionary<string, object?> EncodeLibraryVersion(ImportLibraryVersion ver)
    {
        var map = new Dictionary<string, object?>
        {
            ["origin"] = EncodeOrigin(ver.Origin),
            ["libraryId"] = ver.LibraryId,
            ["version"] = ver.Version,
        };
        Set(map, "assemblyVersion", ver.AssemblyVersion);
        Set(map, "name", ver.Name);
        Set(map, "author", ver.Author);
        SetExtensions(map, ver.Extensions, "LibraryVersion");
        return map;
    }

    private static Dictionary<string, object?> EncodeNodeType(ImportNodeType nodeType)
    {
        var map = new Dictionary<string, object?>
        {
            ["origin"] = EncodeOrigin(nodeType.Origin),
            ["typeId"] = nodeType.TypeId,
        };
        Set(map, "name", nodeType.Name);
        Set(map, "libraryId", nodeType.LibraryId);
        Set(map, "version", nodeType.Version);
        Set(map, "assemblyVersion", nodeType.AssemblyVersion);
        SetExtensions(map, nodeType.Extensions, "NodeType");
        return map;
    }

    private static Dictionary<string, object?> EncodeUsedBy(ImportUsedBy usedBy)
    {
        var map = new Dictionary<string, object?>
        {
            ["origin"] = EncodeOrigin(usedBy.Origin),
            ["libraryId"] = usedBy.LibraryId,
            ["version"] = usedBy.Version,
            ["documentId"] = usedBy.DocumentId,
            ["versionId"] = usedBy.VersionId.ToString("D"),
        };
        Set(map, "assemblyVersion", usedBy.AssemblyVersion);
        return map;
    }

    private static void SetExtensions(Dictionary<string, object?> map, IDictionary<string, object?>? extensions, string entityType)
    {
        if (extensions == null || extensions.Count == 0)
            return;
        var core = ExtensionPropertiesValidator.CorePropertyNames(entityType);
        var flat = new Dictionary<string, object>(extensions.Count, StringComparer.Ordinal);
        ExtensionPropertiesValidator.ValidateAndFlatten(extensions, core, flat);
        if (flat.Count == 0)
            return;
        var list = new List<Dictionary<string, object?>>(flat.Count);
        foreach (var (key, value) in flat)
        {
            list.Add(new Dictionary<string, object?> { ["key"] = key, ["equals"] = value });
        }
        map["extensions"] = list;
    }

    private static void Set(Dictionary<string, object?> map, string key, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            map[key] = value;
    }

    private static string EncodeOrigin(string origin) => origin switch
    {
        GraphOrigins.Grasshopper => "GRASSHOPPER",
        GraphOrigins.Dynamo => "DYNAMO",
        GraphOrigins.GraphRoots => "GRAPHROOTS",
        _ => throw new InvalidOperationException($"Unknown origin '{origin}'."),
    };

    private static string EncodeKind(string kind) => kind switch
    {
        NodeKinds.Operator => "OPERATOR",
        NodeKinds.Parameter => "PARAMETER",
        NodeKinds.Group => "GROUP",
        NodeKinds.Annotation => "ANNOTATION",
        NodeKinds.Cluster => "CLUSTER",
        _ => throw new InvalidOperationException($"Unknown kind '{kind}'."),
    };

    private static string EncodeDirection(string direction) => direction switch
    {
        PortDirections.In => "IN",
        PortDirections.Out => "OUT",
        PortDirections.Both => "BOTH",
        _ => throw new InvalidOperationException($"Unknown direction '{direction}'."),
    };
}
