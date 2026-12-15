using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

/// <summary>
/// Materializes a background-removal (preprocess) job's result into a derived
/// <c>preprocessed_image</c> artifact linked to its source (<c>parent_ids = [source]</c>) via
/// streaming downloads, staged under <c>staging/rook-recon-stage-{jobId}</c>, and committed with
/// an explicit <paramref name="intendedResultArtifactId"/> and <c>.recon-job-</c> temp marker.
/// </summary>
public sealed class ReconstructionPreprocessMaterializer
{
    public const long AggregatePreprocessBudgetBytes = 60_000_000L;

    private readonly ArtifactStore _store;
    private readonly IReconstructionRemoteAssetDownloader _downloader;

    public ReconstructionPreprocessMaterializer(
        ArtifactStore store,
        IReconstructionRemoteAssetDownloader downloader)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
    }

    public async Task<ReconstructionMaterializeResult> MaterializeAsync(
        Guid jobId,
        Guid intendedResultArtifactId,
        IReadOnlyList<Guid> sourceArtifactIds,
        string provider,
        string modelId,
        ProviderResultEnvelope envelope,
        CancellationToken ct)
    {
        if (envelope is null) throw new ArgumentNullException(nameof(envelope));

        var hasImage = envelope.Artifacts.Any(a => a.Role == ReconstructionFileRoles.Image);
        if (!hasImage)
            return new ReconstructionMaterializeResult(false, null, new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                "Background-removal result contained no image asset.",
                Retryable: false));

        var stageDir = Path.Combine(_store.StagingRoot, $"{ArtifactStore.ReconStagePrefix}{jobId:D}");
        Directory.CreateDirectory(stageDir);

        try
        {
            var blobFiles = new List<BlobFileInput>();
            var remainingBudget = AggregatePreprocessBudgetBytes;

            foreach (var artifact in envelope.Artifacts)
            {
                if (artifact.Role != ReconstructionFileRoles.Image
                    && artifact.Role != ReconstructionFileRoles.Mask)
                    continue;
                if (blobFiles.Any(b => string.Equals(b.Role, artifact.Role, StringComparison.Ordinal)))
                    continue;
                if (artifact.Body is not RemoteArtifactBody remote)
                    continue;

                var partPath = Path.Combine(stageDir, $"{artifact.Role}.part");
                var download = await _downloader
                    .DownloadToFileAsync(remote.Url, provider, artifact.Role, partPath, remainingBudget, ct)
                    .ConfigureAwait(false);
                if (!download.Success)
                    return new ReconstructionMaterializeResult(false, null, download.Error);

                remainingBudget -= download.BytesWritten;
                var ext = ExtensionFor(download.MimeType);
                var finalPath = Path.Combine(stageDir, $"{artifact.Role}.{ext}");
                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(partPath, finalPath);

                blobFiles.Add(new BlobFileInput(
                    artifact.Role,
                    finalPath,
                    ext,
                    ExpectedBytes: download.BytesWritten));
            }

            var metadata = new Dictionary<string, JsonNode?>
            {
                ["provider"] = JsonValue.Create(provider),
                ["model_id"] = JsonValue.Create(modelId),
                ["job_id"] = JsonValue.Create(jobId.ToString("D")),
                ["asset_roles"] = ToJsonArray(blobFiles.Select(b => b.Role)),
            };

            var artifactRecord = _store.CreateFromFiles(
                ReconstructionArtifactKinds.PreprocessedImage,
                blobFiles,
                parentIds: sourceArtifactIds,
                metadata: metadata,
                ownerJobId: jobId,
                artifactId: intendedResultArtifactId,
                tempDomainPrefix: ArtifactStore.ReconJobTempMarker);
            return new ReconstructionMaterializeResult(true, artifactRecord, null);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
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

    private static string ExtensionFor(string? mimeType) => mimeType?.ToLowerInvariant() switch
    {
        "image/jpeg" => "jpg",
        "image/webp" => "webp",
        _ => "png",
    };

    private static JsonArray ToJsonArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
            array.Add(value);
        return array;
    }
}
