using System.Text;
using System.Text.Json;

namespace Rook.Gh2.GraphRoots;

public sealed record ProvenanceStampPointer(
    int V,
    string Doc,
    string Ver,
    string Exec,
    string Aid,
    string? Node = null,
    string? Port = null,
    string? Path = null,
    int? Idx = null,
    string? Bk = null);

public static class ProvenanceStamp
{
    public const string UserStringKey = "rook.provenance.v1";
    public const int MaxStampUtf8Bytes = 512;

    public static readonly Guid ArtifactIdNamespace = Guid.Parse("a4f78b56-4d87-4d6d-9b72-52d4f63b1e44");

    public static Guid ComputeArtifactId(Guid executionId, Guid rhinoObjectGuid) =>
        Uuid5.Generate(ArtifactIdNamespace, $"{executionId:D}:{rhinoObjectGuid:D}");

    public static string BuildBoundedStampJson(
        Guid docId,
        Guid versionId,
        Guid executionId,
        Guid artifactId,
        Guid? nodeId = null,
        Guid? portId = null,
        string? treePath = null,
        int? leafIndex = null,
        string? bakeKey = null)
    {
        var docStr = docId.ToString("D");
        var verStr = versionId.ToString("D");
        var execStr = executionId.ToString("D");
        var aidStr = artifactId.ToString("D");
        var nodeStr = nodeId.HasValue && nodeId.Value != Guid.Empty ? nodeId.Value.ToString("D") : null;
        var portStr = portId.HasValue && portId.Value != Guid.Empty ? portId.Value.ToString("D") : null;
        var cleanPath = string.IsNullOrEmpty(treePath) ? null : treePath;
        var cleanBk = string.IsNullOrEmpty(bakeKey) ? null : bakeKey;

        // 1. Full stamp
        var candidate = SerializePointer(new ProvenanceStampPointer(
            1, docStr, verStr, execStr, aidStr, nodeStr, portStr, cleanPath, leafIndex, cleanBk));
        if (Encoding.UTF8.GetByteCount(candidate) <= MaxStampUtf8Bytes)
            return candidate;

        // 2. Drop bk
        if (cleanBk != null)
        {
            candidate = SerializePointer(new ProvenanceStampPointer(
                1, docStr, verStr, execStr, aidStr, nodeStr, portStr, cleanPath, leafIndex, null));
            if (Encoding.UTF8.GetByteCount(candidate) <= MaxStampUtf8Bytes)
                return candidate;
        }

        // 3. Drop path and idx
        if (cleanPath != null || leafIndex.HasValue)
        {
            candidate = SerializePointer(new ProvenanceStampPointer(
                1, docStr, verStr, execStr, aidStr, nodeStr, portStr, null, null, null));
            if (Encoding.UTF8.GetByteCount(candidate) <= MaxStampUtf8Bytes)
                return candidate;
        }

        // 4. Fixed-size canonical fallback (~215 ASCII UTF-8 bytes, guaranteed <= 512)
        return SerializePointer(new ProvenanceStampPointer(
            1, docStr, verStr, execStr, aidStr, null, null, null, null, null));
    }

    public static bool TryParseStamp(string? rawJson, out ProvenanceStampPointer? pointer)
    {
        pointer = null;
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (!root.TryGetProperty("v", out var vEl) || vEl.ValueKind != JsonValueKind.Number || !vEl.TryGetInt32(out var v) || v != 1)
                return false;

            if (!TryGetNonEmptyGuidString(root, "doc", out var docStr) ||
                !TryGetNonEmptyGuidString(root, "ver", out var verStr) ||
                !TryGetNonEmptyGuidString(root, "exec", out var execStr) ||
                !TryGetNonEmptyGuidString(root, "aid", out var aidStr))
            {
                return false;
            }

            var nodeStr = TryGetOptionalString(root, "node");
            var portStr = TryGetOptionalString(root, "port");
            var pathStr = TryGetOptionalString(root, "path");
            var bkStr = TryGetOptionalString(root, "bk");
            int? idxVal = null;
            if (root.TryGetProperty("idx", out var idxEl) && idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out var parsedIdx))
            {
                idxVal = parsedIdx;
            }

            pointer = new ProvenanceStampPointer(v, docStr!, verStr!, execStr!, aidStr!, nodeStr, portStr, pathStr, idxVal, bkStr);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SerializePointer(ProvenanceStampPointer pointer) =>
        JsonSerializer.Serialize(pointer, GraphRootsJson.Portable);

    private static bool TryGetNonEmptyGuidString(JsonElement obj, string prop, out string? normalized)
    {
        normalized = null;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        var s = el.GetString();
        if (string.IsNullOrWhiteSpace(s) || !Guid.TryParse(s, out var g) || g == Guid.Empty)
            return false;
        normalized = g.ToString("D");
        return true;
    }

    private static string? TryGetOptionalString(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
            return null;
        return el.GetString();
    }
}
