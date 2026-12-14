using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image
{
    internal delegate ImageArtifactFetchRequest ImageArtifactRequestFactory(ResultArtifact artifact);

    internal sealed class ImageArtifactFetchRequest
    {
        private ImageArtifactFetchRequest(HttpRequestMessage? request, GenerationError? error)
        {
            Request = request;
            Error = error;
        }

        public HttpRequestMessage? Request { get; }
        public GenerationError? Error { get; }

        public static ImageArtifactFetchRequest Created(HttpRequestMessage request)
        {
            if (request is null) throw new ArgumentNullException(nameof(request));
            return new ImageArtifactFetchRequest(request, error: null);
        }

        public static ImageArtifactFetchRequest Failed(GenerationError error)
        {
            if (error is null) throw new ArgumentNullException(nameof(error));
            return new ImageArtifactFetchRequest(request: null, error);
        }
    }

    internal sealed class ImageArtifactMaterializer
    {
        internal const long MaxGeneratedImageBytes = 25L * 1024 * 1024;
        internal const long MaxConfiguredImageBytes = 150L * 1024 * 1024;
        internal const int MaxConfiguredRedirectHops = 3;
        internal static readonly TimeSpan ConfiguredDownloadTimeout = TimeSpan.FromMinutes(5);

        private readonly HttpClient _httpClient;
        private readonly HttpClient _configuredHttpClient;

        public ImageArtifactMaterializer()
        {
            _httpClient = new HttpClient();
            _configuredHttpClient = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        internal ImageArtifactMaterializer(HttpMessageHandler handler)
        {
            if (handler is null) throw new ArgumentNullException(nameof(handler));

            _httpClient = new HttpClient(handler);
            _configuredHttpClient = new HttpClient(handler)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }

        public Task<ImageArtifactMaterializationResult> MaterializeAsync(
            ResultArtifact artifact,
            CancellationToken cancellationToken) =>
            MaterializeAsync(artifact, cancellationToken, requestFactory: null);

        public async Task<ImageArtifactMaterializationResult> MaterializeAsync(
            ResultArtifact artifact,
            CancellationToken cancellationToken,
            ImageArtifactRequestFactory? requestFactory)
        {
            if (artifact is null) throw new ArgumentNullException(nameof(artifact));

            if (artifact.Body is InlineArtifactBody inline)
            {
                if (inline.Bytes.LongLength > MaxGeneratedImageBytes)
                {
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Inline image artifact exceeded the maximum allowed size."));
                }

                return ImageArtifactMaterializationResult.Ok(
                    inline.Bytes,
                    artifact.DeclaredMimeType!);
            }

            if (artifact.Body is not RemoteArtifactBody remote)
                return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                    "Image artifact body type is unsupported."));

            try
            {
                var fetchRequest = CreateRequest(artifact, remote, requestFactory);
                if (fetchRequest.Error is not null)
                    return ImageArtifactMaterializationResult.Fail(fetchRequest.Error);

                if (fetchRequest.Request is null)
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Image artifact request factory did not return a request."));

                using var request = fetchRequest.Request;
                using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return ImageArtifactMaterializationResult.Fail(
                        new GenerationError(
                            GenerationErrorCode.DependencyUnavailable,
                            $"Remote image artifact fetch failed with HTTP {(int)response.StatusCode}.",
                            IsRetryableStatus(response.StatusCode)));
                }

                var contentLength = response.Content?.Headers.ContentLength;
                if (contentLength > MaxGeneratedImageBytes)
                {
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Remote image artifact exceeded the maximum allowed size."));
                }

                if (response.Content is null)
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Remote image artifact response was empty."));

                var mimeType = ResolveMimeType(
                    artifact.DeclaredMimeType,
                    response.Content.Headers.ContentType?.MediaType);

                using var stream = await response.Content.ReadAsStreamAsync()
                    .ConfigureAwait(false);

                var bytes = await CappedStreamReader.ReadCappedAsync(
                        stream, MaxGeneratedImageBytes, cancellationToken)
                    .ConfigureAwait(false);
                if (bytes is null)
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Remote image artifact exceeded the maximum allowed size."));

                if (bytes.Length == 0)
                    return ImageArtifactMaterializationResult.Fail(ExecutionFailed(
                        "Remote image artifact response was empty."));

                return ImageArtifactMaterializationResult.Ok(bytes, mimeType);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return ImageArtifactMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.Interrupted,
                        "Remote image artifact fetch was cancelled.",
                        Retryable: false));
            }
            catch (TaskCanceledException)
            {
                return ImageArtifactMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch timed out.",
                        Retryable: true));
            }
            catch (HttpRequestException)
            {
                return ImageArtifactMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch failed due to a transport error.",
                        Retryable: true));
            }
            catch (IOException)
            {
                return ImageArtifactMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch failed while reading the response stream.",
                        Retryable: true));
            }
        }

        public async Task<ImageArtifactFileMaterializationResult> MaterializeConfiguredToFileAsync(
            ResultArtifact artifact,
            string destinationPath,
            long maxBytes,
            CancellationToken cancellationToken,
            TimeSpan? downloadTimeout = null)
        {
            if (artifact is null) throw new ArgumentNullException(nameof(artifact));
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("Destination path is required.", nameof(destinationPath));
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));

            if (artifact.Body is InlineArtifactBody inline)
            {
                if (inline.Bytes.LongLength > maxBytes)
                    return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                        "Inline image exceeded the maximum allowed size."));
                var mime = ImageMimeDetector.Detect(inline.Bytes);
                if (!ImageMimeDetector.IsPngJpegOrWebp(mime) || mime != artifact.DeclaredMimeType)
                    return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                        "Inline image data does not match its declared format."));
                using var output = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    81920, useAsync: true);
                await output.WriteAsync(inline.Bytes, 0, inline.Bytes.Length, cancellationToken).ConfigureAwait(false);
                return ImageArtifactFileMaterializationResult.Ok(destinationPath, inline.Bytes.LongLength, mime);
            }
            if (artifact.Body is not RemoteArtifactBody remote)
                return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                    "Configured image artifact body type is unsupported."));

            var currentUri = remote.Url;
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCts.CancelAfter(downloadTimeout ?? ConfiguredDownloadTimeout);
            var downloadCt = downloadCts.Token;

            try
            {
                HttpResponseMessage? response = null;
                try
                {
                    for (int hop = 0; hop <= MaxConfiguredRedirectHops; hop++)
                    {
                        if (!FalPayloadMapper.IsAllowedFalResultUrl(currentUri))
                        {
                            return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                                "Configured image artifact URL origin is not permitted."));
                        }

                        using var request = new HttpRequestMessage(HttpMethod.Get, currentUri);
                        response = await _configuredHttpClient.SendAsync(
                                request, HttpCompletionOption.ResponseHeadersRead, downloadCt)
                            .ConfigureAwait(false);

                        int status = (int)response.StatusCode;
                        if (status is 301 or 302 or 303 or 307 or 308)
                        {
                            var location = response.Headers.Location;
                            response.Dispose();
                            response = null;
                            if (location is null)
                            {
                                return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                                    "Configured image redirect response omitted Location header."));
                            }

                            var nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                            if (!FalPayloadMapper.IsAllowedFalResultUrl(nextUri))
                            {
                                return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                                    "Configured image redirect destination is not permitted."));
                            }

                            if (hop == MaxConfiguredRedirectHops)
                            {
                                return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                                    "Configured image download exceeded maximum redirects."));
                            }

                            currentUri = nextUri;
                            continue;
                        }

                        break;
                    }

                    if (response is null)
                    {
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            "Configured image download failed before receiving a response."));
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        return ImageArtifactFileMaterializationResult.Fail(
                            new GenerationError(
                                GenerationErrorCode.DependencyUnavailable,
                                $"Remote image artifact fetch failed with HTTP {(int)response.StatusCode}.",
                                IsRetryableStatus(response.StatusCode)));
                    }

                    if (response.Content?.Headers.ContentLength is long contentLength && contentLength > maxBytes)
                    {
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            "Remote image artifact exceeded the maximum allowed size."));
                    }

                    if (response.Content is null)
                    {
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            "Remote image artifact response was empty."));
                    }

                    var dir = Path.GetDirectoryName(destinationPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    long totalRead = 0;
                    bool exceededLimit = false;
                    using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (downloadCt.Register(() =>
                    {
                        try { stream.Dispose(); } catch { }
                        try { response.Dispose(); } catch { }
                    }))
                    using (var output = new FileStream(
                        destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        var buffer = new byte[81920];
                        while (true)
                        {
                            int read;
                            try
                            {
                                read = await stream.ReadAsync(buffer, 0, buffer.Length, downloadCt)
                                    .ConfigureAwait(false);
                            }
                            catch (ObjectDisposedException) when (downloadCt.IsCancellationRequested)
                            {
                                throw new OperationCanceledException(downloadCt);
                            }
                            catch (IOException) when (downloadCt.IsCancellationRequested)
                            {
                                throw new OperationCanceledException(downloadCt);
                            }

                            if (read <= 0) break;
                            totalRead += read;
                            if (totalRead > maxBytes)
                            {
                                exceededLimit = true;
                                break;
                            }
                            await output.WriteAsync(buffer, 0, read, downloadCt).ConfigureAwait(false);
                        }
                        if (!exceededLimit)
                            await output.FlushAsync(downloadCt).ConfigureAwait(false);
                    }

                    if (exceededLimit)
                    {
                        TryDeleteFileQuietly(destinationPath);
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            "Remote image artifact exceeded the maximum allowed size."));
                    }

                    if (totalRead == 0)
                    {
                        TryDeleteFileQuietly(destinationPath);
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            "Remote image artifact response was empty."));
                    }

                    var header = new byte[(int)Math.Min(64, totalRead)];
                    using (var sniffStream = new FileStream(
                        destinationPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        int offset = 0;
                        while (offset < header.Length)
                        {
                            int n = sniffStream.Read(header, offset, header.Length - offset);
                            if (n <= 0) break;
                            offset += n;
                        }
                    }

                    var detectedMime = ImageMimeDetector.Detect(header, destinationPath);
                    if (detectedMime is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
                    {
                        TryDeleteFileQuietly(destinationPath);
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            $"Downloaded image bytes had unsupported MIME type '{detectedMime}'."));
                    }

                    var normalizedDeclared = NormalizeMime(artifact.DeclaredMimeType)
                        ?? NormalizeMime(response.Content.Headers.ContentType?.MediaType);
                    if (normalizedDeclared != null
                        && normalizedDeclared != "application/octet-stream"
                        && !string.Equals(normalizedDeclared, detectedMime, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFileQuietly(destinationPath);
                        return ImageArtifactFileMaterializationResult.Fail(ExecutionFailed(
                            $"Downloaded image bytes ({detectedMime}) did not match declared MIME ({normalizedDeclared})."));
                    }

                    return ImageArtifactFileMaterializationResult.Ok(destinationPath, totalRead, detectedMime);
                }
                finally
                {
                    response?.Dispose();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFileQuietly(destinationPath);
                return ImageArtifactFileMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.Interrupted,
                        "Remote image artifact fetch was cancelled.",
                        Retryable: false));
            }
            catch (OperationCanceledException)
            {
                TryDeleteFileQuietly(destinationPath);
                return ImageArtifactFileMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch timed out.",
                        Retryable: true));
            }
            catch (HttpRequestException)
            {
                TryDeleteFileQuietly(destinationPath);
                return ImageArtifactFileMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch failed due to a transport error.",
                        Retryable: true));
            }
            catch (IOException)
            {
                TryDeleteFileQuietly(destinationPath);
                return ImageArtifactFileMaterializationResult.Fail(
                    new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "Remote image artifact fetch failed while reading or writing the response stream.",
                        Retryable: true));
            }
        }

        private static string? NormalizeMime(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var normalized = raw!.Split(';')[0].Trim().ToLowerInvariant();
            return normalized.Length == 0 ? null : normalized;
        }

        private static void TryDeleteFileQuietly(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static ImageArtifactFetchRequest CreateRequest(
            ResultArtifact artifact,
            RemoteArtifactBody remote,
            ImageArtifactRequestFactory? requestFactory)
        {
            if (requestFactory is null)
                return ImageArtifactFetchRequest.Created(
                    new HttpRequestMessage(HttpMethod.Get, remote.Url));

            return requestFactory(artifact)
                ?? ImageArtifactFetchRequest.Failed(ExecutionFailed(
                    "Image artifact request factory did not return a request."));
        }

        private static string ResolveMimeType(
            string? declaredMimeType,
            string? responseMimeType)
        {
            if (!string.IsNullOrWhiteSpace(declaredMimeType))
                return declaredMimeType!;

            if (!string.IsNullOrWhiteSpace(responseMimeType))
                return responseMimeType!;

            return "image/png";
        }

        private static bool IsRetryableStatus(HttpStatusCode statusCode)
        {
            var status = (int)statusCode;
            return status >= 500 && status <= 599;
        }

        private static GenerationError ExecutionFailed(string message) =>
            new GenerationError(
                GenerationErrorCode.ExecutionFailed,
                message,
                Retryable: false);
    }

    internal sealed class ImageArtifactMaterializationResult
    {
        private ImageArtifactMaterializationResult(
            bool success,
            byte[]? bytes,
            string? mimeType,
            GenerationError? error)
        {
            Success = success;
            Bytes = bytes;
            MimeType = mimeType;
            Error = error;
        }

        public bool Success { get; }
        public byte[]? Bytes { get; }
        public string? MimeType { get; }
        public GenerationError? Error { get; }

        public static ImageArtifactMaterializationResult Ok(
            byte[] bytes,
            string mimeType) =>
            new ImageArtifactMaterializationResult(
                success: true,
                bytes: bytes,
                mimeType: mimeType,
                error: null);

        public static ImageArtifactMaterializationResult Fail(
            GenerationError error) =>
            new ImageArtifactMaterializationResult(
                success: false,
                bytes: null,
                mimeType: null,
                error: error);
    }

    internal sealed class ImageArtifactFileMaterializationResult
    {
        private ImageArtifactFileMaterializationResult(
            bool success,
            string? filePath,
            long byteLength,
            string? mimeType,
            GenerationError? error)
        {
            Success = success;
            FilePath = filePath;
            ByteLength = byteLength;
            MimeType = mimeType;
            Error = error;
        }

        public bool Success { get; }
        public string? FilePath { get; }
        public long ByteLength { get; }
        public string? MimeType { get; }
        public GenerationError? Error { get; }

        public static ImageArtifactFileMaterializationResult Ok(
            string filePath,
            long byteLength,
            string mimeType) =>
            new ImageArtifactFileMaterializationResult(
                success: true,
                filePath: filePath,
                byteLength: byteLength,
                mimeType: mimeType,
                error: null);

        public static ImageArtifactFileMaterializationResult Fail(
            GenerationError error) =>
            new ImageArtifactFileMaterializationResult(
                success: false,
                filePath: null,
                byteLength: 0,
                mimeType: null,
                error: error);
    }
}
