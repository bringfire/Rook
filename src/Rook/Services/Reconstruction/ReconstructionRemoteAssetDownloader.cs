using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction;

public sealed record ReconstructionDownloadResult(
    bool Success,
    byte[]? Bytes,
    string? MimeType,
    GenerationError? Error);

public sealed record ReconstructionFileDownloadResult(
    bool Success,
    string? FilePath,
    long BytesWritten,
    string? MimeType,
    GenerationError? Error);

public interface IReconstructionRemoteAssetDownloader
{
    Task<ReconstructionFileDownloadResult> DownloadToFileAsync(
        Uri url,
        string providerId,
        string role,
        string destinationPath,
        long remainingPackageBudgetBytes,
        CancellationToken ct);

    Task<ReconstructionDownloadResult> DownloadBytesAsync(
        Uri url,
        string providerId,
        string role,
        CancellationToken ct);
}

/// <summary>
/// Disciplined streaming downloader for reconstruction package assets:
/// enforces HTTPS (port 443, non-IP DNS host, empty UserInfo, non-loopback),
/// per-provider CDN allowlist validation across both initial URIs and manual redirect hops
/// (&lt;= 3 hops, never forwarding Authorization), per-role and aggregate package byte caps,
/// and transient-transport-only retries.
/// </summary>
public sealed class ReconstructionRemoteAssetDownloader : IReconstructionRemoteAssetDownloader
{
    private readonly HttpClient _http;
    private readonly IReconstructionProviderRegistry _registry;
    private readonly Func<string, long> _maxBytesByRole;
    private const int MaxAttempts = 3;
    private const int MaxRedirectHops = 3;

    public ReconstructionRemoteAssetDownloader(
        HttpClient http,
        IReconstructionProviderRegistry registry,
        Func<string, long> maxBytesByRole)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _maxBytesByRole = maxBytesByRole ?? throw new ArgumentNullException(nameof(maxBytesByRole));
    }

    public async Task<ReconstructionFileDownloadResult> DownloadToFileAsync(
        Uri url,
        string providerId,
        string role,
        string destinationPath,
        long remainingPackageBudgetBytes,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Destination path is required.", nameof(destinationPath));

        if (!TryValidateUri(url, providerId, out var validationError))
            return FailFile(validationError!);

        var roleCap = _maxBytesByRole(role);
        var cap = Math.Min(roleCap, remainingPackageBudgetBytes);
        if (cap <= 0)
            return FailFile(GenerationErrorCode.UnsupportedMedia, "Asset exceeds remaining package size budget.");

        var parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await SendWithValidatedRedirectsAsync(url, providerId, ct).ConfigureAwait(false);
                if (!resp.RedirectValid)
                    return FailFile(resp.Error!);

                var httpResp = resp.Response!;
                if (!httpResp.IsSuccessStatusCode)
                {
                    if (IsTransientStatus((int)httpResp.StatusCode) && attempt < MaxAttempts)
                        continue;
                    return FailFile(
                        GenerationErrorCode.DependencyUnavailable,
                        $"Asset download failed: HTTP {(int)httpResp.StatusCode}.");
                }

                if (httpResp.Content.Headers.ContentLength is { } len && len > cap)
                    return FailFile(GenerationErrorCode.UnsupportedMedia, $"Asset exceeds {cap} bytes (declared {len}).");

                var mime = httpResp.Content.Headers.ContentType?.MediaType;
                // net48: HttpContent.ReadAsStreamAsync has no CancellationToken overload.
                using var sourceStream = await httpResp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                long bytesWritten = 0;
                var succeeded = false;
                try
                {
                    using (var destStream = new FileStream(
                        destinationPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.None,
                        bufferSize: 81920,
                        useAsync: true))
                    {
                        var buffer = new byte[81920];
                        int read;
                        while (true)
                        {
                            try
                            {
                                read = await sourceStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                            }
                            catch (Exception ex) when ((ex is IOException or ObjectDisposedException) && !ct.IsCancellationRequested)
                            {
                                throw new HttpRequestException($"Asset stream read failed: {ex.Message}", ex);
                            }
                            if (read <= 0)
                                break;
                            bytesWritten += read;
                            if (bytesWritten > cap)
                            {
                                return FailFile(
                                    GenerationErrorCode.UnsupportedMedia,
                                    $"Asset exceeds {cap} bytes while streaming.");
                            }
                            await destStream.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        }
                    }

                    if (bytesWritten == 0)
                        return FailFile(GenerationErrorCode.ExecutionFailed, "Asset body was empty.");

                    succeeded = true;
                    return new ReconstructionFileDownloadResult(true, destinationPath, bytesWritten, mime, null);
                }
                finally
                {
                    if (!succeeded)
                        TryDeleteFile(destinationPath);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                TryDeleteFile(destinationPath);
                throw;
            }
            catch (Exception ex) when (IsTransientTransport(ex) && attempt < MaxAttempts)
            {
                TryDeleteFile(destinationPath);
            }
            catch (Exception ex) when (IsTransientTransport(ex))
            {
                TryDeleteFile(destinationPath);
                return FailFile(GenerationErrorCode.DependencyUnavailable, $"Asset download error: {ex.Message}");
            }
        }
    }

    public async Task<ReconstructionDownloadResult> DownloadBytesAsync(
        Uri url,
        string providerId,
        string role,
        CancellationToken ct)
    {
        if (!TryValidateUri(url, providerId, out var validationError))
            return FailBytes(validationError!);

        var cap = _maxBytesByRole(role);
        if (cap <= 0)
            return FailBytes(new GenerationError(GenerationErrorCode.UnsupportedMedia, $"Asset exceeds {cap} bytes.", Retryable: false));

        for (var attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var resp = await SendWithValidatedRedirectsAsync(url, providerId, ct).ConfigureAwait(false);
                if (!resp.RedirectValid)
                    return FailBytes(resp.Error!);

                var httpResp = resp.Response!;
                if (!httpResp.IsSuccessStatusCode)
                {
                    if (IsTransientStatus((int)httpResp.StatusCode) && attempt < MaxAttempts)
                        continue;
                    return FailBytes(new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        $"Asset download failed: HTTP {(int)httpResp.StatusCode}.",
                        Retryable: true));
                }

                if (httpResp.Content.Headers.ContentLength is { } len && len > cap)
                    return FailBytes(new GenerationError(
                        GenerationErrorCode.UnsupportedMedia,
                        $"Asset exceeds {cap} bytes (declared {len}).",
                        Retryable: false));

                var mime = httpResp.Content.Headers.ContentType?.MediaType;
                using var stream = await httpResp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                byte[]? bytes;
                try
                {
                    bytes = await CappedStreamReader.ReadCappedAsync(stream, cap, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when ((ex is IOException or ObjectDisposedException) && !ct.IsCancellationRequested)
                {
                    throw new HttpRequestException($"Asset stream read failed: {ex.Message}", ex);
                }
                if (bytes is null)
                    return FailBytes(new GenerationError(
                        GenerationErrorCode.UnsupportedMedia,
                        $"Asset exceeds {cap} bytes while streaming.",
                        Retryable: false));
                if (bytes.Length == 0)
                    return FailBytes(new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Asset body was empty.",
                        Retryable: false));

                return new ReconstructionDownloadResult(true, bytes, mime, null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsTransientTransport(ex) && attempt < MaxAttempts)
            {
            }
            catch (Exception ex) when (IsTransientTransport(ex))
            {
                return FailBytes(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    $"Asset download error: {ex.Message}",
                    Retryable: true));
            }
        }
    }

    private sealed class RedirectStepResult : IDisposable
    {
        public bool RedirectValid { get; init; }
        public HttpResponseMessage? Response { get; init; }
        public GenerationError? Error { get; init; }
        public void Dispose() => Response?.Dispose();
    }

    private async Task<RedirectStepResult> SendWithValidatedRedirectsAsync(
        Uri initialUri,
        string providerId,
        CancellationToken ct)
    {
        var currentUri = initialUri;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (!IsRedirectStatus(response.StatusCode))
                return new RedirectStepResult { RedirectValid = true, Response = response };

            var location = response.Headers.Location;
            response.Dispose();

            if (hop >= MaxRedirectHops)
            {
                return new RedirectStepResult
                {
                    RedirectValid = false,
                    Error = new GenerationError(
                        GenerationErrorCode.InvalidRequest,
                        $"Asset URL exceeded maximum redirect hops ({MaxRedirectHops}).",
                        Retryable: false),
                };
            }

            if (location is null || !Uri.TryCreate(currentUri, location, out var nextUri))
            {
                return new RedirectStepResult
                {
                    RedirectValid = false,
                    Error = new GenerationError(
                        GenerationErrorCode.InvalidRequest,
                        "Asset redirect target was missing or invalid.",
                        Retryable: false),
                };
            }

            if (!TryValidateUri(nextUri, providerId, out var redirectError))
            {
                return new RedirectStepResult
                {
                    RedirectValid = false,
                    Error = redirectError,
                };
            }

            currentUri = nextUri;
        }
    }

    private bool TryValidateUri(Uri? url, string providerId, out GenerationError? error)
    {
        if (url is null || !url.IsAbsoluteUri || !string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = new GenerationError(GenerationErrorCode.InvalidRequest, "Asset URL must be absolute HTTPS.", Retryable: false);
            return false;
        }

        if (!url.IsDefaultPort || !string.IsNullOrEmpty(url.UserInfo) || url.IsLoopback || IPAddress.TryParse(url.Host, out _))
        {
            error = new GenerationError(
                GenerationErrorCode.InvalidRequest,
                $"Asset URL host '{url.Host}' is not permitted.",
                Retryable: false);
            return false;
        }

        if (!_registry.TryGet(providerId, out var reg) || reg is null || !reg.IsAllowedDownloadUri(url))
        {
            error = new GenerationError(
                GenerationErrorCode.InvalidRequest,
                $"Asset URL host '{url.Host}' is not in the allowlist for provider '{providerId}'.",
                Retryable: false);
            return false;
        }

        error = null;
        return true;
    }

    private static bool IsRedirectStatus(HttpStatusCode status)
        => status == HttpStatusCode.MovedPermanently
            || status == HttpStatusCode.Found
            || status == HttpStatusCode.SeeOther
            || status == HttpStatusCode.TemporaryRedirect
            || (int)status == 308;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // best-effort cleanup of partial downloads
        }
    }

    private static bool IsTransientTransport(Exception ex) => ex is HttpRequestException || ex is TaskCanceledException;
    private static bool IsTransientStatus(int s) => s >= 500 || s == 408 || s == 429;

    private static ReconstructionFileDownloadResult FailFile(GenerationError error) => new(false, null, 0, null, error);

    private static ReconstructionFileDownloadResult FailFile(GenerationErrorCode c, string m)
        => new(false, null, 0, null, new GenerationError(c, m, Retryable: c == GenerationErrorCode.DependencyUnavailable));

    private static ReconstructionDownloadResult FailBytes(GenerationError error) => new(false, null, null, error);
}
