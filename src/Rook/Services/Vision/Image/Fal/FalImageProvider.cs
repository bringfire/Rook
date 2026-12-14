using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image.Fal
{
    public sealed class FalImageProvider : IModelAwareImageProvider, IImageDispatchAwareProvider
    {
        private const int SourceMediaExpirationSeconds = 3600;
        private static readonly Uri FluxSchnellEndpoint =
            new("https://fal.run/fal-ai/flux/schnell");
        private static readonly Uri GptImage2EditQueueEndpoint =
            new("https://queue.fal.run/openai/gpt-image-2/edit");
        private const string GptImage2EditLifecycleRouteBase =
            "https://queue.fal.run/openai/gpt-image-2/requests";
        private const string GptImage2EditCancelHttpMethod = "PUT";

        private readonly Func<string?> _apiKeyProvider;
        private readonly FalApiClient _client;

        public FalImageProvider(Func<string?> apiKeyProvider, FalApiClient? client = null)
        {
            _apiKeyProvider = apiKeyProvider
                ?? throw new ArgumentNullException(nameof(apiKeyProvider));
            _client = client ?? new FalApiClient();
        }

        public string ProviderName => FalImageCapabilities.ProviderName;

        public Task<ProviderSubmitOutcome> SubmitAsync(
            ImageGenerationRequest request,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> media,
            CancellationToken ct) =>
            SubmitAsync(request, media, _ => Task.FromResult<GenerationError?>(null), () => { }, ct);

        public async Task<ProviderSubmitOutcome> SubmitAsync(
            ImageGenerationRequest request, IReadOnlyDictionary<MediaRef, ResolvedMedia> media,
            Func<CancellationToken, Task<GenerationError?>> generationDispatchPreparing,
            Action generationDispatchStarting, CancellationToken ct)
        {
            if (request is null)
                return FailedSubmit(
                    GenerationErrorCode.InvalidRequest,
                    "Request is null.",
                    "request");

            if (request.Options is not FalImageOptions)
                return FailedSubmit(
                    GenerationErrorCode.InvalidRequest,
                    $"fal image provider requires {nameof(FalImageOptions)}; got " +
                    $"{request.Options?.GetType().Name ?? "null"}.",
                    "options");

            if (ImageRoutingCodec.IsFalModel(request.Model))
                return await SubmitNanoBananaAsync(request, media, generationDispatchPreparing, generationDispatchStarting, ct)
                    .ConfigureAwait(false);

            var isGptImage2Edit = string.Equals(
                request.Model,
                FalImageCapabilities.GptImage2Edit,
                StringComparison.Ordinal);
            var isFluxSchnell = string.Equals(
                request.Model,
                FalImageCapabilities.FluxSchnell,
                StringComparison.Ordinal);
            if (!isGptImage2Edit && !isFluxSchnell)
            {
                return FailedSubmit(
                    GenerationErrorCode.InvalidRequest,
                    $"fal image provider does not support model '{request.Model}'.",
                    "model");
            }

            FalGptImage2EditSourcePayload? gptSourcePayload = null;
            if (isGptImage2Edit)
            {
                var source = FalGptImage2EditSourcePayload.FromResolvedMedia(media);
                if (source.Error is not null)
                    return new FailedSubmitOutcome(source.Error);
                gptSourcePayload = source.Payload;
            }

            var apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return FailedSubmit(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal API key is not configured. Set it via the Vision settings " +
                    "before calling /vision/generate.");
            }

            string bodyJson;
            Uri endpoint;
            try
            {
                if (isGptImage2Edit)
                {
                    var upload = await TryUploadGptImage2SourceAsync(
                        apiKey!,
                        gptSourcePayload!,
                        ct).ConfigureAwait(false);
                    if (upload.Error is not null)
                        return new FailedSubmitOutcome(upload.Error);

                    bodyJson = BuildGptImage2EditRequestJson(
                        request,
                        upload.Url);
                    endpoint = GptImage2EditQueueEndpoint;
                }
                else
                {
                    bodyJson = BuildRequestJson(request);
                    endpoint = FluxSchnellEndpoint;
                }
            }
            catch (ArgumentException)
            {
                return FailedSubmit(
                    GenerationErrorCode.InvalidRequest,
                    "fal image request has an unsupported aspect ratio.",
                    "aspect_ratio");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return FailedSubmit(
                    GenerationErrorCode.Interrupted,
                    "Request cancelled (bridge timeout).");
            }

            FalHttpResponse response;
            try
            {
                response = await _client.PostJsonAsync(apiKey!, endpoint, bodyJson, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return FailedSubmit(
                    GenerationErrorCode.Interrupted,
                    "Request cancelled (bridge timeout).");
            }
            catch (TaskCanceledException)
            {
                return FailedSubmit(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal image request timed out. Try again.",
                    retryable: true);
            }
            catch (HttpRequestException)
            {
                return FailedSubmit(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal image request failed due to a transport error.",
                    retryable: true);
            }

            if (!response.IsSuccessStatusCode)
                return new FailedSubmitOutcome(FalErrorMapper.MapHttpFailure(response));

            if (isGptImage2Edit)
            {
                return ParseGptImage2EditSubmit(response.Body);
            }

            return ParseSuccess(response.Body);
        }

        private async Task<ProviderSubmitOutcome> SubmitNanoBananaAsync(
            ImageGenerationRequest request, IReadOnlyDictionary<MediaRef, ResolvedMedia> media,
            Func<CancellationToken, Task<GenerationError?>> preparing, Action starting, CancellationToken ct)
        {
            var validation = new FalImageOptionsCodec().Validate(request, request.Options,
                FalImageCapabilities.Models[request.Model]);
            if (!validation.Success)
                return FailedSubmit(GenerationErrorCode.InvalidRequest, validation.Message!, validation.Field);
            var key = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(key))
                return new FailedSubmitOutcome(new GenerationError(GenerationErrorCode.DependencyUnavailable,
                    "fal API key is not configured.", false, ProviderErrorCode: ImageCredentialErrors.FalMissing));
            string payload;
            try
            {
                var ordered = FalNanoBananaPayload.OrderedInputs(request, media);
                // Keep small requests inline. For larger bundles upload each unique
                // input once and preserve repeated references in the provider payload.
                if (ordered.Sum(k => media[k].Bytes.LongLength) > 10L * 1024 * 1024)
                {
                    var urls = new Dictionary<MediaRef, string>();
                    foreach (var input in ordered.Distinct())
                    {
                        ct.ThrowIfCancellationRequested();
                        var source = media[input];
                        urls[input] = await _client.UploadFileToCdnAsync(key!,
                            $"rook-source-{Guid.NewGuid():N}.{ExtensionForMime(source.MimeType)}",
                            source.Bytes, source.MimeType, FalUploadPlatformHeaders.ForSourceUpload(SourceMediaExpirationSeconds),
                            ct).ConfigureAwait(false);
                    }
                    payload = FalNanoBananaPayload.Encode(request, ordered.Select(k => urls[k]));
                }
                else payload = FalNanoBananaPayload.Encode(request, media);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            { return FailedSubmit(GenerationErrorCode.Interrupted, "Image execution stopped."); }
            catch (FalApiException ex) when (ex.AuthenticatedRequest && ex.StatusCode == 401)
            { return new FailedSubmitOutcome(new GenerationError(GenerationErrorCode.DependencyUnavailable,
                "fal.ai rejected its API key.", false, ProviderErrorCode: ImageCredentialErrors.FalRejected)); }
            catch (Exception ex) when (ex is FalApiException or HttpRequestException or TaskCanceledException)
            { return FailedSubmit(GenerationErrorCode.DependencyUnavailable, "fal source upload failed. No generation was submitted.", retryable: true); }
            catch (ArgumentException ex) { return FailedSubmit(GenerationErrorCode.InvalidRequest, ex.Message, ex.ParamName); }
            try
            {
                ct.ThrowIfCancellationRequested();
                var denied = await preparing(ct).ConfigureAwait(false);
                if (denied != null) return new FailedSubmitOutcome(denied);
                ct.ThrowIfCancellationRequested();
                starting();
                var response = await _client.PostJsonAsync(key!, new Uri("https://fal.run/" +
                    FalNanoBananaPayload.EndpointId(request.Model, media.Count != 0)), payload, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var error = FalErrorMapper.MapHttpFailure(response);
                    return new FailedSubmitOutcome(error with
                    {
                        ProviderErrorCode = response.StatusCode == 401
                            ? ImageCredentialErrors.FalRejected
                            : ImageCredentialErrors.IsReserved(error.ProviderErrorCode) ? "upstream." + error.ProviderErrorCode : error.ProviderErrorCode
                    });
                }
                try
                {
                    var root = JsonNode.Parse(response.Body) as JsonObject;
                    if (root?["images"] is not JsonArray images || images.Count != 1 ||
                        images[0] is not JsonObject image || !TryGetString(image["url"], out var url) ||
                        !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                        !string.IsNullOrEmpty(uri.UserInfo))
                        return SyncFailed(GenerationErrorCode.ExecutionFailed, "fal response must contain exactly one HTTPS image.", "images");
                }
                catch (JsonException) { return SyncFailed(GenerationErrorCode.ExecutionFailed, "fal response was not valid JSON."); }
                return ParseSuccess(response.Body);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            { return FailedSubmit(GenerationErrorCode.Interrupted, "Image execution stopped."); }
            catch (TaskCanceledException)
            { return FailedSubmit(GenerationErrorCode.DependencyUnavailable, "fal image request timed out.", retryable: true); }
            catch (HttpRequestException)
            { return FailedSubmit(GenerationErrorCode.DependencyUnavailable, "fal image transport failed.", retryable: true); }
        }

        public Task<ProviderStatusOutcome> GetStatusAsync(
            ProviderJobHandle handle,
            CancellationToken ct) =>
            throw new InvalidOperationException("fal sync image provider has no status step.");

        public Task<ProviderCancelOutcome> CancelAsync(
            ProviderJobHandle handle,
            CancellationToken ct) =>
            throw new InvalidOperationException("fal sync image provider has no cancel step.");

        public Task<ProviderResultOutcome> FetchResultAsync(
            ProviderJobHandle handle,
            CancellationToken ct) =>
            throw new InvalidOperationException("fal sync image provider has no fetch step.");

        public Task<ProviderStatusOutcome> GetStatusAsync(
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (!string.Equals(
                    modelId,
                    FalImageCapabilities.GptImage2Edit,
                    StringComparison.Ordinal))
            {
                return Task.FromResult<ProviderStatusOutcome>(FailedStatus(
                    GenerationErrorCode.InvalidRequest,
                    $"fal image provider does not support async status for model '{modelId}'.",
                    "model"));
            }

            return GetGptImage2EditStatusAsync(handle, ct);
        }

        public Task<ProviderCancelOutcome> CancelAsync(
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (!string.Equals(
                    modelId,
                    FalImageCapabilities.GptImage2Edit,
                    StringComparison.Ordinal))
            {
                return Task.FromResult<ProviderCancelOutcome>(FailedCancel(
                    GenerationErrorCode.InvalidRequest,
                    $"fal image provider does not support async cancel for model '{modelId}'.",
                    "model"));
            }

            return CancelGptImage2EditAsync(handle, ct);
        }

        public Task<ProviderResultOutcome> FetchResultAsync(
            string modelId,
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (!string.Equals(
                    modelId,
                    FalImageCapabilities.GptImage2Edit,
                    StringComparison.Ordinal))
            {
                return Task.FromResult<ProviderResultOutcome>(FailedResult(
                    GenerationErrorCode.InvalidRequest,
                    $"fal image provider does not support async result fetch for model '{modelId}'.",
                    "model"));
            }

            return FetchGptImage2EditResultAsync(handle, ct);
        }

        private static string BuildRequestJson(ImageGenerationRequest request)
        {
            var body = new JsonObject
            {
                ["prompt"] = request.Prompt,
                ["image_size"] = FalImageOptionsCodec.ToFalImageSize(request.AspectRatio),
                ["num_images"] = 1,
                ["enable_safety_checker"] = true,
                ["output_format"] = "jpeg",
                ["sync_mode"] = false,
            };

            return body.ToJsonString();
        }

        private static string BuildGptImage2EditRequestJson(
            ImageGenerationRequest request,
            string? sourceImageUrl)
        {
            if (string.IsNullOrWhiteSpace(sourceImageUrl))
                throw new InvalidOperationException(
                    "GPT Image 2 Edit source image URL was not prepared.");

            return new JsonObject
            {
                ["prompt"] = request.Prompt,
                ["image_urls"] = new JsonArray { sourceImageUrl },
                ["image_size"] = "auto",
                ["quality"] = "high",
                ["num_images"] = 1,
                ["output_format"] = "png",
            }.ToJsonString();
        }

        private async Task<(string? Url, GenerationError? Error)> TryUploadGptImage2SourceAsync(
            string apiKey,
            FalGptImage2EditSourcePayload sourcePayload,
            CancellationToken ct)
        {
            try
            {
                return (
                    await UploadGptImage2SourceAsync(
                        apiKey,
                        sourcePayload,
                        ct).ConfigureAwait(false),
                    null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (FalApiException)
            {
                return (null, GptImage2SourceUploadFailed());
            }
            catch (TaskCanceledException)
            {
                return (null, GptImage2SourceUploadFailed());
            }
        }

        private async Task<string> UploadGptImage2SourceAsync(
            string apiKey,
            FalGptImage2EditSourcePayload sourcePayload,
            CancellationToken ct)
        {
            try
            {
                return await UploadGptImage2SourceOnceAsync(
                    apiKey,
                    sourcePayload,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (FalApiException)
            {
                return await UploadGptImage2SourceOnceAsync(
                    apiKey,
                    sourcePayload,
                    ct).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return await UploadGptImage2SourceOnceAsync(
                    apiKey,
                    sourcePayload,
                    ct).ConfigureAwait(false);
            }
        }

        private Task<string> UploadGptImage2SourceOnceAsync(
            string apiKey,
            FalGptImage2EditSourcePayload sourcePayload,
            CancellationToken ct) =>
            _client.UploadFileToCdnAsync(
                apiKey,
                BuildGptImage2SourceFileName(sourcePayload.MimeType),
                sourcePayload.Bytes,
                sourcePayload.MimeType,
                FalUploadPlatformHeaders.ForSourceUpload(
                    SourceMediaExpirationSeconds),
                ct);

        private static string BuildGptImage2SourceFileName(string mimeType) =>
            $"gpt-image-2-source-{Guid.NewGuid():N}.{ExtensionForMime(mimeType)}";

        private static string ExtensionForMime(string mimeType) =>
            mimeType switch
            {
                "image/png" => "png",
                "image/jpeg" => "jpg",
                "image/webp" => "webp",
                _ => throw new ArgumentOutOfRangeException(nameof(mimeType)),
            };

        private static ProviderSubmitOutcome ParseGptImage2EditSubmit(
            string responseJson)
        {
            try
            {
                var root = JsonNode.Parse(responseJson) as JsonObject
                    ?? throw new JsonException();
                if (!TryGetString(root["request_id"], out var requestId)
                    || string.IsNullOrWhiteSpace(requestId))
                {
                    return FailedSubmit(
                        GenerationErrorCode.ExecutionFailed,
                        "fal submit response was missing request id.");
                }

                if (!IsSafeFalRequestId(requestId))
                {
                    return FailedSubmit(
                        GenerationErrorCode.ExecutionFailed,
                        "fal submit response contained an invalid request id.",
                        "provider_job_id");
                }

                return new QueuedSubmitOutcome(new ProviderJobHandle(requestId!));
            }
            catch (JsonException)
            {
                return FailedSubmit(
                    GenerationErrorCode.ExecutionFailed,
                    "fal submit response was not valid JSON.");
            }
        }

        private async Task<ProviderStatusOutcome> GetGptImage2EditStatusAsync(
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (handle is null)
                return FailedStatus(
                    GenerationErrorCode.InvalidRequest,
                    "ProviderJobHandle is required.",
                    nameof(handle));

            var apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
                return FailedStatus(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal API key is not configured.");

            FalHttpResponse response;
            try
            {
                response = await _client.GetAsync(
                    apiKey!,
                    GptImage2EditRequestUri(handle.ProviderJobId, "status"),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                return FailedStatus(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal status request timed out.",
                    retryable: true);
            }
            catch (HttpRequestException)
            {
                return FailedStatus(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal status request failed due to a transport error.",
                    retryable: true);
            }

            if (!response.IsSuccessStatusCode)
                return new FailedStatusOutcome(FalErrorMapper.MapHttpFailure(response));

            try
            {
                var root = JsonNode.Parse(response.Body);
                return root is null
                    ? FailedStatus(
                        GenerationErrorCode.ExecutionFailed,
                        "fal status response was empty.")
                    : FalLifecycleMapper.MapStatus(handle, root);
            }
            catch (JsonException)
            {
                return FailedStatus(
                    GenerationErrorCode.ExecutionFailed,
                    "fal status response was not valid JSON.");
            }
        }

        private async Task<ProviderCancelOutcome> CancelGptImage2EditAsync(
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (handle is null)
                return FailedCancel(
                    GenerationErrorCode.InvalidRequest,
                    "ProviderJobHandle is required.",
                    nameof(handle));

            var apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
                return FailedCancel(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal API key is not configured.");

            FalHttpResponse response;
            try
            {
                response = await _client.SendAsync(
                    apiKey!,
                    new HttpMethod(GptImage2EditCancelHttpMethod),
                    GptImage2EditRequestUri(handle.ProviderJobId, "cancel"),
                    bodyJson: null,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                return FailedCancel(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal cancel request timed out.",
                    retryable: true);
            }
            catch (HttpRequestException)
            {
                return FailedCancel(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal cancel request failed due to a transport error.",
                    retryable: true);
            }

            if (response.StatusCode == 202 || response.IsSuccessStatusCode)
                return new CanceledOutcome();

            if (response.StatusCode == 400)
                return new AlreadyTerminalOutcome(GenerationLifecycleState.Completed);

            return new FailedCancelOutcome(FalErrorMapper.MapHttpFailure(response));
        }

        private async Task<ProviderResultOutcome> FetchGptImage2EditResultAsync(
            ProviderJobHandle handle,
            CancellationToken ct)
        {
            if (handle is null)
                return FailedResult(
                    GenerationErrorCode.InvalidRequest,
                    "ProviderJobHandle is required.",
                    nameof(handle));

            var apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
                return FailedResult(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal API key is not configured.");

            FalHttpResponse response;
            try
            {
                response = await _client.GetAsync(
                    apiKey!,
                    GptImage2EditResultUri(handle.ProviderJobId),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                return FailedResult(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal result fetch timed out.",
                    retryable: true);
            }
            catch (HttpRequestException)
            {
                return FailedResult(
                    GenerationErrorCode.DependencyUnavailable,
                    "fal result fetch failed due to a transport error.",
                    retryable: true);
            }

            if (!response.IsSuccessStatusCode)
                return new FailedResultOutcome(FalErrorMapper.MapHttpFailure(response));

            return ParseGptImage2EditResult(response.Body);
        }

        private static ProviderResultOutcome ParseGptImage2EditResult(string body)
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(body) as JsonObject
                    ?? throw new JsonException();
            }
            catch (JsonException)
            {
                return FailedResult(
                    GenerationErrorCode.ExecutionFailed,
                    "fal result response was not valid JSON.");
            }

            if (root["images"] is not JsonArray images || images.Count != 1)
            {
                return FailedResult(
                    GenerationErrorCode.ExecutionFailed,
                    "fal result response must contain exactly one image.",
                    "images");
            }

            if (images[0] is not JsonObject firstImage)
            {
                return FailedResult(
                    GenerationErrorCode.ExecutionFailed,
                    "fal result image was not an object.",
                    "images");
            }

            if (!TryGetString(firstImage["url"], out var urlText)
                || !Uri.TryCreate(urlText, UriKind.Absolute, out var url)
                || (url.Scheme != Uri.UriSchemeHttp
                    && url.Scheme != Uri.UriSchemeHttps))
            {
                return FailedResult(
                    GenerationErrorCode.ExecutionFailed,
                    "fal result image URL was missing or invalid.",
                    "images.url");
            }

            var artifact = new ResultArtifact(
                Role: ImageMediaRoles.Image,
                Body: new RemoteArtifactBody(url),
                DeclaredMimeType:
                    TryGetString(firstImage["content_type"], out var contentType)
                        ? contentType
                        : null,
                ProviderMetadata: new Dictionary<string, JsonNode>());

            return new SuccessResultOutcome(
                new ProviderResultEnvelope(
                    new[] { artifact },
                    new Dictionary<string, JsonNode>()));
        }

        private static Uri GptImage2EditRequestUri(
            string requestId,
            string suffix) =>
            new(
                $"{GptImage2EditLifecycleRouteBase}/" +
                $"{Uri.EscapeDataString(requestId)}/{suffix}");

        private static Uri GptImage2EditResultUri(string requestId) =>
            new(
                $"{GptImage2EditLifecycleRouteBase}/" +
                $"{Uri.EscapeDataString(requestId)}");

        private static ProviderSubmitOutcome ParseSuccess(string responseJson)
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(responseJson);
            }
            catch (JsonException ex)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    $"fal response was not valid JSON: {ex.Message}");
            }

            if (root is not JsonObject rootObject)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response root was not a JSON object.");
            }

            var imagesNode = rootObject["images"];
            if (imagesNode is not JsonArray images)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response images was not an array.",
                    "images");
            }

            if (images.Count == 0)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response images was empty.",
                    "images");
            }

            if (images[0] is not JsonObject firstImage)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response images[0] was not an object.",
                    "images");
            }

            if (!TryGetString(firstImage["url"], out var urlText)
                || string.IsNullOrWhiteSpace(urlText)
                || !Uri.TryCreate(urlText, UriKind.Absolute, out var uri))
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response image url was missing or invalid.",
                    "images.url");
            }

            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "fal response image url must use http or https.",
                    "images.url");
            }

            var artifactMetadata = new Dictionary<string, JsonNode>
            {
                ["url"] = urlText!,
            };
            AddMetadata(firstImage, artifactMetadata, "width");
            AddMetadata(firstImage, artifactMetadata, "height");

            var declaredMimeType = TryGetString(firstImage["content_type"], out var contentType)
                && !string.IsNullOrWhiteSpace(contentType)
                    ? contentType
                    : null;

            var artifact = new ResultArtifact(
                Role: ImageMediaRoles.Image,
                Body: new RemoteArtifactBody(uri),
                DeclaredMimeType: declaredMimeType,
                ProviderMetadata: artifactMetadata);

            var envelopeMetadata = new Dictionary<string, JsonNode>();
            AddMetadata(rootObject, envelopeMetadata, "seed");
            AddMetadata(rootObject, envelopeMetadata, "prompt");
            AddMetadata(rootObject, envelopeMetadata, "timings");
            AddMetadata(rootObject, envelopeMetadata, "has_nsfw_concepts");

            return new SyncSubmitOutcome(
                new SuccessResultOutcome(
                    new ProviderResultEnvelope(
                        new[] { artifact },
                        envelopeMetadata)));
        }

        private static ProviderSubmitOutcome FailedSubmit(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new FailedSubmitOutcome(new GenerationError(
                Code: code,
                Message: message,
                Retryable: retryable,
                Field: field));

        private static GenerationError GptImage2SourceUploadFailed() =>
            new(
                Code: GenerationErrorCode.DependencyUnavailable,
                Message: "fal GPT Image 2 Edit source upload failed.",
                Retryable: true,
                Field: "input_image_path");

        private static ProviderSubmitOutcome SyncFailed(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new SyncSubmitOutcome(
                new FailedResultOutcome(new GenerationError(
                    Code: code,
                    Message: message,
                    Retryable: retryable,
                    Field: field)));

        private static ProviderStatusOutcome FailedStatus(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new FailedStatusOutcome(new GenerationError(
                Code: code,
                Message: message,
                Retryable: retryable,
                Field: field));

        private static ProviderCancelOutcome FailedCancel(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new FailedCancelOutcome(new GenerationError(
                Code: code,
                Message: message,
                Retryable: retryable,
                Field: field));

        private static ProviderResultOutcome FailedResult(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new FailedResultOutcome(new GenerationError(
                Code: code,
                Message: message,
                Retryable: retryable,
                Field: field));

        private static void AddMetadata(
            JsonObject source,
            IDictionary<string, JsonNode> metadata,
            string key)
        {
            var node = source[key]?.DeepClone();
            if (node is not null)
                metadata[key] = node;
        }

        private static bool TryGetString(JsonNode? node, out string? value)
        {
            value = null;
            if (node is null) return false;
            try
            {
                value = node.GetValue<string>();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSafeFalRequestId(string? requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId))
                return false;
            if (!string.Equals(requestId, requestId!.Trim(), StringComparison.Ordinal))
                return false;
            if (requestId.Length > 128)
                return false;

            foreach (var ch in requestId)
            {
                if ((ch >= 'a' && ch <= 'z')
                    || (ch >= 'A' && ch <= 'Z')
                    || (ch >= '0' && ch <= '9')
                    || ch == '-'
                    || ch == '_')
                {
                    continue;
                }

                return false;
            }

            return true;
        }
    }
}
