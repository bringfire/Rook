using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

public sealed record ReconstructionMaterializeResult(
    bool Success,
    Artifact? Package,
    GenerationError? Error);

/// <summary>
/// Provider-agnostic package materializer: consumes a shared <see cref="ProviderResultEnvelope"/>,
/// streams each remote asset through <see cref="IReconstructionRemoteAssetDownloader.DownloadToFileAsync"/>
/// into a domain-isolated reconstruction staging directory (enforcing a 400 MB aggregate package
/// budget), and atomically commits via <see cref="ArtifactStore.CreateFromFiles"/>.
/// </summary>
public sealed class ReconstructionPackageMaterializer
{
    public const long AggregatePackageBudgetBytes = 400_000_000L;
    public const long MaxModelRoleBytes = 300_000_000L;
    public const long MaxNonModelRoleBytes = 25_000_000L;

    public static readonly HashSet<string> ImportableAssetRoles = new(StringComparer.Ordinal)
    {
        ReconstructionFileRoles.ModelFbx,
        ReconstructionFileRoles.ModelObj,
        ReconstructionFileRoles.ModelGlb,
    };

    public static readonly HashSet<string> ExportOnlyAssetRoles = new(StringComparer.Ordinal)
    {
        ReconstructionFileRoles.ModelStl,
        ReconstructionFileRoles.ModelUsdz,
    };

    private readonly ArtifactStore _store;
    private readonly IReconstructionRemoteAssetDownloader _downloader;

    public ReconstructionPackageMaterializer(
        ArtifactStore store,
        IReconstructionRemoteAssetDownloader downloader)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
    }

    public Task<ReconstructionMaterializeResult> MaterializeAsync(
        Guid jobId,
        Guid intendedResultArtifactId,
        IReadOnlyList<Guid> sourceArtifactIds,
        string provider,
        string modelId,
        ProviderResultEnvelope envelope,
        CancellationToken ct)
        => MaterializeAsync(
            jobId,
            intendedResultArtifactId,
            sourceArtifactIds,
            provider,
            modelId,
            envelope,
            ct,
            providerJobId: null,
            parentPackageId: null,
            rootPackageId: null,
            operation: null,
            topology: null);

    public async Task<ReconstructionMaterializeResult> MaterializeAsync(
        Guid jobId,
        Guid intendedResultArtifactId,
        IReadOnlyList<Guid> sourceArtifactIds,
        string provider,
        string modelId,
        ProviderResultEnvelope envelope,
        CancellationToken ct,
        string? providerJobId = null,
        Guid? parentPackageId = null,
        Guid? rootPackageId = null,
        string? operation = null,
        string? topology = null)
    {
        if (envelope is null) throw new ArgumentNullException(nameof(envelope));

        var hasImportableModel = envelope.Artifacts.Any(a => ImportableAssetRoles.Contains(a.Role));
        var isConvertOperation = string.Equals(operation, ReconstructionOperationKind.Convert, StringComparison.Ordinal);
        var hasExportOnlyModel = isConvertOperation && envelope.Artifacts.Any(a => ExportOnlyAssetRoles.Contains(a.Role));
        if (!hasImportableModel && !hasExportOnlyModel)
            return new ReconstructionMaterializeResult(false, null, new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                "Reconstruction package has no supported model asset.",
                Retryable: false));

        var stageDir = Path.Combine(_store.StagingRoot, $"{ArtifactStore.ReconStagePrefix}{jobId:D}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var blobFiles = new List<BlobFileInput>();
            var providerFileNames = new Dictionary<string, string>(StringComparer.Ordinal);
            var assetSizes = new Dictionary<string, long>(StringComparer.Ordinal);
            var remainingBudget = AggregatePackageBudgetBytes;

            foreach (var artifact in envelope.Artifacts)
            {
                if (blobFiles.Any(b => string.Equals(b.Role, artifact.Role, StringComparison.Ordinal)))
                    continue;

                switch (artifact.Body)
                {
                    case RemoteArtifactBody remote:
                    {
                        var extHint = ExtensionFor(artifact, artifact.DeclaredMimeType);
                        var stagedTempPath = Path.Combine(stageDir, $"{artifact.Role}.{extHint}.part");
                        var download = await _downloader
                            .DownloadToFileAsync(remote.Url, provider, artifact.Role, stagedTempPath, remainingBudget, ct)
                            .ConfigureAwait(false);
                        if (!download.Success)
                            return new ReconstructionMaterializeResult(false, null, download.Error);

                        var isZip = IsZipContainerArtifact(artifact, stagedTempPath, extHint);
                        if (isZip && string.Equals(artifact.Role, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal))
                        {
                            var unpackError = UnpackObjZipArchive(
                                stagedTempPath,
                                stageDir,
                                blobFiles,
                                providerFileNames,
                                assetSizes,
                                ref remainingBudget);
                            if (unpackError is not null)
                                return new ReconstructionMaterializeResult(false, null, unpackError);
                            TryDeleteFile(stagedTempPath);
                            break;
                        }

                        if (string.Equals(artifact.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal))
                        {
                            if (!ReconstructionAssetConfinement.ValidateGlbFile(stagedTempPath, out var glbError))
                            {
                                return new ReconstructionMaterializeResult(false, null, new GenerationError(
                                    GenerationErrorCode.UnsupportedMedia,
                                    glbError!,
                                    Retryable: false));
                            }
                        }

                        remainingBudget -= download.BytesWritten;
                        var finalExt = ExtensionFor(artifact, download.MimeType);
                        var finalStagedPath = Path.Combine(stageDir, $"{artifact.Role}.{finalExt}");
                        if (!string.Equals(stagedTempPath, finalStagedPath, StringComparison.Ordinal))
                        {
                            if (File.Exists(finalStagedPath)) File.Delete(finalStagedPath);
                            File.Move(stagedTempPath, finalStagedPath);
                        }

                        blobFiles.Add(new BlobFileInput(
                            artifact.Role,
                            finalStagedPath,
                            finalExt,
                            ExpectedBytes: download.BytesWritten));
                        assetSizes[artifact.Role] = download.BytesWritten;
                        RecordSanitizedFileName(providerFileNames, artifact);
                        break;
                    }

                case InlineArtifactBody inline:
                {
                    var roleCap = inline.Bytes.LongLength;
                    var maxRoleBytes = artifact.Role.StartsWith("model_", StringComparison.Ordinal)
                        ? MaxModelRoleBytes
                        : MaxNonModelRoleBytes;
                    if (roleCap > maxRoleBytes || roleCap > remainingBudget)
                    {
                        return new ReconstructionMaterializeResult(false, null, new GenerationError(
                            GenerationErrorCode.UnsupportedMedia,
                            "Inline asset exceeds package size budget.",
                            Retryable: false));
                    }
                    if (string.Equals(artifact.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal)
                        && !ReconstructionAssetConfinement.ValidateGlbContainerBytes(inline.Bytes, out var glbError))
                    {
                        return new ReconstructionMaterializeResult(false, null, new GenerationError(
                            GenerationErrorCode.UnsupportedMedia,
                            glbError!,
                            Retryable: false));
                    }
                    remainingBudget -= roleCap;
                    var ext = ExtensionFor(artifact, artifact.DeclaredMimeType);
                    var stagedPath = Path.Combine(stageDir, $"{artifact.Role}.{ext}");
                    WriteAllBytes(stagedPath, inline.Bytes);
                    blobFiles.Add(new BlobFileInput(
                        artifact.Role,
                        stagedPath,
                        ext,
                        ExpectedBytes: inline.Bytes.Length));
                    assetSizes[artifact.Role] = inline.Bytes.LongLength;
                    RecordSanitizedFileName(providerFileNames, artifact);
                    break;
                }
            }
        }

        var providerResultJson = envelope.EnvelopeMetadata.TryGetValue("provider_result_json", out var pj)
            ? pj
            : new JsonObject();

        var effectiveTopology = ResolveEffectiveTopology(
            topology,
            providerResultJson,
            blobFiles,
            out var preStatsBlob,
            out var preStats);

        var manifestNode = BuildInitialImportManifest(blobFiles, effectiveTopology, isConvertOperation);
        var providerJsonBytes = Encoding.UTF8.GetBytes(providerResultJson.ToJsonString());
        var manifestBytes = Encoding.UTF8.GetBytes(manifestNode.ToJsonString());
        if (providerJsonBytes.LongLength > MaxNonModelRoleBytes
            || manifestBytes.LongLength > MaxNonModelRoleBytes)
        {
            return new ReconstructionMaterializeResult(false, null, new GenerationError(
                GenerationErrorCode.UnsupportedMedia,
                "Metadata sidecar exceeds per-role size cap.",
                Retryable: false));
        }

        if (providerJsonBytes.LongLength + manifestBytes.LongLength > remainingBudget)
        {
            return new ReconstructionMaterializeResult(false, null, new GenerationError(
                GenerationErrorCode.UnsupportedMedia,
                "Reconstruction package exceeds aggregate size budget.",
                Retryable: false));
        }

        var providerJsonPath = Path.Combine(stageDir, $"{ReconstructionFileRoles.ProviderResultJson}.json");
        WriteAllBytes(providerJsonPath, providerJsonBytes);
        blobFiles.Add(new BlobFileInput(
            ReconstructionFileRoles.ProviderResultJson,
            providerJsonPath,
            "json",
            ExpectedBytes: providerJsonBytes.Length));

        var manifestPath = Path.Combine(stageDir, $"{ReconstructionFileRoles.ImportManifest}.json");
        WriteAllBytes(manifestPath, manifestBytes);
        blobFiles.Add(new BlobFileInput(
            ReconstructionFileRoles.ImportManifest,
            manifestPath,
            "json",
            ExpectedBytes: manifestBytes.Length));

            var metadata = new Dictionary<string, JsonNode?>
            {
                ["provider"] = JsonValue.Create(provider),
                ["model_id"] = JsonValue.Create(modelId),
                ["job_id"] = JsonValue.Create(jobId.ToString("D")),
                ["asset_roles"] = ToJsonArray(blobFiles.Select(b => b.Role)),
                ["provider_file_names"] = ToJsonObject(providerFileNames),
                ["asset_sizes"] = ToJsonObject(assetSizes),
            };
            if (!string.IsNullOrWhiteSpace(providerJobId))
                metadata["provider_job_id"] = JsonValue.Create(providerJobId!);
            if (parentPackageId.HasValue && parentPackageId.Value != Guid.Empty)
                metadata["parent_package_id"] = JsonValue.Create(parentPackageId.Value.ToString("D"));
            var resolvedRootId = rootPackageId is { } rId && rId != Guid.Empty ? rId : intendedResultArtifactId;
            metadata["root_package_id"] = JsonValue.Create(resolvedRootId.ToString("D"));
            if (!string.IsNullOrWhiteSpace(operation))
                metadata["operation"] = JsonValue.Create(operation!);
            if (!string.IsNullOrWhiteSpace(effectiveTopology))
                metadata["topology"] = JsonValue.Create(effectiveTopology!);
            if (envelope.EnvelopeMetadata.TryGetValue("files_expire_at", out var expiresAt))
                metadata["files_expire_at"] = expiresAt.DeepClone();
            if (envelope.EnvelopeMetadata.TryGetValue("files_expired", out var expired))
                metadata["files_expired"] = expired.DeepClone();

            var hasEmbeddedTextures = false;
            JsonObject? meshStats = null;
            var preferredRole = manifestNode["preferred_asset"] is JsonValue prefVal && prefVal.TryGetValue<string>(out var pr)
                ? pr
                : null;
            BlobFileInput? primaryStatsBlob = null;
            foreach (var bf in blobFiles)
            {
                if ((string.Equals(bf.Role, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                        || string.Equals(bf.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal)
                        || string.Equals(bf.Role, ReconstructionFileRoles.ModelUsdz, StringComparison.Ordinal))
                    && ReconstructionAssetConfinement.HasEmbeddedTextures(bf.Role, bf.SourcePath))
                {
                    hasEmbeddedTextures = true;
                }
                if (string.Equals(bf.Role, preferredRole, StringComparison.Ordinal))
                    primaryStatsBlob = bf;
            }
            primaryStatsBlob ??= blobFiles.FirstOrDefault(b =>
                string.Equals(b.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal)
                || string.Equals(b.Role, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                || string.Equals(b.Role, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal));
            if (primaryStatsBlob is not null)
            {
                meshStats = ReferenceEquals(primaryStatsBlob, preStatsBlob)
                    ? preStats
                    : ReconstructionAssetConfinement.TryExtractMeshStats(primaryStatsBlob.Role, primaryStatsBlob.SourcePath);
            }

            if (hasEmbeddedTextures)
                metadata["has_embedded_textures"] = JsonValue.Create(true);
            if (meshStats is not null)
                metadata["mesh_stats"] = meshStats;

            var package = _store.CreateFromFiles(
                ReconstructionArtifactKinds.Package,
                blobFiles,
                parentIds: sourceArtifactIds,
                metadata: metadata,
                ownerJobId: jobId,
                artifactId: intendedResultArtifactId,
                tempDomainPrefix: ArtifactStore.ReconJobTempMarker);
            return new ReconstructionMaterializeResult(true, package, null);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    private static GenerationError? UnpackObjZipArchive(
        string zipPath,
        string stageDir,
        List<BlobFileInput> blobFiles,
        Dictionary<string, string> providerFileNames,
        Dictionary<string, long> assetSizes,
        ref long remainingBudget)
    {
        const int MaxZipEntries = 64;
        try
        {
            using var zipStream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > MaxZipEntries)
            {
                return new GenerationError(
                    GenerationErrorCode.UnsupportedMedia,
                    $"Reconstruction ZIP archive exceeds maximum entry count ({MaxZipEntries}).",
                    Retryable: false);
            }

            var existingRoles = new HashSet<string>(blobFiles.Select(b => b.Role), StringComparer.Ordinal);
            var roleCounters = new Dictionary<string, int>(StringComparer.Ordinal);
            var foundObj = false;

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name) && entry.FullName.EndsWith("/", StringComparison.Ordinal))
                    continue;

                if (!ReconstructionAssetConfinement.IsSingleSegmentSafeFileName(entry.FullName))
                {
                    return new GenerationError(
                        GenerationErrorCode.UnsupportedMedia,
                        $"Reconstruction ZIP archive contains an unsafe entry path '{entry.FullName}'.",
                        Retryable: false);
                }

                var safeName = entry.FullName.Trim();
                var ext = Path.GetExtension(safeName).TrimStart('.').ToLowerInvariant();
                string? baseRole = ext switch
                {
                    "obj" => ReconstructionFileRoles.ModelObj,
                    "mtl" => ReconstructionFileRoles.MaterialMtl,
                    "png" or "jpg" or "jpeg" or "webp" => FalReconstructionResultMapper.ClassifyTextureRole(safeName, null),
                    _ => null,
                };
                if (baseRole is null) continue;

                var role = baseRole;
                if (existingRoles.Contains(role))
                {
                    if (role == ReconstructionFileRoles.ModelObj || role == ReconstructionFileRoles.MaterialMtl)
                    {
                        return new GenerationError(
                            GenerationErrorCode.UnsupportedMedia,
                            $"Reconstruction ZIP archive contains duplicate '{role}' entries.",
                            Retryable: false);
                    }
                    var idx = roleCounters.TryGetValue(baseRole, out var last) ? last + 1 : 2;
                    while (existingRoles.Contains($"{baseRole}_{idx}")) idx++;
                    roleCounters[baseRole] = idx;
                    role = $"{baseRole}_{idx}";
                }

                var maxRoleBytes = role.StartsWith("model_", StringComparison.Ordinal)
                    ? MaxModelRoleBytes
                    : MaxNonModelRoleBytes;
                var entryLimit = Math.Min(maxRoleBytes, remainingBudget);
                var destPath = Path.Combine(stageDir, $"{role}.{ext}");

                long written = 0;
                using (var entryStream = entry.Open())
                using (var outStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = entryStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        written += read;
                        if (written > entryLimit)
                        {
                            return new GenerationError(
                                GenerationErrorCode.UnsupportedMedia,
                                $"ZIP entry '{safeName}' exceeds size budget.",
                                Retryable: false);
                        }
                        outStream.Write(buffer, 0, read);
                    }
                }

                remainingBudget -= written;
                existingRoles.Add(role);
                blobFiles.Add(new BlobFileInput(role, destPath, ext, ExpectedBytes: written));
                providerFileNames[role] = safeName;
                assetSizes[role] = written;
                if (role == ReconstructionFileRoles.ModelObj)
                    foundObj = true;
            }

            if (!foundObj)
            {
                return new GenerationError(
                    GenerationErrorCode.ExecutionFailed,
                    "Reconstruction OBJ ZIP archive did not contain an .obj file.",
                    Retryable: false);
            }

            return null;
        }
        catch (InvalidDataException)
        {
            return new GenerationError(
                GenerationErrorCode.UnsupportedMedia,
                "Reconstruction archive is not a valid ZIP container.",
                Retryable: false);
        }
    }

    private static bool IsZipContainerArtifact(ResultArtifact artifact, string path, string extHint)
    {
        if (string.Equals(artifact.Role, ReconstructionFileRoles.ModelUsdz, StringComparison.Ordinal))
            return false;
        if (string.Equals(extHint, "zip", StringComparison.OrdinalIgnoreCase))
            return true;
        if (artifact.ProviderMetadata.TryGetValue("container", out var cNode)
            && cNode is JsonValue jv
            && jv.TryGetValue<string>(out var container)
            && string.Equals(container, "zip", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var prefix = ReadFilePrefix(path, 4);
        return prefix.Length >= 4
            && prefix[0] == 0x50 && prefix[1] == 0x4B && prefix[2] == 0x03 && prefix[3] == 0x04;
    }

    private static void RecordSanitizedFileName(Dictionary<string, string> target, ResultArtifact artifact)
    {
        if (target.ContainsKey(artifact.Role)) return;
        if (artifact.ProviderMetadata.TryGetValue("file_name", out var node)
            && node is JsonValue jv
            && jv.TryGetValue<string>(out var raw)
            && ReconstructionAssetConfinement.IsSingleSegmentSafeFileName(raw))
        {
            target[artifact.Role] = raw.Trim();
        }
    }

    private static byte[] ReadFilePrefix(string path, int maxBytes)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var count = (int)Math.Min(maxBytes, fs.Length);
        var buf = new byte[count];
        var read = fs.Read(buf, 0, count);
        if (read < count) Array.Resize(ref buf, read);
        return buf;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    private static void WriteAllBytes(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        fs.Write(bytes, 0, bytes.Length);
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static string ExtensionFor(ResultArtifact artifact, string? mimeType)
    {
        if (artifact.ProviderMetadata.TryGetValue("file_extension", out var hint)
            && hint is JsonValue value
            && value.TryGetValue<string>(out var ext)
            && !string.IsNullOrWhiteSpace(ext))
        {
            return ext;
        }

        var mime = string.IsNullOrWhiteSpace(mimeType) ? artifact.DeclaredMimeType : mimeType;
        return mime?.ToLowerInvariant() switch
        {
            "model/gltf-binary" => "glb",
            "model/obj" => "obj",
            "application/wavefront-obj" => "obj",
            "image/png" => "png",
            "image/jpeg" => "jpg",
            _ => DefaultExtensionForRole(artifact.Role),
        };
    }

    private static string DefaultExtensionForRole(string role)
    {
        if (role == ReconstructionFileRoles.ModelGlb) return "glb";
        if (role == ReconstructionFileRoles.ModelFbx) return "fbx";
        if (role == ReconstructionFileRoles.ModelObj) return "obj";
        if (role == ReconstructionFileRoles.ModelStl) return "stl";
        if (role == ReconstructionFileRoles.ModelUsdz) return "usdz";
        if (role == ReconstructionFileRoles.MaterialMtl) return "mtl";
        if (role == ReconstructionFileRoles.Thumbnail
            || role.StartsWith("texture", StringComparison.Ordinal))
            return "png";
        return "bin";
    }

    private static string? ResolveEffectiveTopology(
        string? topology,
        JsonNode? providerResultJson,
        IReadOnlyList<BlobFileInput> blobFiles,
        out BlobFileInput? statsBlob,
        out JsonObject? meshStats)
    {
        statsBlob = null;
        meshStats = null;

        var quadNode = providerResultJson?["data"]?["input"]?["quad"]
            ?? providerResultJson?["input"]?["quad"];
        if (quadNode is JsonValue qv && qv.TryGetValue<bool>(out var quadEnabled))
            return quadEnabled ? "quad" : "triangle";

        statsBlob = blobFiles.FirstOrDefault(b => string.Equals(b.Role, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal))
            ?? blobFiles.FirstOrDefault(b => string.Equals(b.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal))
            ?? blobFiles.FirstOrDefault(b => string.Equals(b.Role, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal));
        if (statsBlob is not null)
        {
            meshStats = ReconstructionAssetConfinement.TryExtractMeshStats(statsBlob.Role, statsBlob.SourcePath);
            if (meshStats is not null
                && meshStats["quads"] is JsonValue qCountNode && qCountNode.TryGetValue<long>(out var quads)
                && meshStats["triangles"] is JsonValue tCountNode && tCountNode.TryGetValue<long>(out var tris)
                && (quads > 0 || tris > 0))
            {
                return (quads > 0 && quads >= tris) ? "quad" : "triangle";
            }
        }

        if (!string.IsNullOrWhiteSpace(topology)
            && !string.Equals(topology, "dynamic", StringComparison.OrdinalIgnoreCase))
        {
            return topology;
        }

        return topology;
    }

    private static JsonObject BuildInitialImportManifest(
        IReadOnlyList<BlobFileInput> blobFiles,
        string? topology,
        bool isConvertOperation)
    {
        var hasFbx = blobFiles.Any(b => string.Equals(b.Role, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal));
        var hasObj = blobFiles.Any(b => string.Equals(b.Role, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal));
        var hasGlb = blobFiles.Any(b => string.Equals(b.Role, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal));
        var hasImportable = hasFbx || hasObj || hasGlb;

        string? preferredAsset = null;
        string[] fallbackOrder = Array.Empty<string>();
        if (hasImportable)
        {
            if (hasFbx && (string.Equals(topology, "quad", StringComparison.OrdinalIgnoreCase) || !hasGlb))
            {
                preferredAsset = ReconstructionFileRoles.ModelFbx;
                fallbackOrder = new[]
                {
                    ReconstructionFileRoles.ModelFbx,
                    ReconstructionFileRoles.ModelObj,
                    ReconstructionFileRoles.ModelGlb,
                };
            }
            else
            {
                preferredAsset = ReconstructionFileRoles.ModelGlb;
                fallbackOrder = new[]
                {
                    ReconstructionFileRoles.ModelGlb,
                    ReconstructionFileRoles.ModelObj,
                    ReconstructionFileRoles.ModelFbx,
                };
            }
        }
        else if (!isConvertOperation)
        {
            preferredAsset = ReconstructionFileRoles.ModelGlb;
            fallbackOrder = new[]
            {
                ReconstructionFileRoles.ModelGlb,
                ReconstructionFileRoles.ModelObj,
            };
        }

        return new JsonObject
        {
            ["schema_version"] = 1,
            ["preferred_asset"] = preferredAsset is null ? null : JsonValue.Create(preferredAsset),
            ["fallback_order"] = ToJsonArray(fallbackOrder),
            ["asset_bindings"] = new JsonObject
            {
                [ReconstructionFileRoles.ModelObj] = new JsonObject
                {
                    ["companion_roles"] = ToJsonArray(new[]
                    {
                        ReconstructionFileRoles.MaterialMtl,
                        ReconstructionFileRoles.Texture,
                    }),
                },
                [ReconstructionFileRoles.ModelFbx] = new JsonObject
                {
                    ["companion_roles"] = ToJsonArray(new[]
                    {
                        ReconstructionFileRoles.Texture,
                    }),
                },
            },
            ["placement"] = new JsonObject
            {
                ["mode"] = "document_default",
                ["transform"] = null,
                ["units_policy"] = "provider_default",
            },
            ["imports"] = new JsonArray(),
        };
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, string> map)
    {
        var obj = new JsonObject();
        foreach (var kvp in map)
            obj[kvp.Key] = JsonValue.Create(kvp.Value);
        return obj;
    }

    private static JsonObject ToJsonObject(IReadOnlyDictionary<string, long> map)
    {
        var obj = new JsonObject();
        foreach (var kvp in map)
            obj[kvp.Key] = JsonValue.Create(kvp.Value);
        return obj;
    }

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(value);
        return array;
    }
}
