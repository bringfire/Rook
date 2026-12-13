using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Jobs;
using Rook.Tests.Services.Vision.Fal;
using Rook.Tests.Services.Vision.Image.Jobs;
using Xunit;

namespace Rook.Tests.Services.Vision.Image
{
    public sealed class GeminiNanoBanana3Tests
    {
        private const string Model = GeminiImageCapabilities.NanoBanana3;
        private const string Layers = GeminiImageCapabilities.NanoBanana3Layers;

        private static HttpResponseMessage Response(int count)
        {
            var image = new { type = "image", mime_type = "image/png", data = Convert.ToBase64String(ImageFallbackFixture.Png) };
            return ImageFallbackFixture.Json(200, JsonSerializer.Serialize(new
            {
                steps = new object[]
                {
                    new { type = "user_input", content = new[] { image } },
                    new { type = "thought", content = new[] { image } },
                    new { type = "model_output", content = Enumerable.Repeat(image, count) }
                }
            }));
        }

        [Theory]
        [InlineData("gemini-3.1-flash-image-preview", "gemini-3.1-flash-image")]
        [InlineData("gemini-3-pro-image-preview", "gemini-3-pro-image")]
        public async Task LegacyRequestsUseEquivalentProductionId(string retired, string stable)
        {
            using var f = new ImageFallbackFixture();
            Assert.True(f.Registry.TryResolve(retired, out var model));
            Assert.Equal(stable, model.ModelId);
            Assert.Equal(stable, GeminiImageCapabilities.ResolveShortName(retired));
            Assert.Equal(ImageRoutingCodec.FalModel(stable), ImageRoutingCodec.FalModel(retired));
            await model.Provider.SubmitAsync(f.Request(retired), f.Media, CancellationToken.None);
            Assert.Equal($"/v1beta/models/{stable}:generateContent", Assert.Single(f.GoogleHttp.Requests).Uri.AbsolutePath);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task TransparentPngGenerationAndEditingUseDirectInteractions(bool edit)
        {
            using var f = new ImageFallbackFixture();
            f.GoogleHttp.OnSendAsync = (http, _) =>
            {
                Assert.Equal("2026-05-20", Assert.Single(http.Headers.GetValues("Api-Revision")));
                return Task.FromResult(Response(1));
            };
            Assert.True(f.Registry.TryResolve(Model, out var model));
            Assert.Equal(ImageSubmissionMode.AsyncImageJob, model.SubmissionMode);
            var options = new JsonObject { ["background"] = "transparent", ["thinking_level"] = "minimal" };
            var decoded = model.OptionsCodec.Deserialize(options).Options!;
            Assert.True(JsonNode.DeepEquals(options, model.OptionsCodec.Serialize(decoded)));
            var request = f.Request(Model, "8K", "auto").With(options: decoded);
            if (!edit) request = request.With(referenceImages: Array.Empty<MediaRef>());
            var result = await model.Provider.SubmitAsync(request,
                edit ? f.Media : new Dictionary<MediaRef, ResolvedMedia>(), CancellationToken.None);
            var success = Assert.IsType<SuccessResultOutcome>(Assert.IsType<SyncSubmitOutcome>(result).Result);
            Assert.Equal("image/png", Assert.Single(success.Envelope.Artifacts).DeclaredMimeType);
            var sent = Assert.Single(f.GoogleHttp.Requests);
            Assert.Equal("/v1beta/interactions", sent.Uri.AbsolutePath);
            var json = JsonNode.Parse(sent.Body!)!;
            Assert.Equal(Model, json["model"]!.GetValue<string>());
            Assert.False(json["store"]!.GetValue<bool>());
            Assert.Equal(edit ? 3 : 1, json["input"]!.AsArray().Count);
            Assert.Equal("minimal", json["generation_config"]!["thinking_level"]!.GetValue<string>());
            Assert.Equal("transparent", json["response_format"]!["background"]!.GetValue<string>());
            Assert.Equal("image/png", json["response_format"]!["mime_type"]!.GetValue<string>());
            Assert.Equal("8K", json["response_format"]!["image_size"]!.GetValue<string>());
            Assert.Null(json["response_format"]!["aspect_ratio"]);
        }

        [Theory]
        [InlineData(3, ImageJobState.Complete)]
        [InlineData(2, ImageJobState.Error)]
        public async Task LayerFilesArePublishedTogetherOrNotAtAll(int count, ImageJobState expected)
        {
            using var f = new ImageFallbackFixture();
            using var manager = new ImageJobManager(f.Registry, f.Store, null, null, null, 1, null, null,
                new JsonlImageJobLedger(Path.Combine(f.Root, "ledger.jsonl")));
            f.GoogleHttp.OnSendAsync = (_, _) => Task.FromResult(Response(count));
            var request = f.Request(Layers, "2K").With(prompt: "", referenceImages: Array.Empty<MediaRef>(),
                options: new GeminiImageOptions(numLayers: 3));
            var source = f.Media.Where(p => p.Key.Role == ImageMediaRoles.InputImage).ToDictionary(p => p.Key, p => p.Value);
            var parents = new[] { f.ParentArtifactIds[0] };
            var submit = await manager.SubmitAsync(new ImageJobStartRequest(request, source, parents), CancellationToken.None);
            var status = await ImageJobFallbackTests.Terminal(manager, submit.JobId!.Value);
            await ImageJobFallbackTests.Settled(manager);
            Assert.Equal(expected, status.State);
            var json = JsonNode.Parse(Assert.Single(f.GoogleHttp.Requests).Body!)!;
            Assert.Equal(Model, json["model"]!.GetValue<string>());
            Assert.Contains("exactly 3", json["input"]![1]!["text"]!.GetValue<string>());
            Assert.Null(json["response_format"]!["background"]);
            if (expected == ImageJobState.Error)
            {
                Assert.Null(status.ResultArtifactId);
                return;
            }
            var artifact = f.Store.Get(status.ResultArtifactId!.Value)!;
            Assert.Equal(parents, artifact.ParentIds);
            Assert.Equal(new[] { "image", "layer_1", "layer_2" }, artifact.Files.Select(file => file.Role));
            Assert.Equal("gemini", artifact.Metadata["provider"]!.GetValue<string>());
        }

        [Theory]
        [InlineData(Model, """{"background":"transparent","output_format":"jpeg"}""")]
        [InlineData(Model, """{"num_layers":4}""")]
        [InlineData(Layers, """{"num_layers":7}""")]
        [InlineData(Layers, """{"background":"transparent"}""")]
        [InlineData(GeminiImageCapabilities.NanoBananaPro, """{"background":"transparent"}""")]
        public void UnsupportedSettingsAreRejected(string model, string options)
        {
            var codec = new GeminiImageOptionsCodec();
            var decoded = codec.Deserialize(JsonNode.Parse(options)!.AsObject()).Options!;
            var request = new ImageGenerationRequest(model, "test", "2K", "", 1, null, decoded);
            Assert.False(codec.Validate(request, decoded, GeminiImageCapabilities.Models[model]).Success);
        }

        [Theory]
        [InlineData(true, true, "quote_confirmation_required")]
        [InlineData(true, false, ImageCredentialErrors.GeminiRejected)]
        [InlineData(false, true, "gemini_submission_unknown")]
        public async Task RejectedKeyOffersOnlyConfiguredFalAndLostConnectionNeverFallsBack(bool rejected, bool hasFalKey, string code)
        {
            using var f = new ImageFallbackFixture();
            using var run = new ConfiguredRun();
            var fal = ConfiguredFalRegistrationTests.ImageModel(id: "google/nano-banana-3");
            var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
            {
                new GeminiImageProviderRegistration(new GeminiImageProvider(() => "key", new HttpClient(f.GoogleHttp))),
                ConfiguredFalRegistrationTests.ImageRegistration(fal, run.Executor)
            });
            f.GoogleHttp.OnSendAsync = (_, _) => rejected
                ? Task.FromResult(ImageFallbackFixture.Json(401, """{"error":{"status":"UNAUTHENTICATED"}}"""))
                : throw new HttpRequestException();
            Assert.True(registry.TryResolve(Model, out var model));
            var request = f.Request(Model).With(options: new GeminiImageOptions(background: "transparent"));
            var result = await new ImageSubmissionExecutor(registry, () => hasFalKey).SubmitAsync(request, model, f.Media,
                new ImageExecutionContext(), CancellationToken.None);
            var failed = Assert.IsType<FailedSubmitOutcome>(result.Outcome);
            Assert.Equal(code, failed.Error.ProviderErrorCode);
            var projected = ImageFailureProjection.Build(failed.Error, "gemini", Model, result.Execution.Routing);
            Assert.Equal(rejected && hasFalKey, projected.ContainsKey("requires_quote_confirmation"));
            Assert.Equal(rejected && hasFalKey, projected.ContainsKey("fallback_model"));
            Assert.False(failed.Error.Retryable);
            Assert.Equal(rejected, result.Execution.Routing?.CredentialFailure != null);
            Assert.Same(request, result.Execution.EffectiveRequest);
            Assert.Single(f.GoogleHttp.Requests);
        }
    }
}
