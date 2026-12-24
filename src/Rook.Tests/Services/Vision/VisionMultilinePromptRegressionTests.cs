using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Reconstruction.Tripo;
using Rook.Services.Vision;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Image.Fal;
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Replicate;
using Rook.Services.Vision.Image.Vertex;
using Rook.Services.Vision.Replicate;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Framing;
using Rook.Services.Vision.Video.Vertex;
using Rook.Tests.Services.Vision.Fal;
using Rook.Tests.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Vision
{
    public sealed class VisionMultilinePromptRegressionTests
    {
        private const string MultilinePrompt = "Glass pavilion\r\nWarm dusk lighting\n\tTimber soffit";
        private static readonly byte[] TinyPng =
        {
            137, 80, 78, 71, 13, 10, 26, 10,
            0, 0, 0, 13, 73, 72, 68, 82,
            0, 0, 0, 1, 0, 0, 0, 1, 8, 6, 0, 0, 0, 31, 21, 196, 137,
            0, 0, 0, 10, 73, 68, 65, 84, 120, 156, 99, 0, 1, 0, 0, 5, 0, 1, 13, 10, 45, 180,
            0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130
        };

        // ─── Legacy Image Providers ──────────────────────────────────────

        [Fact]
        public async Task Legacy_image_providers_preserve_multiline_prompts()
        {
            // GeminiImageProvider (standard)
            string? geminiBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                geminiBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"AQIDBA==\"}}]}}]}");
            })))
            {
                var provider = new GeminiImageProvider(() => "fake-key", http);
                var req = new ImageGenerationRequest(GeminiImageCapabilities.DefaultModel, MultilinePrompt, "1K", "16:9", 1, Array.Empty<MediaRef>(), new GeminiImageOptions());
                Assert.IsType<SyncSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.NotNull(geminiBody);
                Assert.Equal(MultilinePrompt, JsonNode.Parse(geminiBody!)!["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
            }

            // GeminiImageProvider (layer decomposition prepends instructions before user prompt)
            string? layersBody = null;
            var sourceRef = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            string pngB64 = Convert.ToBase64String(TinyPng);
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                layersBody = await req.Content!.ReadAsStringAsync();
                var fourImages = string.Join(",", Enumerable.Repeat($"{{\"type\":\"image\",\"data\":\"{pngB64}\"}}", 4));
                return JsonResp(HttpStatusCode.OK, $"{{\"steps\":[{{\"type\":\"model_output\",\"content\":[{fourImages}]}}]}}");
            })))
            {
                var provider = new GeminiImageProvider(() => "fake-key", http);
                var req = new ImageGenerationRequest(GeminiImageCapabilities.NanoBanana3Layers, MultilinePrompt, "1K", "16:9", 1, Array.Empty<MediaRef>(), new GeminiImageOptions());
                var media = new Dictionary<MediaRef, ResolvedMedia> { [sourceRef] = new(TinyPng, "image/png") };
                Assert.IsType<SyncSubmitOutcome>(await provider.SubmitAsync(req, media, CancellationToken.None));
                var text = JsonNode.Parse(layersBody!)!["input"]!.AsArray()
                    .First(item => item!["type"]!.GetValue<string>() == "text")!["text"]!.GetValue<string>();
                Assert.EndsWith(MultilinePrompt, text, StringComparison.Ordinal);
            }

            // VertexImageProvider
            string? vertexBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                vertexBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"candidates\":[{\"content\":{\"parts\":[{\"inlineData\":{\"mimeType\":\"image/png\",\"data\":\"AQIDBA==\"}}]}}]}");
            })))
            {
                var provider = new VertexImageProvider(new VertexTestTokenSource(), http);
                var req = new ImageGenerationRequest("vertex_ai/gemini-3.1-flash-image", MultilinePrompt, "1K", "16:9", 1, null, new GeminiImageOptions());
                Assert.IsType<SyncSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(vertexBody!)!["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
            }

            // FalImageProvider
            string? falBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                falBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"images\":[{\"url\":\"https://fal.media/result.png\",\"content_type\":\"image/png\"}]}");
            })))
            {
                var provider = new FalImageProvider(() => "fake-fal", new FalApiClient(http));
                var req = new ImageGenerationRequest(FalImageCapabilities.FluxSchnell, MultilinePrompt, "1K", "16:9", 1, Array.Empty<MediaRef>(), new FalImageOptions());
                Assert.IsType<SyncSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(falBody!)!["prompt"]!.GetValue<string>());
            }

            // ReplicateImageProvider
            string? repBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                repBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.Created, "{\"id\":\"pred-1\",\"status\":\"starting\",\"urls\":{\"get\":\"https://api.replicate.com/v1/predictions/pred-1\",\"cancel\":\"https://api.replicate.com/v1/predictions/pred-1/cancel\"}}");
            })))
            {
                var provider = new ReplicateImageProvider(() => "r8_fake", new ReplicateApiClient(http));
                var req = new ImageGenerationRequest(ReplicateImageCapabilities.Flux2Pro, MultilinePrompt, "1 MP", "16:9", 1, Array.Empty<MediaRef>(), new ReplicateImageOptions());
                Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(repBody!)!["input"]!["prompt"]!.GetValue<string>());
            }
        }

        // ─── Legacy Video Providers ──────────────────────────────────────

        [Fact]
        public async Task Legacy_video_providers_preserve_multiline_prompts()
        {
            // VeoProvider
            string? veoBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                veoBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"name\":\"models/veo-3.1-lite-generate-preview/operations/op-1\"}");
            })))
            {
                var provider = new VeoProvider(() => "fake-key", new VeoClient(http));
                var req = new VideoGenerationRequest(VeoCapabilities.DefaultModelId, VideoMode.T2V, 4, "720p", "16:9", MultilinePrompt, null, null, null, null, new VeoOptions(PersonGenerationPolicy.AllowAll), 1);
                Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(veoBody!)!["instances"]![0]!["prompt"]!.GetValue<string>());
            }

            // OmniProvider
            string? omniBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                omniBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"id\":\"inter-1\",\"status\":\"in_progress\"}");
            })))
            {
                var provider = new OmniProvider(() => "fake-key", http);
                var req = new VideoGenerationRequest(OmniCapabilities.ModelId, VideoMode.T2V, 4, "720p", "16:9", MultilinePrompt, null, null, null, null, new OmniOptions(), 1);
                Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(omniBody!)!["input"]![0]!["text"]!.GetValue<string>());
            }

            // VertexVeoProvider
            string? vertexVeoBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                vertexVeoBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"name\":\"projects/company-project/locations/us-central1/publishers/google/models/veo-3.1-fast-generate-001/operations/accepted_job\"}");
            })))
            {
                var provider = new VertexVeoProvider(new VertexTestTokenSource(), new VertexVeoClient(http));
                var req = new VideoGenerationRequest("vertex_ai/veo-3.1-fast-generate-001", VideoMode.T2V, 4, "720p", "16:9", MultilinePrompt, null, null, null, null, new VertexVeoOptions(PersonGenerationPolicy.AllowAdult), 1);
                Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(vertexVeoBody!)!["instances"]![0]!["prompt"]!.GetValue<string>());
            }

            // FalVideoProvider (Kling)
            string? falVideoBody = null;
            var startFrame = MediaRef.ForArtifact(Guid.NewGuid(), "start_frame");
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                falVideoBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"request_id\":\"fixture-job\",\"status\":\"IN_QUEUE\"}");
            })))
            {
                var provider = new FalVideoProvider(() => "fake-fal", new FalApiClient(http), new StubFalSourceTransport());
                var req = new VideoGenerationRequest(FalVideoCapabilities.KlingV3StandardI2v, VideoMode.I2V, 5, "720p", "16:9", MultilinePrompt, startFrame, null, null, null, new FalVideoOptions(), 1);
                Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(req, new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(falVideoBody!)!["prompt"]!.GetValue<string>());
            }

            // FalVeoQueueAdapter (direct Veo 3.1 T2V)
            string? falVeoBody = null;
            using (var http = new HttpClient(new CaptureHandler(async req =>
            {
                falVeoBody = await req.Content!.ReadAsStringAsync();
                return JsonResp(HttpStatusCode.OK, "{\"request_id\":\"veo-job-1\",\"status\":\"IN_QUEUE\",\"status_url\":\"https://queue.fal.run/fal-ai/veo3.1/requests/veo-job-1/status\",\"response_url\":\"https://queue.fal.run/fal-ai/veo3.1/requests/veo-job-1\",\"cancel_url\":\"https://queue.fal.run/fal-ai/veo3.1/requests/veo-job-1/cancel\"}");
            })))
            {
                var adapter = new FalVeoQueueAdapter(() => "fake-fal", new FalApiClient(http), new FalVeoBindingCatalog(), new StubFalVeoSourceTransport());
                var req = new VideoGenerationRequest("fal-ai/veo3.1", VideoMode.T2V, 4, "720p", "16:9", MultilinePrompt, null, null, null, null, new FalVeoOptions(), 1);
                using var phase = await VideoPreparationResources.Shared.AcquireAsync(CancellationToken.None);
                using var snap = VideoPreparedMediaSnapshot.Capture(req, new Dictionary<MediaRef, ResolvedMedia>(), phase);
                Assert.IsType<QueuedSubmitOutcome>(await adapter.SubmitPreparedAsync(req, snap, () => { }, CancellationToken.None, phase));
                Assert.Equal(MultilinePrompt, JsonNode.Parse(falVeoBody!)!["prompt"]!.GetValue<string>());
            }

            // FalOmniProviderRegistration payload builder
            var omniReq = new VideoGenerationRequest(FalOmniProviderRegistration.ModelId, VideoMode.T2V, 4, "720p", "16:9", MultilinePrompt, null, null, null, null, new OmniOptions(), 1);
            var omniPayload = FalOmniProviderRegistration.Payload(omniReq, new FalVeoSourceUrls(null, null, Array.Empty<string>()));
            Assert.Equal(MultilinePrompt, omniPayload["prompt"]!.GetValue<string>());
        }

        // ─── 3D Reconstruction ───────────────────────────────────────────

        [Fact]
        public async Task Reconstruction_providers_and_ledger_preserve_multiline_prompts()
        {
            const string paddedMultiline = "  line 1\nline 2  ";
            const string trimmedMultiline = "line 1\nline 2";
            const string explicitTexture = "matte ceramic\n\tsubtle grain";

            // FalReconstructionProvider: explicit texture_prompt passed unchanged
            var falTransport = new StubFalReconTransport();
            var falProvider = new FalReconstructionProvider(falTransport);
            await falProvider.SubmitAsync(new ReconstructionProviderSubmitRequest(
                "fal-ai/meshy/v6/image-to-3d",
                "fal-ai/meshy/v6/image-to-3d",
                ReconstructionOperationKind.ImageToModel,
                Prompt: paddedMultiline,
                Views: new[] { new ReconstructionProviderViewInput("front", "image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/front.png"), null, "png")) },
                ParentProviderTaskId: null,
                ParentModelAsset: null,
                Options: new JsonObject { ["should_texture"] = true, ["texture_prompt"] = explicitTexture }), CancellationToken.None);
            Assert.Equal(explicitTexture, JsonNode.Parse(falTransport.LastBody!)!["texture_prompt"]!.GetValue<string>());

            // FalReconstructionProvider: omitted texture_prompt falls back to trimmed top-level prompt
            await falProvider.SubmitAsync(new ReconstructionProviderSubmitRequest(
                "fal-ai/meshy/v6/image-to-3d",
                "fal-ai/meshy/v6/image-to-3d",
                ReconstructionOperationKind.ImageToModel,
                Prompt: paddedMultiline,
                Views: new[] { new ReconstructionProviderViewInput("front", "image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/front.png"), null, "png")) },
                ParentProviderTaskId: null,
                ParentModelAsset: null,
                Options: new JsonObject { ["should_texture"] = true }), CancellationToken.None);
            Assert.Equal(trimmedMultiline, JsonNode.Parse(falTransport.LastBody!)!["texture_prompt"]!.GetValue<string>());

            // FalReconstructionProvider: should_texture: false suppresses texture guidance
            await falProvider.SubmitAsync(new ReconstructionProviderSubmitRequest(
                "fal-ai/meshy/v6/image-to-3d",
                "fal-ai/meshy/v6/image-to-3d",
                ReconstructionOperationKind.ImageToModel,
                Prompt: paddedMultiline,
                Views: new[] { new ReconstructionProviderViewInput("front", "image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/front.png"), null, "png")) },
                ParentProviderTaskId: null,
                ParentModelAsset: null,
                Options: new JsonObject { ["should_texture"] = false }), CancellationToken.None);
            Assert.False(JsonNode.Parse(falTransport.LastBody!)!.AsObject().ContainsKey("texture_prompt"));

            // TripoReconstructionProvider: trimmed text-to-model prompt preserves internal newlines
            var tripoTransport = new StubTripoTransport();
            var tripoProvider = new TripoReconstructionProvider(tripoTransport);
            await tripoProvider.SubmitAsync(new ReconstructionProviderSubmitRequest(
                "tripo/v3.1/text-to-model",
                "v3.1-20260211",
                ReconstructionOperationKind.TextToModel,
                Prompt: paddedMultiline,
                Views: Array.Empty<ReconstructionProviderViewInput>(),
                ParentProviderTaskId: null,
                ParentModelAsset: null,
                Options: new JsonObject()), CancellationToken.None);
            Assert.Equal(trimmedMultiline, JsonNode.Parse(tripoTransport.LastBody!)!["prompt"]!.GetValue<string>());

            // ReconstructionJobLedger: single-line JSONL framing & top-level Prompt recovery (ledger does not persist texture_prompt)
            var dir = Path.Combine(Path.GetTempPath(), "rook-recon-ml-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var ledgerPath = Path.Combine(dir, "recon.jsonl");
                var ledger = new JsonlReconstructionJobLedger(ledgerPath);
                ledger.Append(ReconstructionJobLedgerRecord.Queued(
                    Guid.NewGuid(),
                    "tripo/v3.1/text-to-model",
                    Guid.Empty,
                    "none",
                    task: "text_to_3d",
                    provider: "tripo",
                    prompt: trimmedMultiline));
                var lines = File.ReadAllLines(ledgerPath);
                Assert.Single(lines);
                Assert.NotNull(JsonNode.Parse(lines[0]));
                var loaded = Assert.Single(ledger.List(10).Jobs);
                Assert.Equal(trimmedMultiline, loaded.Prompt);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        [Fact]
        public async Task Reconstruction_options_validator_accepts_multiline_string_and_manager_enforces_trimmed_2000_unit_limit()
        {
            var repo = FalConfiguredConformanceTests.Repo;
            var catalog = ReconstructionModelCatalog.LoadMerged(new[]
            {
                File.ReadAllText(Path.Combine(repo, "src", "Rook", "Services", "Reconstruction", "Fal", "fal-model-catalog.json")),
                File.ReadAllText(Path.Combine(repo, "src", "Rook", "Services", "Reconstruction", "Tripo", "tripo-model-catalog.json")),
            });
            var meshy = catalog.List(includeExperimental: true, includeHidden: true)
                .FirstOrDefault(m => m.Options?.Any(o => o.Key == "texture_prompt") == true);
            Assert.NotNull(meshy);
            var res = ReconstructionOptionsValidator.Validate(new JsonObject { ["texture_prompt"] = "rough stone\nwarm patina" }, meshy!);
            Assert.True(res.Success);
            Assert.Equal("rough stone\nwarm patina", res.Options["texture_prompt"]!.GetValue<string>());

            // ReconstructionOptionsValidator drops explicit texture_prompt when should_texture is false
            var dropped = ReconstructionOptionsValidator.Validate(
                new JsonObject { ["should_texture"] = false, ["texture_prompt"] = "rough stone\nwarm patina" },
                meshy!);
            Assert.True(dropped.Success);
            Assert.False(dropped.Options.ContainsKey("texture_prompt"));

            // ReconstructionJobManager accepts valid trimmed 2000-unit multiline prompt and rejects 2001-unit prompt
            var dir = Path.Combine(Path.GetTempPath(), "rook-recon-mgr-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var store = new ArtifactStore(Path.Combine(dir, "artifacts"));
                var ledger = new JsonlReconstructionJobLedger(Path.Combine(dir, "recon.jsonl"));
                var registry = new ReconstructionProviderRegistry();
                var downloader = new ReconstructionRemoteAssetDownloader(new HttpClient(), registry, _ => 10_000_000L);
                using var manager = new ReconstructionJobManager(
                    store,
                    catalog,
                    ledger,
                    registry,
                    new ReconstructionPackageMaterializer(store, downloader),
                    new ReconstructionPreprocessMaterializer(store, downloader));
                var valid2000 = "  " + new string('a', 1998) + "\n" + "b" + "  ";
                Assert.Equal(2000, valid2000.Trim().Length);
                var okResult = await manager.SubmitAsync(new ReconstructionSubmitRequest(
                    SourceArtifactId: Guid.Empty,
                    SourceRole: "none",
                    ModelId: "tripo/v3.1/text-to-model",
                    PreprocessingChain: Array.Empty<ReconstructionPreprocessingStageRequest>(),
                    Options: new JsonObject(),
                    EstimateRequested: false)
                {
                    Prompt = valid2000,
                }, CancellationToken.None);
                // Prompt check passes; without a registered Tripo provider submission fails later with provider error (not prompt).
                Assert.NotEqual("prompt", okResult.Failure?.Field);

                var tooLong = "  " + new string('a', 1999) + "\n" + "b" + "  ";
                Assert.Equal(2001, tooLong.Trim().Length);
                var result = await manager.SubmitAsync(new ReconstructionSubmitRequest(
                    SourceArtifactId: Guid.Empty,
                    SourceRole: "none",
                    ModelId: "tripo/v3.1/text-to-model",
                    PreprocessingChain: Array.Empty<ReconstructionPreprocessingStageRequest>(),
                    Options: new JsonObject(),
                    EstimateRequested: false)
                {
                    Prompt = tooLong,
                }, CancellationToken.None);
                Assert.False(result.Success);
                Assert.Equal("prompt", result.Failure!.Field);
                Assert.Contains("2000 characters", result.Failure.Message);
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        // ─── PromptEnhancer (3-part honest flow) ─────────────────────────

        [Fact]
        public async Task Prompt_enhancer_handles_multiline_input_compact_escaped_output_and_pretty_json_in_normalizer()
        {
            const string multilineInput = "Modern glass pavilion\nGolden hour\n\tTimber soffit";
            const string enhancedStructured = "{\"subject\":\"Modern glass pavilion\\nGolden hour\",\"camera_constraint\":\"old\"}";
            string googleResp = JsonSerializer.Serialize(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = enhancedStructured } } }, finishReason = "STOP" } }
            });
            string falResp = JsonSerializer.Serialize(new { output = enhancedStructured, partial = false });

            // 1. Multi-line user input survives both Gemini direct and Fal OpenRouter framing
            var recorded = new List<(string Url, string Body)>();
            using var http = new HttpClient(new CaptureHandler(async req =>
            {
                var body = await req.Content!.ReadAsStringAsync();
                recorded.Add((req.RequestUri!.AbsoluteUri, body));
                return req.RequestUri.Host == "fal.run"
                    ? JsonResp(HttpStatusCode.OK, falResp)
                    : JsonResp(HttpStatusCode.OK, googleResp);
            }));

            var enhancer = new PromptEnhancer(http);
            var dir = Path.Combine(Path.GetTempPath(), "rook-enh-ml-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    JsonSerializer.Serialize(new { prompt = multilineInput, context = "architecture" }))!;

                var gHandler = new VisionHandler(new ArtifactStore(Path.Combine(dir, "g")), new InlineSecrets("fake-google", "fake-fal"), enhancer, new ViewportHandler());
                var gResp = await gHandler.EnhancePromptAsync(args, CancellationToken.None);
                Assert.True(gResp.Success);

                var fHandler = new VisionHandler(new ArtifactStore(Path.Combine(dir, "f")), new InlineSecrets(null, "fake-fal"), enhancer, new ViewportHandler());
                var fResp = await fHandler.EnhancePromptAsync(args, CancellationToken.None);
                Assert.True(fResp.Success);

                Assert.Equal(2, recorded.Count);
                Assert.Contains(multilineInput, JsonNode.Parse(recorded[0].Body)!["contents"]![0]!["parts"]![0]!["text"]!.GetValue<string>());
                Assert.Contains(multilineInput, JsonNode.Parse(recorded[1].Body)!["prompt"]!.GetValue<string>());

                // 2. Returned compact JSON is single-line with escaped \n, camera directive enforced, original_prompt in metadata
                var meta = JsonNode.Parse(JsonSerializer.Serialize(gResp.Data))!["metadata"]!;
                Assert.Equal(multilineInput, meta["original_prompt"]!.GetValue<string>());
                string compact = meta["enhanced_prompt"]!.GetValue<string>();
                Assert.DoesNotContain('\n', compact);
                Assert.Contains("\\n", compact);
                var obj = JsonNode.Parse(compact)!.AsObject();
                Assert.Equal("Modern glass pavilion\nGolden hour", obj["subject"]!.GetValue<string>());
                Assert.Contains("EXACT camera angle", obj["camera_constraint"]!.GetValue<string>());

                // 3. Pretty-printed JSON containing physical newlines is accepted verbatim by configured FalModelNormalizer
                string pretty = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                Assert.Contains('\n', pretty);
                using var files = new CatalogFiles();
                var binding = FalModelNormalizerTests.Binding(files);
                var norm = new FalModelNormalizer().Normalize(binding, new FalModelInput(new JsonObject { ["prompt"] = pretty }));
                Assert.True(norm.Success);
                Assert.Equal(pretty, norm.Request!.EffectiveRequestFields["prompt"]!.GetValue<string>());
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        // ─── Fakes ───────────────────────────────────────────────────────

        private static HttpResponseMessage JsonResp(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private sealed class CaptureHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _onSend;
            internal CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> onSend) => _onSend = onSend;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _onSend(request);
        }

        private sealed class StubFalSourceTransport : IFalSourceFrameTransport
        {
            public Task<(FalSourceFrameUrls? Urls, GenerationError? Error)> ResolveAndUploadAsync(
                FalSourceFramePolicy policy, VideoGenerationRequest request, IReadOnlyDictionary<MediaRef, ResolvedMedia> media, string apiKey, CancellationToken ct)
                => Task.FromResult<(FalSourceFrameUrls?, GenerationError?)>((new FalSourceFrameUrls("https://v3.fal.media/files/fixture-source.png", null), null));
        }

        private sealed class StubFalVeoSourceTransport : IFalVeoSourceFrameTransport
        {
            public Task<(FalVeoSourceUrls? Urls, GenerationError? Error)> ResolveAndUploadVeoAsync(
                FalVeoBinding binding, VideoGenerationRequest request, VideoPreparedMediaSnapshot preparedMedia, string apiKey, CancellationToken ct, VideoPreparationLease? phase = null)
                => Task.FromResult<(FalVeoSourceUrls?, GenerationError?)>((new FalVeoSourceUrls(null, null, Array.Empty<string>()), null));
        }

        private sealed class StubFalReconTransport : IFalTransport
        {
            public string? LastBody;
            public Task<FalHttpResponse> PostJsonAsync(Uri url, string bodyJson, CancellationToken ct)
            {
                LastBody = bodyJson;
                return Task.FromResult(new FalHttpResponse(
                    200,
                    "{\"request_id\":\"recon-1\",\"status_url\":\"https://queue.fal.run/status/recon-1\",\"response_url\":\"https://queue.fal.run/response/recon-1\",\"cancel_url\":\"https://queue.fal.run/cancel/recon-1\"}",
                    new Dictionary<string, IReadOnlyList<string>>()));
            }
            public Task<FalHttpResponse> GetAsync(Uri url, CancellationToken ct) => throw new NotSupportedException();
            public Task<FalHttpResponse> SendAsync(HttpMethod method, Uri url, string? bodyJson, CancellationToken ct) => throw new NotSupportedException();
        }

        private sealed class StubTripoTransport : ITripoTransport
        {
            public string? LastBody;
            public Task<TripoHttpResponse> PostJsonAsync(string relativePath, string bodyJson, CancellationToken ct)
            {
                LastBody = bodyJson;
                return Task.FromResult(new TripoHttpResponse(
                    200,
                    "{\"code\":0,\"status\":\"success\",\"data\":{\"task_id\":\"task-ml-1\"}}",
                    new Dictionary<string, IReadOnlyList<string>>()));
            }
            public Task<TripoHttpResponse> GetAsync(string relativePath, CancellationToken ct) => throw new NotSupportedException();
            public Task<TripoHttpResponse> UploadFileAsync(byte[] bytes, string mimeType, string fileName, CancellationToken ct) => throw new NotSupportedException();
            public Task<TripoHttpResponse> UploadFileFromPathAsync(string localPath, string mimeType, string fileName, CancellationToken ct) => throw new NotSupportedException();
        }

        private sealed class InlineSecrets : IGenerationSecretStore
        {
            private readonly string? _google;
            private readonly string? _fal;
            internal InlineSecrets(string? google, string? fal) { _google = google; _fal = fal; }
            public string? GetSecret(string key) => key == GenerationSecretKeys.GeminiApiKey ? _google : key == GenerationSecretKeys.FalApiKey ? _fal : null;
            public bool HasSecret(string key) => !string.IsNullOrWhiteSpace(GetSecret(key));
            public string? GetPreview(string key) => null;
            public void SetSecret(string key, string value) { }
            public void RemoveSecret(string key) { }
        }
    }
}
