using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image.Gemini
{
    public sealed class GeminiImageProvider : IImageProvider
    {
        private const string ApiKeyHeader = "x-goog-api-key";
        private const string BaseUrl =
            "https://generativelanguage.googleapis.com/v1beta/models";

        private readonly Func<string?> _apiKeyProvider;
        private readonly HttpClient _httpClient;

        public GeminiImageProvider(Func<string?> apiKeyProvider, HttpClient? httpClient = null)
        {
            _apiKeyProvider = apiKeyProvider ?? throw new ArgumentNullException(nameof(apiKeyProvider));
            _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        }

        public string ProviderName => GeminiImageCapabilities.ProviderName;

        public async Task<ProviderSubmitOutcome> SubmitAsync(
            ImageGenerationRequest request,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
            CancellationToken ct)
        {
            if (request is null)
                return Failed(GenerationErrorCode.InvalidRequest, "Request is null.", "request");

            if (request.Options is not GeminiImageOptions options)
                return Failed(
                    GenerationErrorCode.InvalidRequest,
                    $"Gemini image provider requires {nameof(GeminiImageOptions)}; got " +
                    $"{request.Options?.GetType().Name ?? "null"}.",
                    "options");

            var model = GeminiImageCapabilities.ResolveRetiredId(request.Model);
            if (!GeminiImageCapabilities.Models.TryGetValue(model, out var capability))
                return Failed(GenerationErrorCode.InvalidRequest, "Unknown Gemini image model.", "model");
            var validation = new GeminiImageOptionsCodec().Validate(request, options, capability);
            if (!validation.Success)
                return Failed(GenerationErrorCode.InvalidRequest, validation.Message!, validation.Field);

            bool interaction = GeminiImageCapabilities.IsNanoBanana3(model);
            bool layers = model == GeminiImageCapabilities.NanoBanana3Layers;
            if (layers && resolvedMedia.Count != 1)
                return Failed(GenerationErrorCode.InvalidRequest, "Layer decomposition requires one input image.", "media");
            if (interaction && !layers && string.IsNullOrWhiteSpace(request.Prompt))
                return Failed(GenerationErrorCode.InvalidRequest, "Enter an image prompt.", "prompt");
            if (interaction && request.ReferenceImages?.Any(r => !resolvedMedia.ContainsKey(r)) == true)
                return Failed(GenerationErrorCode.InvalidRequest, "A reference image is missing.", "reference_images");

            var apiKey = _apiKeyProvider();
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                return new FailedSubmitOutcome(new GenerationError(
                    GenerationErrorCode.DependencyUnavailable,
                    "Gemini API key is not configured. Set it via the Vision settings " +
                    "before calling /vision/generate.", false,
                    ProviderErrorCode: ImageCredentialErrors.GeminiMissing));
            }

            try
            {
                var url = interaction ? "https://generativelanguage.googleapis.com/v1beta/interactions"
                    : $"{BaseUrl}/{model}:generateContent";
                var bodyJson = interaction ? BuildInteraction(request, options, resolvedMedia, layers)
                    : BuildRequestJson(request, resolvedMedia);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
                };
                httpRequest.Headers.Add(ApiKeyHeader, apiKey);
                if (interaction) httpRequest.Headers.Add("Api-Revision", "2026-05-20");

                using var response = await _httpClient.SendAsync(httpRequest,
                    interaction ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct)
                    .ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500)
                    return UnknownSubmission($"Gemini returned HTTP {(int)response.StatusCode}.");
                if (interaction && response.IsSuccessStatusCode)
                {
                    using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    // Allow for base64 expansion and response metadata without a second UTF-16 copy.
                    const long responseLimit = Jobs.ImageJobManager.MaxConfiguredOutputAggregateBytes * 4 / 3 + 1024 * 1024;
                    var bytes = await CappedStreamReader.ReadCappedAsync(stream, responseLimit, ct).ConfigureAwait(false);
                    if (bytes == null) return SyncFailed(GenerationErrorCode.ExecutionFailed, "Gemini image response exceeded the size limit.");
                    return ParseInteraction(bytes, options, layers);
                }
                var responseJson = await response.Content.ReadAsStringAsync()
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                    return new FailedSubmitOutcome(MapProviderError(response.StatusCode, responseJson));

                return ParseSuccess(responseJson);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Failed(
                    GenerationErrorCode.Interrupted,
                    "Request cancelled (bridge timeout).");
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException)
            {
                return UnknownSubmission("The connection to Gemini ended before a result arrived.");
            }
        }

        private static FailedSubmitOutcome UnknownSubmission(string reason) =>
            new(new GenerationError(GenerationErrorCode.DependencyUnavailable,
                reason + " The request may have been billed. No job ID was returned for recovery and Rook did not resubmit.",
                false, ProviderErrorCode: "gemini_submission_unknown"), SubmissionDisposition.Unknown);

        public Task<ProviderStatusOutcome> GetStatusAsync(
            ProviderJobHandle handle, CancellationToken ct) =>
            throw new InvalidOperationException("Gemini image provider has no status step.");

        public Task<ProviderCancelOutcome> CancelAsync(
            ProviderJobHandle handle, CancellationToken ct) =>
            throw new InvalidOperationException("Gemini image provider has no cancel step.");

        public Task<ProviderResultOutcome> FetchResultAsync(
            ProviderJobHandle handle, CancellationToken ct) =>
            throw new InvalidOperationException("Gemini image provider has no fetch step.");

        internal static string BuildRequestJson(
            ImageGenerationRequest request,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia)
        {
            var parts = new List<object> { new { text = request.Prompt } };

            var referenceSet = new HashSet<MediaRef>();
            if (request.ReferenceImages is not null)
            {
                foreach (var mediaRef in request.ReferenceImages)
                {
                    referenceSet.Add(mediaRef);
                    if (resolvedMedia.TryGetValue(mediaRef, out var media))
                        parts.Add(InlineDataPart(media));
                }
            }

            foreach (var kvp in resolvedMedia)
            {
                if (!referenceSet.Contains(kvp.Key))
                    parts.Add(InlineDataPart(kvp.Value));
            }

            var requestDict = new Dictionary<string, object>
            {
                ["contents"] = new[]
                {
                    new Dictionary<string, object> { ["parts"] = parts },
                },
                ["generationConfig"] = new Dictionary<string, object>
                {
                    ["responseModalities"] = new[] { "IMAGE" },
                    ["imageConfig"] = BuildImageConfig(request.Resolution, request.AspectRatio),
                },
            };

            return JsonSerializer.Serialize(requestDict, new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            });
        }

        private static object InlineDataPart(ResolvedMedia media) =>
            new
            {
                inlineData = new
                {
                    mimeType = string.IsNullOrWhiteSpace(media.MimeType)
                        ? "image/png"
                        : media.MimeType,
                    data = Convert.ToBase64String(media.Bytes),
                },
            };

        private static Dictionary<string, object> BuildImageConfig(
            string resolution,
            string aspectRatio)
        {
            var imageConfig = new Dictionary<string, object>
            {
                ["imageSize"] = string.IsNullOrWhiteSpace(resolution)
                    ? "1K"
                    : resolution.ToUpperInvariant(),
            };

            if (!string.IsNullOrWhiteSpace(aspectRatio) && aspectRatio != "auto")
                imageConfig["aspectRatio"] = aspectRatio;

            return imageConfig;
        }

        // The Interactions API can force PNG for every layer, including the opaque base.
        // https://ai.google.dev/gemini-api/docs/image-generation#layer-decomposition
        private static string BuildInteraction(ImageGenerationRequest request, GeminiImageOptions options,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> media, bool layers)
        {
            var input = new List<object>();
            var references = request.ReferenceImages ?? Array.Empty<MediaRef>();
            foreach (var key in media.Keys.Except(references).Concat(references))
            {
                var source = media[key];
                input.Add(new { type = "image", mime_type = source.MimeType, data = Convert.ToBase64String(source.Bytes) });
            }
            var prompt = layers
                ? $"Decompose this image into exactly {options.LayerCount} separate full-canvas PNG layers in back-to-front order. " +
                  "Return an opaque inpainted background first, then isolated transparent foreground layers. " +
                  "Preserve pixel positions and scale so the layers align when stacked. " + request.Prompt
                : request.Prompt;
            input.Add(new { type = "text", text = prompt });
            var format = new Dictionary<string, object>
            {
                ["type"] = "image",
                ["mime_type"] = options.MimeType,
                ["image_size"] = string.IsNullOrWhiteSpace(request.Resolution) ? "1K" : request.Resolution.ToUpperInvariant()
            };
            if (!layers) format["background"] = options.Background ?? "auto";
            if (!string.IsNullOrWhiteSpace(request.AspectRatio) && request.AspectRatio != "auto")
                format["aspect_ratio"] = request.AspectRatio;
            return JsonSerializer.Serialize(new
            {
                model = GeminiImageCapabilities.NanoBanana3, store = false, input,
                generation_config = new { thinking_level = options.ThinkingLevel ?? (layers ? "high" : "medium") },
                response_format = format
            });
        }

        private static ProviderSubmitOutcome ParseInteraction(byte[] response, GeminiImageOptions options, bool layers)
        {
            var artifacts = new List<ResultArtifact>();
            int expected = layers ? options.LayerCount : 1;
            try
            {
                using var document = JsonDocument.Parse(response);
                foreach (var step in document.RootElement.GetProperty("steps").EnumerateArray())
                {
                    if (step.GetProperty("type").GetString() != "model_output") continue;
                    foreach (var block in step.GetProperty("content").EnumerateArray())
                    {
                        if (block.GetProperty("type").GetString() != "image") continue;
                        if (!block.GetProperty("data").TryGetBytesFromBase64(out var data) ||
                            data == null || ImageMimeDetector.Detect(data) != options.MimeType)
                            return SyncFailed(GenerationErrorCode.ExecutionFailed, $"Gemini did not return a valid {options.MimeType} image.");
                        var role = artifacts.Count == 0 ? ImageMediaRoles.Image : $"layer_{artifacts.Count}";
                        artifacts.Add(new ResultArtifact(role, new InlineArtifactBody(data), options.MimeType,
                            new Dictionary<string, JsonNode>()));
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                return SyncFailed(GenerationErrorCode.ExecutionFailed, "Gemini returned an incomplete image response.");
            }
            if (artifacts.Count != expected)
                return SyncFailed(GenerationErrorCode.ExecutionFailed,
                    $"Requested {expected} image output(s) but Gemini returned {artifacts.Count}.");
            return new SyncSubmitOutcome(new SuccessResultOutcome(
                new ProviderResultEnvelope(artifacts, new Dictionary<string, JsonNode>())));
        }

        private static ProviderSubmitOutcome ParseSuccess(string responseJson)
        {
            JsonNode? root;
            try { root = JsonNode.Parse(responseJson); }
            catch (JsonException ex)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    $"Gemini response was not valid JSON: {ex.Message}");
            }
            var rootObject = root as JsonObject;
            if (rootObject is null)
            {
                return SyncFailed(
                    GenerationErrorCode.ExecutionFailed,
                    "Gemini response root was not a JSON object.");
            }

            var artifacts = new List<ResultArtifact>();
            var candidates = rootObject["candidates"] as JsonArray;
            if (candidates is not null)
            {
                foreach (var candidateNode in candidates)
                {
                    if (candidateNode is not JsonObject candidate) continue;
                    var finishReason = CloneNode(candidate["finishReason"]);
                    var contentNode = candidate["content"];
                    if (contentNode is not null && contentNode is not JsonObject)
                    {
                        return SyncFailed(
                            GenerationErrorCode.ExecutionFailed,
                            "Gemini response candidate.content was not a JSON object.",
                            "candidates.content");
                    }

                    var content = contentNode as JsonObject;
                    var partsNode = content?["parts"];
                    if (partsNode is not null && partsNode is not JsonArray)
                    {
                        return SyncFailed(
                            GenerationErrorCode.ExecutionFailed,
                            "Gemini response candidate.content.parts was not an array.",
                            "candidates.content.parts");
                    }

                    var parts = partsNode as JsonArray;
                    if (parts is null) continue;

                    foreach (var partNode in parts)
                    {
                        var part = partNode as JsonObject;
                        if (part is null) continue;

                        var inlineNode = part["inlineData"];
                        if (inlineNode is not null && inlineNode is not JsonObject)
                        {
                            return SyncFailed(
                                GenerationErrorCode.ExecutionFailed,
                                "Gemini response part.inlineData was not a JSON object.",
                                "inlineData");
                        }

                        var inline = inlineNode as JsonObject;
                        if (inline is null) continue;

                        var dataNode = inline["data"];
                        if (dataNode is not null && !TryGetString(dataNode, out _))
                        {
                            return SyncFailed(
                                GenerationErrorCode.ExecutionFailed,
                                "Gemini response inlineData.data was not a string.",
                                "inlineData.data");
                        }

                        var data = TryGetString(dataNode, out var dataText)
                            ? dataText
                            : null;
                        if (string.IsNullOrEmpty(data)) continue;

                        byte[] bytes;
                        try { bytes = Convert.FromBase64String(data!); }
                        catch (FormatException)
                        {
                            return SyncFailed(
                                GenerationErrorCode.ExecutionFailed,
                                "Gemini response image was not valid base64.",
                                "inlineData.data");
                        }

                        var mimeNode = inline["mimeType"];
                        if (mimeNode is not null && !TryGetString(mimeNode, out _))
                        {
                            return SyncFailed(
                                GenerationErrorCode.ExecutionFailed,
                                "Gemini response inlineData.mimeType was not a string.",
                                "inlineData.mimeType");
                        }

                        var mime = TryGetString(mimeNode, out var mimeText)
                            ? mimeText
                            : "image/png";
                        var metadata = new Dictionary<string, JsonNode>();
                        if (finishReason is not null)
                            metadata["finishReason"] = finishReason;
                        var thoughtSignature = CloneNode(part?["thoughtSignature"]);
                        if (thoughtSignature is not null)
                            metadata["thoughtSignature"] = thoughtSignature;

                        artifacts.Add(new ResultArtifact(
                            Role: ImageMediaRoles.Image,
                            Body: new InlineArtifactBody(bytes),
                            DeclaredMimeType: mime,
                            ProviderMetadata: metadata));
                    }
                }
            }

            if (artifacts.Count == 0)
                return SyncFailed(GenerationErrorCode.ExecutionFailed, "No image in response");

            var envelopeMetadata = new Dictionary<string, JsonNode>();
            AddMetadata(rootObject, envelopeMetadata, "modelVersion");
            AddMetadata(rootObject, envelopeMetadata, "responseId");
            AddMetadata(rootObject, envelopeMetadata, "usageMetadata");

            return new SyncSubmitOutcome(
                new SuccessResultOutcome(
                    new ProviderResultEnvelope(artifacts, envelopeMetadata)));
        }

        private static GenerationError MapProviderError(HttpStatusCode status, string responseJson)
        {
            var code = status switch
            {
                HttpStatusCode.BadRequest => GenerationErrorCode.InvalidRequest,
                HttpStatusCode.Unauthorized => GenerationErrorCode.DependencyUnavailable,
                HttpStatusCode.Forbidden => GenerationErrorCode.DependencyUnavailable,
                (HttpStatusCode)429 => GenerationErrorCode.QuotaExceeded,
                _ => GenerationErrorCode.ExecutionFailed,
            };

            JsonNode? root = null;
            try { root = JsonNode.Parse(responseJson); }
            catch { }

            var rootObject = root as JsonObject;
            var error = rootObject?["error"];
            var errorObject = error as JsonObject;
            var providerCode = TryGetString(errorObject?["status"], out var statusText)
                ? statusText
                : errorObject?["code"]?.ToJsonString();
            if (GoogleCredentialErrors.IsRejectedKey(status, errorObject))
                providerCode = ImageCredentialErrors.GeminiRejected;
            else if (ImageCredentialErrors.IsReserved(providerCode))
                providerCode = "upstream." + providerCode;
            var message = TryGetString(errorObject?["message"], out var messageText)
                ? messageText
                : null;
            if (string.IsNullOrWhiteSpace(message))
                message = $"API Error ({status}): {responseJson}";

            var detail = new Dictionary<string, JsonNode>();
            if (root is not null)
                detail["error"] = CloneNode(error) ?? CloneNode(root)!;

            return new GenerationError(
                Code: code,
                Message: message!,
                Retryable: false,
                ProviderErrorCode: providerCode,
                ProviderDetail: detail.Count == 0 ? null : detail);
        }

        private static ProviderSubmitOutcome Failed(
            GenerationErrorCode code,
            string message,
            string? field = null,
            bool retryable = false) =>
            new FailedSubmitOutcome(new GenerationError(
                Code: code,
                Message: message,
                Retryable: retryable,
                Field: field));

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

        private static void AddMetadata(
            JsonNode? root,
            IDictionary<string, JsonNode> metadata,
            string key)
        {
            var node = CloneNode(root?[key]);
            if (node is not null) metadata[key] = node;
        }

        private static JsonNode? CloneNode(JsonNode? node)
        {
            if (node is null) return null;
            return JsonNode.Parse(node.ToJsonString());
        }
    }
}
