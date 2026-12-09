using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Deterministic UUIDv5 hashing for root documents ("file_bytes" / "canonical_live_graph") and nested clusters.
/// </summary>
public static class CanonicalVersionHasher
{
    public static Guid FromFileBytes(ReadOnlySpan<byte> fileBytes) =>
        Uuid5.Generate(GraphRootsConstants.DocumentVersionNamespace, fileBytes);

    public static Guid FromClusterHashBytes(ReadOnlySpan<byte> canonicalBytes) =>
        Uuid5.Generate(GraphRootsConstants.ClusterVersionNamespace, canonicalBytes);

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static string SerializeCanonicalGraph(
        IEnumerable<CanonicalNode> nodes,
        IEnumerable<CanonicalPort> ports,
        IEnumerable<CanonicalEdge> edges,
        IEnumerable<CanonicalGroup> groups,
        IEnumerable<CanonicalLibraryVersion> libraryVersions)
    {
        var sortedNodes = nodes
            .OrderBy(n => n.NodeId, StringComparer.Ordinal)
            .Select(n => new Dictionary<string, object?>
            {
                ["nodeId"] = n.NodeId,
                ["typeId"] = n.TypeId,
                ["kind"] = n.Kind,
                ["name"] = n.Name ?? "",
                ["nickName"] = n.NickName ?? "",
                ["locked"] = n.Locked,
                ["hidden"] = n.Hidden,
                ["x"] = n.X?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                ["y"] = n.Y?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                ["clusterVersionId"] = n.ClusterVersionId ?? "",
                ["source"] = n.Source ?? "",
                ["language"] = n.Language ?? "",
                ["text"] = n.Text ?? "",
                ["extensions"] = CanonicalSortedExtensions(n.Extensions),
            })
            .ToList();

        var sortedPorts = ports
            .OrderBy(p => p.NodeId, StringComparer.Ordinal)
            .ThenBy(p => p.PortId, StringComparer.Ordinal)
            .Select(p => new Dictionary<string, object?>
            {
                ["portId"] = p.PortId,
                ["nodeId"] = p.NodeId,
                ["direction"] = p.Direction ?? "",
                ["access"] = p.Access ?? "",
                ["name"] = p.Name ?? "",
                ["extensions"] = CanonicalSortedExtensions(p.Extensions),
            })
            .ToList();

        var sortedEdges = edges
            .OrderBy(e => e.SourcePortId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetPortId, StringComparer.Ordinal)
            .ThenBy(e => e.WireOrder)
            .Select(e => new Dictionary<string, object?>
            {
                ["sourcePortId"] = e.SourcePortId,
                ["targetPortId"] = e.TargetPortId,
                ["wireOrder"] = e.WireOrder,
                ["clusterSourcePortId"] = e.ClusterSourcePortId ?? "",
                ["clusterTargetPortId"] = e.ClusterTargetPortId ?? "",
            })
            .ToList();

        var sortedGroups = groups
            .OrderBy(g => g.GroupNodeId, StringComparer.Ordinal)
            .Select(g => new Dictionary<string, object?>
            {
                ["groupNodeId"] = g.GroupNodeId,
                ["colour"] = g.Colour ?? "",
                ["border"] = g.Border ?? "",
                ["memberIds"] = g.MemberNodeIds.OrderBy(m => m, StringComparer.Ordinal).ToList(),
            })
            .ToList();

        var sortedLibs = libraryVersions
            .OrderBy(l => l.LibraryId, StringComparer.Ordinal)
            .ThenBy(l => l.Version, StringComparer.Ordinal)
            .ThenBy(l => l.AssemblyVersion ?? "", StringComparer.Ordinal)
            .Select(l => new Dictionary<string, object?>
            {
                ["libraryId"] = l.LibraryId,
                ["version"] = l.Version,
                ["assemblyVersion"] = l.AssemblyVersion ?? "",
            })
            .ToList();

        var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["edges"] = sortedEdges,
            ["groups"] = sortedGroups,
            ["libraryVersions"] = sortedLibs,
            ["nodes"] = sortedNodes,
            ["ports"] = sortedPorts,
        };

        return JsonSerializer.Serialize(payload, GraphRootsJson.Portable);
    }

    public static Guid ComputeLiveDocumentVersionId(
        IEnumerable<CanonicalNode> nodes,
        IEnumerable<CanonicalPort> ports,
        IEnumerable<CanonicalEdge> edges,
        IEnumerable<CanonicalGroup> groups,
        IEnumerable<CanonicalLibraryVersion> libraryVersions)
    {
        var canonical = SerializeCanonicalGraph(nodes, ports, edges, groups, libraryVersions);
        return Uuid5.Generate(GraphRootsConstants.DocumentVersionNamespace, Encoding.UTF8.GetBytes(canonical));
    }

    public static Guid ComputeClusterVersionId(
        IEnumerable<CanonicalNode> nodes,
        IEnumerable<CanonicalPort> ports,
        IEnumerable<CanonicalEdge> edges,
        IEnumerable<CanonicalGroup> groups,
        IEnumerable<CanonicalLibraryVersion> libraryVersions)
    {
        var canonical = SerializeCanonicalGraph(nodes, ports, edges, groups, libraryVersions);
        return Uuid5.Generate(GraphRootsConstants.ClusterVersionNamespace, Encoding.UTF8.GetBytes(canonical));
    }

    /// <summary>
    /// Computes the shared deterministic Cluster VersionId across both live Rhino 9 and offline .ghz extractors
    /// using purely archive-reproducible fields and SHA-256-hashed script source (immune to JSON escape differences).
    /// </summary>
    public static string HashUtf8OrEmpty(string? text) =>
        string.IsNullOrEmpty(text) ? "" : Sha256Hex(Encoding.UTF8.GetBytes(text));

    public static string FormatCanonicalDoubleHex(double? v) =>
        v.HasValue ? BitConverter.DoubleToInt64Bits(v.Value == 0.0 ? 0.0 : v.Value).ToString("x16") : "";

    public static string HashPortableSlider(double? lower, double? upper, double? value) =>
        Sha256Hex(Encoding.UTF8.GetBytes($"slider:{FormatCanonicalDoubleHex(lower)}:{FormatCanonicalDoubleHex(upper)}:{FormatCanonicalDoubleHex(value)}"));

    public static string HashPortablePanel(string? text) =>
        Sha256Hex(Encoding.UTF8.GetBytes($"panel:{text ?? ""}"));

    public static string HashPortableToggle(bool val) =>
        Sha256Hex(Encoding.UTF8.GetBytes(val ? "toggle:1" : "toggle:0"));

    public static string HashPortableColour(string? hex) =>
        string.IsNullOrWhiteSpace(hex) ? "" : Sha256Hex(Encoding.UTF8.GetBytes($"colour:{hex.Trim().ToUpperInvariant()}"));

    public static string HashPortableModifiers(
        bool graft,
        bool flatten,
        bool simplify,
        bool reverse,
        bool removeNulls,
        bool removeEmptyTwigs,
        bool removeInvalidItems,
        bool sort,
        bool expressionEnabled,
        string? expressionText)
    {
        var hasExprText = !string.IsNullOrEmpty(expressionText);
        if (!graft && !flatten && !simplify && !reverse && !removeNulls && !removeEmptyTwigs &&
            !removeInvalidItems && !sort && !hasExprText)
        {
            return "";
        }

        var effectiveExprEnabled = expressionEnabled && hasExprText;
        var raw =
            $"g={(graft ? 1 : 0)};f={(flatten ? 1 : 0)};s={(simplify ? 1 : 0)};r={(reverse ? 1 : 0)};" +
            $"rn={(removeNulls ? 1 : 0)};re={(removeEmptyTwigs ? 1 : 0)};ri={(removeInvalidItems ? 1 : 0)};" +
            $"so={(sort ? 1 : 0)};ee={(effectiveExprEnabled ? 1 : 0)};et={HashUtf8OrEmpty(expressionText)}";
        return Sha256Hex(Encoding.UTF8.GetBytes(raw));
    }

    public static Guid ComputePortableClusterVersionId(
        IEnumerable<PortableClusterNode> nodes,
        IEnumerable<PortableClusterPort> ports,
        IEnumerable<PortableClusterEdge> edges,
        IEnumerable<PortableClusterGroup> groups)
    {
        var sortedNodes = nodes
            .OrderBy(n => n.NodeId, StringComparer.Ordinal)
            .Select(n => new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["clusterVersionId"] = n.ClusterVersionId ?? "",
                ["hidden"] = n.Hidden,
                ["kind"] = n.Kind ?? "",
                ["language"] = n.Language ?? "",
                ["locked"] = n.Locked,
                ["nameSha256"] = HashUtf8OrEmpty(n.Name),
                ["nickNameSha256"] = HashUtf8OrEmpty(n.NickName),
                ["nodeId"] = n.NodeId,
                ["sourceSha256"] = string.IsNullOrEmpty(n.Source)
                    ? (n.Source == "" ? Sha256Hex(ReadOnlySpan<byte>.Empty) : "")
                    : Sha256Hex(Encoding.UTF8.GetBytes(n.Source)),
                ["typeId"] = n.TypeId,
                ["widgetStateSha256"] = n.WidgetStateSha256 ?? "",
            })
            .ToList();

        var sortedPorts = ports
            .OrderBy(p => p.NodeId, StringComparer.Ordinal)
            .ThenBy(p => p.PortId, StringComparer.Ordinal)
            .Select(p => new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["access"] = p.Access ?? "",
                ["direction"] = p.Direction ?? "",
                ["modifiersSha256"] = p.ModifiersSha256 ?? "",
                ["nameSha256"] = HashUtf8OrEmpty(p.Name),
                ["nodeId"] = p.NodeId,
                ["portId"] = p.PortId,
                ["rhinoRefIds"] = (p.RhinoRefIds ?? [])
                    .Where(r => !string.IsNullOrWhiteSpace(r))
                    .Select(r => r.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(r => r, StringComparer.Ordinal)
                    .ToList(),
            })
            .ToList();

        var sortedEdges = edges
            .OrderBy(e => e.SourcePortId, StringComparer.Ordinal)
            .ThenBy(e => e.TargetPortId, StringComparer.Ordinal)
            .ThenBy(e => e.WireOrder)
            .Select(e => new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["clusterSourcePortId"] = e.ClusterSourcePortId ?? "",
                ["clusterTargetPortId"] = e.ClusterTargetPortId ?? "",
                ["sourcePortId"] = e.SourcePortId,
                ["targetPortId"] = e.TargetPortId,
                ["wireOrder"] = e.WireOrder,
            })
            .ToList();

        var sortedGroups = groups
            .OrderBy(g => g.GroupNodeId, StringComparer.Ordinal)
            .Select(g => new SortedDictionary<string, object?>(StringComparer.Ordinal)
            {
                ["groupNodeId"] = g.GroupNodeId,
                ["memberIds"] = g.MemberNodeIds.Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal).ToList(),
            })
            .ToList();

        var payload = new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["edges"] = sortedEdges,
            ["groups"] = sortedGroups,
            ["nodes"] = sortedNodes,
            ["ports"] = sortedPorts,
        };

        var canonical = JsonSerializer.Serialize(payload, GraphRootsJson.Portable);
        return Uuid5.Generate(GraphRootsConstants.ClusterVersionNamespace, Encoding.UTF8.GetBytes(canonical));
    }

    public sealed record PortableClusterNode(
        string NodeId,
        string TypeId,
        string? Kind,
        bool Locked,
        bool Hidden,
        string? ClusterVersionId,
        string? Source,
        string? Language,
        string? Name = null,
        string? NickName = null,
        string? WidgetStateSha256 = null);

    public sealed record PortableClusterPort(
        string PortId,
        string NodeId,
        string? Direction,
        string? Access,
        string? Name = null,
        string? ModifiersSha256 = null,
        IReadOnlyList<string>? RhinoRefIds = null);

    public sealed record PortableClusterEdge(
        string SourcePortId,
        string TargetPortId,
        int WireOrder,
        string? ClusterSourcePortId,
        string? ClusterTargetPortId);

    public sealed record PortableClusterGroup(
        string GroupNodeId,
        IReadOnlyList<string> MemberNodeIds);

    private static SortedDictionary<string, object?> CanonicalSortedExtensions(IDictionary<string, object?>? extensions)
    {
        var result = new SortedDictionary<string, object?>(StringComparer.Ordinal);
        if (extensions == null)
            return result;
        foreach (var (k, v) in extensions)
        {
            if (v == null)
                continue;
            result[k] = v;
        }
        return result;
    }

    public sealed record CanonicalNode(
        string NodeId,
        string TypeId,
        string Kind,
        string? Name,
        string? NickName,
        bool Locked,
        bool Hidden,
        float? X,
        float? Y,
        string? ClusterVersionId,
        string? Source,
        string? Language,
        string? Text,
        IDictionary<string, object?>? Extensions);

    public sealed record CanonicalPort(
        string PortId,
        string NodeId,
        string? Direction,
        string? Access,
        string? Name,
        IDictionary<string, object?>? Extensions);

    public sealed record CanonicalEdge(
        string SourcePortId,
        string TargetPortId,
        int WireOrder,
        string? ClusterSourcePortId,
        string? ClusterTargetPortId);

    public sealed record CanonicalGroup(
        string GroupNodeId,
        string? Colour,
        string? Border,
        IReadOnlyList<string> MemberNodeIds);

    public sealed record CanonicalLibraryVersion(
        string LibraryId,
        string Version,
        string? AssemblyVersion);
}
