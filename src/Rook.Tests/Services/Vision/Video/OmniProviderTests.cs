using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Vision;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video;
using Xunit;
using Http = Rook.Tests.Services.Vision.Video.Fal.FalVeoQueueAdapterTests.Http;

namespace Rook.Tests.Services.Vision.Video
{
    public sealed class OmniProviderTests
    {
        private static VideoGenerationRequest Request(VideoMode mode = VideoMode.T2V, MediaRef? source = null) =>
            TestVideoFixtures.DefaultT2vRequest(OmniCapabilities.ModelId, mode, mode == VideoMode.Edit ? 15 : 8,
                startFrame: source, endFrame: mode == VideoMode.Interp ? source : null).With(options: new OmniOptions());

        private static ResolvedVideoModel Resolve()
        {
            var registry = new DefaultVideoProviderRegistry(
                VisionProviderRegistrations.CreateVideoRegistrations(() => throw new Exception(), () => throw new Exception()));
            Assert.True(registry.TryResolve(OmniCapabilities.ModelId, out var model));
            Assert.Equal("gemini", model.ProviderName);
            return model;
        }

        [Fact]
        public void Google_quote_counts_video_output_and_rejects_unsupported_settings()
        {
            var model = Resolve();
            var estimator = new VideoCostEstimator();
            var request = Request();
            var estimate = estimator.Estimate(model, request).Estimate!;
            Assert.Equal(.556032m, estimate.DollarsUsd);
            Assert.Contains("output only", estimate.Breakdown.Single().Label);
            Assert.NotNull(estimator.Estimate(model, request.With(seed: 42)).Error);
            Assert.NotNull(estimator.Estimate(model, Request(VideoMode.Edit)).Error);
            Assert.NotNull(estimator.Estimate(model, Request(VideoMode.Extend,
                MediaRef.ForArtifact(Guid.NewGuid(), "video")).With(durationSeconds: 11)).Error);
            Assert.NotNull(model.OptionsCodec.Deserialize(new JsonObject { ["person_generation"] = "allow_all" }).Error);
            Assert.IsType<OmniOptions>(VideoRequestIntent.Normalize(request, new JsonObject()).Request.Options);
        }

        [Theory]
        [InlineData(VideoMode.T2V, "text_to_video")]
        [InlineData(VideoMode.I2V, "image_to_video")]
        [InlineData(VideoMode.Interp, "image_to_video")]
        [InlineData(VideoMode.Edit, "edit")]
        [InlineData(VideoMode.Extend, "extend")]
        public async Task Sends_one_background_interaction_with_explicit_media_task(VideoMode mode, string task)
        {
            bool video = mode is VideoMode.Edit or VideoMode.Extend;
            var source = mode == VideoMode.T2V ? null : MediaRef.ForArtifact(Guid.NewGuid(), video ? "video" : "image");
            var request = Request(mode, source);
            var inputs = new Dictionary<MediaRef, ResolvedMedia>();
            if (source != null) inputs[source] = video
                ? new ResolvedMedia(VideoFalFallbackManagerTests.ValidVideoBytes(), "video/mp4")
                : new ResolvedMedia(new byte[] { 45, 3, 0 }, "image/png");
            int sends = 0;
            var http = new Http { Send = async message =>
            {
                sends++;
                Assert.Equal(HttpMethod.Post, message.Method);
                Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions", message.RequestUri!.AbsoluteUri);
                Assert.Equal("test-only", message.Headers.GetValues("x-goog-api-key").Single());
                var body = JsonNode.Parse(await message.Content!.ReadAsStringAsync())!;
                Assert.True(body["background"]!.GetValue<bool>());
                Assert.True(body["store"]!.GetValue<bool>());
                Assert.Equal(OmniCapabilities.ModelId, body["model"]!.GetValue<string>());
                Assert.Equal(task, body["generation_config"]!["video_config"]!["task"]!.GetValue<string>());
                var format = body["response_format"]!;
                Assert.Equal(mode == VideoMode.Edit ? null : "8s", format["duration"]?.GetValue<string>());
                Assert.Equal(video ? null : "16:9", format["aspect_ratio"]?.GetValue<string>());
                var parts = body["input"]!.AsArray();
                Assert.Equal(request.Prompt, parts.Last()!["text"]!.GetValue<string>());
                Assert.Equal(source == null ? 1 : mode == VideoMode.Interp ? 3 : 2, parts.Count);
                if (source != null)
                {
                    Assert.Equal(video ? "video" : "image", parts[0]!["type"]!.GetValue<string>());
                    Assert.Equal(inputs[source].Bytes, Convert.FromBase64String(parts[0]!["data"]!.GetValue<string>()));
                }
                return Http.Json(200, "{\"id\":\"v1_job\",\"status\":\"in_progress\"}");
            }};
            var provider = new OmniProvider(() => "test-only", new HttpClient(http));
            var queued = Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(request, inputs, default));
            Assert.Equal("v1_job", queued.Handle.ProviderJobId);
            Assert.Equal(1, sends);
        }

        [Theory]
        [InlineData(401, "{\"error\":{\"status\":\"UNAUTHENTICATED\"}}", "rook.gemini.key_rejected")]
        [InlineData(200, "{\"id\":\"../malformed\"}", "submission_unknown")]
        [InlineData(502, "provider-error", "submission_unknown")]
        [InlineData(0, "", "submission_unknown")]
        public async Task Only_verified_key_rejection_is_eligible_for_fallback(int status, string body, string code)
        {
            int sends = 0;
            var http = new Http { Send = _ =>
            {
                sends++;
                if (status == 0) throw new HttpRequestException("connection reset");
                return Task.FromResult(Http.Json(status, body));
            }};
            var provider = new OmniProvider(() => "test-only", new HttpClient(http));
            var failed = Assert.IsType<FailedSubmitOutcome>(await provider.SubmitAsync(Request(), new Dictionary<MediaRef, ResolvedMedia>(), default));
            Assert.Equal(code, failed.Error.ProviderErrorCode);
            Assert.Equal(status == 401, VideoSubmissionCoordinator.FallbackReason(failed.Error) != null);
            Assert.Equal(1, sends);
        }

        [Fact]
        public async Task Recovered_poll_uses_original_id_and_never_publishes_echoed_source_media()
        {
            int polls = 0;
            var http = new Http { Send = message =>
            {
                Assert.Equal(HttpMethod.Get, message.Method);
                Assert.Equal("/v1beta/interactions/v1_job", message.RequestUri!.AbsolutePath);
                if (++polls == 1) throw new HttpRequestException("connection reset");
                return Task.FromResult(Http.Json(200, "{\"id\":\"v1_job\",\"status\":\"completed\",\"steps\":[" +
                    "{\"type\":\"user_input\",\"content\":[{\"type\":\"video\",\"mime_type\":\"video/mp4\",\"data\":\"AA==\"}]}," +
                    "{\"type\":\"model_output\",\"content\":[{\"type\":\"video\",\"mime_type\":\"video/mp4\",\"data\":\"AQID\"}]}]}"));
            }};
            var provider = new OmniProvider(() => "test-only", new HttpClient(http));
            var complete = Assert.IsType<ProviderCompleteStatusOutcome>(await provider.GetStatusAsync(new ProviderJobHandle("v1_job"), default));
            Assert.Equal("v1_job", complete.UpdatedHandle.ProviderResultToken);
            var result = Assert.IsType<SuccessResultOutcome>(await provider.FetchResultAsync(complete.UpdatedHandle, default));
            Assert.Equal(new byte[] { 1, 2, 3 }, Assert.IsType<InlineArtifactBody>(result.Envelope.Artifacts.Single().Body).Bytes);
            Assert.Equal(2, polls);
        }

        [Fact]
        public async Task Edit_reads_the_video_blob_only_when_the_source_job_is_visible()
        {
            var root = Path.Combine(Path.GetTempPath(), "rook-omni-" + Guid.NewGuid());
            try
            {
                var store = new ArtifactStore(root);
                var bytes = VideoFalFallbackManagerTests.ValidVideoBytes();
                var artifact = store.Create("generated_video", new[] { new BlobInput("video", bytes, "mp4") },
                    metadata: new Dictionary<string, JsonNode?> { ["video_job_id"] = JsonValue.Create(Guid.NewGuid().ToString()) });
                var reference = MediaRef.ForArtifact(artifact.Id, "video");
                var request = Request(VideoMode.Edit, reference);
                bool visible = false;
                var resolver = new ArtifactOnlyVideoMediaResolver(store,
                    Rook.Services.Vision.Video.Framing.VideoPreparationResources.Shared, _ => visible);
                using var hidden = await resolver.ResolveMediaAsync(request, default);
                Assert.False(hidden.Success);
                visible = true;
                using var result = await resolver.ResolveMediaAsync(request, default);
                Assert.Equal("video/mp4", result.Resolved![reference].MimeType);
                Assert.Equal(bytes, result.Resolved[reference].Bytes);
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        }

        [Fact]
        public void Ledger_preserves_edit_source_and_interaction_id_across_reopen()
        {
            var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".jsonl");
            try
            {
                var request = Request(VideoMode.Edit, MediaRef.ForArtifact(Guid.NewGuid(), "video"));
                var model = Resolve();
                var estimate = new VideoCostEstimator().Estimate(model, request).Estimate!;
                var now = DateTimeOffset.UtcNow;
                var record = VideoJobRecordFactory.From(Guid.NewGuid(), request, model, estimate, VideoJobState.Submitting, now);
                var data = VideoExecutionSnapshotTests.Data();
                data["requested_provider"] = "gemini";
                data["requested_model"] = request.Model;
                data["attempts"]![0]!["provider"] = "gemini";
                data["attempts"]![0]!["dispatch_state"] = "accepted";
                record = VideoExecutionSnapshot.Write(record, new VideoExecutionSnapshot(1, data));
                new JsonlVideoJobLedger(path).Append(VideoJobRecordFactory.WithState(record,
                    VideoJobState.Polling, now, providerHandle: new ProviderJobHandle("v1_job")));

                var restored = new JsonlVideoJobLedger(path).ReadAll().Records.Single();
                Assert.Null(VideoExecutionSnapshot.Read(restored).Error);
                Assert.Equal("v1_job", restored.ProviderHandle!.ProviderJobId);
                Assert.Equal(VideoMode.Edit, restored.NormalizedRequest.Mode);
                Assert.Equal("video", restored.NormalizedRequest.StartFrame!.Role);
            }
            finally { File.Delete(path); }
        }
    }
}
