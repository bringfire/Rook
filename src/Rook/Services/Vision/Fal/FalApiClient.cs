using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.Services.Vision.Fal
{
    public readonly struct FalJsonPlatformHeaders
    {
        private FalJsonPlatformHeaders(
            int objectLifecyclePreferenceSeconds,
            bool disableStoreIo,
            bool disableFalRetry)
        {
            ObjectLifecyclePreferenceSeconds = objectLifecyclePreferenceSeconds;
            DisableStoreIo = disableStoreIo;
            DisableFalRetry = disableFalRetry;
            IsSpecified = true;
        }

        public int ObjectLifecyclePreferenceSeconds { get; }
        public bool DisableStoreIo { get; }
        public bool DisableFalRetry { get; }
        public bool IsSpecified { get; }

        public static FalJsonPlatformHeaders ForVeoSubmit(int objectLifecyclePreferenceSeconds) =>
            ForSeedanceSubmit(objectLifecyclePreferenceSeconds, disableStoreIo: true, disableFalRetry: true);

        public static FalJsonPlatformHeaders ForSeedanceSubmit(
            int objectLifecyclePreferenceSeconds,
            bool disableStoreIo,
            bool disableFalRetry)
        {
            if (objectLifecyclePreferenceSeconds <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(objectLifecyclePreferenceSeconds),
                    "fal object lifecycle preference seconds must be positive.");

            return new FalJsonPlatformHeaders(
                objectLifecyclePreferenceSeconds,
                disableStoreIo,
                disableFalRetry);
        }
    }

    public readonly struct FalUploadPlatformHeaders
    {
        private FalUploadPlatformHeaders(int objectLifecycleSeconds)
        {
            ObjectLifecycleSeconds = objectLifecycleSeconds;
            IsSpecified = true;
        }

        public int ObjectLifecycleSeconds { get; }
        public bool IsSpecified { get; }

        public static FalUploadPlatformHeaders ForSourceUpload(int objectLifecycleSeconds)
        {
            if (objectLifecycleSeconds <= 0)
                throw new ArgumentOutOfRangeException(
                    nameof(objectLifecycleSeconds),
                    "fal object lifecycle seconds must be positive.");

            return new FalUploadPlatformHeaders(objectLifecycleSeconds);
        }
    }

    public sealed class FalApiException : Exception
    {
        public FalApiException(string message, int? statusCode = null, bool authenticatedRequest = false)
            : base(message)
        {
            StatusCode = statusCode;
            AuthenticatedRequest = authenticatedRequest;
        }
        public int? StatusCode { get; }
        public bool AuthenticatedRequest { get; }
    }

    public sealed class FalApiClient
    {
        internal const int MaxLifecycleJsonBytes = 4 * 1024 * 1024;
        private static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromMinutes(5);
        private static readonly Uri UploadInitiateUrl = new(
            "https://rest.fal.ai/storage/upload/initiate?storage_type=fal-cdn-v3");

        private readonly HttpClient _httpClient;

        public FalApiClient(HttpClient? httpClient = null)
        {
            _httpClient = httpClient ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = TimeSpan.FromMinutes(5),
            };
        }

        public Task<FalHttpResponse> PostJsonAsync(
            string apiKey,
            Uri url,
            string bodyJson,
            CancellationToken ct) =>
            SendAsync(apiKey, HttpMethod.Post, url, bodyJson, ct);

        public Task<FalHttpResponse> PostJsonAsync(
            string apiKey,
            Uri url,
            string bodyJson,
            FalJsonPlatformHeaders platformHeaders,
            CancellationToken ct) =>
            SendAsync(apiKey, HttpMethod.Post, url, bodyJson, platformHeaders, ct);

        public Task<FalHttpResponse> GetAsync(
            string apiKey,
            Uri url,
            CancellationToken ct) =>
            SendAsync(apiKey, HttpMethod.Get, url, bodyJson: null, ct);

        public Task<FalHttpResponse> SendAsync(
            string apiKey,
            HttpMethod method,
            Uri url,
            string? bodyJson,
            CancellationToken ct)
        {
            return SendAsync(
                apiKey,
                method,
                url,
                bodyJson,
                platformHeaders: null,
                ct);
        }

        internal Task<FalHttpResponse> SendAsync(
            string apiKey,
            HttpMethod method,
            Uri url,
            string? bodyJson,
            TimeSpan? callTimeout,
            CancellationToken ct)
        {
            return SendAsync(
                apiKey,
                method,
                url,
                bodyJson,
                platformHeaders: null,
                ct,
                callTimeout);
        }

        private async Task<FalHttpResponse> SendAsync(
            string apiKey,
            HttpMethod method,
            Uri url,
            string? bodyJson,
            FalJsonPlatformHeaders? platformHeaders,
            CancellationToken ct,
            TimeSpan? callTimeout = null)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("fal API key must be non-empty.", nameof(apiKey));
            if (method is null) throw new ArgumentNullException(nameof(method));
            if (url is null) throw new ArgumentNullException(nameof(url));
            if (!url.IsAbsoluteUri)
                throw new ArgumentException("fal URL must be absolute.", nameof(url));
            if (url.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException(
                    $"fal URL must use https scheme; got '{url.Scheme}'.",
                    nameof(url));
            if (!IsAllowedFalHost(url.Host))
                throw new ArgumentException(
                    $"fal URL host must be fal.run or a fal.run subdomain; got '{url.Host}'.",
                    nameof(url));

            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Key", apiKey);
            if (platformHeaders.HasValue)
                ApplyJsonPlatformHeaders(request, platformHeaders.Value);

            if (bodyJson is not null)
            {
                request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            }

            var effectiveTimeout = callTimeout ?? DefaultCallTimeout;
            var deadline = DateTimeOffset.UtcNow + effectiveTimeout;
            using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            callCts.CancelAfter(effectiveTimeout);

            using var response = await _httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, callCts.Token)
                .ConfigureAwait(false);
            CancellationTokenSource? postBodyCts = null;
            CancellationTokenRegistration postCancelReg = default;
            var bodyToken = callCts.Token;
            if (method == HttpMethod.Post)
            {
                var maxGrace = TimeSpan.FromSeconds(10);
                var remaining = deadline - DateTimeOffset.UtcNow;
                postBodyCts = new CancellationTokenSource();
                if (ct.IsCancellationRequested)
                {
                    var bounded = remaining < maxGrace ? remaining : maxGrace;
                    if (bounded <= TimeSpan.Zero) postBodyCts.Cancel();
                    else postBodyCts.CancelAfter(bounded);
                }
                else
                {
                    if (remaining <= TimeSpan.Zero) postBodyCts.Cancel();
                    else postBodyCts.CancelAfter(remaining);
                    if (ct.CanBeCanceled)
                    {
                        postCancelReg = ct.Register(() =>
                        {
                            try
                            {
                                var rem = deadline - DateTimeOffset.UtcNow;
                                var bounded = rem < maxGrace ? rem : maxGrace;
                                if (bounded <= TimeSpan.Zero) postBodyCts.Cancel();
                                else postBodyCts.CancelAfter(bounded);
                            }
                            catch (ObjectDisposedException) { }
                        });
                    }
                }
                bodyToken = postBodyCts.Token;
            }
            string body;
            try
            {
                body = await ReadCappedBodyAsync(response, MaxLifecycleJsonBytes, bodyToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                postCancelReg.Dispose();
                postBodyCts?.Dispose();
            }

            return new FalHttpResponse(
                (int)response.StatusCode,
                body,
                CopyHeaders(response));
        }

        private static async Task<string> ReadCappedBodyAsync(
            HttpResponseMessage response,
            int maxBytes,
            CancellationToken ct)
        {
            if (response.Content is null) return string.Empty;
            if (response.Content.Headers.ContentLength is long cl && cl > maxBytes)
                throw new InvalidDataException($"fal response exceeded maximum allowed size ({maxBytes} bytes).");

            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reg = ct.Register(() =>
            {
                try { stream.Dispose(); } catch { }
                try { response.Dispose(); } catch { }
            });

            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int total = 0;
            while (true)
            {
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                }
                catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                catch (IOException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }

                if (read <= 0) break;
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException($"fal response exceeded maximum allowed size ({maxBytes} bytes).");
                ms.Write(buffer, 0, read);
            }

            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }

        public async Task<string> UploadFileToCdnAsync(
            string apiKey, string fileName, byte[] bytes, string contentType,
            FalUploadPlatformHeaders platformHeaders, CancellationToken ct)
        {
            if (bytes is null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length == 0) throw new ArgumentException("fal upload bytes must be non-empty.", nameof(bytes));
            using var content = new ByteArrayContent(bytes);
            return await UploadContentAsync(apiKey, fileName, content, contentType, platformHeaders, ct).ConfigureAwait(false);
        }

        internal async Task<string> UploadStreamToCdnAsync(
            string apiKey, string fileName, Stream stream, string contentType,
            FalUploadPlatformHeaders platformHeaders, CancellationToken ct)
        {
            using var content = new StreamContent(stream);
            content.Headers.ContentLength = stream.Length;
            return await UploadContentAsync(apiKey, fileName, content, contentType, platformHeaders, ct).ConfigureAwait(false);
        }

        private async Task<string> UploadContentAsync(
            string apiKey,
            string fileName,
            HttpContent content,
            string contentType,
            FalUploadPlatformHeaders platformHeaders,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new ArgumentException("fal API key must be non-empty.", nameof(apiKey));
            if (!IsSafeFileName(fileName))
                throw new ArgumentException("fal upload file name must be a safe file name.", nameof(fileName));

            if (string.IsNullOrWhiteSpace(contentType))
                throw new ArgumentException("fal upload content type must be non-empty.", nameof(contentType));
            if (!MediaTypeHeaderValue.TryParse(contentType, out var parsedContentType))
                throw new ArgumentException("fal upload content type must be valid.", nameof(contentType));
            if (!platformHeaders.IsSpecified)
                throw new ArgumentNullException(nameof(platformHeaders));

            var initiateBody = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["content_type"] = contentType,
                ["file_name"] = fileName,
            });

            using var initiateRequest = new HttpRequestMessage(HttpMethod.Post, UploadInitiateUrl);
            initiateRequest.Headers.Authorization = new AuthenticationHeaderValue("Key", apiKey);
            initiateRequest.Headers.TryAddWithoutValidation(
                "X-Fal-Object-Lifecycle",
                LifecycleJson(platformHeaders.ObjectLifecycleSeconds));
            initiateRequest.Content = new StringContent(initiateBody, Encoding.UTF8, "application/json");

            using var initiateResponse = await SendUploadRequestAsync(
                initiateRequest,
                "fal upload initiate request failed.",
                ct).ConfigureAwait(false);
            var initiateResponseBody = initiateResponse.Content is null
                ? string.Empty
                : await initiateResponse.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!initiateResponse.IsSuccessStatusCode)
                throw new FalApiException(
                    $"fal upload initiate request failed with status {(int)initiateResponse.StatusCode}.", (int)initiateResponse.StatusCode, authenticatedRequest: true);

            var uploadInfo = ParseUploadInitiateResponse(initiateResponseBody);

            using var uploadRequest = new HttpRequestMessage(HttpMethod.Put, uploadInfo.UploadUrl);
            uploadRequest.Content = content;
            uploadRequest.Content.Headers.ContentType = parsedContentType;

            using var uploadResponse = await SendUploadRequestAsync(
                uploadRequest,
                "fal CDN upload failed.",
                ct).ConfigureAwait(false);

            if (!uploadResponse.IsSuccessStatusCode)
                throw new FalApiException(
                    $"fal CDN upload failed with status {(int)uploadResponse.StatusCode}.", (int)uploadResponse.StatusCode);

            return uploadInfo.FileUrl.ToString();
        }

        private async Task<HttpResponseMessage> SendUploadRequestAsync(
            HttpRequestMessage request,
            string failureMessage,
            CancellationToken ct)
        {
            try
            {
                return await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                throw new FalApiException(failureMessage);
            }
            catch (TaskCanceledException)
            {
                throw new FalApiException(failureMessage);
            }
        }

        private static void ApplyJsonPlatformHeaders(
            HttpRequestMessage request,
            FalJsonPlatformHeaders platformHeaders)
        {
            if (!platformHeaders.IsSpecified)
                throw new ArgumentNullException(nameof(platformHeaders));

            request.Headers.TryAddWithoutValidation(
                "X-Fal-Object-Lifecycle-Preference",
                LifecycleJson(platformHeaders.ObjectLifecyclePreferenceSeconds));
            request.Headers.TryAddWithoutValidation(
                "X-Fal-Store-IO",
                platformHeaders.DisableStoreIo ? "0" : "1");
            request.Headers.TryAddWithoutValidation(
                "X-Fal-No-Retry",
                platformHeaders.DisableFalRetry ? "1" : "0");
        }

        private static (Uri UploadUrl, Uri FileUrl) ParseUploadInitiateResponse(string body)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("upload_url", out var uploadUrlElement) ||
                    !doc.RootElement.TryGetProperty("file_url", out var fileUrlElement))
                {
                    throw InvalidInitiateResponse();
                }

                var uploadUrlText = uploadUrlElement.GetString();
                var fileUrlText = fileUrlElement.GetString();
                if (!Uri.TryCreate(uploadUrlText, UriKind.Absolute, out var uploadUrl) ||
                    uploadUrl.Scheme != Uri.UriSchemeHttps ||
                    !Uri.TryCreate(fileUrlText, UriKind.Absolute, out var fileUrl) ||
                    !IsFalCdnFileUrl(fileUrl))
                {
                    throw InvalidInitiateResponse();
                }

                return (uploadUrl, fileUrl);
            }
            catch (JsonException)
            {
                throw InvalidInitiateResponse();
            }
            catch (InvalidOperationException)
            {
                throw InvalidInitiateResponse();
            }
        }

        private static FalApiException InvalidInitiateResponse() =>
            new("fal upload initiate returned an invalid response.");

        private static string LifecycleJson(int seconds) =>
            $"{{\"expiration_duration_seconds\":{seconds}}}";

        private static bool IsSafeFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return false;
            if (fileName == "." || fileName == "..")
                return false;
            if (fileName.Contains("/") || fileName.Contains("\\"))
                return false;
            if (Uri.TryCreate(fileName, UriKind.Absolute, out _))
                return false;

            return true;
        }

        private static bool IsFalCdnFileUrl(Uri url) =>
            url.Scheme == Uri.UriSchemeHttps &&
            url.Host.StartsWith("v3", StringComparison.OrdinalIgnoreCase) &&
            url.Host.EndsWith(".fal.media", StringComparison.OrdinalIgnoreCase) &&
            url.AbsolutePath.StartsWith("/files/", StringComparison.Ordinal);

        private static bool IsAllowedFalHost(string host) =>
            string.Equals(host, "fal.run", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".fal.run", StringComparison.OrdinalIgnoreCase);

        private static IReadOnlyDictionary<string, IReadOnlyList<string>> CopyHeaders(
            HttpResponseMessage response)
        {
            var headers = new Dictionary<string, IReadOnlyList<string>>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var header in response.Headers)
                headers[header.Key] = new ReadOnlyCollection<string>(
                    new List<string>(header.Value));

            if (response.Content is not null)
            {
                foreach (var header in response.Content.Headers)
                    headers[header.Key] = new ReadOnlyCollection<string>(
                        new List<string>(header.Value));
            }

            return new ReadOnlyDictionary<string, IReadOnlyList<string>>(headers);
        }
    }
}
