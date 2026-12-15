using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rook.Services.Reconstruction;

public sealed record FbxExtractedTexture(string Channel, string Path, string FileName);

/// <summary>
/// Pre-import security confinement checks for GLB, OBJ/MTL, and binary FBX assets before
/// Rhino <c>_-Import</c> touches the document. Ensures no asset can reference external or
/// escaping filesystem paths outside the prepared import bundle.
/// </summary>
public static class ReconstructionAssetConfinement
{
    private static readonly byte[] GlbMagic = { 0x67, 0x6C, 0x54, 0x46 }; // "glTF"
    private static readonly byte[] ZipMagic = { 0x50, 0x4B, 0x03, 0x04 }; // "PK\x03\x04"
    private static readonly byte[] BinaryFbxMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0");
    private const uint GlbJsonChunkType = 0x4E4F534A; // "JSON" little-endian
    private const uint GlbBinChunkType = 0x004E4942;  // "BIN\0" little-endian

    public static bool IsSingleSegmentSafeFileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value!.Trim();
        if (trimmed == "." || trimmed == "..") return false;
        if (trimmed.Contains("/") || trimmed.Contains("\\") || trimmed.Contains(":") || trimmed.Contains("\""))
            return false;
        if (trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch)) return false;
        }
        return true;
    }

    public static bool ValidateGlbContainerBytes(byte[] bytes, out string? error)
    {
        if (bytes.Length >= 4 && BytesEqual(bytes, 0, ZipMagic))
        {
            error = "GLB asset appears to be a ZIP archive rather than a binary glTF container.";
            return false;
        }

        if (StartsWithJsonObject(bytes))
        {
            error = "GLB asset appears to be plain JSON .gltf rather than a self-contained binary .glb container.";
            return false;
        }

        if (bytes.Length < 4 || !BytesEqual(bytes, 0, GlbMagic))
        {
            error = "GLB asset is missing the binary glTF magic header.";
            return false;
        }

        using var ms = new MemoryStream(bytes, writable: false);
        return ValidateGlbStream(ms, out error);
    }

    public static bool ValidateGlbFile(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path))
        {
            error = "GLB file does not exist.";
            return false;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ValidateGlbStream(stream, out error);
    }

    private static bool ValidateGlbStream(Stream stream, out string? error)
    {
        error = null;
        if (stream.Length < 20)
        {
            error = "GLB file is truncated or missing binary glTF v2 header.";
            return false;
        }

        var len = (int)Math.Min(64, stream.Length);
        var header = new byte[len];
        var read = stream.Read(header, 0, len);
        if (read < len) Array.Resize(ref header, read);

        if (header.Length >= 4 && BytesEqual(header, 0, ZipMagic))
        {
            error = "GLB asset appears to be a ZIP archive rather than a binary glTF container.";
            return false;
        }

        if (StartsWithJsonObject(header))
        {
            error = "GLB asset appears to be plain JSON .gltf rather than a self-contained binary .glb container.";
            return false;
        }

        if (header.Length < 4 || !BytesEqual(header, 0, GlbMagic))
        {
            error = "GLB asset is missing the binary glTF magic header.";
            return false;
        }

        stream.Position = 0;

        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        br.ReadBytes(4); // magic
        var version = br.ReadUInt32();
        var totalLen = br.ReadUInt32();
        if (version != 2 || totalLen < 20 || totalLen > stream.Length)
        {
            error = "Unsupported or malformed GLB v2 header.";
            return false;
        }

        var chunkLen = br.ReadUInt32();
        var chunkType = br.ReadUInt32();
        if (chunkType != GlbJsonChunkType || chunkLen > totalLen - 20 || chunkLen > 16 * 1024 * 1024)
        {
            error = "GLB binary is missing a valid JSON chunk.";
            return false;
        }

        var jsonBytes = br.ReadBytes((int)chunkLen);
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(Encoding.UTF8.GetString(jsonBytes).TrimEnd('\0', ' ')) as JsonObject;
        }
        catch (JsonException)
        {
            error = "GLB JSON chunk is malformed.";
            return false;
        }

        if (root is null)
        {
            error = "GLB JSON chunk must be an object.";
            return false;
        }

        if (!CheckGlbUriArray(root["buffers"] as JsonArray, "buffer", out error))
            return false;
        if (!CheckGlbUriArray(root["images"] as JsonArray, "image", out error))
            return false;

        stream.Position = 20L + chunkLen;
        var hasBinChunk = false;
        var binChunkLen = 0u;
        while ((ulong)stream.Position < totalLen)
        {
            if (totalLen - (ulong)stream.Position < 8)
            {
                error = "GLB contains a truncated chunk header.";
                return false;
            }

            var nextLen = br.ReadUInt32();
            var nextType = br.ReadUInt32();
            if (nextLen > totalLen - (ulong)stream.Position)
            {
                error = "GLB chunk length exceeds container length.";
                return false;
            }

            if (nextType == GlbBinChunkType && !hasBinChunk)
            {
                hasBinChunk = true;
                binChunkLen = nextLen;
            }

            stream.Position += nextLen;
        }

        if (root["buffers"] is JsonArray buffers)
        {
            foreach (var item in buffers)
            {
                if (item is not JsonObject bufObj) continue;
                var hasUri = bufObj.TryGetPropertyValue("uri", out var uriNode)
                    && uriNode is JsonValue uv
                    && uv.TryGetValue<string>(out var uriText)
                    && !string.IsNullOrWhiteSpace(uriText);
                if (hasUri) continue;

                if (!hasBinChunk)
                {
                    error = "GLB declares an embedded buffer without a BIN chunk.";
                    return false;
                }

                if (bufObj.TryGetPropertyValue("byteLength", out var blNode)
                    && blNode is JsonValue blVal
                    && blVal.TryGetValue<long>(out var requiredBytes)
                    && (requiredBytes < 0 || requiredBytes > binChunkLen))
                {
                    error = "GLB embedded buffer byteLength exceeds BIN chunk size.";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool CheckGlbUriArray(JsonArray? arr, string kind, out string? error)
    {
        error = null;
        if (arr is null) return true;

        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            if (!obj.TryGetPropertyValue("uri", out var uriNode) || uriNode is null) continue;
            if (uriNode is not JsonValue jv || !jv.TryGetValue<string>(out var uri))
            {
                error = $"GLB {kind} contains a non-string uri.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(uri)) continue;
            if (!uri.Trim().StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                error = $"GLB {kind} references an external URI '{uri}'.";
                return false;
            }
        }
        return true;
    }

    public static bool ValidateObjAndMtlBundle(
        string objPath,
        IEnumerable<string> mtlPaths,
        IReadOnlyCollection<string> declaredCompanionNames,
        out string? error)
        => ValidateObjAndMtlBundle(objPath, mtlPaths, declaredCompanionNames, declaredCompanionNames, out error);

    public static bool ValidateObjAndMtlBundle(
        string objPath,
        IEnumerable<string> mtlPaths,
        IReadOnlyCollection<string> declaredMtlNames,
        IReadOnlyCollection<string> declaredTextureNames,
        out string? error)
    {
        error = null;
        if (!File.Exists(objPath))
        {
            error = "OBJ file was not found.";
            return false;
        }

        var allowedMtls = new HashSet<string>(declaredMtlNames, StringComparer.OrdinalIgnoreCase);
        var allowedTextures = new HashSet<string>(declaredTextureNames, StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in File.ReadLines(objPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (!line.StartsWith("mtllib", StringComparison.OrdinalIgnoreCase)
                || (line.Length > 6 && line[6] != ' ' && line[6] != '\t'))
            {
                continue;
            }

            var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length != 2)
            {
                error = "OBJ mtllib directive has unsupported multi-token or missing syntax.";
                return false;
            }
            var target = tokens[1].Trim();
            if (!IsSingleSegmentSafeFileName(target) || !allowedMtls.Contains(target))
            {
                error = $"OBJ mtllib references undeclared or escaping file '{target}'.";
                return false;
            }
        }

        foreach (var mtlPath in mtlPaths)
        {
            if (!File.Exists(mtlPath))
            {
                error = "Declared MTL companion file was not found.";
                return false;
            }

            foreach (var rawLine in File.ReadLines(mtlPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                var tokens = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0) continue;

                var keyword = tokens[0];
                var isMap = keyword.StartsWith("map_", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(keyword, "bump", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(keyword, "norm", StringComparison.OrdinalIgnoreCase);
                if (!isMap) continue;

                if (!TryParseMtlMapFileName(tokens, out var target))
                {
                    error = $"MTL directive '{keyword}' uses unsupported syntax.";
                    return false;
                }
                if (!IsSingleSegmentSafeFileName(target) || !allowedTextures.Contains(target))
                {
                    error = $"MTL directive '{keyword}' references undeclared or escaping texture '{target}'.";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool TryParseMtlMapFileName(string[] tokens, out string fileName)
    {
        fileName = string.Empty;
        if (tokens.Length < 2) return false;
        foreach (var t in tokens)
        {
            if (t.IndexOf('"') >= 0) return false;
        }

        var i = 1;
        while (i < tokens.Length - 1)
        {
            var opt = tokens[i];
            if (!opt.StartsWith("-", StringComparison.Ordinal))
                return false;

            switch (opt.ToLowerInvariant())
            {
                case "-bm":
                case "-boost":
                    if (i + 1 >= tokens.Length - 1 || !IsMtlFloat(tokens[i + 1])) return false;
                    i += 2;
                    break;
                case "-texres":
                case "-clamp":
                case "-blendu":
                case "-blendv":
                case "-cc":
                case "-imfchan":
                    if (i + 1 >= tokens.Length - 1) return false;
                    i += 2;
                    break;
                case "-mm":
                    if (i + 2 >= tokens.Length - 1 || !IsMtlFloat(tokens[i + 1]) || !IsMtlFloat(tokens[i + 2])) return false;
                    i += 3;
                    break;
                case "-o":
                case "-s":
                case "-t":
                {
                    var consumed = 0;
                    var j = i + 1;
                    while (j < tokens.Length - 1 && consumed < 3 && IsMtlFloat(tokens[j]))
                    {
                        consumed++;
                        j++;
                    }
                    if (consumed == 0) return false;
                    i = j;
                    break;
                }
                default:
                    return false;
            }
        }

        if (i != tokens.Length - 1) return false;
        fileName = tokens[i].Trim();
        return fileName.Length > 0;
    }

    private static bool IsMtlFloat(string token)
        => double.TryParse(token, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            && !double.IsNaN(v) && !double.IsInfinity(v);

    public static bool ValidateBinaryFbxFile(
        string fbxPath,
        IReadOnlyCollection<string> declaredCompanionNames,
        out string? error)
    {
        error = null;
        if (!File.Exists(fbxPath))
        {
            error = "FBX file was not found.";
            return false;
        }

        using var fs = new FileStream(fbxPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 27)
        {
            error = "Only binary Kaydara FBX files are supported (file is too short or ASCII FBX).";
            return false;
        }

        using var br = new BinaryReader(fs, Encoding.UTF8);
        var magic = br.ReadBytes(21);
        if (!BytesEqual(magic, 0, BinaryFbxMagic))
        {
            error = "Only binary Kaydara FBX files are supported (ASCII FBX is rejected).";
            return false;
        }

        br.ReadBytes(2); // 0x1A, 0x00
        var version = br.ReadUInt32();
        var is64Bit = version >= 7500;
        var fileLimit = (ulong)fs.Length;

        var companions = new HashSet<string>(declaredCompanionNames, StringComparer.OrdinalIgnoreCase);
        var videos = new List<FbxConfinementVideo>();
        var textures = new List<FbxConfinementTexture>();
        var textureToVideos = new Dictionary<long, HashSet<long>>();

        while ((ulong)fs.Position < fileLimit)
        {
            if (!TryReadNode(br, is64Bit, fileLimit, out var name, out var endOffset, out _, out var hasChildrenStart))
            {
                error = "Malformed binary FBX node structure.";
                return false;
            }
            if (name is null) break;

            if (string.Equals(name, "Objects", StringComparison.Ordinal))
            {
                if (!InspectObjectsNodeForConfinement(br, is64Bit, fileLimit, hasChildrenStart, endOffset, videos, textures))
                {
                    error = "Malformed binary FBX Objects section.";
                    return false;
                }
            }
            else if (string.Equals(name, "Connections", StringComparison.Ordinal))
            {
                if (!InspectConnectionsNode(br, is64Bit, fileLimit, hasChildrenStart, endOffset, textureToVideos))
                {
                    error = "Malformed binary FBX Connections section.";
                    return false;
                }
            }

            if (endOffset > fileLimit || endOffset < (ulong)fs.Position)
            {
                error = "Malformed binary FBX node offset.";
                return false;
            }
            fs.Position = (long)endOffset;
        }

        var videosById = new Dictionary<long, FbxConfinementVideo>();
        var videosByName = new Dictionary<string, FbxConfinementVideo?>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in videos)
        {
            if (v.Id.HasValue)
                videosById[v.Id.Value] = v;
            if (!string.IsNullOrWhiteSpace(v.NodeName))
                videosByName[v.NodeName!] = videosByName.ContainsKey(v.NodeName!) ? null : v;

            if (!v.HasContent)
            {
                if (!string.IsNullOrWhiteSpace(v.FileName) && !IsAllowedFbxCompanionReference(v.FileName!, companions))
                {
                    error = $"Binary FBX contains unembedded video reference '{v.FileName}' escaping the bundle.";
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(v.RelativeFileName) && !IsAllowedFbxCompanionReference(v.RelativeFileName!, companions))
                {
                    error = $"Binary FBX contains unembedded video reference '{v.RelativeFileName}' escaping the bundle.";
                    return false;
                }
            }
        }

        foreach (var tex in textures)
        {
            var linkedEmbedded = IsTextureBackedByEmbeddedVideo(tex, textureToVideos, videosById, videosByName);
            if (linkedEmbedded)
                continue;

            foreach (var rawPath in new[] { tex.FileName, tex.RelativeFileName })
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                if (!IsAllowedFbxCompanionReference(rawPath!, companions))
                {
                    error = $"Binary FBX references external unembedded texture '{rawPath}'.";
                    return false;
                }
            }
        }

        return true;
    }

    private sealed class FbxConfinementVideo
    {
        public long? Id { get; set; }
        public string? NodeName { get; set; }
        public bool HasContent { get; set; }
        public string? FileName { get; set; }
        public string? RelativeFileName { get; set; }
    }

    private sealed class FbxConfinementTexture
    {
        public long? Id { get; set; }
        public string? NodeName { get; set; }
        public string? Media { get; set; }
        public string? FileName { get; set; }
        public string? RelativeFileName { get; set; }
    }

    private static bool IsTextureBackedByEmbeddedVideo(
        FbxConfinementTexture tex,
        IReadOnlyDictionary<long, HashSet<long>> textureToVideos,
        IReadOnlyDictionary<long, FbxConfinementVideo> videosById,
        IReadOnlyDictionary<string, FbxConfinementVideo?> videosByName)
    {
        if (tex.Id.HasValue && textureToVideos.TryGetValue(tex.Id.Value, out var linkedVideoIds) && linkedVideoIds.Count > 0)
        {
            foreach (var vidId in linkedVideoIds)
            {
                if (videosById.TryGetValue(vidId, out var linkedVideo) && linkedVideo.HasContent)
                    return true;
            }
            return false;
        }

        if (!string.IsNullOrWhiteSpace(tex.Media)
            && videosByName.TryGetValue(tex.Media!, out var mediaVideo)
            && mediaVideo is { HasContent: true })
        {
            return true;
        }

        return false;
    }

    private static bool InspectObjectsNodeForConfinement(
        BinaryReader br,
        bool is64Bit,
        ulong fileLimit,
        long childrenStart,
        ulong parentEndOffset,
        List<FbxConfinementVideo> videos,
        List<FbxConfinementTexture> textures)
    {
        var fs = br.BaseStream;
        fs.Position = childrenStart;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        var bound = Math.Min(fileLimit, parentEndOffset);

        while ((ulong)fs.Position <= bound && bound - (ulong)fs.Position >= sentinelLen)
        {
            if (!TryReadNode(br, is64Bit, bound, out var childName, out var childEnd, out var nodeProps, out var grandChildrenStart))
                return false;
            if (childName is null) break;

            if (string.Equals(childName, "Video", StringComparison.Ordinal))
            {
                var video = new FbxConfinementVideo
                {
                    Id = FirstLongProp(nodeProps),
                    NodeName = StripFbxNodeClassSuffix(FirstStringProp(nodeProps)),
                };
                if (!InspectVideoNodeProperties(br, is64Bit, childEnd, grandChildrenStart, video))
                    return false;
                videos.Add(video);
            }
            else if (string.Equals(childName, "Texture", StringComparison.Ordinal))
            {
                var tex = new FbxConfinementTexture
                {
                    Id = FirstLongProp(nodeProps),
                    NodeName = StripFbxNodeClassSuffix(FirstStringProp(nodeProps)),
                };
                if (!InspectTextureNodeProperties(br, is64Bit, childEnd, grandChildrenStart, tex))
                    return false;
                textures.Add(tex);
            }

            if (childEnd > bound || childEnd < (ulong)fs.Position)
                return false;
            fs.Position = (long)childEnd;
        }

        return true;
    }

    private static bool InspectConnectionsNode(
        BinaryReader br,
        bool is64Bit,
        ulong fileLimit,
        long childrenStart,
        ulong parentEndOffset,
        Dictionary<long, HashSet<long>> childToParents)
    {
        var fs = br.BaseStream;
        fs.Position = childrenStart;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        var bound = Math.Min(fileLimit, parentEndOffset);

        while ((ulong)fs.Position <= bound && bound - (ulong)fs.Position >= sentinelLen)
        {
            if (!TryReadNode(br, is64Bit, bound, out var childName, out var childEnd, out var props, out _))
                return false;
            if (childName is null) break;

            if (string.Equals(childName, "C", StringComparison.Ordinal) && props.Count >= 3)
            {
                var kind = props[0].StringValue;
                if ((string.Equals(kind, "OO", StringComparison.Ordinal) || string.Equals(kind, "OP", StringComparison.Ordinal))
                    && props[1].LongValue.HasValue && props[2].LongValue.HasValue)
                {
                    var childId = props[1].LongValue!.Value;
                    var parentId = props[2].LongValue!.Value;
                    if (!childToParents.TryGetValue(parentId, out var set))
                    {
                        set = new HashSet<long>();
                        childToParents[parentId] = set;
                    }
                    set.Add(childId);
                }
            }

            if (childEnd > bound || childEnd < (ulong)fs.Position)
                return false;
            fs.Position = (long)childEnd;
        }

        return true;
    }

    private static bool InspectVideoNodeProperties(
        BinaryReader br,
        bool is64Bit,
        ulong nodeEnd,
        long childrenStart,
        FbxConfinementVideo video)
    {
        var fs = br.BaseStream;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        fs.Position = childrenStart;
        while ((ulong)fs.Position <= nodeEnd && nodeEnd - (ulong)fs.Position >= sentinelLen)
        {
            if (!TryReadNode(br, is64Bit, nodeEnd, out var propName, out var propEnd, out var props, out _))
                return false;
            if (propName is null) break;

            if (string.Equals(propName, "Content", StringComparison.Ordinal))
            {
                if (props.Any(p => p.Type == 'R' && p.RawLength > 0))
                    video.HasContent = true;
            }
            else if (string.Equals(propName, "FileName", StringComparison.OrdinalIgnoreCase))
            {
                video.FileName = FirstStringProp(props)?.Trim();
            }
            else if (string.Equals(propName, "RelativeFilename", StringComparison.OrdinalIgnoreCase))
            {
                video.RelativeFileName = FirstStringProp(props)?.Trim();
            }

            if (propEnd > nodeEnd || propEnd < (ulong)fs.Position)
                return false;
            fs.Position = (long)propEnd;
        }
        return true;
    }

    private static bool InspectTextureNodeProperties(
        BinaryReader br,
        bool is64Bit,
        ulong nodeEnd,
        long childrenStart,
        FbxConfinementTexture tex)
    {
        var fs = br.BaseStream;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        fs.Position = childrenStart;
        while ((ulong)fs.Position <= nodeEnd && nodeEnd - (ulong)fs.Position >= sentinelLen)
        {
            if (!TryReadNode(br, is64Bit, nodeEnd, out var propName, out var propEnd, out var props, out _))
                return false;
            if (propName is null) break;

            if (string.Equals(propName, "Media", StringComparison.OrdinalIgnoreCase))
            {
                tex.Media = StripFbxNodeClassSuffix(FirstStringProp(props));
            }
            else if (string.Equals(propName, "FileName", StringComparison.OrdinalIgnoreCase))
            {
                tex.FileName = FirstStringProp(props)?.Trim();
            }
            else if (string.Equals(propName, "RelativeFilename", StringComparison.OrdinalIgnoreCase))
            {
                tex.RelativeFileName = FirstStringProp(props)?.Trim();
            }

            if (propEnd > nodeEnd || propEnd < (ulong)fs.Position)
                return false;
            fs.Position = (long)propEnd;
        }
        return true;
    }

    private static long? FirstLongProp(IReadOnlyList<FbxPropValue> props)
    {
        foreach (var p in props)
        {
            if (p.Type == 'L' && p.LongValue.HasValue)
                return p.LongValue;
        }
        return null;
    }

    private static string? FirstStringProp(IReadOnlyList<FbxPropValue> props)
    {
        foreach (var p in props)
        {
            if (p.StringValue is not null)
                return p.StringValue;
        }
        return null;
    }

    private static bool IsAllowedFbxCompanionReference(string rawPath, HashSet<string> companions)
        => IsSingleSegmentSafeFileName(rawPath) && companions.Contains(rawPath);

    private static string? SafePathLeaf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var normalized = raw!.Replace('\\', '/');
        var idx = normalized.LastIndexOf('/');
        var leaf = idx >= 0 ? normalized.Substring(idx + 1) : normalized;
        return string.IsNullOrWhiteSpace(leaf) ? null : leaf.Trim();
    }

    public static bool ExtractBinaryFbxEmbeddedPbrTextures(
        string fbxPath,
        string destinationDir,
        string filePrefix,
        out IReadOnlyDictionary<string, FbxExtractedTexture> extractedByChannel,
        out string? error)
    {
        var empty = new Dictionary<string, FbxExtractedTexture>(StringComparer.Ordinal);
        extractedByChannel = empty;
        error = null;

        if (string.IsNullOrWhiteSpace(destinationDir))
        {
            error = "Destination directory is required for FBX texture extraction.";
            return false;
        }
        if (!IsSingleSegmentSafeFileName(filePrefix))
        {
            error = "Invalid file prefix for FBX texture extraction.";
            return false;
        }
        if (!File.Exists(fbxPath))
        {
            error = "FBX file was not found.";
            return false;
        }

        using var fs = new FileStream(fbxPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 27)
        {
            error = "Only binary Kaydara FBX files are supported (file is too short or ASCII FBX).";
            return false;
        }

        using var br = new BinaryReader(fs, Encoding.UTF8);
        var magic = br.ReadBytes(21);
        if (!BytesEqual(magic, 0, BinaryFbxMagic))
        {
            error = "Only binary Kaydara FBX files are supported (ASCII FBX is rejected).";
            return false;
        }

        br.ReadBytes(2); // 0x1A, 0x00
        var version = br.ReadUInt32();
        var is64Bit = version >= 7500;

        var videos = new List<FbxVideoEntry>();
        var textures = new List<FbxTextureEntry>();
        var fileLimit = (ulong)fs.Length;
        var materialCount = 0;

        while ((ulong)fs.Position < fileLimit)
        {
            if (!TryReadNode(br, is64Bit, fileLimit, out var name, out var endOffset, out _, out var hasChildrenStart))
            {
                error = "Malformed binary FBX node structure.";
                return false;
            }
            if (name is null) break;

            if (string.Equals(name, "Objects", StringComparison.Ordinal))
            {
                if (!CollectObjectsForExtraction(br, is64Bit, fileLimit, hasChildrenStart, endOffset, videos, textures, out materialCount))
                {
                    error = "Malformed binary FBX Objects section.";
                    return false;
                }
                break;
            }

            if (endOffset > fileLimit || endOffset < (ulong)fs.Position)
            {
                error = "Malformed binary FBX node offset.";
                return false;
            }
            fs.Position = (long)endOffset;
        }

        // Preserve distinct per-mesh materials on multi-material FBXs rather than collapsing them
        // into a single repaired material.
        if (videos.Count == 0 || materialCount > 1)
            return true;

        var candidates = new Dictionary<string, (FbxVideoEntry Video, string Ext)>(StringComparer.Ordinal);
        foreach (var video in videos)
        {
            var channel = ClassifyFbxVideoChannel(video, textures);
            if (channel is null || candidates.ContainsKey(channel))
                continue;

            var header = ReadStreamSlice(fs, video.ContentOffset, Math.Min(16, video.ContentLength));
            var ext = ResolveEmbeddedImageExtension(header, video.RelativeFileName ?? video.FileName);
            if (ext is null)
                continue;

            candidates[channel] = (video, ext);
        }

        if (!candidates.ContainsKey("base_color"))
            return true;

        Directory.CreateDirectory(destinationDir);
        var result = new Dictionary<string, FbxExtractedTexture>(StringComparer.Ordinal);
        foreach (var channel in new[] { "base_color", "normal", "roughness", "metallic" })
        {
            if (!candidates.TryGetValue(channel, out var match))
                continue;

            var fileName = $"{filePrefix}_fbx_{channel}{match.Ext}";
            var outPath = Path.Combine(destinationDir, fileName);
            fs.Position = match.Video.ContentOffset;
            var remaining = match.Video.ContentLength;
            using (var outStream = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[Math.Min(81920, remaining)];
                while (remaining > 0)
                {
                    var toRead = Math.Min(buffer.Length, remaining);
                    var read = fs.Read(buffer, 0, toRead);
                    if (read <= 0)
                    {
                        error = "Unexpected end of FBX stream while extracting embedded texture.";
                        return false;
                    }
                    outStream.Write(buffer, 0, read);
                    remaining -= read;
                }
            }

            result[channel] = new FbxExtractedTexture(channel, outPath, fileName);
        }

        extractedByChannel = result;
        return true;
    }

    private sealed class FbxVideoEntry
    {
        public string? NodeName { get; set; }
        public string? FileName { get; set; }
        public string? RelativeFileName { get; set; }
        public long ContentOffset { get; set; }
        public int ContentLength { get; set; }
    }

    private sealed class FbxTextureEntry
    {
        public string? NodeName { get; set; }
        public string? Media { get; set; }
        public string? FileName { get; set; }
        public string? RelativeFileName { get; set; }
    }

    private static bool CollectObjectsForExtraction(
        BinaryReader br,
        bool is64Bit,
        ulong fileLimit,
        long childrenStart,
        ulong parentEndOffset,
        List<FbxVideoEntry> videos,
        List<FbxTextureEntry> textures,
        out int materialCount)
    {
        materialCount = 0;
        var fs = br.BaseStream;
        fs.Position = childrenStart;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        var bound = Math.Min(fileLimit, parentEndOffset);

        while ((ulong)fs.Position <= bound && bound - (ulong)fs.Position >= sentinelLen)
        {
            if (!TryReadNode(br, is64Bit, bound, out var childName, out var childEnd, out var nodeProps, out var grandChildrenStart))
                return false;
            if (childName is null) break;

            if (string.Equals(childName, "Material", StringComparison.Ordinal))
            {
                materialCount++;
            }
            else if (string.Equals(childName, "Video", StringComparison.Ordinal))
            {
                var entry = new FbxVideoEntry
                {
                    NodeName = StripFbxNodeClassSuffix(FirstStringProp(nodeProps)),
                };
                fs.Position = grandChildrenStart;
                while ((ulong)fs.Position <= childEnd && childEnd - (ulong)fs.Position >= sentinelLen)
                {
                    if (!TryReadNode(br, is64Bit, childEnd, out var propName, out var propEnd, out var props, out _))
                        return false;
                    if (propName is null) break;

                    if (string.Equals(propName, "Content", StringComparison.Ordinal))
                    {
                        foreach (var p in props)
                        {
                            if (p.Type == 'R' && p.RawLength > 0 && p.RawLength <= 25_000_000)
                            {
                                entry.ContentOffset = p.RawOffset;
                                entry.ContentLength = p.RawLength;
                                break;
                            }
                        }
                    }
                    else if (string.Equals(propName, "FileName", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.FileName = FirstStringProp(props);
                    }
                    else if (string.Equals(propName, "RelativeFilename", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.RelativeFileName = FirstStringProp(props);
                    }

                    if (propEnd > childEnd || propEnd < (ulong)fs.Position)
                        return false;
                    fs.Position = (long)propEnd;
                }

                if (entry.ContentLength > 0)
                    videos.Add(entry);
            }
            else if (string.Equals(childName, "Texture", StringComparison.Ordinal))
            {
                var texEntry = new FbxTextureEntry
                {
                    NodeName = StripFbxNodeClassSuffix(FirstStringProp(nodeProps)),
                };
                fs.Position = grandChildrenStart;
                while ((ulong)fs.Position <= childEnd && childEnd - (ulong)fs.Position >= sentinelLen)
                {
                    if (!TryReadNode(br, is64Bit, childEnd, out var propName, out var propEnd, out var props, out _))
                        return false;
                    if (propName is null) break;

                    if (string.Equals(propName, "Media", StringComparison.OrdinalIgnoreCase))
                    {
                        texEntry.Media = StripFbxNodeClassSuffix(FirstStringProp(props));
                    }
                    else if (string.Equals(propName, "FileName", StringComparison.OrdinalIgnoreCase))
                    {
                        texEntry.FileName = FirstStringProp(props);
                    }
                    else if (string.Equals(propName, "RelativeFilename", StringComparison.OrdinalIgnoreCase))
                    {
                        texEntry.RelativeFileName = FirstStringProp(props);
                    }

                    if (propEnd > childEnd || propEnd < (ulong)fs.Position)
                        return false;
                    fs.Position = (long)propEnd;
                }

                textures.Add(texEntry);
            }

            if (childEnd > bound || childEnd < (ulong)fs.Position)
                return false;
            fs.Position = (long)childEnd;
        }

        return true;
    }

    private static string? StripFbxNodeClassSuffix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var nul = raw!.IndexOf('\0');
        var clean = nul >= 0 ? raw.Substring(0, nul) : raw;
        return string.IsNullOrWhiteSpace(clean) ? null : clean.Trim();
    }

    private static string? ClassifyFbxVideoChannel(FbxVideoEntry video, IReadOnlyList<FbxTextureEntry> textures)
    {
        var videoLeaf = SafePathLeaf(video.RelativeFileName ?? video.FileName);
        foreach (var tex in textures)
        {
            var matched = (!string.IsNullOrWhiteSpace(video.NodeName)
                    && string.Equals(tex.Media, video.NodeName, StringComparison.OrdinalIgnoreCase))
                || (videoLeaf is not null
                    && string.Equals(SafePathLeaf(tex.RelativeFileName ?? tex.FileName), videoLeaf, StringComparison.OrdinalIgnoreCase));
            if (!matched) continue;

            var byTex = ClassifyPbrChannelFromHints(tex.NodeName, tex.RelativeFileName, tex.FileName);
            if (byTex is not null)
                return byTex;
        }

        return ClassifyPbrChannelFromHints(video.NodeName, video.RelativeFileName, video.FileName);
    }

    private static string? ClassifyPbrChannelFromHints(params string?[] hints)
    {
        foreach (var hint in hints)
        {
            if (string.IsNullOrWhiteSpace(hint)) continue;
            var lower = hint!.ToLowerInvariant();
            if (lower.Contains("base_color") || lower.Contains("basecolor") || lower.Contains("albedo") || lower.Contains("diffuse"))
                return "base_color";
            if (lower.Contains("normal") || lower.Contains("bump"))
                return "normal";
            if (lower.Contains("roughness"))
                return "roughness";
            if (lower.Contains("metallic") || lower.Contains("metalness"))
                return "metallic";
        }
        return null;
    }

    private static byte[] ReadStreamSlice(FileStream fs, long offset, int length)
    {
        if (length <= 0) return Array.Empty<byte>();
        var saved = fs.Position;
        try
        {
            fs.Position = offset;
            var buf = new byte[length];
            var read = fs.Read(buf, 0, length);
            if (read < length) Array.Resize(ref buf, read);
            return buf;
        }
        finally
        {
            fs.Position = saved;
        }
    }

    private static string? ResolveEmbeddedImageExtension(byte[] header, string? hintPath)
    {
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return ".jpg";
        if (header.Length >= 4 && header[0] == 0x89 && header[1] == 0x50 && header[2] == 0x4E && header[3] == 0x47)
            return ".png";
        if (header.Length >= 12
            && header[0] == 0x52 && header[1] == 0x49 && header[2] == 0x46 && header[3] == 0x46
            && header[8] == 0x57 && header[9] == 0x45 && header[10] == 0x42 && header[11] == 0x50)
            return ".webp";

        var leaf = SafePathLeaf(hintPath);
        if (leaf is null) return null;
        var ext = Path.GetExtension(leaf).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" ? ext : null;
    }

    private readonly struct FbxPropValue
    {
        public FbxPropValue(char type, string? stringValue, int rawLength, long rawOffset = 0, long? longValue = null)
        {
            Type = type;
            StringValue = stringValue;
            RawLength = rawLength;
            RawOffset = rawOffset;
            LongValue = longValue;
        }
        public char Type { get; }
        public string? StringValue { get; }
        public int RawLength { get; }
        public long RawOffset { get; }
        public long? LongValue { get; }
    }

    private static bool TryReadNode(
        BinaryReader br,
        bool is64Bit,
        ulong maxEndOffset,
        out string? name,
        out ulong endOffset,
        out List<FbxPropValue> props,
        out long childrenStartOffset)
    {
        name = null;
        endOffset = 0;
        props = new List<FbxPropValue>();
        childrenStartOffset = 0;

        var fs = br.BaseStream;
        var pos = (ulong)fs.Position;
        var headerMin = is64Bit ? 25UL : 13UL;
        if (pos > maxEndOffset || maxEndOffset - pos < headerMin) return false;

        endOffset = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
        var numProperties = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
        var propertyListLen = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
        var nameLen = br.ReadByte();

        if (endOffset == 0 && numProperties == 0 && propertyListLen == 0 && nameLen == 0)
            return true; // Null sentinel

        var afterHeader = (ulong)fs.Position;
        if (endOffset > maxEndOffset || endOffset < afterHeader)
            return false;
        if ((ulong)nameLen > endOffset - afterHeader)
            return false;

        var nameBytes = br.ReadBytes(nameLen);
        name = Encoding.ASCII.GetString(nameBytes);

        var propsStart = (ulong)fs.Position;
        if (propertyListLen > endOffset - propsStart || propertyListLen > (ulong)long.MaxValue)
            return false;
        var propsEnd = (long)(propsStart + propertyListLen);

        for (ulong i = 0; i < numProperties; i++)
        {
            if (fs.Position >= propsEnd) return false;
            var rem = propsEnd - fs.Position;
            var typeCode = (char)br.ReadByte();
            rem -= 1;
            switch (typeCode)
            {
                case 'Y':
                    if (rem < 2) return false;
                    fs.Position += 2;
                    break;
                case 'C':
                    if (rem < 1) return false;
                    fs.Position += 1;
                    break;
                case 'I':
                case 'F':
                    if (rem < 4) return false;
                    fs.Position += 4;
                    break;
                case 'D':
                    if (rem < 8) return false;
                    fs.Position += 8;
                    break;
                case 'L':
                    if (rem < 8) return false;
                    props.Add(new FbxPropValue('L', null, 8, 0, br.ReadInt64()));
                    break;
                case 'f':
                case 'd':
                case 'l':
                case 'i':
                case 'b':
                {
                    if (rem < 12) return false;
                    br.ReadUInt32(); // arrayLen
                    br.ReadUInt32(); // encoding
                    var compLen = br.ReadUInt32();
                    if ((ulong)compLen > (ulong)(propsEnd - fs.Position)) return false;
                    fs.Position += compLen;
                    break;
                }
                case 'S':
                case 'R':
                {
                    if (rem < 4) return false;
                    var len = br.ReadUInt32();
                    if (len > int.MaxValue || (ulong)len > (ulong)(propsEnd - fs.Position)) return false;
                    if (typeCode == 'S')
                    {
                        var str = Encoding.UTF8.GetString(br.ReadBytes((int)len));
                        props.Add(new FbxPropValue('S', str, (int)len));
                    }
                    else
                    {
                        var rawOffset = fs.Position;
                        fs.Position += (long)len;
                        props.Add(new FbxPropValue('R', null, (int)len, rawOffset));
                    }
                    break;
                }
                default:
                    return false;
            }
        }

        if (fs.Position != propsEnd)
            return false;

        childrenStartOffset = propsEnd;
        return true;
    }

    private static bool BytesEqual(byte[] buffer, int offset, byte[] expected)
    {
        if (offset + expected.Length > buffer.Length) return false;
        for (var i = 0; i < expected.Length; i++)
        {
            if (buffer[offset + i] != expected[i]) return false;
        }
        return true;
    }

    private static bool StartsWithJsonObject(byte[] buffer)
    {
        foreach (var b in buffer)
        {
            if (b == ' ' || b == '\t' || b == '\r' || b == '\n') continue;
            return b == '{';
        }
        return false;
    }

    public static int CountMtlMaterials(string mtlPath)
    {
        if (string.IsNullOrWhiteSpace(mtlPath) || !File.Exists(mtlPath))
            return 0;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadLines(mtlPath))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                continue;
            var commentIdx = trimmed.IndexOf('#');
            if (commentIdx >= 0) trimmed = trimmed.Substring(0, commentIdx).Trim();
            if (trimmed.Length == 0) continue;
            var tokens = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 2 && string.Equals(tokens[0], "newmtl", StringComparison.OrdinalIgnoreCase))
                names.Add(tokens[1].Trim());
        }
        return names.Count;
    }

    public static bool CountBinaryFbxMaterials(string fbxPath, out int materialCount)
    {
        materialCount = 0;
        if (string.IsNullOrWhiteSpace(fbxPath) || !File.Exists(fbxPath))
            return false;

        try
        {
            using var fs = new FileStream(fbxPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (fs.Length < 27) return false;
            using var br = new BinaryReader(fs, Encoding.UTF8);
            var magic = br.ReadBytes(21);
            if (!BytesEqual(magic, 0, BinaryFbxMagic)) return false;
            br.ReadBytes(2);
            var version = br.ReadUInt32();
            var is64Bit = version >= 7500;
            var fileLimit = (ulong)fs.Length;
            var videos = new List<FbxVideoEntry>();
            var textures = new List<FbxTextureEntry>();

            while ((ulong)fs.Position < fileLimit)
            {
                if (!TryReadNode(br, is64Bit, fileLimit, out var name, out var endOffset, out _, out var hasChildrenStart))
                    return false;
                if (name is null) break;
                if (string.Equals(name, "Objects", StringComparison.Ordinal))
                    return CollectObjectsForExtraction(br, is64Bit, fileLimit, hasChildrenStart, endOffset, videos, textures, out materialCount);
                if (endOffset > fileLimit || endOffset < (ulong)fs.Position)
                    return false;
                fs.Position = (long)endOffset;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool HasEmbeddedTextures(string role, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            if (string.Equals(role, "model_fbx", StringComparison.Ordinal))
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 27) return false;
                using var br = new BinaryReader(fs, Encoding.UTF8);
                if (!BytesEqual(br.ReadBytes(21), 0, BinaryFbxMagic)) return false;
                br.ReadBytes(2);
                var is64Bit = br.ReadUInt32() >= 7500;
                var fileLimit = (ulong)fs.Length;
                var videos = new List<FbxVideoEntry>();
                var textures = new List<FbxTextureEntry>();
                while ((ulong)fs.Position < fileLimit)
                {
                    if (!TryReadNode(br, is64Bit, fileLimit, out var name, out var endOffset, out _, out var childrenStart))
                        return false;
                    if (name is null) break;
                    if (string.Equals(name, "Objects", StringComparison.Ordinal))
                    {
                        if (!CollectObjectsForExtraction(br, is64Bit, fileLimit, childrenStart, endOffset, videos, textures, out _))
                            return false;
                        return videos.Any(v => v.ContentLength > 0);
                    }
                    if (endOffset > fileLimit || endOffset < (ulong)fs.Position) return false;
                    fs.Position = (long)endOffset;
                }
                return false;
            }

            if (string.Equals(role, "model_glb", StringComparison.Ordinal))
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var root = ReadGlbJsonRoot(fs);
                return root?["images"] is JsonArray arr && arr.Count > 0;
            }

            if (string.Equals(role, "model_usdz", StringComparison.Ordinal))
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
                if (archive.Entries.Count > 256)
                    return false;
                foreach (var entry in archive.Entries)
                {
                    if (entry.Length <= 0)
                        continue;
                    var ext = Path.GetExtension(entry.FullName);
                    if (string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".webp", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".exr", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".tga", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".ktx2", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ext, ".bmp", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return false;
        }

        return false;
    }

    public static JsonObject? TryExtractMeshStats(string role, string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        try
        {
            return role switch
            {
                "model_glb" => TryExtractGlbMeshStats(filePath),
                "model_obj" => TryExtractObjMeshStats(filePath),
                "model_fbx" => TryExtractFbxMeshStats(filePath),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    private static JsonObject? ReadGlbJsonRoot(Stream stream)
    {
        if (stream.Length < 20) return null;
        stream.Position = 0;
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!BytesEqual(br.ReadBytes(4), 0, GlbMagic)) return null;
        var version = br.ReadUInt32();
        var totalLen = br.ReadUInt32();
        if (version != 2 || totalLen < 20 || totalLen > stream.Length) return null;
        var chunkLen = br.ReadUInt32();
        var chunkType = br.ReadUInt32();
        if (chunkType != GlbJsonChunkType || chunkLen > totalLen - 20 || chunkLen > 16 * 1024 * 1024) return null;
        var jsonBytes = br.ReadBytes((int)chunkLen);
        return JsonNode.Parse(Encoding.UTF8.GetString(jsonBytes).TrimEnd('\0', ' ')) as JsonObject;
    }

    private static JsonObject? TryExtractGlbMeshStats(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var root = ReadGlbJsonRoot(fs);
        if (root is null) return null;

        var accessors = root["accessors"] as JsonArray;
        var meshes = root["meshes"] as JsonArray;
        long vertices = 0;
        long triangles = 0;
        double[]? bMin = null;
        double[]? bMax = null;

        if (meshes is not null && accessors is not null)
        {
            foreach (var meshNode in meshes)
            {
                if (meshNode is not JsonObject meshObj || meshObj["primitives"] is not JsonArray prims) continue;
                foreach (var primNode in prims)
                {
                    if (primNode is not JsonObject primObj) continue;
                    long primVerts = 0;
                    if (primObj["attributes"] is JsonObject attrs
                        && attrs["POSITION"] is JsonValue posVal
                        && posVal.TryGetValue<int>(out var posIdx)
                        && posIdx >= 0 && posIdx < accessors.Count
                        && accessors[posIdx] is JsonObject posAcc)
                    {
                        if (posAcc["count"] is JsonValue cVal && cVal.TryGetValue<long>(out var vc) && vc >= 0)
                        {
                            primVerts = vc;
                            vertices += vc;
                        }
                        TryMergeVec3(posAcc["min"] as JsonArray, ref bMin, takeMin: true);
                        TryMergeVec3(posAcc["max"] as JsonArray, ref bMax, takeMin: false);
                    }

                    var mode = primObj["mode"] is JsonValue mVal && mVal.TryGetValue<int>(out var m) ? m : 4;
                    if (mode == 4)
                    {
                        if (primObj["indices"] is JsonValue idxVal
                            && idxVal.TryGetValue<int>(out var idxAccIdx)
                            && idxAccIdx >= 0 && idxAccIdx < accessors.Count
                            && accessors[idxAccIdx] is JsonObject idxAcc
                            && idxAcc["count"] is JsonValue icVal
                            && icVal.TryGetValue<long>(out var ic) && ic >= 0)
                        {
                            triangles += ic / 3;
                        }
                        else
                        {
                            triangles += primVerts / 3;
                        }
                    }
                }
            }
        }

        var stats = new JsonObject
        {
            ["vertices"] = vertices,
            ["faces"] = triangles,
            ["triangles"] = triangles,
            ["quads"] = 0L,
        };
        if (bMin is not null && bMax is not null)
        {
            stats["bounds_min"] = new JsonArray(bMin.Select(v => JsonValue.Create(v)).ToArray());
            stats["bounds_max"] = new JsonArray(bMax.Select(v => JsonValue.Create(v)).ToArray());
        }
        return stats;
    }

    private static void TryMergeVec3(JsonArray? arr, ref double[]? target, bool takeMin)
    {
        if (arr is null || arr.Count < 3) return;
        var vec = new double[3];
        for (var i = 0; i < 3; i++)
        {
            if (arr[i] is not JsonValue jv || !jv.TryGetValue<double>(out var v) || double.IsNaN(v) || double.IsInfinity(v))
                return;
            vec[i] = v;
        }
        if (target is null)
        {
            target = vec;
            return;
        }
        for (var i = 0; i < 3; i++)
            target[i] = takeMin ? Math.Min(target[i], vec[i]) : Math.Max(target[i], vec[i]);
    }

    private static JsonObject TryExtractObjMeshStats(string filePath)
    {
        long vertices = 0;
        long faces = 0;
        long triangles = 0;
        long quads = 0;
        double[]? bMin = null;
        double[]? bMax = null;

        foreach (var rawLine in File.ReadLines(filePath))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.StartsWith("v ", StringComparison.Ordinal))
            {
                vertices++;
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                {
                    if (bMin is null || bMax is null)
                    {
                        bMin = new[] { x, y, z };
                        bMax = new[] { x, y, z };
                    }
                    else
                    {
                        bMin[0] = Math.Min(bMin[0], x); bMin[1] = Math.Min(bMin[1], y); bMin[2] = Math.Min(bMin[2], z);
                        bMax[0] = Math.Max(bMax[0], x); bMax[1] = Math.Max(bMax[1], y); bMax[2] = Math.Max(bMax[2], z);
                    }
                }
            }
            else if (trimmed.StartsWith("f ", StringComparison.Ordinal))
            {
                faces++;
                var parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                var nVerts = parts.Length - 1;
                if (nVerts == 3) triangles++;
                else if (nVerts == 4) quads++;
            }
        }

        var stats = new JsonObject
        {
            ["vertices"] = vertices,
            ["faces"] = faces,
            ["triangles"] = triangles,
            ["quads"] = quads,
        };
        if (bMin is not null && bMax is not null)
        {
            stats["bounds_min"] = new JsonArray(bMin.Select(v => JsonValue.Create(v)).ToArray());
            stats["bounds_max"] = new JsonArray(bMax.Select(v => JsonValue.Create(v)).ToArray());
        }
        return stats;
    }

    private static JsonObject? TryExtractFbxMeshStats(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length < 27) return null;
        using var br = new BinaryReader(fs, Encoding.UTF8);
        if (!BytesEqual(br.ReadBytes(21), 0, BinaryFbxMagic)) return null;
        br.ReadBytes(2);
        var is64Bit = br.ReadUInt32() >= 7500;
        var fileLimit = (ulong)fs.Length;

        long vertices = 0;
        long faces = 0;
        long triangles = 0;
        long quads = 0;

        while ((ulong)fs.Position < fileLimit)
        {
            if (!TryReadNode(br, is64Bit, fileLimit, out var name, out var endOffset, out _, out var childrenStart))
                return null;
            if (name is null) break;
            if (string.Equals(name, "Objects", StringComparison.Ordinal))
            {
                var sentinelLen = is64Bit ? 25UL : 13UL;
                var bound = Math.Min(fileLimit, endOffset);
                fs.Position = childrenStart;
                while ((ulong)fs.Position <= bound && bound - (ulong)fs.Position >= sentinelLen)
                {
                    if (!TryReadNode(br, is64Bit, bound, out var objName, out var objEnd, out _, out var objChildren))
                        return null;
                    if (objName is null) break;
                    if (string.Equals(objName, "Geometry", StringComparison.Ordinal))
                    {
                        AccumulateFbxGeometryStats(br, is64Bit, objChildren, Math.Min(bound, objEnd), ref vertices, ref faces, ref triangles, ref quads);
                    }
                    if (objEnd > bound || objEnd < (ulong)fs.Position) return null;
                    fs.Position = (long)objEnd;
                }
                break;
            }
            if (endOffset > fileLimit || endOffset < (ulong)fs.Position) return null;
            fs.Position = (long)endOffset;
        }

        return new JsonObject
        {
            ["vertices"] = vertices,
            ["faces"] = faces,
            ["triangles"] = triangles,
            ["quads"] = quads,
        };
    }

    private static void AccumulateFbxGeometryStats(
        BinaryReader br,
        bool is64Bit,
        long childrenStart,
        ulong nodeEnd,
        ref long vertices,
        ref long faces,
        ref long triangles,
        ref long quads)
    {
        var fs = br.BaseStream;
        var sentinelLen = is64Bit ? 25UL : 13UL;
        fs.Position = childrenStart;

        while ((ulong)fs.Position <= nodeEnd && nodeEnd - (ulong)fs.Position >= sentinelLen)
        {
            var start = (ulong)fs.Position;
            var endOffset = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
            var numProps = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
            var propListLen = is64Bit ? br.ReadUInt64() : br.ReadUInt32();
            var nameLen = br.ReadByte();
            if (endOffset == 0 && numProps == 0 && propListLen == 0 && nameLen == 0)
                break;

            var afterHeader = (ulong)fs.Position;
            if (endOffset > nodeEnd || endOffset < afterHeader || (ulong)nameLen > endOffset - afterHeader)
                return;
            var nodeName = Encoding.ASCII.GetString(br.ReadBytes(nameLen));
            var propsStart = (ulong)fs.Position;
            if (propListLen > endOffset - propsStart || propListLen > (ulong)long.MaxValue)
                return;
            var propsEnd = (long)(propsStart + propListLen);

            if ((string.Equals(nodeName, "Vertices", StringComparison.Ordinal) || string.Equals(nodeName, "PolygonVertexIndex", StringComparison.Ordinal))
                && numProps == 1 && fs.Position + 13 <= propsEnd)
            {
                var typeCode = (char)br.ReadByte();
                var arrLen = br.ReadUInt32();
                var encoding = br.ReadUInt32();
                var compLen = br.ReadUInt32();
                if (arrLen <= 15_000_000 && compLen <= (ulong)(propsEnd - fs.Position))
                {
                    if (string.Equals(nodeName, "Vertices", StringComparison.Ordinal) && typeCode == 'd')
                    {
                        vertices += arrLen / 3;
                    }
                    else if (string.Equals(nodeName, "PolygonVertexIndex", StringComparison.Ordinal) && typeCode == 'i')
                    {
                        var indices = ReadFbxInt32Array(br, arrLen, encoding, compLen);
                        if (indices is not null)
                        {
                            var polyLen = 0;
                            foreach (var idx in indices)
                            {
                                polyLen++;
                                if (idx < 0)
                                {
                                    faces++;
                                    if (polyLen == 3) triangles++;
                                    else if (polyLen == 4) quads++;
                                    polyLen = 0;
                                }
                            }
                        }
                    }
                }
            }

            fs.Position = (long)endOffset;
        }
    }

    private static int[]? ReadFbxInt32Array(BinaryReader br, uint count, uint encoding, uint compLen)
    {
        const uint MaxBytes = 64u * 1024u * 1024u;
        var rawBytes = br.ReadBytes((int)compLen);
        byte[] decoded;
        if (encoding == 0)
        {
            decoded = rawBytes;
        }
        else if (encoding == 1)
        {
            if (rawBytes.Length < 3) return null;
            using var ms = new MemoryStream(rawBytes, 2, rawBytes.Length - 2, writable: false);
            using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = deflate.Read(buf, 0, buf.Length)) > 0)
            {
                if (outMs.Length + n > MaxBytes) return null;
                outMs.Write(buf, 0, n);
            }
            decoded = outMs.ToArray();
        }
        else
        {
            return null;
        }

        if ((long)decoded.Length < (long)count * 4L) return null;
        var result = new int[count];
        for (var i = 0; i < count; i++)
            result[i] = BitConverter.ToInt32(decoded, i * 4);
        return result;
    }
}
