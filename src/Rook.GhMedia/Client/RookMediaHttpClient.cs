using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Client
{
    /// <summary>
    /// HTTP client speaking directly to RookNative's local /vision/* routes
    /// discovered for the current Rhino PID.
    /// </summary>
    public sealed class RookMediaHttpClient : IRookMediaClient, IDisposable
    {
        public const string ClientHeaderName = "X-Rook-Client";
        public const string ClientHeaderValue = "Rook.GhMedia/0.1";

        private sealed record CachedFalAvailability(
            ModelAvailabilityState Availability,
            string? Detail,
            DateTimeOffset FetchedUtc);

        private static readonly TimeSpan FalAvailabilityCacheTtl = TimeSpan.FromSeconds(30);

        private readonly HttpClient _http;
        private readonly bool _ownsHttpClient;
        private readonly Func<Uri?> _baseUriResolver;
        private readonly object _falCacheSync = new();
        private long _falRequestSeq;
        private long _lastCommittedFalSeq;
        private volatile CachedFalAvailability? _cachedFalAvailability;

        public RookMediaHttpClient(Func<Uri?>? baseUriResolver = null, HttpMessageHandler? handler = null)
        {
            _baseUriResolver = baseUriResolver ?? (() => RookInstanceDiscovery.DiscoverForCurrentProcess()?.BaseUri);
            _ownsHttpClient = handler == null;
            _http = handler != null ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
            _http.Timeout = TimeSpan.FromSeconds(180);
            _http.DefaultRequestHeaders.TryAddWithoutValidation(ClientHeaderName, ClientHeaderValue);
        }

        public RookMediaHttpClient(Uri fixedBaseUri, HttpMessageHandler? handler = null)
            : this(() => fixedBaseUri, handler)
        {
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
                _http.Dispose();
        }

        private Uri ResolveBaseUri()
        {
            var uri = _baseUriResolver();
            if (uri == null)
            {
                throw new RookMediaClientException(
                    "Could not find a running RookNative HTTP server for this Rhino process. Ensure RookNative is loaded.");
            }
            return uri;
        }

        public async Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default)
        {
            var body = new JsonObject();
            if (!string.IsNullOrWhiteSpace(request.ViewName)) body["view_name"] = request.ViewName;
            if (!string.IsNullOrWhiteSpace(request.DisplayMode)) body["display_mode"] = request.DisplayMode;
            if (request.Width is > 0) body["width"] = request.Width.Value;
            if (request.Height is > 0) body["height"] = request.Height.Value;
            if (request.ZoomExtents.HasValue) body["zoom_extents"] = request.ZoomExtents.Value;
            if (request.DocumentSerialNumber.HasValue) body["documentSerialNumber"] = request.DocumentSerialNumber.Value;
            if (!string.IsNullOrWhiteSpace(request.ViewId)) body["view_id"] = request.ViewId;
            if (request.Camera != null)
            {
                body["camera"] = SerializeCameraSpec(request.Camera);
                body["prefer_detached_draw"] = request.PreferDetachedDraw ?? true;
            }
            else if (request.PreferDetachedDraw.HasValue)
            {
                body["prefer_detached_draw"] = request.PreferDetachedDraw.Value;
            }

            var data = await PostJsonAsync("vision/capture-viewport", body, ct).ConfigureAwait(false);
            return ParseArtifactEnvelope(data);
        }

        public async Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default)
        {
            var body = new JsonObject();
            if (!string.IsNullOrWhiteSpace(request.ViewName)) body["view"] = request.ViewName;
            if (request.MaxEdge is > 0) body["max_edge"] = request.MaxEdge.Value;
            if (request.Width is > 0) body["width"] = request.Width.Value;
            if (request.Height is > 0) body["height"] = request.Height.Value;
            if (request.DocumentSerialNumber.HasValue) body["documentSerialNumber"] = request.DocumentSerialNumber.Value;
            if (!string.IsNullOrWhiteSpace(request.ViewId)) body["view_id"] = request.ViewId;
            if (request.Camera != null) body["camera"] = SerializeCameraSpec(request.Camera);
            if (request.RequireZBuffer) body["require_zbuffer"] = true;

            var data = await PostJsonAsync("vision/capture-depth", body, ct).ConfigureAwait(false);
            return ParseArtifactEnvelope(data);
        }

        private static JsonObject SerializeCameraSpec(CameraSpecDto camera)
        {
            static JsonArray ToArray(double[] values)
            {
                var arr = new JsonArray();
                foreach (var v in values) arr.Add(v);
                return arr;
            }

            return new JsonObject
            {
                ["projection"] = camera.Projection,
                ["location"] = ToArray(camera.Location),
                ["direction"] = ToArray(camera.Direction),
                ["up"] = ToArray(camera.Up),
                ["frustum"] = ToArray(camera.Frustum),
                ["axial_target_distance"] = camera.AxialTargetDistance,
                ["lens_mm"] = camera.LensMm,
            };
        }

        public async Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(
            string filePath,
            string kind = "imported_image",
            IReadOnlyDictionary<string, object?>? metadata = null,
            string? expectedSha256 = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("File path cannot be empty.", nameof(filePath));

            var body = new JsonObject
            {
                ["file_path"] = filePath,
                ["kind"] = kind,
            };

            if (!string.IsNullOrWhiteSpace(expectedSha256))
                body["expected_sha256"] = expectedSha256!.Trim();

            if (metadata is { Count: > 0 })
            {
                var metaObj = new JsonObject();
                foreach (var kvp in metadata)
                    metaObj[kvp.Key] = kvp.Value == null ? null : JsonSerializer.SerializeToNode(kvp.Value);
                body["metadata"] = metaObj;
            }

            var data = await PostJsonAsync("vision/artifacts/import-image", body, ct).ConfigureAwait(false);
            return ParseArtifactEnvelope(data);
        }

        public async Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
            byte[] imageBytes,
            string kind = "mask",
            string role = "image",
            IReadOnlyList<Guid>? parentIds = null,
            IReadOnlyDictionary<string, object?>? metadata = null,
            CancellationToken ct = default)
        {
            if (imageBytes == null || imageBytes.Length == 0)
                throw new ArgumentException("Image bytes cannot be empty.", nameof(imageBytes));

            var body = new JsonObject
            {
                ["image_base64"] = Convert.ToBase64String(imageBytes),
                ["kind"] = kind,
                ["role"] = role,
            };

            if (parentIds is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var id in parentIds)
                    arr.Add(id.ToString("D"));
                body["parent_ids"] = arr;
            }

            if (metadata is { Count: > 0 })
            {
                var metaObj = new JsonObject();
                foreach (var kvp in metadata)
                    metaObj[kvp.Key] = kvp.Value == null ? null : JsonSerializer.SerializeToNode(kvp.Value);
                body["metadata"] = metaObj;
            }

            var data = await PostJsonAsync("vision/artifacts/import-image-bytes", body, ct).ConfigureAwait(false);
            return ParseArtifactEnvelope(data);
        }

        public async Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
        {
            var data = await GetJsonAsync($"vision/artifacts/{artifactId:D}", ct).ConfigureAwait(false);
            return ParseArtifactEnvelope(data);
        }

        public async Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default)
        {
            var data = await GetJsonAsync("vision/image/models", ct).ConfigureAwait(false);
            return ParseModelIdList(data);
        }

        public async Task<IReadOnlyList<ImageModelInfoDto>> ListImageModelInfosAsync(CancellationToken ct = default)
        {
            long seq = Interlocked.Increment(ref _falRequestSeq);
            var data = await GetJsonAsync("vision/image/models", ct).ConfigureAwait(false);
            var infos = ParseImageModelInfos(data);
            var (falState, falDetail) = ExtractFalImageAvailability(infos);
            if (falState.HasValue)
            {
                lock (_falCacheSync)
                {
                    if (seq > _lastCommittedFalSeq)
                    {
                        _lastCommittedFalSeq = seq;
                        _cachedFalAvailability = new CachedFalAvailability(falState.Value, falDetail, DateTimeOffset.UtcNow);
                    }
                }
            }
            return infos;
        }

        public async Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
        {
            if (request.MaskImage != null)
            {
                throw new RookMediaClientException(
                    "Explicit mask input is not yet supported by Rook image endpoints; omit Mask or pass a Reference image.",
                    400,
                    "unsupported_mask_channel");
            }

            var body = BuildConfiguredImageBody(
                request.Model,
                request.Prompt,
                request.Resolution,
                request.AspectRatio,
                request.Seed,
                request.InputImage,
                request.ReferenceImages,
                request.Operation,
                request.Transparent,
                request.NumLayers,
                quoteFingerprint: null,
                maxCostUsd: null);

            var (success, status, rootData) = await PostJsonAllowFailureAsync("vision/image/estimate", body, ct).ConfigureAwait(false);
            if (!success)
            {
                var code = rootData.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                if (string.Equals(code, "model_unavailable", StringComparison.Ordinal))
                    return new MediaEstimateDto(Supported: false, null, null, null, null, request.Model);

                throw BuildClientException(status, rootData, "Image estimate failed");
            }

            return ParseEstimate(rootData, request.Model);
        }

        public async Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
        {
            if (request.MaskImage != null)
            {
                throw new RookMediaClientException(
                    "Explicit mask input is not yet supported by Rook image endpoints; omit Mask or pass a Reference image.",
                    400,
                    "unsupported_mask_channel");
            }

            // Nano Banana 3 accepts the same media and options schema on both routes.
            var useConfigured = !string.IsNullOrWhiteSpace(request.QuoteFingerprint)
                || IsNanoBanana3(request.Model) || IsLayerDecomposition(request.Model)
                || request.Transparent || request.NumLayers.HasValue;
            var body = useConfigured
                ? BuildConfiguredImageBody(
                    request.Model,
                    request.Prompt,
                    request.Resolution,
                    request.AspectRatio,
                    request.Seed,
                    request.InputImage,
                    request.ReferenceImages,
                    request.Operation,
                    request.Transparent,
                    request.NumLayers,
                    request.QuoteFingerprint,
                    request.MaxEstimatedCostUsd)
                : BuildStandardImageBody(request);

            var data = await PostJsonAsync("vision/image/jobs", body, ct).ConfigureAwait(false);
            return ParseJobSubmit(data);
        }

        public async Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
        {
            var data = await GetJsonAsync($"vision/image/jobs/{jobId:D}", ct).ConfigureAwait(false);
            return ParseJobStatus(data, jobId);
        }

        public async Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
        {
            var data = await GetJsonAsync($"vision/image/jobs/{jobId:D}/result", ct).ConfigureAwait(false);
            return ParseJobResult(data, jobId);
        }

        public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default)
            => PostJsonAsync($"vision/image/jobs/{jobId:D}/cancel", new JsonObject(), ct);

        public async Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default)
        {
            var data = await GetJsonAsync("vision/video/models", ct).ConfigureAwait(false);
            return ParseModelIdList(data);
        }

        public async Task<IReadOnlyList<VideoModelInfoDto>> ListVideoModelInfosAsync(CancellationToken ct = default)
        {
            var data = await GetJsonAsync("vision/video/models", ct).ConfigureAwait(false);
            var cached = _cachedFalAvailability;
            bool isFresh = cached != null && (DateTimeOffset.UtcNow - cached.FetchedUtc) < FalAvailabilityCacheTtl;
            if (!isFresh && NeedsFalCrossReference(data))
            {
                try
                {
                    await ListImageModelInfosAsync(ct).ConfigureAwait(false);
                    cached = _cachedFalAvailability;
                    isFresh = cached != null && (DateTimeOffset.UtcNow - cached.FetchedUtc) < FalAvailabilityCacheTtl;
                }
                catch
                {
                    // Cross-reference is strictly best-effort; expired availability must not stay eligible.
                }
            }

            return ParseVideoModelInfos(
                data,
                isFresh ? cached!.Availability : null,
                isFresh ? cached!.Detail : null);
        }

        public async Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
        {
            var body = BuildVideoBody(
                request.Model,
                request.Mode,
                request.DurationSeconds,
                request.Resolution,
                request.AspectRatio,
                request.Prompt,
                request.StartFrame,
                request.EndFrame,
                request.ReferenceFrames,
                request.Seed,
                request.Operation,
                request.SourceFraming,
                request.PersonGeneration,
                quoteFingerprint: null,
                estimateFingerprint: null,
                maxCostUsd: null);

            var data = await PostJsonAsync("vision/video/estimate", body, ct).ConfigureAwait(false);
            return ParseEstimate(data, request.Model);
        }

        public async Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
        {
            var body = BuildVideoBody(
                request.Model,
                request.Mode,
                request.DurationSeconds,
                request.Resolution,
                request.AspectRatio,
                request.Prompt,
                request.StartFrame,
                request.EndFrame,
                request.ReferenceFrames,
                request.Seed,
                request.Operation,
                request.SourceFraming,
                request.PersonGeneration,
                request.QuoteFingerprint,
                request.EstimateFingerprint,
                request.MaxEstimatedCostUsd);

            var data = await PostJsonAsync("vision/video/jobs", body, ct).ConfigureAwait(false);
            return ParseJobSubmit(data);
        }

        public async Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
        {
            var data = await GetJsonAsync($"vision/video/jobs/{jobId:D}", ct).ConfigureAwait(false);
            return ParseJobStatus(data, jobId);
        }

        public async Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
        {
            var data = await GetJsonAsync($"vision/video/jobs/{jobId:D}/result", ct).ConfigureAwait(false);
            return ParseJobResult(data, jobId);
        }

        public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default)
            => PostJsonAsync($"vision/video/jobs/{jobId:D}/cancel", new JsonObject(), ct);

        private static JsonObject BuildStandardImageBody(ImageJobStartRequestDto request)
        {
            var body = new JsonObject
            {
                ["model"] = request.Model,
                ["prompt"] = request.Prompt,
            };
            if (!string.IsNullOrWhiteSpace(request.Resolution)) body["resolution"] = request.Resolution;
            if (!string.IsNullOrWhiteSpace(request.AspectRatio)) body["aspect_ratio"] = request.AspectRatio;

            if (request.InputImage is { } input)
            {
                body["input_image"] = ToArtifactRefNode(input);
            }

            if (request.ReferenceImages is { Count: > 0 } refs)
            {
                var arr = new JsonArray();
                foreach (var r in refs)
                    arr.Add(ToArtifactRefNode(r));
                body["reference_images"] = arr;
            }

            return body;
        }

        private static JsonObject BuildConfiguredImageBody(
            string model,
            string? prompt,
            string? resolution,
            string? aspectRatio,
            int? seed,
            ArtifactRefDto? inputImage,
            IReadOnlyList<ArtifactRefDto>? referenceImages,
            string? operation,
            bool transparent,
            int? numLayers,
            string? quoteFingerprint,
            decimal? maxCostUsd)
        {
            bool isPromptless = IsPromptlessImageModel(model);
            var body = new JsonObject
            {
                ["model"] = model,
            };
            if (!string.IsNullOrWhiteSpace(operation)) body["operation"] = operation;
            if (!isPromptless && !string.IsNullOrWhiteSpace(prompt)) body["prompt"] = prompt;
            if (!isPromptless && seed.HasValue) body["seed"] = seed.Value;

            if (transparent)
            {
                if (!IsNanoBanana3(model))
                    throw new RookMediaClientException("Transparent output requires Nano Banana 3.");
                body["options"] = new JsonObject { ["background"] = "transparent", ["output_format"] = "png" };
            }
            if (numLayers.HasValue)
            {
                if (!IsLayerDecomposition(model) || numLayers is < 3 or > 6)
                    throw new RookMediaClientException("NumLayers requires Nano Banana 3 layer decomposition and a count from 3 to 6.");
                body["options"] = new JsonObject { ["num_layers"] = numLayers.Value };
            }

            if (string.Equals(model, "fal-ai/flux-2", StringComparison.Ordinal))
            {
                // fal-ai/flux-2 declares options.image_size instead of top-level resolution/aspect_ratio.
                var mappedSize = MapFlux2ImageSize(aspectRatio);
                if (mappedSize != null)
                {
                    body["options"] = new JsonObject { ["image_size"] = mappedSize };
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(resolution)) body["resolution"] = resolution;
                if (!isPromptless && !string.IsNullOrWhiteSpace(aspectRatio)) body["aspect_ratio"] = aspectRatio;
            }

            var media = new JsonArray();
            if (inputImage is { } input)
            {
                media.Add(new JsonObject
                {
                    ["semantic_role"] = "primary_image",
                    ["artifact_id"] = input.ArtifactId.ToString("D"),
                    ["artifact_role"] = input.Role,
                });
            }
            if (referenceImages != null)
            {
                foreach (var r in referenceImages)
                {
                    media.Add(new JsonObject
                    {
                        ["semantic_role"] = "reference_image",
                        ["artifact_id"] = r.ArtifactId.ToString("D"),
                        ["artifact_role"] = r.Role,
                    });
                }
            }
            if (media.Count > 0) body["media"] = media;

            if (!string.IsNullOrWhiteSpace(quoteFingerprint)) body["quote_fingerprint"] = quoteFingerprint;
            if (maxCostUsd.HasValue) body["max_estimated_cost_usd"] = maxCostUsd.Value;
            return body;
        }

        internal static bool IsPromptlessImageModel(string? modelId) =>
            string.Equals(modelId?.Trim(), "google/nano-banana-3/upsample", StringComparison.Ordinal);

        internal static bool IsNanoBanana3(string model) =>
            model is "nano-banana-3" or "gemini-nano-banana-3" or "google/nano-banana-3";

        internal static bool IsLayerDecomposition(string model) =>
            model is "nano-banana-3-layer-decomposition" or "gemini-nano-banana-3/layer-decomposition" or "google/nano-banana-3/layer-decomposition";

        internal static string? MapFlux2ImageSize(string? aspectRatio)
        {
            if (string.IsNullOrWhiteSpace(aspectRatio)) return null;
            return aspectRatio!.Trim() switch
            {
                "1:1" => "square_hd",
                "4:3" => "landscape_4_3",
                "3:4" => "portrait_4_3",
                "16:9" => "landscape_16_9",
                "9:16" => "portrait_16_9",
                _ => throw new RookMediaClientException(
                    $"Aspect ratio '{aspectRatio}' is not supported by fal-ai/flux-2 (supported: 1:1, 4:3, 3:4, 16:9, 9:16).",
                    400,
                    "unsupported_aspect_ratio"),
            };
        }

        internal const string DefaultVertexPeople = "allow_adult";

        internal static bool IsVertexVeo(string model) =>
            string.Equals(model, "vertex_ai/veo-3.1-fast-generate-001", StringComparison.OrdinalIgnoreCase);

        internal static bool IsVertexPeoplePolicy(string policy) => policy is "allow_adult" or "disallow";

        private static JsonObject BuildVideoBody(
            string model,
            string mode,
            int durationSeconds,
            string resolution,
            string aspectRatio,
            string? prompt,
            ArtifactRefDto? startFrame,
            ArtifactRefDto? endFrame,
            IReadOnlyList<ArtifactRefDto>? referenceFrames,
            int? seed,
            string? operation,
            string? sourceFraming,
            string? personGeneration,
            string? quoteFingerprint,
            string? estimateFingerprint,
            decimal? maxCostUsd)
        {
            var body = new JsonObject
            {
                ["model"] = model,
                ["mode"] = mode,
                ["resolution"] = resolution,
                ["options"] = new JsonObject(),
            };
            if (mode != "edit") body["duration_seconds"] = durationSeconds;
            if (mode is "edit" or "extend")
            {
                if (startFrame?.Role != "video" || endFrame != null || referenceFrames is { Count: > 0 })
                    throw new RookMediaClientException("Omni edit and extend require one source video and no image frames.");
                body["source_video"] = ToArtifactRefNode(startFrame);
            }
            else
            {
                body["aspect_ratio"] = aspectRatio;
                if (startFrame is { } start) body["start_frame"] = ToArtifactRefNode(start);
            }
            if (IsVertexVeo(model))
            {
                var policy = personGeneration ?? DefaultVertexPeople;
                if (!IsVertexPeoplePolicy(policy))
                    throw new RookMediaClientException("VertexPeople must be allow_adult or disallow.");
                body["options"]!["person_generation"] = policy;
            }
            else if (!string.IsNullOrWhiteSpace(sourceFraming))
                body["source_framing"] = sourceFraming.Trim();
            else if (SupportsVeo31SourceFraming(model, mode, startFrame, endFrame, referenceFrames))
                body["source_framing"] = "fill";
            if (!string.IsNullOrWhiteSpace(operation)) body["operation"] = operation;
            if (!string.IsNullOrWhiteSpace(prompt)) body["prompt"] = prompt;
            if (seed.HasValue) body["seed"] = seed.Value;
            if (endFrame is { } end) body["end_frame"] = ToArtifactRefNode(end);
            if (referenceFrames is { Count: > 0 })
            {
                var arr = new JsonArray();
                foreach (var rf in referenceFrames) arr.Add(ToArtifactRefNode(rf));
                body["reference_frames"] = arr;
            }
            if (!string.IsNullOrWhiteSpace(quoteFingerprint)) body["quote_fingerprint"] = quoteFingerprint;
            if (!string.IsNullOrWhiteSpace(estimateFingerprint)) body["estimate_fingerprint"] = estimateFingerprint;
            if (maxCostUsd.HasValue) body["max_estimated_cost_usd"] = maxCostUsd.Value;
            return body;
        }

        internal static bool SupportsVeo31SourceFraming(
            string model,
            string mode,
            ArtifactRefDto? startFrame,
            ArtifactRefDto? endFrame,
            IReadOnlyList<ArtifactRefDto>? referenceFrames)
        {
            if (string.IsNullOrWhiteSpace(model)) return false;
            var m = model.Trim();
            bool isVeo31 = m.StartsWith("veo-3.1", StringComparison.OrdinalIgnoreCase)
                || m.StartsWith("fal-ai/veo3.1", StringComparison.OrdinalIgnoreCase);
            if (!isVeo31 || startFrame == null || (referenceFrames?.Count ?? 0) != 0)
                return false;

            if (string.Equals(mode, "i2v", StringComparison.OrdinalIgnoreCase))
                return endFrame == null;
            if (string.Equals(mode, "interp", StringComparison.OrdinalIgnoreCase))
                return endFrame != null;
            return false;
        }

        private static JsonObject ToArtifactRefNode(ArtifactRefDto r) => new()
        {
            ["kind"] = "artifact_id",
            ["artifact_id"] = r.ArtifactId.ToString("D"),
            ["role"] = r.Role,
        };

        private async Task<JsonElement> GetJsonAsync(string relativePath, CancellationToken ct)
        {
            var uri = new Uri(ResolveBaseUri(), relativePath);
            using var resp = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return UnwrapResponseOrThrow((int)resp.StatusCode, text, relativePath);
        }

        private async Task<JsonElement> PostJsonAsync(string relativePath, JsonObject body, CancellationToken ct)
        {
            var (success, status, data) = await PostJsonAllowFailureAsync(relativePath, body, ct).ConfigureAwait(false);
            if (!success)
                throw BuildClientException(status, data, $"POST /{relativePath} failed");
            return data;
        }

        private async Task<(bool Success, int Status, JsonElement Data)> PostJsonAllowFailureAsync(
            string relativePath,
            JsonObject body,
            CancellationToken ct)
        {
            var uri = new Uri(ResolveBaseUri(), relativePath);
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(uri, content, ct).ConfigureAwait(false);
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("success", out var succEl) && succEl.ValueKind == JsonValueKind.True;
            var data = root.TryGetProperty("data", out var dataEl) ? dataEl.Clone() : root.Clone();
            return (ok && resp.IsSuccessStatusCode, (int)resp.StatusCode, data);
        }

        private static JsonElement UnwrapResponseOrThrow(int statusCode, string responseText, string route)
        {
            using var doc = JsonDocument.Parse(responseText);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("success", out var succEl) && succEl.ValueKind == JsonValueKind.True;
            var data = root.TryGetProperty("data", out var dataEl) ? dataEl.Clone() : root.Clone();
            if (!ok || statusCode >= 400)
                throw BuildClientException(statusCode, data, $"GET /{route} failed");
            return data;
        }

        private static RookMediaClientException BuildClientException(int status, JsonElement data, string fallback)
        {
            if (data.ValueKind == JsonValueKind.String)
                return new RookMediaClientException(data.GetString() ?? fallback, status);

            if (data.ValueKind == JsonValueKind.Object)
            {
                var msg = data.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                    ? m.GetString()
                    : null;
                var code = data.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String
                    ? c.GetString()
                    : null;
                return new RookMediaClientException(msg ?? data.GetRawText(), status, code);
            }

            return new RookMediaClientException(fallback, status);
        }

        internal static bool IsVideoArtifactKind(string? kind)
            => string.Equals(kind, "generated_video", StringComparison.OrdinalIgnoreCase)
            || string.Equals(kind, "imported_video", StringComparison.OrdinalIgnoreCase);

        internal static ArtifactEnvelopeDto ParseArtifactEnvelope(JsonElement data)
        {
            var id = Guid.Parse(data.GetProperty("artifact_id").GetString()!);
            var kind = data.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
                ? kindEl.GetString() ?? string.Empty
                : string.Empty;
            var filePath = data.TryGetProperty("file_path", out var fpEl) && fpEl.ValueKind == JsonValueKind.String
                ? fpEl.GetString()
                : null;

            var rolePaths = new Dictionary<string, string>(StringComparer.Ordinal);
            var baseDir = !string.IsNullOrWhiteSpace(filePath) ? Path.GetDirectoryName(filePath) : null;
            if (data.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in filesEl.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var role = entry.TryGetProperty("role", out var rEl) ? rEl.GetString() : null;
                    var relPath = entry.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(role) || string.IsNullOrWhiteSpace(relPath)) continue;

                    var abs = Path.IsPathRooted(relPath)
                        ? relPath!
                        : (baseDir != null ? Path.Combine(baseDir, relPath!) : relPath!);
                    rolePaths[role!] = abs;
                }
            }

            if (!string.IsNullOrWhiteSpace(filePath) && rolePaths.Count == 0)
            {
                rolePaths[IsVideoArtifactKind(kind) ? "video" : "image"] = filePath!;
            }

            var parents = new List<Guid>();
            if (data.TryGetProperty("parent_ids", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pArr.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String && Guid.TryParse(p.GetString(), out var pg))
                        parents.Add(pg);
                }
            }

            var metadata = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (data.TryGetProperty("metadata", out var mObj) && mObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in mObj.EnumerateObject())
                    metadata[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : prop.Value.GetRawText();
            }

            return new ArtifactEnvelopeDto(id, kind, filePath, rolePaths, parents, metadata);
        }

        private static IReadOnlyList<string> ParseModelIdList(JsonElement data)
        {
            var list = new List<string>();
            if (data.TryGetProperty("models", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("model_id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                    {
                        var id = idEl.GetString();
                        if (!string.IsNullOrWhiteSpace(id)) list.Add(id!);
                    }
                }
            }
            return list;
        }

        private static readonly HashSet<string> RegisteredCredentialProviders = new(StringComparer.OrdinalIgnoreCase)
        {
            "gemini",
            "fal",
            "replicate",
        };

        internal static (ModelAvailabilityState? Availability, string? Detail) ExtractFalImageAvailability(
            IReadOnlyList<ImageModelInfoDto> imageModels)
        {
            if (imageModels == null || imageModels.Count == 0)
                return (null, null);

            var falTargets = imageModels
                .Where(m => !m.IsPreferredAlias
                    && string.Equals(m.ProviderName, "fal", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (falTargets.Count == 0)
                return (null, null);

            foreach (var m in falTargets)
            {
                if (m.Availability == ModelAvailabilityState.Ready)
                    return (ModelAvailabilityState.Ready, null);
            }

            foreach (var m in falTargets)
            {
                if (m.Availability == ModelAvailabilityState.MissingCredentials)
                    return (ModelAvailabilityState.MissingCredentials, m.AvailabilityDetail);
            }

            foreach (var m in falTargets)
            {
                if (m.Availability == ModelAvailabilityState.EndpointUnavailable)
                    return (ModelAvailabilityState.EndpointUnavailable, m.AvailabilityDetail);
            }

            return (falTargets[0].Availability, falTargets[0].AvailabilityDetail);
        }

        private static bool NeedsFalCrossReference(JsonElement data)
        {
            if (data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("models", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var provider = ReadJsonString(item, "provider_name");
                if (!string.Equals(provider, "fal", StringComparison.OrdinalIgnoreCase)) continue;
                bool hasCanGenerate = item.TryGetProperty("can_generate", out var cg) && cg.ValueKind is JsonValueKind.True or JsonValueKind.False;
                bool hasCredCfg = item.TryGetProperty("credential_configured", out var cc) && cc.ValueKind is JsonValueKind.True or JsonValueKind.False;
                if (!hasCanGenerate && !hasCredCfg)
                    return true;
            }
            return false;
        }

        internal static IReadOnlyList<ImageModelInfoDto> ParseImageModelInfos(JsonElement data)
        {
            var result = new List<ImageModelInfoDto>();
            if (data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("models", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var modelId = ReadJsonString(item, "model_id");
                if (string.IsNullOrWhiteSpace(modelId)) continue;

                var providerName = ReadJsonString(item, "provider_name") ?? string.Empty;
                var modelAlias = ReadJsonString(item, "model_alias");

                bool hasCap = item.TryGetProperty("capability", out var capEl) && capEl.ValueKind == JsonValueKind.Object;
                var cap = hasCap ? capEl : default;

                var displayName = (hasCap ? ReadJsonString(cap, "name") : null) ?? modelId!;
                var capStatus = hasCap ? ReadJsonString(cap, "status") : null;
                var resolutions = ReadJsonStringArray(hasCap ? cap : item, "resolutions");
                if (resolutions.Count == 0 && hasCap)
                    resolutions = ReadJsonStringArray(item, "resolutions");

                var aspectRatios = ReadJsonStringArray(hasCap ? cap : item, "aspect_ratios");
                if (aspectRatios.Count == 0 && hasCap)
                    aspectRatios = ReadJsonStringArray(item, "aspect_ratios");

                // supported_options is emitted at model-row root in VisionHandler; gracefully fall back to capability.
                var supportedOptions = ReadJsonStringArray(item, "supported_options");
                if (supportedOptions.Count == 0 && hasCap)
                    supportedOptions = ReadJsonStringArray(cap, "supported_options");

                int maxRefs = ReadJsonInt(hasCap ? cap : item, "max_reference_images")
                    ?? (hasCap ? ReadJsonInt(item, "max_reference_images") : null)
                    ?? 0;

                var (availability, detail) = ClassifyImageAvailability(item, providerName, capStatus);

                result.Add(new ImageModelInfoDto(
                    modelId!,
                    providerName,
                    modelAlias,
                    displayName,
                    availability,
                    detail,
                    resolutions,
                    aspectRatios,
                    supportedOptions,
                    maxRefs,
                    IsPreferredAlias: false));
            }

            SynthesizeImagePreferredAliases(result);
            return result;
        }

        internal static IReadOnlyList<VideoModelInfoDto> ParseVideoModelInfos(
            JsonElement data,
            ModelAvailabilityState? falImageAvailability = null,
            string? falImageDetail = null)
        {
            var result = new List<VideoModelInfoDto>();
            if (data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("models", out var arr)
                || arr.ValueKind != JsonValueKind.Array)
            {
                return result;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var modelId = ReadJsonString(item, "model_id");
                if (string.IsNullOrWhiteSpace(modelId)) continue;

                var providerName = ReadJsonString(item, "provider_name") ?? string.Empty;
                var modelAlias = ReadJsonString(item, "model_alias");
                var pricingKind = ReadJsonString(item, "pricing_kind");

                bool hasCap = item.TryGetProperty("capability", out var capEl) && capEl.ValueKind == JsonValueKind.Object;
                var cap = hasCap ? capEl : default;

                var displayName = (hasCap ? ReadJsonString(cap, "name") : null) ?? modelId!;
                var capStatus = hasCap ? ReadJsonString(cap, "status") : null;

                var resolutions = ReadJsonStringArray(hasCap ? cap : item, "resolutions");
                if (resolutions.Count == 0 && hasCap)
                    resolutions = ReadJsonStringArray(item, "resolutions");

                var durations = ReadJsonIntArray(hasCap ? cap : item, "durations");
                if (durations.Count == 0 && hasCap)
                    durations = ReadJsonIntArray(item, "durations");

                var aspectRatios = ReadJsonStringArray(hasCap ? cap : item, "aspect_ratios");
                if (aspectRatios.Count == 0 && hasCap)
                    aspectRatios = ReadJsonStringArray(item, "aspect_ratios");

                var modes = ReadJsonStringArray(hasCap ? cap : item, "modes");
                if (modes.Count == 0 && hasCap)
                    modes = ReadJsonStringArray(item, "modes");

                var must8sWith = ReadJsonStringArray(hasCap ? cap : item, "must_8s_with");
                if (must8sWith.Count == 0 && hasCap)
                    must8sWith = ReadJsonStringArray(item, "must_8s_with");

                var sourceVideoModes = ReadJsonStringArray(item, "source_video_modes");
                bool supportsRefs = (hasCap ? ReadJsonBool(cap, "supports_reference_images") : null)
                    ?? ReadJsonBool(item, "supports_reference_images")
                    ?? false;
                int maxRefs = (hasCap ? ReadJsonInt(cap, "max_reference_images") : null)
                    ?? ReadJsonInt(item, "max_reference_images")
                    ?? 0;

                var (availability, detail) = ClassifyVideoAvailability(
                    item,
                    providerName,
                    capStatus,
                    falImageAvailability,
                    falImageDetail);

                result.Add(new VideoModelInfoDto(
                    modelId!,
                    providerName,
                    modelAlias,
                    displayName,
                    pricingKind,
                    availability,
                    detail,
                    resolutions,
                    durations,
                    aspectRatios,
                    modes,
                    sourceVideoModes,
                    must8sWith,
                    supportsRefs,
                    maxRefs,
                    IsPreferredAlias: false));
            }

            SynthesizeVideoPreferredAliases(result);
            return result;
        }

        private static (ModelAvailabilityState Availability, string? Detail) ClassifyImageAvailability(
            JsonElement row,
            string providerName,
            string? capabilityStatus)
        {
            if (IsExplicitlyDisabledStatus(capabilityStatus))
                return (ModelAvailabilityState.EndpointUnavailable, $"Model status: {capabilityStatus!.Trim()}");

            var primaryAvail = ReadJsonString(row, "credential_availability");
            var primaryMsg = ReadJsonString(row, "credential_message");
            var (primaryState, primaryDetail) = ClassifyCredentialStatus(providerName, primaryAvail, primaryMsg);

            ModelAvailabilityState? fallbackState = null;
            string? fallbackDetail = null;
            if (row.TryGetProperty("fallback_available", out var fbEl) && fbEl.ValueKind == JsonValueKind.Object)
            {
                var fbProvider = ReadJsonString(fbEl, "provider_name") ?? string.Empty;
                var fbAvail = ReadJsonString(fbEl, "credential_availability");
                var fbMsg = ReadJsonString(fbEl, "credential_message");
                (fallbackState, fallbackDetail) = ClassifyCredentialStatus(fbProvider, fbAvail, fbMsg);
            }

            if (primaryState == ModelAvailabilityState.Ready)
                return (ModelAvailabilityState.Ready, null);

            if (fallbackState == ModelAvailabilityState.Ready)
                return (ModelAvailabilityState.Ready, null);

            if (primaryState == ModelAvailabilityState.MissingCredentials)
                return (ModelAvailabilityState.MissingCredentials, primaryDetail ?? fallbackDetail);

            if (fallbackState == ModelAvailabilityState.MissingCredentials)
                return (ModelAvailabilityState.MissingCredentials, fallbackDetail ?? primaryDetail);

            return (ModelAvailabilityState.Unknown, primaryDetail ?? fallbackDetail);
        }

        private static (ModelAvailabilityState Availability, string? Detail) ClassifyCredentialStatus(
            string providerName,
            string? availability,
            string? message)
        {
            if (string.IsNullOrWhiteSpace(availability))
                return (ModelAvailabilityState.Unknown, string.IsNullOrWhiteSpace(message) ? null : message);

            switch (availability!.Trim())
            {
                case "available":
                    return (ModelAvailabilityState.Ready, null);

                case "available_but_unverified":
                case "available_with_inconclusive_validation":
                    if (RegisteredCredentialProviders.Contains(providerName))
                        return (ModelAvailabilityState.Ready, null);
                    return (ModelAvailabilityState.Unknown, string.IsNullOrWhiteSpace(message) ? "Credentials unverified" : message);

                case "missing_required_secret":
                case "invalid_credential":
                    return (ModelAvailabilityState.MissingCredentials, string.IsNullOrWhiteSpace(message) ? "Missing or invalid API key" : message);

                default:
                    return (ModelAvailabilityState.Unknown, string.IsNullOrWhiteSpace(message) ? null : message);
            }
        }

        private static (ModelAvailabilityState Availability, string? Detail) ClassifyVideoAvailability(
            JsonElement row,
            string providerName,
            string? capabilityStatus,
            ModelAvailabilityState? falImageAvailability,
            string? falImageDetail)
        {
            var availReason = ReadJsonString(row, "availability_reason");
            var genReason = ReadJsonString(row, "generation_unavailable_reason");
            var detailCode = ReadJsonString(row, "generation_unavailable_detail_code");
            bool? credConfigured = ReadJsonBool(row, "credential_configured");
            bool? newSubAvailable = ReadJsonBool(row, "new_submission_available");
            bool? canGenerate = ReadJsonBool(row, "can_generate");

            if (IsExplicitlyDisabledStatus(capabilityStatus)
                || string.Equals(availReason, "retired", StringComparison.OrdinalIgnoreCase))
            {
                return (ModelAvailabilityState.EndpointUnavailable, genReason ?? availReason ?? $"Model status: {capabilityStatus ?? availReason}");
            }

            if (canGenerate == true)
                return (ModelAvailabilityState.Ready, null);

            if (string.Equals(detailCode, "secret_access_failed", StringComparison.OrdinalIgnoreCase))
                return (ModelAvailabilityState.CredentialStoreError, genReason ?? "Generation credential store could not be read.");

            if (canGenerate == false)
            {
                if (newSubAvailable == false
                    || string.Equals(availReason, "endpoint_continuity_unverified", StringComparison.OrdinalIgnoreCase))
                {
                    return (ModelAvailabilityState.EndpointUnavailable, genReason ?? availReason ?? "Video endpoint unavailable");
                }

                if (credConfigured == false)
                    return (ModelAvailabilityState.MissingCredentials, genReason ?? "Configure a video provider API key in Vision Settings.");

                return (ModelAvailabilityState.EndpointUnavailable, genReason ?? availReason ?? "Video generation unavailable");
            }

            // can_generate is absent/null: inspect explicit availability signals before Fal cross-ref.
            if (newSubAvailable == false)
                return (ModelAvailabilityState.EndpointUnavailable, genReason ?? availReason ?? "Video endpoint unavailable");

            if (credConfigured == false)
                return (ModelAvailabilityState.MissingCredentials, genReason ?? "Configure a video provider API key in Vision Settings.");

            if (credConfigured == true)
                return (ModelAvailabilityState.Ready, null);

            if (string.Equals(providerName, "fal", StringComparison.OrdinalIgnoreCase)
                && falImageAvailability is { } falState
                && falState is ModelAvailabilityState.Ready
                    or ModelAvailabilityState.MissingCredentials
                    or ModelAvailabilityState.EndpointUnavailable)
            {
                var detail = falImageDetail ?? (falState == ModelAvailabilityState.MissingCredentials ? "Missing fal.ai API key" : null);
                return (falState, detail);
            }

            return (ModelAvailabilityState.Unknown, genReason ?? availReason);
        }

        private static bool IsExplicitlyDisabledStatus(string? status)
        {
            if (string.IsNullOrWhiteSpace(status)) return false;
            var s = status!.Trim();
            return string.Equals(s, "retired", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "disabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "unavailable", StringComparison.OrdinalIgnoreCase);
        }

        private static void SynthesizeImagePreferredAliases(List<ImageModelInfoDto> models)
        {
            if (models.Count == 0)
                return;

            if (!models.Any(m => string.Equals(m.ModelId, "nano-banana-3", StringComparison.OrdinalIgnoreCase)))
            {
                var match = models.FirstOrDefault(m =>
                    string.Equals(m.ModelAlias, "nano-banana-3", StringComparison.OrdinalIgnoreCase)
                    || IsNanoBanana3(m.ModelId));
                if (match != null)
                {
                    models.Add(match with
                    {
                        ModelId = "nano-banana-3",
                        ModelAlias = "nano-banana-3",
                        DisplayName = "Nano Banana 3 (Preferred)",
                        IsPreferredAlias = true,
                    });
                }
            }

            if (!models.Any(m => string.Equals(m.ModelId, "nano-banana-3-layer-decomposition", StringComparison.OrdinalIgnoreCase)))
            {
                var match = models.FirstOrDefault(m =>
                    string.Equals(m.ModelAlias, "nano-banana-3-layer-decomposition", StringComparison.OrdinalIgnoreCase)
                    || IsLayerDecomposition(m.ModelId));
                if (match != null)
                {
                    models.Add(match with
                    {
                        ModelId = "nano-banana-3-layer-decomposition",
                        ModelAlias = "nano-banana-3-layer-decomposition",
                        DisplayName = "Nano Banana 3 Layers (Preferred)",
                        IsPreferredAlias = true,
                    });
                }
            }

            if (!models.Any(m => string.Equals(m.ModelId, "auto", StringComparison.OrdinalIgnoreCase)))
            {
                // Runtime "auto" routes strictly to fal-ai/flux-2 (no ref) or fal-ai/nano-banana-2 (with ref).
                var falAutoTargets = models
                    .Where(m => string.Equals(m.ModelId, "fal-ai/flux-2", StringComparison.OrdinalIgnoreCase)
                             || string.Equals(m.ModelId, "fal-ai/nano-banana-2", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (falAutoTargets.Count == 0)
                {
                    falAutoTargets = models
                        .Where(m => !m.IsPreferredAlias
                            && string.Equals(m.ProviderName, "fal", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                }

                var (autoState, autoDetail) = CombinePreferredStates(falAutoTargets.Select(m => (m.Availability, m.AvailabilityDetail)));
                models.Add(new ImageModelInfoDto(
                    "auto",
                    "fal",
                    "auto",
                    "Auto (Flux 2 / Nano Banana 2)",
                    autoState,
                    autoDetail,
                    new[] { "1K", "2K", "4K" },
                    new[] { "1:1", "4:3", "3:4", "16:9", "9:16" },
                    Array.Empty<string>(),
                    8,
                    IsPreferredAlias: true));
            }
        }

        private static void SynthesizeVideoPreferredAliases(List<VideoModelInfoDto> models)
        {
            if (models.Any(m => string.Equals(m.ModelId, "omni", StringComparison.OrdinalIgnoreCase)))
                return;

            var omniRows = models
                .Where(m => string.Equals(m.ModelAlias, "omni", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (omniRows.Count == 0)
                return;

            var (state, detail) = CombinePreferredStates(omniRows.Select(m => (m.Availability, m.AvailabilityDetail)));
            var template = omniRows.FirstOrDefault(m => m.Availability == state) ?? omniRows[0];
            models.Add(template with
            {
                ModelId = "omni",
                ModelAlias = "omni",
                DisplayName = "Gemini Omni (Preferred)",
                Availability = state,
                AvailabilityDetail = detail,
                IsPreferredAlias = true,
            });
        }

        private static (ModelAvailabilityState State, string? Detail) CombinePreferredStates(
            IEnumerable<(ModelAvailabilityState State, string? Detail)> states)
        {
            var list = states.ToList();
            if (list.Count == 0)
                return (ModelAvailabilityState.Unknown, null);

            foreach (var item in list)
            {
                if (item.State == ModelAvailabilityState.Ready)
                    return (ModelAvailabilityState.Ready, null);
            }

            foreach (var priority in new[]
            {
                ModelAvailabilityState.CredentialStoreError,
                ModelAvailabilityState.MissingCredentials,
                ModelAvailabilityState.EndpointUnavailable,
                ModelAvailabilityState.Unknown,
            })
            {
                var hit = list.FirstOrDefault(x => x.State == priority);
                if (hit.State == priority && list.Any(x => x.State == priority))
                    return hit;
            }

            return (ModelAvailabilityState.Unknown, null);
        }

        private static string? ReadJsonString(JsonElement obj, string prop)
            => obj.ValueKind == JsonValueKind.Object
               && obj.TryGetProperty(prop, out var el)
               && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;

        private static bool? ReadJsonBool(JsonElement obj, string prop)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el))
                return null;
            return el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }

        private static int? ReadJsonInt(JsonElement obj, string prop)
        {
            if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var el))
                return null;
            return el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var val) ? val : null;
        }

        private static IReadOnlyList<string> ReadJsonStringArray(JsonElement obj, string prop)
        {
            if (obj.ValueKind != JsonValueKind.Object
                || !obj.TryGetProperty(prop, out var el)
                || el.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var list = new List<string>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var s = item.GetString();
                    if (!string.IsNullOrWhiteSpace(s))
                        list.Add(s!);
                }
            }
            return list;
        }

        private static IReadOnlyList<int> ReadJsonIntArray(JsonElement obj, string prop)
        {
            if (obj.ValueKind != JsonValueKind.Object
                || !obj.TryGetProperty(prop, out var el)
                || el.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<int>();
            }

            var list = new List<int>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n))
                    list.Add(n);
            }
            return list;
        }

        private static MediaEstimateDto ParseEstimate(JsonElement data, string requestedModel)
        {
            static string? ReadString(JsonElement obj, string name) =>
                obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

            decimal? dollars = TryGetDecimal(data, "dollars_usd");
            // Configured Fal quotes emit `max_estimated_cost_usd`; routed Veo quotes emit `maximum_estimated_cost_usd`.
            decimal? maxDollars = TryGetDecimal(data, "max_estimated_cost_usd")
                ?? TryGetDecimal(data, "maximum_estimated_cost_usd")
                ?? dollars;
            // Earlier companions returned zero alongside Vertex's external billing marker.
            var model = ReadString(data, "model") ?? requestedModel;
            if (IsVertexVeo(model) &&
                (ReadString(data, "pricing_status") == "unavailable" ||
                 (data.TryGetProperty("pricing", out var pricing) && pricing.ValueKind == JsonValueKind.Object &&
                  ReadString(pricing, "pricing_source") == "vertex-project-billing-unpriced")))
                dollars = maxDollars = null;
            var primary = ReadString(data, "primary_provider");
            string? routeNote = null;
            if (primary != null && data.TryGetProperty("candidate_routes", out var routes) && routes.ValueKind == JsonValueKind.Array)
            {
                foreach (var route in routes.EnumerateArray())
                {
                    if (route.ValueKind != JsonValueKind.Object || ReadString(route, "provider") is not { } provider ||
                        provider == primary || !route.TryGetProperty("eligible", out var eligible) || eligible.ValueKind != JsonValueKind.False)
                        continue;
                    var reason = ReadString(route, "incompatible_reason") ?? ReadString(route, "incompatible_field") ?? "Incompatible settings";
                    routeNote = $"{MediaEstimateDto.ProviderLabel(provider)} is unavailable. {reason}";
                    break;
                }
            }
            return new MediaEstimateDto(true, dollars, maxDollars,
                ReadString(data, "quote_fingerprint"), ReadString(data, "estimate_fingerprint"), model)
            {
                ClipUploadNote = ReadString(data, "clip_upload_note"),
                PrimaryProvider = primary,
                RouteNote = routeNote
            };
        }

        private static JobSubmitDto ParseJobSubmit(JsonElement data)
        {
            var jobId = Guid.Parse(data.GetProperty("job_id").GetString()!);
            var state = data.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString() ?? "queued" : "queued";
            return new JobSubmitDto(jobId, state);
        }

        private static JobStatusDto ParseJobStatus(JsonElement data, Guid jobId)
        {
            var state = data.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString() ?? "unknown" : "unknown";
            double? pct = null;
            string? msg = null;
            if (data.TryGetProperty("progress", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
            {
                if (pEl.TryGetProperty("pct", out var pctEl) && pctEl.ValueKind == JsonValueKind.Number)
                    pct = pctEl.GetDouble();
                if (pEl.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.String)
                    msg = msgEl.GetString();
            }

            Guid? resultArtifactId = null;
            if (data.TryGetProperty("result_artifact_id", out var rEl)
                && rEl.ValueKind == JsonValueKind.String
                && Guid.TryParse(rEl.GetString(), out var parsedId))
            {
                resultArtifactId = parsedId;
            }

            string? errMsg = null;
            if (data.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
            {
                if (errEl.TryGetProperty("message", out var em) && em.ValueKind == JsonValueKind.String)
                    errMsg = em.GetString();
            }

            return new JobStatusDto(jobId, state, pct, msg, resultArtifactId, errMsg);
        }

        private static JobResultDto ParseJobResult(JsonElement data, Guid jobId)
        {
            var state = data.TryGetProperty("state", out var sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString() ?? "complete" : "complete";
            var artifactId = Guid.Parse(data.GetProperty("result_artifact_id").GetString()!);
            var files = new Dictionary<string, string>(StringComparer.Ordinal);
            if (data.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in arr.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object) continue;
                    var role = entry.TryGetProperty("role", out var rEl) ? rEl.GetString() : null;
                    var path = entry.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(role) && !string.IsNullOrWhiteSpace(path))
                        files[role!] = path!;
                }
            }
            return new JobResultDto(jobId, state, artifactId, files);
        }

        private static decimal? TryGetDecimal(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d))
                return d;
            return null;
        }
    }
}
