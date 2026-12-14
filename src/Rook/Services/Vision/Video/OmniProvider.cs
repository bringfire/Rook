using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    // https://aistudio.google.com/docs/background-execution
    // Only an interaction ID crosses the durable provider-handle boundary.
    internal sealed class OmniProvider : IVideoProvider, IPreparedMediaVideoProvider
    {
        private const string Interactions = "https://generativelanguage.googleapis.com/v1beta/interactions";
        private static readonly HttpClient SharedHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(2),
            MaxResponseContentBufferSize = 2 * VideoArtifactMaterializer.MaxGeneratedVideoBytes,
        };
        private static readonly IReadOnlyDictionary<string, JsonNode> Empty = new Dictionary<string, JsonNode>();
        private readonly Func<string?> _getKey;
        private readonly HttpClient _http;
        // GET can return the whole MP4 even when URI delivery was requested.
        // Pass it from poll to fetch without logging or downloading it twice.
        private readonly ConditionalWeakTable<ProviderJobHandle, byte[]> _completed = new();

        internal OmniProvider(Func<string?> getKey, HttpClient? http = null)
        {
            _getKey = getKey;
            _http = http ?? SharedHttp;
        }

        public string ProviderName => OmniCapabilities.ProviderName;

        private GenerationError? ReadKey(out string key)
        {
            try { key = _getKey() ?? ""; }
            catch { key = ""; return VideoCredentialErrors.AccessFailed(); }
            return string.IsNullOrWhiteSpace(key) ? VideoCredentialErrors.Missing(ProviderName) : null;
        }

        public async Task<ProviderSubmitOutcome> SubmitAsync(VideoGenerationRequest request,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia, CancellationToken ct)
        {
            try
            {
                using var phase = await VideoPreparationResources.Shared.AcquireAsync(ct).ConfigureAwait(false);
                using var media = VideoPreparedMediaSnapshot.Capture(request, resolvedMedia, phase);
                return await SubmitPreparedAsync(request, media, () => { }, ct, phase).ConfigureAwait(false);
            }
            catch (VideoPreparationBusyException) { return new FailedSubmitOutcome(VideoSourcePreparationErrors.Busy("media")); }
            catch (ArgumentException) { return Invalid("Input media is missing or exceeds the size limit.", "media"); }
        }

        public async Task<ProviderSubmitOutcome> SubmitPreparedAsync(VideoGenerationRequest request,
            VideoPreparedMediaSnapshot preparedMedia, Action beforeDispatch, CancellationToken ct, VideoPreparationLease? phase = null)
        {
            if (request.Model != OmniCapabilities.ModelId) return Invalid("Unknown Gemini Omni model.", "model");
            var shape = CapabilityValidator.Validate(OmniCapabilities.Google, request);
            if (!shape.Success) return Invalid(shape.Message!, shape.Field);
            var options = new OmniOptionsCodec().Validate(request, request.Options, OmniCapabilities.Google);
            if (!options.Success) return Invalid(options.Message!, options.Field);
            if (OmniCapabilities.ValidateMedia(request, preparedMedia) is { } invalid) return new FailedSubmitOutcome(invalid);
            if (ReadKey(out var key) is { } error) return new FailedSubmitOutcome(error);

            try
            {
                using var owned = phase == null ? await VideoPreparationResources.Shared.AcquireAsync(ct).ConfigureAwait(false) : null;
                string? sourceUri = null;
                var clip = preparedMedia.Slots.FirstOrDefault(s => s.Role == "source_video");
                if (clip != null && UsesFiles(clip, request.Mode))
                {
                    var upload = await UploadClipAsync(clip, request.Mode, key, ct).ConfigureAwait(false);
                    if (upload.Error != null) return new FailedSubmitOutcome(upload.Error);
                    sourceUri = upload.Uri;
                }
                ct.ThrowIfCancellationRequested();
                using var post = Request(HttpMethod.Post, Interactions, key);
                post.Content = new OmniPreparedContent(request, preparedMedia, phase ?? owned!, ct, sourceUri);
                beforeDispatch();
                ct.ThrowIfCancellationRequested();
                // Only a failed initial connection is proof of non-acceptance.
                // Once headers arrive, even a failed body read is ambiguous.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(_http.Timeout);
                HttpResponseMessage response;
                try { response = await _http.SendAsync(post, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false); }
                catch (HttpRequestException ex) when (VeoClient.ConnectionWasNotEstablished(ex))
                {
                    return new FailedSubmitOutcome(new GenerationError(GenerationErrorCode.DependencyUnavailable,
                        "Could not establish a connection to Google.", false, null, "rook.gemini.not_accepted"));
                }
                using var owner = response;
                using var abort = deadline.Token.Register(response.Dispose);
                if ((int)response.StatusCode is >= 500 or 408)
                    return new FailedSubmitOutcome(VideoCredentialErrors.Unknown());
                if (!response.IsSuccessStatusCode)
                    return new FailedSubmitOutcome(await HttpErrorAsync(response).ConfigureAwait(false));

                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                var id = StringField(doc.RootElement, "id");
                return ValidId(id)
                    ? new QueuedSubmitOutcome(new ProviderJobHandle(id!))
                    : new FailedSubmitOutcome(VideoCredentialErrors.Unknown());
            }
            catch (VideoPreparationBusyException) { return new FailedSubmitOutcome(VideoSourcePreparationErrors.Busy("media")); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new FailedSubmitOutcome(VideoCredentialErrors.Unknown()); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or ObjectDisposedException)
            { return new FailedSubmitOutcome(VideoCredentialErrors.Unknown()); }
        }

        internal static bool UsesFiles(VideoPreparedMediaSlot clip, VideoMode mode) =>
            clip.ByteLength > VideoPreparationLimits.OriginalBytes || clip.EditPatch(mode) != null;

        // The background interaction can still be reading its input after acceptance.
        // Use Google's 48-hour Files expiry. Never persist the upload URL or file URI.
        private async Task<(string? Uri, GenerationError? Error)> UploadClipAsync(
            VideoPreparedMediaSlot clip, VideoMode mode, string key, CancellationToken ct)
        {
            const string origin = "https://generativelanguage.googleapis.com";
            const string endpoint = origin + "/upload/v1beta/files";
            var failure = Failed("Google could not prepare the source MP4. No generation was submitted.");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            var token = deadline.Token;
            try
            {
                using var start = Request(HttpMethod.Post, endpoint, key);
                start.Headers.Add("X-Goog-Upload-Protocol", "resumable");
                start.Headers.Add("X-Goog-Upload-Command", "start");
                start.Headers.Add("X-Goog-Upload-Header-Content-Length", clip.ByteLength.ToString(System.Globalization.CultureInfo.InvariantCulture));
                start.Headers.Add("X-Goog-Upload-Header-Content-Type", "video/mp4");
                start.Content = new StringContent("{\"file\":{\"display_name\":\"rook-source.mp4\"}}", System.Text.Encoding.UTF8, "application/json");
                using var opened = await _http.SendAsync(start, token).ConfigureAwait(false);
                if ((int)opened.StatusCode is 400 or 401 or 403)
                    return (null, await HttpErrorAsync(opened).ConfigureAwait(false));
                if (!opened.IsSuccessStatusCode || !opened.Headers.TryGetValues("X-Goog-Upload-URL", out var urls)
                    || !Uri.TryCreate(urls.FirstOrDefault(), UriKind.Absolute, out var target)
                    || target.GetLeftPart(UriPartial.Path) != endpoint || target.UserInfo.Length != 0)
                    return (null, failure);

                using var upload = new HttpRequestMessage(HttpMethod.Post, target);
                upload.Headers.Add("X-Goog-Upload-Command", "upload, finalize");
                upload.Headers.Add("X-Goog-Upload-Offset", "0");
                upload.Content = new StreamContent(clip.Buffer.OpenRead(clip.EditPatch(mode)));
                upload.Content.Headers.ContentLength = clip.ByteLength;
                upload.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("video/mp4");
                using var sent = await _http.SendAsync(upload, token).ConfigureAwait(false);
                if (!sent.IsSuccessStatusCode) return (null, failure);
                using var json = JsonDocument.Parse(await sent.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("file", out var file)
                    || StringField(file, "name") is not string name || !name.StartsWith("files/", StringComparison.Ordinal)
                    || !ValidId(name.Substring(6))) return (null, failure);

                string uri = origin + "/v1beta/" + name;
                string? state = StringField(file, "state");
                while (state == "PROCESSING")
                {
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    using var get = Request(HttpMethod.Get, uri, key);
                    using var poll = await _http.SendAsync(get, token).ConfigureAwait(false);
                    if (!poll.IsSuccessStatusCode) return (null, failure);
                    using var status = JsonDocument.Parse(await poll.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                    if (StringField(status.RootElement, "name") != name) return (null, failure);
                    state = StringField(status.RootElement, "state");
                }
                return state == "ACTIVE" ? (uri, null) : (null, failure);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            { return (null, failure); }
        }

        public async Task<ProviderStatusOutcome> GetStatusAsync(ProviderJobHandle handle, CancellationToken ct)
        {
            if (!ValidId(handle.ProviderJobId)) return new FailedStatusOutcome(InvalidHandle());
            if (ReadKey(out var key) is { } error) return new FailedStatusOutcome(error);

            // Recover a transient poll failure against the accepted ID. This
            // operation never sends a second interaction creation request.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var get = Request(HttpMethod.Get, Interactions + "/" + handle.ProviderJobId, key);
                    using var response = await _http.SendAsync(get, ct).ConfigureAwait(false);
                    if (attempt == 0 && (int)response.StatusCode is 408 or 429 or >= 500)
                    {
                        await Task.Delay(1000, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (!response.IsSuccessStatusCode)
                        return new FailedStatusOutcome(await HttpErrorAsync(response).ConfigureAwait(false));
                    using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                    var root = doc.RootElement;
                    if (StringField(root, "id") != handle.ProviderJobId) return new FailedStatusOutcome(InvalidHandle());
                    switch (StringField(root, "status"))
                    {
                        case "in_progress":
                            return new InFlightStatusOutcome(GenerationLifecycleState.Running, null);
                        case "completed":
                            var video = await ReadOutputAsync(root, key, ct).ConfigureAwait(false);
                            if (video == null) return new FailedStatusOutcome(Failed("Google returned no usable MP4 output."));
                            var complete = handle.WithResultToken(handle.ProviderJobId);
                            _completed.Add(complete, video);
                            return new ProviderCompleteStatusOutcome(complete);
                        case "cancelled":
                            return new FailedStatusOutcome(new GenerationError(GenerationErrorCode.Cancelled, "Google cancelled this interaction.", false));
                        default:
                            return new FailedStatusOutcome(Failed("Google could not complete the video interaction."));
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
                {
                    if (attempt > 0) return new FailedStatusOutcome(Unavailable());
                }
            }
        }

        private async Task<byte[]?> ReadOutputAsync(JsonElement root, string key, CancellationToken ct)
        {
            // Raw REST responses include user_input (possibly a source video)
            // as well as model_output. Never publish an echoed input as a result.
            if (!root.TryGetProperty("steps", out var steps) || steps.ValueKind != JsonValueKind.Array) return null;
            foreach (var step in steps.EnumerateArray())
            {
                if (StringField(step, "type") != "model_output" || !step.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in content.EnumerateArray())
                {
                    if (StringField(part, "type") != "video" || StringField(part, "mime_type") != "video/mp4") continue;
                    if (part.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
                        && data.TryGetBytesFromBase64(out var bytes) && bytes is { LongLength: > 0 and <= VideoArtifactMaterializer.MaxGeneratedVideoBytes })
                        return bytes;
                    if (StringField(part, "uri") is { } uri)
                        return await new VeoClient(_http).DownloadVideoAsync(key, uri, ct).ConfigureAwait(false);
                }
            }
            return null;
        }

        public async Task<ProviderResultOutcome> FetchResultAsync(ProviderJobHandle handle, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_completed.TryGetValue(handle, out var bytes))
            {
                // A rehydrated handle contains only the stable interaction ID.
                var status = await GetStatusAsync(handle, ct).ConfigureAwait(false);
                if (status is FailedStatusOutcome failure) return new FailedResultOutcome(failure.Error);
                if (status is not ProviderCompleteStatusOutcome complete ||
                    !_completed.TryGetValue(handle = complete.UpdatedHandle, out bytes))
                    return new FailedResultOutcome(Unavailable());
            }
            _completed.Remove(handle);
            var artifact = new ResultArtifact(VideoMediaRoles.Video, new InlineArtifactBody(bytes), "video/mp4", Empty);
            return new SuccessResultOutcome(new ProviderResultEnvelope(new[] { artifact }, Empty));
        }

        public async Task<ProviderCancelOutcome> CancelAsync(ProviderJobHandle handle, CancellationToken ct)
        {
            if (!ValidId(handle.ProviderJobId)) return new FailedCancelOutcome(InvalidHandle());
            if (ReadKey(out var key) is { } error) return new FailedCancelOutcome(error);
            try
            {
                using var post = Request(HttpMethod.Post, Interactions + "/" + handle.ProviderJobId + "/cancel", key);
                using var response = await _http.SendAsync(post, ct).ConfigureAwait(false);
                return response.IsSuccessStatusCode ? new CanceledOutcome()
                    : new FailedCancelOutcome(await HttpErrorAsync(response).ConfigureAwait(false));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
            { return new FailedCancelOutcome(Unavailable()); }
        }

        private static HttpRequestMessage Request(HttpMethod method, string url, string key)
        {
            var request = new HttpRequestMessage(method, url);
            request.Headers.Add("x-goog-api-key", key);
            return request;
        }

        private static string? StringField(JsonElement element, string field) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var item)
                && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

        private static bool ValidId(string? id) => id is { Length: > 0 and <= 4096 }
            && id.All(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-' or '=');

        private async Task<GenerationError> HttpErrorAsync(HttpResponseMessage response) =>
            VideoCredentialErrors.FromHttp(ProviderName, (int)response.StatusCode,
                await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        private static FailedSubmitOutcome Invalid(string message, string? field) =>
            new(new GenerationError(GenerationErrorCode.InvalidRequest, message, false, field));
        private static GenerationError InvalidHandle() =>
            new(GenerationErrorCode.InvalidRequest, "Invalid Google interaction ID.", false);
        private static GenerationError Failed(string message) => new(GenerationErrorCode.ExecutionFailed, message, false);
        private static GenerationError Unavailable() =>
            new(GenerationErrorCode.DependencyUnavailable, "The original Google interaction could not be reached.", true);
    }
}
