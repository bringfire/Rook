using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction.Tripo;

/// <summary>
/// Uploads reconstruction source images (memory bytes) and model assets (streaming file paths)
/// to Tripo <c>POST /v3/files</c>, returning opaque <c>tripo_file_token</c> assets.
/// </summary>
public sealed class TripoSourceAssetPublisher :
    IReconstructionSourceImagePublisher,
    IReconstructionModelAssetPublisher
{
    private readonly ITripoTransport _transport;

    public TripoSourceAssetPublisher(TripoApiClient client, IGenerationSecretStore secrets)
    {
        if (client is null) throw new ArgumentNullException(nameof(client));
        if (secrets is null) throw new ArgumentNullException(nameof(secrets));
        _transport = new TripoApiTransport(client, () => secrets.GetSecret(GenerationSecretKeys.TripoApiKey));
    }

    public TripoSourceAssetPublisher(ITripoTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    public async Task<PublishedSourceAsset> PublishAsync(
        byte[] bytes,
        string mimeType,
        string fileName,
        CancellationToken ct)
    {
        if (bytes is null || bytes.Length == 0)
            throw new ArgumentException("Source image bytes are required.", nameof(bytes));
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Source image file name is required.", nameof(fileName));

        var safeFileName = TripoApiClient.SanitizeUploadFileName(fileName);
        var response = await ExecuteUploadAsync(
            () => _transport.UploadFileAsync(bytes, mimeType, safeFileName, ct),
            ct).ConfigureAwait(false);
        return ParseUploadResponse(response, safeFileName);
    }

    public async Task<PublishedSourceAsset> PublishModelAsync(
        string localPath,
        string mimeType,
        string fileName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            throw new ArgumentException("Model file path is required.", nameof(localPath));
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Model file name is required.", nameof(fileName));

        var safeFileName = TripoApiClient.SanitizeUploadFileName(fileName);
        var response = await ExecuteUploadAsync(
            () => _transport.UploadFileFromPathAsync(localPath, mimeType, safeFileName, ct),
            ct).ConfigureAwait(false);
        return ParseUploadResponse(response, safeFileName);
    }

    private static async Task<TripoHttpResponse> ExecuteUploadAsync(
        Func<Task<TripoHttpResponse>> call,
        CancellationToken ct)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (ReconstructionCredentialMissingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or InvalidDataException)
        {
            throw new ReconstructionUploadException("tripo", $"Tripo file upload failed: {ex.Message}", ex);
        }
    }

    private static PublishedSourceAsset ParseUploadResponse(TripoHttpResponse response, string fileName)
    {
        if (response.StatusCode == 401 || response.StatusCode == 403)
            throw new ReconstructionUploadException(
                "tripo",
                "Tripo rejected the API key during file upload. Check your Tripo API key in Vision settings.",
                retryable: false,
                providerErrorCode: $"http_{response.StatusCode}");
        if (response.StatusCode >= 300 && response.StatusCode <= 399)
            throw new ReconstructionUploadException("tripo", $"Tripo file upload returned unexpected redirect ({response.StatusCode}).");
        if (!response.IsSuccessStatusCode)
            throw new ReconstructionUploadException("tripo", $"Tripo file upload failed with HTTP {response.StatusCode}.");

        try
        {
            if (JsonNode.Parse(response.Body) is not JsonObject root)
                throw new ReconstructionUploadException("tripo", "Tripo file upload returned invalid JSON object.");

            if (root.TryGetPropertyValue("code", out var codeNode) && codeNode is JsonValue cv)
            {
                if (!cv.TryGetValue<int>(out var codeInt) || codeInt != 0)
                    throw new ReconstructionUploadException("tripo", $"Tripo file upload returned error code {codeInt}.");
            }

            if (root["data"] is not JsonObject data
                || data["file_token"] is not JsonValue tokenVal
                || !tokenVal.TryGetValue<string>(out var fileToken)
                || string.IsNullOrWhiteSpace(fileToken))
            {
                throw new ReconstructionUploadException("tripo", "Tripo file upload did not return a file_token.");
            }

            var ext = Path.GetExtension(fileName).TrimStart('.');
            return new PublishedSourceAsset(
                "tripo_file_token",
                Url: null,
                Token: fileToken.Trim(),
                FileExtension: string.IsNullOrWhiteSpace(ext) ? null : ext.ToLowerInvariant());
        }
        catch (JsonException ex)
        {
            throw new ReconstructionUploadException("tripo", "Tripo file upload returned malformed JSON.", ex);
        }
    }
}
