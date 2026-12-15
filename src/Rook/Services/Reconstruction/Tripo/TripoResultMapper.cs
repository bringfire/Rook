using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction.Tripo;

/// <summary>
/// Translates Tripo v3 <c>GET /v3/tasks/{id}</c> success payloads into shared
/// <see cref="ProviderResultEnvelope"/> deliverables, preserving sanitized original companion
/// filenames on <see cref="ResultArtifact.ProviderMetadata"/> and tolerating non-URL output fields
/// such as <c>normalize_scale</c> and <c>normalize_translation</c>.
/// </summary>
public static class TripoResultMapper
{
    private static readonly string[] ModelOutputKeys =
    {
        "model_url",
        "pbr_model",
        "base_model",
        "model",
    };

    private static readonly string[] ThumbnailOutputKeys =
    {
        "rendered_image_url",
        "rendered_image",
    };

    private static readonly string[] SourceImageOutputKeys =
    {
        "generated_image_url",
        "generated_image",
    };

    public static ProviderResultEnvelope ToEnvelope(JsonNode resultJson)
    {
        if (resultJson is null) throw new ArgumentNullException(nameof(resultJson));

        var artifacts = MapArtifacts(resultJson);
        var meta = new Dictionary<string, JsonNode>
        {
            ["provider_result_json"] = SanitizeForPersistence(resultJson),
        };

        var data = ResolveDataObject(resultJson);
        if (data is not null)
        {
            CopyOptional(data, meta, "credits_consumed");
            CopyOptional(data, meta, "files_expire_at");
            CopyOptional(data, meta, "files_expired");
            if (data.TryGetPropertyValue("type", out var taskType) && taskType is not null)
                meta["task_type"] = taskType.DeepClone();
        }

        return new ProviderResultEnvelope(artifacts, meta);
    }

    public static IReadOnlyList<ResultArtifact> MapArtifacts(JsonNode resultJson)
    {
        if (resultJson is null) throw new ArgumentNullException(nameof(resultJson));

        var data = ResolveDataObject(resultJson);
        if (data is null || data["output"] is not JsonObject output)
            return Array.Empty<ResultArtifact>();

        var requestedConvertFormat = data["input"] is JsonObject inputObj
            && inputObj["format"] is JsonValue fmtVal
            && fmtVal.TryGetValue<string>(out var fmtStr)
                ? fmtStr
                : null;

        var byRole = new Dictionary<string, ResultArtifact>(StringComparer.Ordinal);
        var order = new List<string>();

        foreach (var key in ModelOutputKeys)
        {
            if (!output.TryGetPropertyValue(key, out var node))
                continue;
            var urlText = ExtractUrl(node);
            if (urlText is null || !TryParseHttpsUri(urlText, out var uri))
                continue;

            var (role, ext, isZip) = ClassifyModelAsset(uri!, requestedConvertFormat);
            AddRemote(byRole, order, role, ext, uri!, isZip);
        }

        foreach (var key in ThumbnailOutputKeys)
        {
            if (!output.TryGetPropertyValue(key, out var node))
                continue;
            var urlText = ExtractUrl(node);
            if (urlText is null || !TryParseHttpsUri(urlText, out var uri))
                continue;

            var ext = NormalizeImageExtension(uri!, fallback: "webp");
            AddRemote(byRole, order, ReconstructionFileRoles.Thumbnail, ext, uri!, isZip: false);
        }

        foreach (var key in SourceImageOutputKeys)
        {
            if (!output.TryGetPropertyValue(key, out var node))
                continue;
            var urlText = ExtractUrl(node);
            if (urlText is null || !TryParseHttpsUri(urlText, out var uri))
                continue;

            var ext = NormalizeImageExtension(uri!, fallback: "jpeg");
            AddRemote(byRole, order, ReconstructionFileRoles.SourceImage, ext, uri!, isZip: false);
        }

        return order.Select(role => byRole[role]).ToList();
    }

    private static JsonObject? ResolveDataObject(JsonNode rootNode)
    {
        if (rootNode is not JsonObject obj)
            return null;
        if (obj["data"] is JsonObject dataObj)
            return dataObj;
        return obj;
    }

    private static string? ExtractUrl(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s))
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (node is JsonObject obj && obj["url"] is JsonValue urlVal && urlVal.TryGetValue<string>(out var nested))
            return string.IsNullOrWhiteSpace(nested) ? null : nested.Trim();
        return null;
    }

    private static bool TryParseHttpsUri(string raw, out Uri? uri)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var parsed)
            && string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }
        uri = null;
        return false;
    }

    private static (string Role, string Ext, bool IsZip) ClassifyModelAsset(Uri uri, string? convertFormat)
    {
        var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        return ext switch
        {
            ".glb" or ".gltf" => (ReconstructionFileRoles.ModelGlb, "glb", false),
            ".fbx" => (ReconstructionFileRoles.ModelFbx, "fbx", false),
            ".obj" => (ReconstructionFileRoles.ModelObj, "obj", false),
            ".stl" => (ReconstructionFileRoles.ModelStl, "stl", false),
            ".usdz" => (ReconstructionFileRoles.ModelUsdz, "usdz", false),
            ".zip" => (RoleForZipFormat(convertFormat), "zip", true),
            _ => (ReconstructionFileRoles.ModelGlb, "glb", false),
        };
    }

    private static string RoleForZipFormat(string? convertFormat)
    {
        if (string.IsNullOrWhiteSpace(convertFormat))
            return ReconstructionFileRoles.ModelObj;
        return convertFormat!.Trim().ToUpperInvariant() switch
        {
            "FBX" => ReconstructionFileRoles.ModelFbx,
            "STL" => ReconstructionFileRoles.ModelStl,
            "USDZ" => ReconstructionFileRoles.ModelUsdz,
            "GLTF" or "GLB" => ReconstructionFileRoles.ModelGlb,
            _ => ReconstructionFileRoles.ModelObj,
        };
    }

    private static string NormalizeImageExtension(Uri uri, string fallback)
    {
        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" or "jpg" or "jpeg" or "webp" => ext,
            _ => fallback,
        };
    }

    private static void AddRemote(
        Dictionary<string, ResultArtifact> byRole,
        List<string> order,
        string role,
        string ext,
        Uri uri,
        bool isZip)
    {
        if (byRole.ContainsKey(role)) return;

        var metadata = new Dictionary<string, JsonNode>
        {
            ["file_extension"] = ext,
        };
        if (isZip)
            metadata["container"] = "zip";

        var sanitizedFileName = SanitizeFileNameFromUri(uri);
        if (sanitizedFileName is not null)
            metadata["file_name"] = sanitizedFileName;

        byRole[role] = new ResultArtifact(
            role,
            new RemoteArtifactBody(uri),
            DeclaredMimeType: null,
            metadata);
        order.Add(role);
    }

    private static string? SanitizeFileNameFromUri(Uri uri)
    {
        var rawName = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(rawName))
            return null;

        rawName = Uri.UnescapeDataString(rawName).Trim();
        if (string.IsNullOrWhiteSpace(rawName)
            || rawName == "."
            || rawName == ".."
            || rawName.Contains("/")
            || rawName.Contains("\\")
            || rawName.Contains(":")
            || rawName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return null;
        }

        foreach (var ch in rawName)
        {
            if (char.IsControl(ch))
                return null;
        }

        return rawName;
    }

    private static JsonNode SanitizeForPersistence(JsonNode node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var kvp in obj)
                {
                    if (kvp.Value is null)
                    {
                        copy[kvp.Key] = null;
                    }
                    else if (kvp.Key.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        copy[kvp.Key] = JsonValue.Create("[redacted]");
                    }
                    else
                    {
                        copy[kvp.Key] = SanitizeForPersistence(kvp.Value);
                    }
                }
                return copy;
            }
            case JsonArray arr:
            {
                var copy = new JsonArray();
                foreach (var item in arr)
                    copy.Add(item is null ? null : SanitizeForPersistence(item));
                return copy;
            }
            case JsonValue val when val.TryGetValue<string>(out var text)
                && Uri.TryCreate(text, UriKind.Absolute, out var uri)
                && (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                && (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)):
            {
                return JsonValue.Create(uri.GetLeftPart(UriPartial.Path));
            }
            default:
                return node.DeepClone();
        }
    }

    private static void CopyOptional(JsonObject source, Dictionary<string, JsonNode> target, string key)
    {
        if (source.TryGetPropertyValue(key, out var node) && node is not null)
            target[key] = node.DeepClone();
    }
}
