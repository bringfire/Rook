using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rook.Gh2.GraphRoots;

public static class GraphOrigins
{
    public const string Grasshopper = "grasshopper";
    public const string Dynamo = "dynamo";
    public const string GraphRoots = "graphroots";

    public static bool IsImportSupported(string? origin) =>
        string.Equals(origin, Grasshopper, StringComparison.Ordinal) ||
        string.Equals(origin, Dynamo, StringComparison.Ordinal);
}

public static class NodeKinds
{
    public const string Operator = "Operator";
    public const string Parameter = "Parameter";
    public const string Group = "Group";
    public const string Annotation = "Annotation";
    public const string Cluster = "Cluster";
}

public static class PortDirections
{
    public const string In = "In";
    public const string Out = "Out";
    public const string Both = "Both";
}

public static class WellKnownExtensionKeys
{
    public const string ClusterVersionId = "gh.clusterVersionId";
    public const string ClusterParamMap = "gh.clusterParamMap";
    public const string ClusterSourcePortId = "gh.clusterSourcePortId";
    public const string ClusterTargetPortId = "gh.clusterTargetPortId";
}

public static class GraphRootsConstants
{
    public const int MajorVersion = 2;
    public const int MaxDenseGraphEntities = 100_000;
    public const int DefaultMaxPageBytes = 524_288; // 512 KiB

    public static readonly Guid DocumentVersionNamespace = Guid.Parse("65ba840b-4fc0-4ec0-86d4-cf9226b23895");
    public static readonly Guid ClusterVersionNamespace = Guid.Parse("e375a37e-75cd-4384-9506-ba3ff670a199");
    public static readonly Guid ArtifactVersionNamespace = Guid.Parse("7d5f47f2-1c29-42b0-9f5c-09b38df2a8d1");

    public const string Gh2CoreLibraryId = "00000000-390c-4df5-8778-eca7227dc7cb";
    public const string Gh2GroupTypeId = "00000000-a510-4750-84a8-2494cf1a3b17";
}

public sealed class GraphRootsValidationException : Exception
{
    public string Code { get; }

    public GraphRootsValidationException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public static GraphRootsValidationException InvalidArgument(string message) =>
        new("invalid_argument", message);

    public static GraphRootsValidationException ResultTooLarge(string message) =>
        new("result_too_large", message);
}

public sealed class ImportSnapshot
{
    public IReadOnlyList<ImportDocument> Documents { get; init; } = [];
    public IReadOnlyList<ImportNode> Nodes { get; init; } = [];
    public IReadOnlyList<ImportPort> Ports { get; init; } = [];
    public IReadOnlyList<ImportEdge> Edges { get; init; } = [];
    public IReadOnlyList<ImportGroupMembership> GroupMemberships { get; init; } = [];
    public IReadOnlyList<ImportNest> Nests { get; init; } = [];
    public IReadOnlyList<ImportLibrary> Libraries { get; init; } = [];
    public IReadOnlyList<ImportLibraryVersion> LibraryVersions { get; init; } = [];
    public IReadOnlyList<ImportNodeType> NodeTypes { get; init; } = [];
    public IReadOnlyList<ImportUsedBy> UsedBy { get; init; } = [];
}

public sealed class ImportDocument
{
    public string DocumentId { get; init; } = "";
    public Guid VersionId { get; init; }
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string? FileName { get; init; }
    public string? FilePath { get; init; }
    public bool? IsNested { get; init; }
    public DateTime? FileCreationTimeUtc { get; init; }
    public DateTime? FileLastWriteTimeUtc { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportNode
{
    public string DocumentId { get; init; } = "";
    public Guid VersionId { get; init; }
    public string NodeId { get; init; } = "";
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string? TypeId { get; init; }
    public string? Name { get; init; }
    public string? NickName { get; init; }
    public string? Kind { get; init; }
    public bool? Locked { get; init; }
    public float? X { get; init; }
    public float? Y { get; init; }
    public string? Source { get; init; }
    public string? Language { get; init; }
    public string? Text { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportPort
{
    public string DocumentId { get; init; } = "";
    public Guid VersionId { get; init; }
    public string NodeId { get; init; } = "";
    public string PortId { get; init; } = "";
    public string? Name { get; init; }
    public string? Direction { get; set; }
    public string? Access { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportEdge
{
    public string DocumentId { get; init; } = "";
    public Guid VersionId { get; init; }
    public string SourcePortId { get; init; } = "";
    public string TargetPortId { get; init; } = "";
    public string? SourceName { get; init; }
    public string? TargetName { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportGroupMembership
{
    public Guid VersionId { get; init; }
    public string MemberNodeId { get; init; } = "";
    public string GroupNodeId { get; init; } = "";
}

public sealed class ImportNest
{
    public string ParentDocumentId { get; init; } = "";
    public Guid ParentVersionId { get; init; }
    public string ChildDocumentId { get; init; } = "";
    public Guid ChildVersionId { get; init; }
}

public sealed class ImportLibrary
{
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string LibraryId { get; init; } = "";
    public string? Name { get; init; }
    public string? Author { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportLibraryVersion
{
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string LibraryId { get; init; } = "";
    public string Version { get; init; } = "";
    public string? AssemblyVersion { get; init; }
    public string? Name { get; init; }
    public string? Author { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportNodeType
{
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string TypeId { get; init; } = "";
    public string? Name { get; init; }
    public string? LibraryId { get; init; }
    public string? Version { get; init; }
    public string? AssemblyVersion { get; init; }
    public IDictionary<string, object?>? Extensions { get; init; }
}

public sealed class ImportUsedBy
{
    public string Origin { get; init; } = GraphOrigins.Grasshopper;
    public string LibraryId { get; init; } = "";
    public string Version { get; init; } = "";
    public string? AssemblyVersion { get; init; }
    public string DocumentId { get; init; } = "";
    public Guid VersionId { get; init; }
}

public static class GraphRootsJson
{
    public static readonly JsonSerializerOptions Portable = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}
