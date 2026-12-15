using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Reconstruction.Tripo;

public sealed record TripoHttpResponse(
    int StatusCode,
    string Body,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Headers)
{
    public bool IsSuccessStatusCode => StatusCode >= 200 && StatusCode <= 299;
}

public interface ITripoTransport
{
    Task<TripoHttpResponse> PostJsonAsync(string relativePath, string bodyJson, CancellationToken ct);
    Task<TripoHttpResponse> GetAsync(string relativePath, CancellationToken ct);
    Task<TripoHttpResponse> UploadFileAsync(byte[] bytes, string mimeType, string fileName, CancellationToken ct);
    Task<TripoHttpResponse> UploadFileFromPathAsync(string localPath, string mimeType, string fileName, CancellationToken ct);
}

/// <summary>
/// Direct HTTPS REST client pinned to <c>https://openapi.tripo3d.ai/v3/</c> with
/// <c>AllowAutoRedirect = false</c>, capped response reads, and streaming file uploads.
/// </summary>
public sealed class TripoApiClient
{
    public const string BaseUrl = "https://openapi.tripo3d.ai/v3/";
    public static readonly Uri BaseOrigin = new(BaseUrl);
    public const long MaxJsonResponseBytes = 4L * 1024L * 1024L;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(180);
    private static readonly Regex TaskIdRegex = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);

    private readonly HttpClient _http;

    public TripoApiClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = DefaultTimeout,
        };
    }

    public static bool IsValidTaskId(string? taskId)
        => !string.IsNullOrWhiteSpace(taskId) && TaskIdRegex.IsMatch(taskId!);

    public static Uri ResolveEndpointUri(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("Tripo endpoint path must be non-empty.", nameof(relativePath));

        var trimmed = relativePath.Trim();
        if (trimmed.StartsWith("/", StringComparison.Ordinal)
            || trimmed.Contains("://")
            || trimmed.Contains("..")
            || trimmed.Contains("\\")
            || trimmed.Contains("?")
            || trimmed.Contains("#"))
        {
            throw new ArgumentException($"Unsafe Tripo relative endpoint '{relativePath}'.", nameof(relativePath));
        }

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
                throw new ArgumentException($"Unsafe control character in Tripo endpoint '{relativePath}'.", nameof(relativePath));
        }

        var resolved = new Uri(BaseOrigin, trimmed);
        if (!resolved.IsAbsoluteUri
            || !string.Equals(resolved.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(resolved.Host, BaseOrigin.Host, StringComparison.OrdinalIgnoreCase)
            || !resolved.IsDefaultPort
            || resolved.Port != 443
            || !resolved.AbsolutePath.StartsWith("/v3/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Resolved URI escaped pinned Tripo v3 origin: {resolved}");
        }

        return resolved;
    }

    public Task<TripoHttpResponse> PostJsonAsync(
        string apiKey,
        string relativePath,
        string bodyJson,
        CancellationToken ct)
    {
        if (bodyJson is null) throw new ArgumentNullException(nameof(bodyJson));
        var url = ResolveEndpointUri(relativePath);
        return SendAsync(apiKey, HttpMethod.Post, url, () =>
            new StringContent(bodyJson, Encoding.UTF8, "application/json"), ct);
    }

    public Task<TripoHttpResponse> GetAsync(
        string apiKey,
        string relativePath,
        CancellationToken ct)
    {
        var url = ResolveEndpointUri(relativePath);
        return SendAsync(apiKey, HttpMethod.Get, url, contentFactory: null, ct);
    }

    public Task<TripoHttpResponse> UploadFileAsync(
        string apiKey,
        byte[] bytes,
        string mimeType,
        string fileName,
        CancellationToken ct)
    {
        if (bytes is null || bytes.Length == 0)
            throw new ArgumentException("Upload bytes must be non-empty.", nameof(bytes));

        var safeFileName = SanitizeUploadFileName(fileName);
        var url = ResolveEndpointUri("files");
        return SendAsync(apiKey, HttpMethod.Post, url, () =>
        {
            var form = new MultipartFormDataContent();
            var payload = new ByteArrayContent(bytes);
            if (!string.IsNullOrWhiteSpace(mimeType))
                payload.Headers.ContentType = MediaTypeHeaderValue.Parse(mimeType);
            form.Add(payload, "file", safeFileName);
            return form;
        }, ct);
    }

    public Task<TripoHttpResponse> UploadFileFromPathAsync(
        string apiKey,
        string localPath,
        string mimeType,
        string fileName,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            throw new ArgumentException("Upload file path is required.", nameof(localPath));

        var safeFileName = SanitizeUploadFileName(fileName);
        var url = ResolveEndpointUri("files");
        return SendAsync(apiKey, HttpMethod.Post, url, () =>
        {
            if ((File.GetAttributes(localPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Upload source path cannot be a symbolic link or reparse point.");
            var form = new MultipartFormDataContent();
            var stream = new FileStream(
                localPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                useAsync: true);
            var payload = new StreamContent(stream);
            if (!string.IsNullOrWhiteSpace(mimeType))
                payload.Headers.ContentType = MediaTypeHeaderValue.Parse(mimeType);
            form.Add(payload, "file", safeFileName);
            return form;
        }, ct);
    }

    private async Task<TripoHttpResponse> SendAsync(
        string apiKey,
        HttpMethod method,
        Uri url,
        Func<HttpContent>? contentFactory,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ReconstructionCredentialMissingException("tripo");

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (contentFactory is not null)
            request.Content = contentFactory();

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        var bytes = await CappedStreamReader.ReadCappedAsync(stream, MaxJsonResponseBytes, ct).ConfigureAwait(false);
        if (bytes is null)
            throw new InvalidDataException($"Tripo response exceeded {MaxJsonResponseBytes} byte JSON cap.");

        var body = Encoding.UTF8.GetString(bytes);
        var headers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in response.Headers)
            headers[h.Key] = new ReadOnlyCollection<string>(new List<string>(h.Value));
        foreach (var h in response.Content.Headers)
            headers[h.Key] = new ReadOnlyCollection<string>(new List<string>(h.Value));

        return new TripoHttpResponse(
            (int)response.StatusCode,
            body,
            new ReadOnlyDictionary<string, IReadOnlyList<string>>(headers));
    }

    internal static string SanitizeUploadFileName(string? rawFileName)
    {
        var candidate = Path.GetFileName((rawFileName ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate == "."
            || candidate == ".."
            || candidate.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || candidate.Contains("/")
            || candidate.Contains("\\")
            || candidate.Contains(":"))
        {
            return "upload.bin";
        }
        return candidate;
    }
}

public sealed class TripoApiTransport : ITripoTransport
{
    private readonly TripoApiClient _client;
    private readonly Func<string?> _apiKey;

    public TripoApiTransport(TripoApiClient client, Func<string?> apiKey)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _apiKey = apiKey ?? throw new ArgumentNullException(nameof(apiKey));
    }

    private string Key()
    {
        var key = _apiKey();
        if (string.IsNullOrWhiteSpace(key))
            throw new ReconstructionCredentialMissingException("tripo");
        return key!;
    }

    public Task<TripoHttpResponse> PostJsonAsync(string relativePath, string bodyJson, CancellationToken ct)
        => _client.PostJsonAsync(Key(), relativePath, bodyJson, ct);

    public Task<TripoHttpResponse> GetAsync(string relativePath, CancellationToken ct)
        => _client.GetAsync(Key(), relativePath, ct);

    public Task<TripoHttpResponse> UploadFileAsync(byte[] bytes, string mimeType, string fileName, CancellationToken ct)
        => _client.UploadFileAsync(Key(), bytes, mimeType, fileName, ct);

    public Task<TripoHttpResponse> UploadFileFromPathAsync(string localPath, string mimeType, string fileName, CancellationToken ct)
        => _client.UploadFileFromPathAsync(Key(), localPath, mimeType, fileName, ct);
}
