using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Vision;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Image.Fal;
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Replicate;
using Rook.Services.Vision.MediaImport;
using Xunit;
using JobFakeImageProvider = Rook.Tests.Services.Vision.Image.FakeImageProvider;

namespace Rook.Tests.Handlers
{
    /// <summary>
    /// Pure-helper tests for <see cref="VisionHandler"/>.
    ///
    /// Dispatch-level tests are NOT here — instantiating VisionHandler and
    /// calling Dispatch triggers RhinoCommon assembly resolution (via
    /// DocumentContext and RhinoApp), which fails in the xUnit test host
    /// where RhinoCommon is not on the probe path. Dispatch-level
    /// validation is covered by the live Python tests at
    /// <c>mcp_server/tests/test_vision_routes_live.py</c>, which run
    /// against a real Rhino instance.
    ///
    /// Covered here:
    /// - Artifact kind constants (pinned strings; changing them
    ///   invalidates previously stored artifacts)
    /// - Validation helpers: ValidateResolution, ParseObjectBody,
    ///   RequireString
    /// - No-secret-leakage: GenericizeProviderError sanitizes API-key
    ///   query parameters from echoed URLs in provider error text
    /// - DPAPI roundtrip: <see cref="VisionSecretStoreTests"/>
    /// </summary>
    public class VisionHandlerTests
    {
        private const string FalImageToImageModel = "fal-ai/flux/dev/image-to-image";

        // ─── Artifact kind constants ────────────────────────────────────

        [Fact]
        public void ArtifactKinds_ArePinned()
        {
            Assert.Equal("generated_image", VisionHandler.ArtifactKindGeneratedImage);
            Assert.Equal("enhanced_prompt", VisionHandler.ArtifactKindEnhancedPrompt);
            Assert.Equal("depth_map", VisionHandler.ArtifactKindDepthMap);
            Assert.Equal("captured_viewport", VisionHandler.ArtifactKindCapturedViewport);
        }

        [Fact]
        public void DispatchOffUi_PublishDirectorVideo_ReachesPublisherValidation()
        {
            var directorRoot = CreateTempRoot("rook-director-publish-dispatch-root");
            var previousDirectorRoot = Environment.GetEnvironmentVariable("ROOK_DIRECTOR_OUTPUT_ROOT");
            Environment.SetEnvironmentVariable("ROOK_DIRECTOR_OUTPUT_ROOT", directorRoot);
            try
            {
                var handler = NewDispatchHandler();

                var response = handler.DispatchOffUi("{\"op\":\"publish_director_video\"}");

                Assert.False(response.Success);
                var data = Assert.IsType<JsonObject>(response.Data);
                Assert.Equal("artifact_boundary_mismatch", data["code"]!.GetValue<string>());
                Assert.Equal("manifest_fact_mismatch", data["managed_subcode"]!.GetValue<string>());
                Assert.Contains("run_id", data["message"]!.GetValue<string>());
            }
            finally
            {
                Environment.SetEnvironmentVariable("ROOK_DIRECTOR_OUTPUT_ROOT", previousDirectorRoot);
                try { Directory.Delete(directorRoot, recursive: true); } catch { }
            }
        }

        [Fact]
        public void Dispatch_PublishDirectorVideo_RejectsNonOffUiDispatcher()
        {
            var handler = NewDispatchHandler();

            var response = handler.Dispatch("{\"op\":\"publish_director_video\"}");

            Assert.False(response.Success);
            var message = Assert.IsType<string>(response.Data);
            Assert.Equal(
                "op 'publish_director_video' must be routed through the off-UI dispatcher, not the sync UI-thread dispatcher.",
                message);
        }

        [Fact]
        public void Dispatch_GetPresentationDiagnostics_ReturnsOkWithJsonDump()
        {
            var handler = NewDispatchHandler();

            var response = handler.Dispatch("{\"op\":\"get_presentation_diagnostics\"}");

            Assert.True(response.Success);
            var data = Assert.IsType<string>(response.Data);
            // Registry contents vary across the suite (other tests may
            // hold live surfaces) — pin only the JSON-array dump shape.
            Assert.StartsWith("[", data.TrimStart());
        }

        [Fact]
        public void Dispatch_RepairPresentation_ReturnsScheduledCountImmediately()
        {
            var handler = NewDispatchHandler();

            var response = handler.Dispatch("{\"op\":\"repair_presentation\"}");

            // Accepted-and-scheduled: the op returns scheduled:<n>
            // synchronously and never blocks on the gapped toggle.
            Assert.True(response.Success);
            var data = Assert.IsType<string>(response.Data);
            Assert.StartsWith("scheduled:", data);
        }

        [Fact]
        public async Task DispatchAsync_PublishDirectorVideo_RejectsNonOffUiDispatcher()
        {
            var handler = NewDispatchHandler();

            var response = await handler.DispatchAsync("{\"op\":\"publish_director_video\"}");

            Assert.False(response.Success);
            var message = Assert.IsType<string>(response.Data);
            Assert.Equal(
                "op 'publish_director_video' must be routed through the off-UI dispatcher, not the async dispatcher.",
                message);
        }

        [Fact]
        public void BuildArtifactCountsByKind_IncludesAllVisionKinds()
        {
            var tempDir = Path.Combine(Path.GetTempPath(),
                "rook-vision-artifact-counts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var artifactStore = new ArtifactStore(tempDir);
                artifactStore.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", new byte[] { 1 }, "png") });
                artifactStore.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", new byte[] { 2 }, "png") });
                artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput("image", new byte[] { 3 }, "png") });
                artifactStore.Create(
                    VisionHandler.ArtifactKindEnhancedPrompt,
                    new[] { new BlobInput("prompt", new byte[] { 4 }, "json") });

                var counts = VisionHandler.BuildArtifactCountsByKind(artifactStore.List());

                Assert.Equal(2, counts[VisionHandler.ArtifactKindGeneratedImage]);
                Assert.Equal(1, counts[VisionHandler.ArtifactKindCapturedViewport]);
                Assert.Equal(1, counts[VisionHandler.ArtifactKindEnhancedPrompt]);
                Assert.Equal(0, counts[VisionHandler.ArtifactKindDepthMap]);
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildOpenFolderStartInfo_UsesShellExecuteForCanonicalFolderPath()
        {
            var path = Path.Combine(Path.GetTempPath(), "rook-vision-artifacts-test");

            var psi = VisionHandler.BuildOpenFolderStartInfo(path);

            Assert.Equal(Path.GetFullPath(path), psi.FileName);
            Assert.True(psi.UseShellExecute);
        }

        [Fact]
        public async Task GenerateAsync_routes_through_image_provider_registry()
        {
            var root = CreateTempRoot("rook-vision-generate-registry");
            var settingsPath = Path.Combine(root, "RookSettings.json");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
                var referencePath = Path.Combine(root, "reference.png");
                File.WriteAllBytes(referencePath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var secrets = new VisionSecretStore(new RookSettingsStore(settingsPath));
                secrets.SetGeminiApiKey("test-gemini-key");
                var provider = new FakeImageProvider();
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new GeminiImageProviderRegistration(provider),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    secrets,
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "reference_image_paths": [ "{{JsonEncodedText.Encode(referencePath)}}" ],
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "16:9"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.True(response.Success);
                Assert.NotNull(provider.CapturedRequest);
                Assert.Equal(GeminiImageCapabilities.NanoBanana2, provider.CapturedRequest!.Model);
                Assert.Equal("1K", provider.CapturedRequest.Resolution);
                Assert.Equal("16:9", provider.CapturedRequest.AspectRatio);
                Assert.Single(provider.CapturedRequest.ReferenceImages!);
                Assert.Equal(2, provider.CapturedMedia!.Count);
                var artifact = Assert.Single(artifactStore.List());
                Assert.Equal(VisionHandler.ArtifactKindGeneratedImage, artifact.Kind);
                Assert.Equal("generated-by-provider", artifact.Metadata["model"]!.GetValue<string>());
                Assert.Equal("image/png", artifact.Metadata["mime_type"]!.GetValue<string>());
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_rejects_unknown_full_gemini_model_without_provider_call()
        {
            var root = CreateTempRoot("rook-vision-generate-unknown-model");
            var settingsPath = Path.Combine(root, "RookSettings.json");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var secrets = new VisionSecretStore(new RookSettingsStore(settingsPath));
                secrets.SetGeminiApiKey("test-gemini-key");
                var provider = new FakeImageProvider();
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new GeminiImageProviderRegistration(provider),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    secrets,
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "gemini-future-image-preview",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.False(response.Success);
                Assert.Null(provider.CapturedRequest);
                Assert.Equal("model_unavailable", Assert.IsType<Dictionary<string, object?>>(response.Data)["code"]);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_resolved_non_gemini_provider_does_not_require_gemini_key_or_resolution()
        {
            var root = CreateTempRoot("rook-vision-generate-non-gemini");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var secrets = new VisionSecretStore(new RookSettingsStore(
                    Path.Combine(root, "RookSettings.json")));
                var provider = new FakeImageProvider(providerName: "custom");
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: "custom",
                        modelId: "custom-image-model"),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    secrets,
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "custom-image-model",
                      "resolution": "custom-resolution",
                      "aspect_ratio": "custom-aspect"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.True(response.Success);
                Assert.NotNull(provider.CapturedRequest);
                Assert.Equal("custom-image-model", provider.CapturedRequest!.Model);
                Assert.Equal("custom-resolution", provider.CapturedRequest.Resolution);
                Assert.Equal("custom-aspect", provider.CapturedRequest.AspectRatio);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_prefers_exact_registry_model_before_gemini_short_name_fallback()
        {
            var root = CreateTempRoot("rook-vision-generate-short-name-collision");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var secrets = new VisionSecretStore(new RookSettingsStore(
                    Path.Combine(root, "RookSettings.json")));
                var provider = new FakeImageProvider(providerName: "custom");
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: "custom",
                        modelId: "nano-banana-2"),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    secrets,
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "nano-banana-2",
                      "resolution": "custom-resolution",
                      "aspect_ratio": "custom-aspect"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.True(response.Success);
                Assert.NotNull(provider.CapturedRequest);
                Assert.Equal("nano-banana-2", provider.CapturedRequest!.Model);
                Assert.Equal("custom", provider.ProviderName);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_resolves_fal_image_to_image_without_gemini_key()
        {
            var root = CreateTempRoot("rook-vision-generate-default-fal");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var provider = new MissingFalKeyImageProvider();
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: FalImageCapabilities.ProviderName,
                        modelId: FalImageToImageModel,
                        resolutions: new[] { "1K" },
                        aspectRatios: new[] { "1:1" }),
                });
                var handler = new VisionHandler(
                    new ArtifactStore(Path.Combine(root, "artifacts")),
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "draw a quiet courtyard",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "{{FalImageToImageModel}}",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.False(response.Success);
                Assert.Equal(
                    "fal API key is not configured. Set it via the Vision settings " +
                    "before calling /vision/generate.",
                    response.Data);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_exact_fal_model_id_wins_before_gemini_fallback()
        {
            var root = CreateTempRoot("rook-vision-generate-exact-fal");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var provider = new MissingFalKeyImageProvider();
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: FalImageCapabilities.ProviderName,
                        modelId: FalImageToImageModel,
                        resolutions: new[] { "1K" },
                        aspectRatios: new[] { "4:3" }),
                });
                var handler = new VisionHandler(
                    new ArtifactStore(Path.Combine(root, "artifacts")),
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry);
                var args = ParseArgs($$"""
                    {
                      "prompt": "draw a quiet courtyard",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "{{FalImageToImageModel}}",
                      "resolution": "1K",
                      "aspect_ratio": "4:3"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.False(response.Success);
                var message = Assert.IsType<string>(response.Data);
                Assert.Contains("fal API key is not configured", message);
                Assert.DoesNotContain("Gemini", message);
                Assert.DoesNotContain("Unknown image model", message);
                Assert.NotNull(provider.CapturedRequest);
                Assert.Equal(FalImageToImageModel, provider.CapturedRequest!.Model);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_persists_remote_provider_artifact_through_materializer()
        {
            var root = CreateTempRoot("rook-vision-generate-remote-artifact");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var responseBytes = new byte[] { 0xFF, 0xD8, 0xFF };
                var httpHandler = new CapturingHttpMessageHandler(_ =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(responseBytes),
                    };
                    response.Content.Headers.ContentType =
                        new MediaTypeHeaderValue("image/png");
                    return response;
                });
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var provider = new FakeImageProvider(
                    providerName: "fal",
                    artifact: RemoteImageArtifact(
                        "https://cdn.example.com/fal/out.jpg?token=secret",
                        declaredMimeType: "image/jpeg"),
                    envelopeMetadata: new Dictionary<string, JsonNode>
                    {
                        ["modelVersion"] = JsonValue.Create("fal-ai/flux/schnell")!,
                    });
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: "fal",
                        modelId: FalImageCapabilities.FluxSchnell,
                        resolutions: new[] { "1K" },
                        aspectRatios: new[] { "1:1" }),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    new VisionSecretStore(new RookSettingsStore(
                        Path.Combine(root, "RookSettings.json"))),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry,
                    new ImageArtifactMaterializer(httpHandler));
                var args = ParseArgs($$"""
                    {
                      "prompt": "draw a quiet courtyard",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "fal-ai/flux/schnell",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.True(response.Success);
                Assert.Equal("https://cdn.example.com/fal/out.jpg?token=secret",
                    httpHandler.RequestUri!.ToString());
                Assert.Null(httpHandler.Authorization);
                var artifact = Assert.Single(artifactStore.List());
                Assert.Equal("image/jpeg", artifact.Metadata["mime_type"]!.GetValue<string>());
                Assert.Equal("fal-ai/flux/schnell", artifact.Metadata["model"]!.GetValue<string>());
                var imagePath = artifactStore.GetBlobAbsolutePath(artifact.Id, "image");
                Assert.Equal(responseBytes, File.ReadAllBytes(imagePath));
                Assert.EndsWith(".jpg", imagePath, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_remote_materialization_failure_returns_sanitized_failure()
        {
            var root = CreateTempRoot("rook-vision-generate-remote-failure");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 9, 8, 7 });

                var httpHandler = new CapturingHttpMessageHandler(_ =>
                    new HttpResponseMessage(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent(
                            "raw remote detail https://cdn.example.com/out.png?token=secret"),
                    });
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var provider = new FakeImageProvider(
                    providerName: "fal",
                    artifact: RemoteImageArtifact(
                        "https://cdn.example.com/out.png?token=secret"));
                var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new FakeImageProviderRegistration(
                        provider,
                        providerName: "fal",
                        modelId: FalImageCapabilities.FluxSchnell,
                        resolutions: new[] { "1K" },
                        aspectRatios: new[] { "1:1" }),
                });
                var handler = new VisionHandler(
                    artifactStore,
                    new VisionSecretStore(new RookSettingsStore(
                        Path.Combine(root, "RookSettings.json"))),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    registry,
                    new ImageArtifactMaterializer(httpHandler));
                var args = ParseArgs($$"""
                    {
                      "prompt": "draw a quiet courtyard",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "fal-ai/flux/schnell",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.False(response.Success);
                Assert.Equal(
                    "Image generation failed. Remote image artifact fetch failed with HTTP 404.",
                    response.Data);
                var message = Assert.IsType<string>(response.Data);
                Assert.DoesNotContain("token", message);
                Assert.Empty(artifactStore.List());
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_AsyncImageProviderStillFailsWithCompatibilityMessage()
        {
            var root = CreateTempRoot("rook-vision-generate-async-provider");
            try
            {
                var inputPath = Path.Combine(root, "input.png");
                File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });

                var provider = new JobFakeImageProvider
                {
                    OnSubmit = (_, _) => JobFakeImageProvider.Queued("pred-1"),
                };
                var handler = NewHandlerWithImageProvider(provider);

                var response = await handler.GenerateAsync(
                    GenerateArgs(inputPath, GeminiImageCapabilities.DefaultModel),
                    CancellationToken.None);

                Assert.False(response.Success);
                var message = Assert.IsType<string>(response.Data);
                Assert.Contains("Provider returned an async job", message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_resolves_artifact_input_and_reference_refs()
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-refs");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var pngBytes = new byte[]
                    { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
                var input = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
                var reference = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{input.Id:D}}",
                        "role": "image"
                      },
                      "reference_images": [
                        {
                          "kind": "artifact_id",
                          "artifact_id": "{{reference.Id:D}}",
                          "role": "image"
                        }
                      ],
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "16:9"
                    }
                    """);

                var result = handler.BuildImageGenerationWorkItem(args);

                Assert.True(result.Success);
                var work = result.WorkItem!;
                Assert.Contains(input.Id, work.ParentArtifactIds);
                Assert.Contains(reference.Id, work.ParentArtifactIds);
                Assert.Equal(2, work.ParentArtifactIds.Distinct().Count());
                Assert.Contains(
                    work.ResolvedMedia,
                    kvp => kvp.Key.Kind == MediaRefKind.Artifact
                        && kvp.Key.ArtifactId == input.Id
                        && kvp.Key.Role == ImageMediaRoles.InputImage
                        && kvp.Value.MimeType == "image/png");
                var refMedia = Assert.Single(work.Request.ReferenceImages!);
                Assert.Equal(MediaRefKind.Artifact, refMedia.Kind);
                Assert.Equal(reference.Id, refMedia.ArtifactId);
                Assert.Equal(ImageMediaRoles.ReferenceImage, refMedia.Role);
                Assert.Contains(
                    work.ResolvedMedia,
                    kvp => kvp.Key.Equals(refMedia)
                        && kvp.Value.MimeType == "image/png");
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_defaults_flux2_prompt_only_async_request_to_model_resolution()
        {
            var root = CreateTempRoot("rook-vision-flux2-prompt-only");
            try
            {
                var handler = new VisionHandler(
                    new ArtifactStore(Path.Combine(root, "artifacts")),
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new ReplicateImageProviderRegistration(
                            new FakeImageProvider(ReplicateImageCapabilities.ProviderName)),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "a clean studio render of a walnut chair",
                      "model": "{{ReplicateImageCapabilities.Flux2Pro}}"
                    }
                    """);

                var result = handler.BuildImageGenerationWorkItem(
                    args,
                    VisionHandler.ImageGenerationWorkItemOptions.AsyncImageJob);

                Assert.True(result.Success);
                var work = result.WorkItem!;
                Assert.Equal(ReplicateImageCapabilities.Flux2Pro, work.Request.Model);
                Assert.Equal("1 MP", work.Request.Resolution);
                Assert.Equal("1:1", work.Request.AspectRatio);
                Assert.Null(work.Request.ReferenceImages);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_allows_flux2_local_source_over_gemini_inline_cap()
        {
            var root = CreateTempRoot("rook-vision-flux2-local-source-size-policy");
            try
            {
                var inputPath = Path.Combine(root, "source.png");
                File.WriteAllBytes(inputPath, CreatePngBytes(12 * 1024 * 1024, 1024, 768));
                var handler = new VisionHandler(
                    new ArtifactStore(Path.Combine(root, "artifacts")),
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new ReplicateImageProviderRegistration(
                            new FakeImageProvider(ReplicateImageCapabilities.ProviderName)),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "{{ReplicateImageCapabilities.Flux2Pro}}",
                      "resolution": "1MP",
                      "aspect_ratio": "match_input_image"
                    }
                    """);

                var result = handler.BuildImageGenerationWorkItem(
                    args,
                    VisionHandler.ImageGenerationWorkItemOptions.AsyncImageJob);

                Assert.True(result.Success);
                var work = result.WorkItem!;
                Assert.Equal(ReplicateImageCapabilities.Flux2Pro, work.Request.Model);
                Assert.Single(work.ResolvedMedia);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_keeps_gemini_local_source_inline_cap()
        {
            var root = CreateTempRoot("rook-vision-gemini-local-source-size-policy");
            try
            {
                var inputPath = Path.Combine(root, "source.png");
                File.WriteAllBytes(inputPath, CreatePngBytes(16 * 1024 * 1024, 1024, 768));
                var handler = new VisionHandler(
                    new ArtifactStore(Path.Combine(root, "artifacts")),
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                      "model": "{{GeminiImageCapabilities.DefaultModel}}",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var ex = Assert.Throws<ArgumentException>(
                    () => handler.BuildImageGenerationWorkItem(args));
                Assert.Contains("size limit", ex.Message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_rejects_artifact_input_over_image_limit()
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-size-limit");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var oversizedBytes = new byte[(int)VisionHandler.MaxAggregateImageBytes + 1];
                var input = artifactStore.Create(
                    MediaImportConstants.ImportedImageKind,
                    new[] { new BlobInput(ImageMediaRoles.Image, oversizedBytes, "png") });
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{input.Id:D}}",
                        "role": "image"
                      },
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var result = handler.BuildImageGenerationWorkItem(args);

                Assert.False(result.Success);
                var message = Assert.IsType<string>(result.Failure?.Data);
                Assert.Contains("size limit", message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BuildImageGenerationWorkItem_counts_duplicate_artifact_reference_occurrences_for_aggregate_limit()
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-duplicate-aggregate");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var input = artifactStore.Create(
                    MediaImportConstants.ImportedImageKind,
                    new[] { new BlobInput(ImageMediaRoles.Image, new byte[] { 1 }, "png") });
                var referenceBytes = new byte[6 * 1024 * 1024];
                var reference = artifactStore.Create(
                    MediaImportConstants.ImportedImageKind,
                    new[] { new BlobInput(ImageMediaRoles.Image, referenceBytes, "png") });
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{input.Id:D}}",
                        "role": "image"
                      },
                      "reference_images": [
                        {
                          "kind": "artifact_id",
                          "artifact_id": "{{reference.Id:D}}",
                          "role": "image"
                        },
                        {
                          "kind": "artifact_id",
                          "artifact_id": "{{reference.Id:D}}",
                          "role": "image"
                        },
                        {
                          "kind": "artifact_id",
                          "artifact_id": "{{reference.Id:D}}",
                          "role": "image"
                        }
                      ],
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var result = handler.BuildImageGenerationWorkItem(args);

                Assert.False(result.Success);
                var message = Assert.IsType<string>(result.Failure?.Data);
                Assert.Contains("Aggregate image payload", message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_artifact_input_persists_source_lineage()
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-lineage");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var pngBytes = new byte[]
                    { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
                var input = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
                var provider = new FakeImageProvider();
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(provider),
                    }));
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{input.Id:D}}",
                        "role": "image"
                      },
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var response = await handler.GenerateAsync(args, CancellationToken.None);

                Assert.True(response.Success);
                var generated = Assert.Single(
                    artifactStore.List(),
                    a => a.Kind == VisionHandler.ArtifactKindGeneratedImage);
                Assert.Equal(new[] { input.Id }, generated.ParentIds);
                Assert.NotNull(provider.CapturedMedia);
                Assert.Contains(
                    provider.CapturedMedia!,
                    kvp => kvp.Key.Kind == MediaRefKind.Artifact
                        && kvp.Key.ArtifactId == input.Id
                        && kvp.Key.Role == ImageMediaRoles.InputImage);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData(@"""role"": ""thumbnail""")]
        public void BuildImageGenerationWorkItem_rejects_input_artifact_ref_without_image_role(
            string roleJson)
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-input-role");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var artifact = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[]
                    {
                        new BlobInput(
                            ImageMediaRoles.Image,
                            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 },
                            "png"),
                    });
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var roleLine = string.IsNullOrEmpty(roleJson)
                    ? string.Empty
                    : "," + Environment.NewLine + "                        " + roleJson;
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{artifact.Id:D}}"{{roleLine}}
                      },
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var ex = Assert.Throws<ArgumentException>(
                    () => handler.BuildImageGenerationWorkItem(args));

                Assert.Contains("input_image.role", ex.Message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("")]
        [InlineData(@"""role"": ""thumbnail""")]
        public void BuildImageGenerationWorkItem_rejects_reference_artifact_ref_without_image_role(
            string roleJson)
        {
            var root = CreateTempRoot("rook-vision-generate-artifact-reference-role");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var pngBytes = new byte[]
                    { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
                var input = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
                var reference = artifactStore.Create(
                    VisionHandler.ArtifactKindCapturedViewport,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler(),
                    new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                    {
                        new TestImageProviderRegistration(new FakeImageProvider()),
                    }));
                var roleLine = string.IsNullOrEmpty(roleJson)
                    ? string.Empty
                    : "," + Environment.NewLine + "                          " + roleJson;
                var args = ParseArgs($$"""
                    {
                      "prompt": "make this rendering warmer",
                      "input_image": {
                        "kind": "artifact_id",
                        "artifact_id": "{{input.Id:D}}",
                        "role": "image"
                      },
                      "reference_images": [
                        {
                          "kind": "artifact_id",
                          "artifact_id": "{{reference.Id:D}}"{{roleLine}}
                        }
                      ],
                      "model": "nano-banana-2",
                      "resolution": "1K",
                      "aspect_ratio": "1:1"
                    }
                    """);

                var ex = Assert.Throws<ArgumentException>(
                    () => handler.BuildImageGenerationWorkItem(args));

                Assert.Contains("reference_images[0].role", ex.Message);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public async Task GenerateAsync_StillRequiresInputImagePath()
        {
            var handler = NewHandlerWithSecrets(new InMemoryGenerationSecretStore());
            var args = ParseArgs("""
                {
                  "prompt": "prompt-only should not use sync generate",
                  "model": "nano-banana-2",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            var response = await handler.GenerateAsync(args, CancellationToken.None);

            Assert.False(response.Success);
            var message = Assert.IsType<string>(response.Data);
            Assert.Contains("input_image_path", message);
        }

        // ─── Import image ───────────────────────────────────────────────

        [Fact]
        public void ImportImage_ValidPng_StoresImportedImageArtifactWithMetadata()
        {
            var handler = NewDispatchHandler();
            var dir = CreateTempRoot("rook-vision-import-png");
            var path = Path.Combine(dir, "elevation.png");
            // Complete decoder-generated 2x3 PNG (IHDR + valid zlib IDAT + IEND)
            var png = new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x03,
                0x08, 0x06, 0x00, 0x00, 0x00, 0xB9, 0xEA, 0xDE, 0x81,
                0x00, 0x00, 0x00, 0x01, 0x73, 0x52, 0x47, 0x42,
                0x00, 0xAE, 0xCE, 0x1C, 0xE9,
                0x00, 0x00, 0x00, 0x04, 0x67, 0x41, 0x4D, 0x41,
                0x00, 0x00, 0xB1, 0x8F, 0x0B, 0xFC, 0x61, 0x05,
                0x00, 0x00, 0x00, 0x09, 0x70, 0x48, 0x59, 0x73,
                0x00, 0x00, 0x0E, 0xC3, 0x00, 0x00, 0x0E, 0xC3, 0x01, 0xC7, 0x6F, 0xA8, 0x64,
                0x00, 0x00, 0x00, 0x12, 0x49, 0x44, 0x41, 0x54,
                0x18, 0x57, 0x63, 0xF8, 0xCF, 0xC0, 0xF0, 0x9F, 0x01, 0x0B, 0xF8, 0xFF, 0x1F, 0x00, 0x33, 0xE7, 0x03, 0xFD,
                0x09, 0x63, 0xCA, 0xBB,
                0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
            };
            File.WriteAllBytes(path, png);

            var response = handler.DispatchOffUi($$"""
                {
                  "op": "import_image",
                  "file_path": "{{JsonEncodedText.Encode(path)}}",
                  "label": "South Elevation",
                  "note": "Batch pass 1"
                }
                """);

            Assert.True(response.Success, Convert.ToString(response.Data));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal(VisionHandler.ArtifactKindImportedImage, data["kind"]);
            Assert.True(File.Exists((string)data["file_path"]!));

            var files = Assert.IsType<List<Dictionary<string, object?>>>(data["files"]);
            var blob = Assert.Single(files);
            Assert.Equal("image", blob["role"]);

            var meta = Assert.IsType<Dictionary<string, JsonNode?>>(data["metadata"]);
            Assert.Equal("image/png", meta["mime_type"]!.GetValue<string>());
            Assert.Equal("elevation.png", meta["source_filename"]!.GetValue<string>());
            Assert.Equal("South Elevation", meta["label"]!.GetValue<string>());
            Assert.Equal("Batch pass 1", meta["note"]!.GetValue<string>());
            Assert.Equal(2, meta["width"]!.GetValue<int>());
            Assert.Equal(3, meta["height"]!.GetValue<int>());
        }

        [Fact]
        public void ImportImage_ValidJpegWebpAndGif_DetectsMimeFromMagicBytes()
        {
            var handler = NewDispatchHandler();
            var dir = CreateTempRoot("rook-vision-import-formats");

            // Genuine encoder-generated 2x3 JPEG
            var jpegBytes = new byte[]
            {
                0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01,
                0x00, 0x01, 0x00, 0x00, 0xFF, 0xDB, 0x00, 0x43, 0x00, 0x08, 0x06, 0x06, 0x07, 0x06, 0x05, 0x08,
                0x07, 0x07, 0x07, 0x09, 0x09, 0x08, 0x0A, 0x0C, 0x14, 0x0D, 0x0C, 0x0B, 0x0B, 0x0C, 0x19, 0x12,
                0x13, 0x0F, 0x14, 0x1D, 0x1A, 0x1F, 0x1E, 0x1D, 0x1A, 0x1C, 0x1C, 0x20, 0x24, 0x2E, 0x27, 0x20,
                0x22, 0x2C, 0x23, 0x1C, 0x1C, 0x28, 0x37, 0x29, 0x2C, 0x30, 0x31, 0x34, 0x34, 0x34, 0x1F, 0x27,
                0x39, 0x3D, 0x38, 0x32, 0x3C, 0x2E, 0x33, 0x34, 0x32, 0xFF, 0xDB, 0x00, 0x43, 0x01, 0x09, 0x09,
                0x09, 0x0C, 0x0B, 0x0C, 0x18, 0x0D, 0x0D, 0x18, 0x32, 0x21, 0x1C, 0x21, 0x32, 0x32, 0x32, 0x32,
                0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32,
                0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32,
                0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0x32, 0xFF, 0xC0,
                0x00, 0x11, 0x08, 0x00, 0x03, 0x00, 0x02, 0x03, 0x01, 0x22, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11,
                0x01, 0xFF, 0xC4, 0x00, 0x1F, 0x00, 0x00, 0x01, 0x05, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09,
                0x0A, 0x0B, 0xFF, 0xC4, 0x00, 0xB5, 0x10, 0x00, 0x02, 0x01, 0x03, 0x03, 0x02, 0x04, 0x03, 0x05,
                0x05, 0x04, 0x04, 0x00, 0x00, 0x01, 0x7D, 0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21,
                0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08, 0x23,
                0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17,
                0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28, 0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A,
                0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A,
                0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A,
                0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99,
                0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7,
                0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5,
                0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1,
                0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA, 0xFF, 0xC4, 0x00, 0x1F, 0x01, 0x00, 0x03,
                0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01,
                0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0xFF, 0xC4, 0x00, 0xB5, 0x11, 0x00,
                0x02, 0x01, 0x02, 0x04, 0x04, 0x03, 0x04, 0x07, 0x05, 0x04, 0x04, 0x00, 0x01, 0x02, 0x77, 0x00,
                0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13,
                0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91, 0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0, 0x15,
                0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26, 0x27,
                0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49,
                0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69,
                0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88,
                0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6,
                0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4,
                0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE2,
                0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9,
                0xFA, 0xFF, 0xDA, 0x00, 0x0C, 0x03, 0x01, 0x00, 0x02, 0x11, 0x03, 0x11, 0x00, 0x3F, 0x00, 0xF2,
                0xCB, 0x8D, 0x4A, 0xED, 0x2E, 0x65, 0x45, 0x97, 0x0A, 0xAE, 0x40, 0x1B, 0x47, 0x4C, 0xFD, 0x28,
                0xA2, 0x8A, 0xFD, 0x5B, 0x09, 0x93, 0x65, 0xD2, 0xC3, 0xD3, 0x6F, 0x0F, 0x06, 0xDA, 0x5F, 0x62,
                0x3D, 0xBD, 0x0D, 0x71, 0x59, 0xAE, 0x3E, 0x35, 0xE6, 0x95, 0x79, 0xDA, 0xEF, 0xED, 0x4B, 0xBF,
                0xA9, 0xFF, 0xD9,
            };
            var jpegPath = Path.Combine(dir, "photo.jpg");
            File.WriteAllBytes(jpegPath, jpegBytes);
            var jpegResp = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(jpegPath)}}"}""");
            Assert.True(jpegResp.Success, Convert.ToString(jpegResp.Data));
            var jpegMeta = Assert.IsType<Dictionary<string, JsonNode?>>(Assert.IsType<Dictionary<string, object?>>(jpegResp.Data)["metadata"]);
            Assert.Equal("image/jpeg", jpegMeta["mime_type"]!.GetValue<string>());
            Assert.Equal(2, jpegMeta["width"]!.GetValue<int>());
            Assert.Equal(3, jpegMeta["height"]!.GetValue<int>());

            // Genuine encoder-generated 2x3 lossless WebP (RIFF/WEBP + VP8L)
            var webpBytes = new byte[]
            {
                0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x4C,
                0x17, 0x00, 0x00, 0x00, 0x2F, 0x01, 0x80, 0x00, 0x00, 0x0F, 0x10, 0xF3, 0xBF, 0xFF, 0xF3, 0x1F,
                0x0E, 0x14, 0x02, 0x08, 0x80, 0x82, 0x26, 0xA2, 0xFF, 0xF1, 0x02, 0x00,
            };
            var webpPath = Path.Combine(dir, "render.webp");
            File.WriteAllBytes(webpPath, webpBytes);
            var webpResp = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(webpPath)}}"}""");
            if (Rook.Services.Vision.Image.WicWebpValidator.IsWebpCodecAvailable())
            {
                Assert.True(webpResp.Success, Convert.ToString(webpResp.Data));
                var webpMeta = Assert.IsType<Dictionary<string, JsonNode?>>(Assert.IsType<Dictionary<string, object?>>(webpResp.Data)["metadata"]);
                Assert.Equal("image/webp", webpMeta["mime_type"]!.GetValue<string>());
                Assert.Equal(2, webpMeta["width"]!.GetValue<int>());
                Assert.Equal(3, webpMeta["height"]!.GetValue<int>());
            }
            else
            {
                Assert.False(webpResp.Success);
                Assert.Contains("codec is unavailable", Convert.ToString(webpResp.Data) ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // Genuine encoder-generated 2x3 GIF87a (Header + GCT + Image Descriptor + LZW pixel data + Trailer)
            var gifBytes = new byte[]
            {
                0x47, 0x49, 0x46, 0x38, 0x37, 0x61, 0x02, 0x00, 0x03, 0x00, 0x81, 0x00, 0x00,
                0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x03, 0x00, 0x00,
                0x08, 0x07, 0x00, 0x01, 0x08, 0x14, 0x18, 0x20, 0x20, 0x00,
                0x3B,
            };
            var gifPath = Path.Combine(dir, "anim.gif");
            File.WriteAllBytes(gifPath, gifBytes);
            var gifResp = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(gifPath)}}"}""");
            Assert.True(gifResp.Success, Convert.ToString(gifResp.Data));
            var gifMeta = Assert.IsType<Dictionary<string, JsonNode?>>(Assert.IsType<Dictionary<string, object?>>(gifResp.Data)["metadata"]);
            Assert.Equal("image/gif", gifMeta["mime_type"]!.GetValue<string>());
            Assert.Equal(2, gifMeta["width"]!.GetValue<int>());
            Assert.Equal(3, gifMeta["height"]!.GetValue<int>());
        }

        [Fact]
        public void ImportImage_RejectsInvalidInputsAndSpoofedBytes()
        {
            var handler = NewDispatchHandler();
            var dir = CreateTempRoot("rook-vision-import-bad");

            // Non-rooted path
            var rel = handler.DispatchOffUi("""{"op":"import_image","file_path":"relative/image.png"}""");
            Assert.False(rel.Success);

            // Drive-relative path
            var driveRel = handler.DispatchOffUi("""{"op":"import_image","file_path":"C:render.png"}""");
            Assert.False(driveRel.Success);

            // UNC path
            var unc = handler.DispatchOffUi("""{"op":"import_image","file_path":"\\\\server\\share\\render.png"}""");
            Assert.False(unc.Success);

            // Missing file
            var missing = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(Path.Combine(dir, "missing.png"))}}"}""");
            Assert.False(missing.Success);

            // Directory path
            var dirResp = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(dir)}}"}""");
            Assert.False(dirResp.Success);

            // Empty file
            var emptyPath = Path.Combine(dir, "empty.png");
            File.WriteAllBytes(emptyPath, Array.Empty<byte>());
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(emptyPath)}}"}""").Success);

            // Spoofed .png containing plain text
            var fakePath = Path.Combine(dir, "fake.png");
            File.WriteAllText(fakePath, "not actually a png");
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(fakePath)}}"}""").Success);

            // Truncated IDAT PNG (non-empty IDAT + IEND whose zlib payload is invalid/truncated)
            var brokenIdatPng = Path.Combine(dir, "broken-idat.png");
            File.WriteAllBytes(brokenIdatPng, new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x03,
                0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x08, 0x49, 0x44, 0x41, 0x54,
                0x78, 0x9C, 0x63, 0x60, 0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(brokenIdatPng)}}"}""").Success);

            // Incomplete PNG (IHDR only, missing IDAT and IEND)
            var ihdrOnlyPng = Path.Combine(dir, "ihdr-only.png");
            File.WriteAllBytes(ihdrOnlyPng, new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x03,
                0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(ihdrOnlyPng)}}"}""").Success);

            // Truncated JPEG (header-only & SOF0 without SOS/EOI)
            var truncJpeg = Path.Combine(dir, "trunc.jpg");
            File.WriteAllBytes(truncJpeg, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(truncJpeg)}}"}""").Success);

            var noSosJpeg = Path.Combine(dir, "nosos.jpg");
            File.WriteAllBytes(noSosJpeg, new byte[]
            {
                0xFF, 0xD8,
                0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x03, 0x00, 0x02, 0x01, 0x01, 0x11, 0x00,
                0xFF, 0xD9,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(noSosJpeg)}}"}""").Success);

            // Truncated WebP (RIFF length exceeding buffer)
            var truncWebp = Path.Combine(dir, "trunc.webp");
            File.WriteAllBytes(truncWebp, new byte[]
            {
                0x52, 0x49, 0x46, 0x46, 0x40, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50,
                0x56, 0x50, 0x38, 0x4C, 0x08, 0x00, 0x00, 0x00,
                0x2F, 0x01, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(truncWebp)}}"}""").Success);

            // Incomplete GIF (header only, missing image descriptor and trailer)
            var truncGif = Path.Combine(dir, "trunc.gif");
            File.WriteAllBytes(truncGif, new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00, 0x3B });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(truncGif)}}"}""").Success);

            // Damaged zlib Adler-32 checksum in genuine 2x3 PNG (last byte of IDAT flipped 0xFD -> 0xFE; valid DEFLATE & chunk CRC)
            var badAdlerPng = Path.Combine(dir, "bad-adler.png");
            File.WriteAllBytes(badAdlerPng, new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x03,
                0x08, 0x06, 0x00, 0x00, 0x00, 0xB9, 0xEA, 0xDE, 0x81,
                0x00, 0x00, 0x00, 0x01, 0x73, 0x52, 0x47, 0x42,
                0x00, 0xAE, 0xCE, 0x1C, 0xE9,
                0x00, 0x00, 0x00, 0x04, 0x67, 0x41, 0x4D, 0x41,
                0x00, 0x00, 0xB1, 0x8F, 0x0B, 0xFC, 0x61, 0x05,
                0x00, 0x00, 0x00, 0x09, 0x70, 0x48, 0x59, 0x73,
                0x00, 0x00, 0x0E, 0xC3, 0x00, 0x00, 0x0E, 0xC3, 0x01, 0xC7, 0x6F, 0xA8, 0x64,
                0x00, 0x00, 0x00, 0x12, 0x49, 0x44, 0x41, 0x54,
                0x18, 0x57, 0x63, 0xF8, 0xCF, 0xC0, 0xF0, 0x9F, 0x01, 0x0B, 0xF8, 0xFF, 0x1F, 0x00, 0x33, 0xE7, 0x03, 0xFE,
                0x90, 0x6A, 0x9B, 0x01,
                0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(badAdlerPng)}}"}""").Success);

            // Synthetic container-only JPEG, WebP, and GIF fixtures with unreadable pixel data
            var fakeDecodeJpeg = Path.Combine(dir, "fake-decode.jpg");
            File.WriteAllBytes(fakeDecodeJpeg, new byte[]
            {
                0xFF, 0xD8,
                0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x03, 0x00, 0x02, 0x01, 0x01, 0x11, 0x00,
                0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
                0x00,
                0xFF, 0xD9,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(fakeDecodeJpeg)}}"}""").Success);

            var fakeDecodeWebp = Path.Combine(dir, "fake-decode.webp");
            File.WriteAllBytes(fakeDecodeWebp, new byte[]
            {
                0x52, 0x49, 0x46, 0x46, 0x14, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50,
                0x56, 0x50, 0x38, 0x4C, 0x08, 0x00, 0x00, 0x00,
                0x2F, 0x01, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(fakeDecodeWebp)}}"}""").Success);

            var fakeDecodeGif = Path.Combine(dir, "fake-decode.gif");
            File.WriteAllBytes(fakeDecodeGif, new byte[]
            {
                0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x03, 0x00, 0x00, 0x00, 0x00,
                0x2C, 0x00, 0x00, 0x00, 0x00, 0x02, 0x00, 0x03, 0x00, 0x00,
                0x02, 0x01, 0x00, 0x00,
                0x3B,
            });
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(fakeDecodeGif)}}"}""").Success);

            // Oversized (> 30 MiB)
            var bigPath = Path.Combine(dir, "big.png");
            using (var fs = new FileStream(bigPath, FileMode.Create, FileAccess.Write))
            {
                fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
                fs.SetLength(VisionHandler.MaxImportImageBytes + 1);
            }
            Assert.False(handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(bigPath)}}"}""").Success);

            // Oversized dimensions (12000 x 8000 = 96M pixels > 67,108,864 limit) rejected from IHDR before IDAT inflation
            var hugeHeaderPng = Path.Combine(dir, "huge-header.png");
            File.WriteAllBytes(hugeHeaderPng, new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x2E, 0xE0, // width: 12000
                0x00, 0x00, 0x1F, 0x40, // height: 8000
                0x08, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82,
            });
            var hugeResp = handler.DispatchOffUi($$"""{"op":"import_image","file_path":"{{JsonEncodedText.Encode(hugeHeaderPng)}}"}""");
            Assert.False(hugeResp.Success);
            Assert.Contains("exceed maximum supported import resolution", hugeResp.Data?.ToString() ?? string.Empty);
        }

        [Fact]
        public void WicWebpValidator_FailsClosedWhenCodecUnavailableOrDecodeFails()
        {
            var dims = new Rook.Services.Vision.Image.ImageDimensions(2, 2);
            var dummy = new byte[] { 0x52, 0x49, 0x46, 0x46 };

            var codecOk = Rook.Services.Vision.Image.WicWebpValidator.Validate(
                dummy,
                dims,
                (_, _) => throw new System.Runtime.InteropServices.COMException("Missing codec", unchecked((int)0x88982F50)),
                out var codecError);
            Assert.False(codecOk);
            Assert.NotNull(codecError);
            Assert.Contains("codec", codecError!, StringComparison.OrdinalIgnoreCase);

            var decodeOk = Rook.Services.Vision.Image.WicWebpValidator.Validate(
                dummy,
                dims,
                (_, _) => throw new System.Runtime.InteropServices.COMException("Corrupt pixel data", unchecked((int)0x88982F72)),
                out var decodeError);
            Assert.False(decodeOk);
            Assert.NotNull(decodeError);
            Assert.Contains("could not be decoded", decodeError!, StringComparison.OrdinalIgnoreCase);
        }

        // ─── Reveal artifact file ───────────────────────────────────────

        private static Dictionary<string, JsonElement> ParseArgs(string json)
            => VisionHandler.ParseObjectBody(json);

        private static VisionHandler NewHandlerWithImageProvider(IImageProvider provider)
            => new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-vision-image-provider")),
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler(),
                new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new TestImageProviderRegistration(provider),
                }));

        private static VisionHandler NewDispatchHandler()
            => new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-vision-dispatch")),
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler());

        private static Dictionary<string, JsonElement> GenerateArgs(
            string inputPath,
            string model)
            => ParseArgs($$"""
                {
                  "prompt": "make this rendering warmer",
                  "input_image_path": "{{JsonEncodedText.Encode(inputPath)}}",
                  "model": "{{JsonEncodedText.Encode(model)}}",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

        private sealed class FakeImageProvider : IImageProvider
        {
            private readonly ResultArtifact? _artifact;
            private readonly IReadOnlyDictionary<string, JsonNode>? _envelopeMetadata;

            public FakeImageProvider(
                string providerName = GeminiImageCapabilities.ProviderName,
                ResultArtifact? artifact = null,
                IReadOnlyDictionary<string, JsonNode>? envelopeMetadata = null)
            {
                ProviderName = providerName;
                _artifact = artifact;
                _envelopeMetadata = envelopeMetadata;
            }

            public string ProviderName { get; }
            public ImageGenerationRequest? CapturedRequest { get; private set; }
            public IReadOnlyDictionary<MediaRef, ResolvedMedia>? CapturedMedia { get; private set; }

            public Task<ProviderSubmitOutcome> SubmitAsync(
                ImageGenerationRequest request,
                IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
                CancellationToken ct)
            {
                CapturedRequest = request;
                CapturedMedia = resolvedMedia;
                var artifact = _artifact ?? InlineImageArtifact(
                    new byte[] { 1, 2, 3 },
                    "image/png",
                    "generated-by-provider");
                var envelopeMetadata = _envelopeMetadata
                    ?? new Dictionary<string, JsonNode>
                    {
                        ["modelVersion"] = JsonValue.Create("generated-by-provider")!,
                    };
                return Task.FromResult<ProviderSubmitOutcome>(
                    new SyncSubmitOutcome(
                        new SuccessResultOutcome(
                            new ProviderResultEnvelope(
                                new[] { artifact },
                                envelopeMetadata))));
            }

            public Task<ProviderStatusOutcome> GetStatusAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderCancelOutcome> CancelAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderResultOutcome> FetchResultAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();
        }

        private sealed class MissingFalKeyImageProvider : IImageProvider
        {
            public string ProviderName => FalImageCapabilities.ProviderName;
            public ImageGenerationRequest? CapturedRequest { get; private set; }

            public Task<ProviderSubmitOutcome> SubmitAsync(
                ImageGenerationRequest request,
                IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
                CancellationToken ct)
            {
                CapturedRequest = request;
                return Task.FromResult<ProviderSubmitOutcome>(
                    new FailedSubmitOutcome(new GenerationError(
                        GenerationErrorCode.DependencyUnavailable,
                        "fal API key is not configured. Set it via the Vision settings " +
                        "before calling /vision/generate.",
                        Retryable: false)));
            }

            public Task<ProviderStatusOutcome> GetStatusAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderCancelOutcome> CancelAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderResultOutcome> FetchResultAsync(
                ProviderJobHandle handle, CancellationToken ct) =>
                throw new InvalidOperationException();
        }

        private sealed class FakeImageProviderRegistration : IImageProviderRegistration
        {
            private readonly IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> _models;

            public FakeImageProviderRegistration(
                IImageProvider provider,
                string providerName,
                string modelId,
                IReadOnlyList<string>? resolutions = null,
                IReadOnlyList<string>? aspectRatios = null)
            {
                Provider = provider;
                ProviderName = providerName;
                _models = new Dictionary<string, (ImageCapability, IPricingModel<ImageGenerationRequest, ImageCapability>)>
                {
                    [modelId] = (
                        new ImageCapability(
                            Id: modelId,
                            Name: modelId,
                            Status: "preview",
                            Resolutions: resolutions ?? new[] { "custom-resolution" },
                            AspectRatios: aspectRatios ?? new[] { "custom-aspect" },
                            MaxReferenceImages: 0,
                            SupportsImageToImage: true,
                            SupportsTextToImage: true),
                        new FakeImagePricingModel()),
                };
            }

            public string ProviderName { get; }
            public ImageSubmissionMode SubmissionMode { get; } = ImageSubmissionMode.Sync;
            public IImageProvider Provider { get; }
            public IProviderOptionsCodec<ImageGenerationRequest, ImageCapability> OptionsCodec { get; }
                = new FakeImageOptionsCodec();
            public IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> Models
                => _models;
            public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; }
                = Array.Empty<ProviderSecretRequirement>();
        }

        private sealed class TestImageProviderRegistration : IImageProviderRegistration
        {
            public TestImageProviderRegistration(IImageProvider provider)
            {
                Provider = provider;
            }

            public string ProviderName => GeminiImageCapabilities.ProviderName;
            public ImageSubmissionMode SubmissionMode => ImageSubmissionMode.Sync;
            public IImageProvider Provider { get; }
            public IProviderOptionsCodec<ImageGenerationRequest, ImageCapability> OptionsCodec { get; }
                = new GeminiImageOptionsCodec();
            public IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> Models { get; }
                = new Dictionary<string, (ImageCapability, IPricingModel<ImageGenerationRequest, ImageCapability>)>
                {
                    [GeminiImageCapabilities.DefaultModel] = (
                        GeminiImageCapabilities.Models[GeminiImageCapabilities.DefaultModel],
                        new GeminiImagePricingModel()),
                };
            public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; }
                = Array.Empty<ProviderSecretRequirement>();
        }

        private sealed class FakeImageOptions : ProviderOptions
        {
        }

        private sealed class FakeImageOptionsCodec
            : IProviderOptionsCodec<ImageGenerationRequest, ImageCapability>
        {
            public ValidationResult Validate(
                ImageGenerationRequest request,
                ProviderOptions options,
                ImageCapability capability) => ValidationResult.Ok();

            public JsonObject Serialize(ProviderOptions options) => new JsonObject();

            public ProviderOptionsDecodeResult Deserialize(JsonObject json) =>
                ProviderOptionsDecodeResult.Ok(new FakeImageOptions());
        }

        private sealed class FakeImagePricingModel
            : IPricingModel<ImageGenerationRequest, ImageCapability>
        {
            public string PricingSource => "test";
            public PricingMetadataLocation MetadataLocation => PricingMetadataLocation.NotApplicable;

            public PricingResult Estimate(
                ImageGenerationRequest request,
                ImageCapability capability) =>
                PricingResult.Ok(
                    new JobPricing("USD", 0m, "call", 1m, 0m, "test"),
                    new CostEstimate(0m, 0m, false, "test-stub"));

            public JobPricing? ExtractActualSpend(
                IReadOnlyDictionary<string, IReadOnlyList<string>> responseHeaders,
                JsonNode? responseBody) => null;
        }

        private static string CreateTempRoot(string name)
        {
            var root = Path.Combine(Path.GetTempPath(), name + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            return root;
        }

        private static byte[] CreatePngBytes(int byteCount, int width, int height)
        {
            if (byteCount < 33)
                throw new ArgumentOutOfRangeException(nameof(byteCount));

            var bytes = new byte[byteCount];
            bytes[0] = 0x89;
            bytes[1] = 0x50;
            bytes[2] = 0x4E;
            bytes[3] = 0x47;
            bytes[4] = 0x0D;
            bytes[5] = 0x0A;
            bytes[6] = 0x1A;
            bytes[7] = 0x0A;
            bytes[11] = 13;
            bytes[12] = 0x49;
            bytes[13] = 0x48;
            bytes[14] = 0x44;
            bytes[15] = 0x52;
            WriteInt32BigEndian(bytes, 16, width);
            WriteInt32BigEndian(bytes, 20, height);
            bytes[24] = 8;
            bytes[25] = 2;
            return bytes;
        }

        private static void WriteInt32BigEndian(byte[] bytes, int offset, int value)
        {
            bytes[offset] = (byte)((value >> 24) & 0xFF);
            bytes[offset + 1] = (byte)((value >> 16) & 0xFF);
            bytes[offset + 2] = (byte)((value >> 8) & 0xFF);
            bytes[offset + 3] = (byte)(value & 0xFF);
        }

        private static VisionHandler NewHandlerWithSecrets(IGenerationSecretStore secrets)
            => new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-vision-secrets")),
                secrets,
                new PromptEnhancer(),
                new ViewportHandler());

        private static IReadOnlyList<Dictionary<string, object?>> AssertObjectList(
            object? value)
        {
            var items = Assert.IsAssignableFrom<IEnumerable<object>>(value);
            return items
                .Select(item => Assert.IsType<Dictionary<string, object?>>(item))
                .ToArray();
        }

        private static string ProviderName(Dictionary<string, object?> item) =>
            Assert.IsType<string>(item["provider_name"]);

        private static void AssertProviderCredential(
            IReadOnlyList<Dictionary<string, object?>> credentials,
            string providerName,
            string availability,
            string secretKey,
            string presence)
        {
            var credential = Assert.Single(
                credentials,
                c => ProviderName(c) == providerName);
            Assert.Equal(availability, Assert.IsType<string>(credential["availability"]));

            var secrets = AssertObjectList(credential["secrets"]);
            var secret = Assert.Single(
                secrets,
                s => Assert.IsType<string>(s["key"]) == secretKey);
            Assert.Equal(secretKey, Assert.IsType<string>(secret["key"]));
            Assert.Equal(presence, Assert.IsType<string>(secret["presence"]));
        }

        private static void AssertNoReplicateCredentialRequirements(
            IReadOnlyList<Dictionary<string, object?>> credentials)
        {
            foreach (var credential in credentials)
            {
                Assert.DoesNotContain(
                    AssertObjectList(credential["secrets"]),
                    s => Assert.IsType<string>(s["key"]) ==
                        GenerationSecretKeys.ReplicateApiToken);
            }
        }

        private static void AssertImageModel(
            IReadOnlyList<Dictionary<string, object?>> models,
            string modelId,
            string providerName,
            string credentialAvailability,
            string? submissionMode = null)
        {
            var model = Assert.Single(
                models,
                m => Assert.IsType<string>(m["model_id"]) == modelId);

            Assert.Equal(providerName, ProviderName(model));
            Assert.Equal(
                credentialAvailability,
                Assert.IsType<string>(model["credential_availability"]));
            if (submissionMode is not null)
                Assert.Equal(
                    submissionMode,
                    Assert.IsType<string>(model["submission_mode"]));
        }

        private static ResultArtifact InlineImageArtifact(
            byte[] bytes,
            string declaredMimeType,
            string model) =>
            new ResultArtifact(
                Role: ImageMediaRoles.Image,
                Body: new InlineArtifactBody(bytes),
                DeclaredMimeType: declaredMimeType,
                ProviderMetadata: new Dictionary<string, JsonNode>
                {
                    ["model"] = JsonValue.Create(model)!,
                });

        private static ResultArtifact RemoteImageArtifact(
            string url,
            string? declaredMimeType = null) =>
            new ResultArtifact(
                Role: ImageMediaRoles.Image,
                Body: new RemoteArtifactBody(new Uri(url)),
                DeclaredMimeType: declaredMimeType,
                ProviderMetadata: new Dictionary<string, JsonNode>
                {
                    ["model"] = JsonValue.Create("fal-ai/flux/schnell")!,
                });

        private sealed class InMemoryGenerationSecretStore : IGenerationSecretStore
        {
            private readonly Dictionary<string, string> _secrets = new(StringComparer.Ordinal);

            public string? GetSecret(string secretKey) =>
                _secrets.TryGetValue(secretKey, out var value) ? value : null;

            public void SetSecret(string secretKey, string value) =>
                _secrets[secretKey] = value;

            public void RemoveSecret(string secretKey) =>
                _secrets.Remove(secretKey);

            public bool HasSecret(string secretKey) =>
                _secrets.ContainsKey(secretKey);

            public string? GetPreview(string secretKey) =>
                HasSecret(secretKey) ? "test-preview" : null;
        }

        private sealed class CapturingHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _onSend;

            public CapturingHttpMessageHandler(
                Func<HttpRequestMessage, HttpResponseMessage> onSend)
            {
                _onSend = onSend;
            }

            public Uri? RequestUri { get; private set; }
            public AuthenticationHeaderValue? Authorization { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                RequestUri = request.RequestUri;
                Authorization = request.Headers.Authorization;
                return Task.FromResult(_onSend(request));
            }
        }

        // ─── Provider secret ops ───────────────────────────────────────

        [Fact]
        public void SetProviderSecret_SavesDeclaredFalKey()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-provider-secret-set")),
                store,
                new PromptEnhancer(),
                new ViewportHandler());
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\",\"value\":\"fal-key-value\"}");

            var response = handler.SetProviderSecret(args);

            Assert.True(response.Success);
            Assert.Equal("fal-key-value", store.GetSecret(GenerationSecretKeys.FalApiKey));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("fal", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.FalApiKey, data["secret_key"]);
            Assert.Equal(true, data["has_secret"]);
            Assert.Equal("test-preview", data["preview"]);
        }

        [Fact]
        public void SetProviderSecret_RejectsCrossProviderSecretKey()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-provider-secret-cross")),
                store,
                new PromptEnhancer(),
                new ViewportHandler());
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"gemini\",\"secret_key\":\"fal.api_key\",\"value\":\"fal-key-value\"}");

            var response = handler.SetProviderSecret(args);

            Assert.False(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
            var message = Assert.IsType<string>(response.Data);
            Assert.Contains("fal.api_key", message);
            Assert.Contains("gemini", message);
        }

        [Fact]
        public void SetProviderSecret_RejectsWhitespaceOnlyValue()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\",\"value\":\"   \"}");

            var response = handler.SetProviderSecret(args);

            Assert.False(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
            var message = Assert.IsType<string>(response.Data);
            Assert.Contains("non-empty", message);
        }

        [Fact]
        public void SetProviderSecret_AcceptsReplicateCredentialOwner()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"replicate\",\"secret_key\":\"replicate.api_token\",\"value\":\"replicate-token\"}");

            var response = handler.SetProviderSecret(args);

            Assert.True(response.Success);
            Assert.Equal("replicate-token", store.GetSecret(GenerationSecretKeys.ReplicateApiToken));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("replicate", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.ReplicateApiToken, data["secret_key"]);
            Assert.Equal(true, data["has_secret"]);
            Assert.NotNull(data["preview"]);
        }

        [Fact]
        public void ClearProviderSecret_RemovesDeclaredFalKey()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.FalApiKey, "fal-key-value");
            var handler = new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-provider-secret-clear")),
                store,
                new PromptEnhancer(),
                new ViewportHandler());
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\"}");

            var response = handler.ClearProviderSecret(args);

            Assert.True(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("fal", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.FalApiKey, data["secret_key"]);
            Assert.Equal(false, data["has_secret"]);
            Assert.Null(data["preview"]);
        }

        [Fact]
        public void ClearProviderSecret_RemovesDeclaredReplicateKey()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.ReplicateApiToken, "replicate-token");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"replicate\",\"secret_key\":\"replicate.api_token\"}");

            var response = handler.ClearProviderSecret(args);

            Assert.True(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.ReplicateApiToken));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("replicate", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.ReplicateApiToken, data["secret_key"]);
            Assert.Equal(false, data["has_secret"]);
            Assert.Null(data["preview"]);
        }

        [Fact]
        public void LegacySetApiKey_RemainsGeminiOnly()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"api_key\":\"gemini-key-value\",\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\"}");

            var response = handler.SetApiKey(args);

            Assert.True(response.Success);
            Assert.Equal("gemini-key-value", store.GetSecret(GenerationSecretKeys.GeminiApiKey));
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
        }

        [Fact]
        public async Task TestProviderSecret_WithoutCandidate_ReadsStoredSecretWithoutPersistingValidation()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.FalApiKey, "fal-stored-key");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\"}");

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            Assert.Equal("fal-stored-key", store.GetSecret(GenerationSecretKeys.FalApiKey));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("fal", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.FalApiKey, data["secret_key"]);
            Assert.Equal("inconclusive", data["validation_state"]);
        }

        [Fact]
        public async Task TestProviderSecret_WithCandidate_DoesNotSaveOrReturnCandidate()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\",\"candidate_value\":\"fal-candidate\"}");

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
            var serialized = JsonSerializer.Serialize(response.Data);
            Assert.DoesNotContain("fal-candidate", serialized);
        }

        [Fact]
        public async Task TestProviderSecret_WithBlankCandidate_FailsWithoutUsingStoredSecret()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.FalApiKey, "fal-stored-key");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\",\"candidate_value\":\"   \"}");

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.False(response.Success);
            Assert.Equal("fal-stored-key", store.GetSecret(GenerationSecretKeys.FalApiKey));
            var message = Assert.IsType<string>(response.Data);
            Assert.Contains("non-empty", message);
        }

        [Fact]
        public async Task GoogleKeyTest_ListsModelsWithoutGeneratingAndKeepsLastGoodResult()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.GeminiApiKey, "stored-key");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                """{"provider_name":"gemini","secret_key":"gemini.api_key"}""");
            int calls = 0;
            using var http = new HttpClient(new CapturingHttpMessageHandler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/v1beta/models", request.RequestUri!.AbsolutePath);
                Assert.DoesNotContain("stored-key", request.RequestUri.Query);
                Assert.Equal("stored-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
                if (++calls > 1) throw new HttpRequestException("should never reach the UI");
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent("""{"models":[{"name":"models/gemini-nano-banana-3"},{"name":"models/gemini-omni-1.2-flash"}]}""")
                };
            }));
            handler.GeminiDirectoryClient = http;
            foreach (var state in new[] { "valid", "inconclusive" })
            {
                var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);
                var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
                Assert.Equal(state, data["validation_state"]);
                var message = Assert.IsType<string>(data["message"]);
                Assert.Contains("Nano Banana 3", message);
                Assert.Contains("Omni 1.2 Flash", message);
                Assert.DoesNotContain("should never reach", message);
            }
        }

        [Fact]
        public void PreferredMediaProvider_SurvivesReopenWithoutChangingCredentials()
        {
            var path = Path.Combine(CreateTempRoot("rook-vision-preference"), "settings.json");
            var secrets = new VisionSecretStore(new RookSettingsStore(path));
            Assert.Equal("auto", secrets.ProviderPreference);
            secrets.SetGeminiApiKey("test-key");
            secrets.ProviderPreference = "fal";
            var reopened = new VisionSecretStore(new RookSettingsStore(path));
            Assert.Equal("fal", reopened.ProviderPreference);
            Assert.Equal("test-key", reopened.GetGeminiApiKey());
            Assert.Throws<ArgumentException>(() => reopened.ProviderPreference = "unknown");
        }

        [Fact]
        public async Task TestProviderSecret_FalInvalidProbe_ReturnsInvalidEnvelope()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            handler.FalCredentialProbeAsync = (_, _) => Task.FromResult(
                VisionHandler.ProviderSecretValidationResult.Invalid("fal rejected the key"));
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\",\"candidate_value\":\"fal-candidate\"}");

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("invalid", data["validation_state"]);
            Assert.Equal("fal rejected the key", data["message"]);
            Assert.Null(store.GetSecret(GenerationSecretKeys.FalApiKey));
        }

        [Fact]
        public async Task TestProviderSecret_Replicate_ReturnsInconclusiveWithoutPersistingCandidate()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.ReplicateApiToken, "replicate-stored-token");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"replicate\",\"secret_key\":\"replicate.api_token\",\"candidate_value\":\"replicate-candidate\"}");

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            Assert.Equal(
                "replicate-stored-token",
                store.GetSecret(GenerationSecretKeys.ReplicateApiToken));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("replicate", data["provider_name"]);
            Assert.Equal(GenerationSecretKeys.ReplicateApiToken, data["secret_key"]);
            Assert.Equal("inconclusive", data["validation_state"]);
            Assert.DoesNotContain("replicate-candidate", JsonSerializer.Serialize(response.Data));
            Assert.Contains("No provider-specific validation probe", data["message"]?.ToString());
        }

        [Fact]
        public async Task LegacyTestApiKey_CannotTestFalSecret()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.FalApiKey, "fal-stored-key");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                "{\"provider_name\":\"fal\",\"secret_key\":\"fal.api_key\"}");

            var response = await handler.TestApiKeyAsync(args, CancellationToken.None);

            Assert.False(response.Success);
            Assert.Contains("No API key provided or stored", response.Data?.ToString());
        }

        [Fact]
        public void GetSettingsOverview_IncludesProviderCredentialsForGeminiFalAndReplicate()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.GeminiApiKey, "gemini-secret");
            var handler = NewHandlerWithSecrets(store);

            var response = handler.GetSettingsOverview(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            var credentials = AssertObjectList(data["provider_credentials"]);
            AssertProviderCredential(
                credentials,
                "gemini",
                "available_but_unverified",
                GenerationSecretKeys.GeminiApiKey,
                "present");
            AssertProviderCredential(
                credentials,
                "fal",
                "missing_required_secret",
                GenerationSecretKeys.FalApiKey,
                "missing");
            AssertProviderCredential(
                credentials,
                "replicate",
                "missing_required_secret",
                GenerationSecretKeys.ReplicateApiToken,
                "missing");
            AssertProviderCredential(
                credentials,
                "tripo",
                "missing_required_secret",
                GenerationSecretKeys.TripoApiKey,
                "missing");
        }

        [Fact]
        public async Task TripoKeyTest_HitsBalanceEndpointWithoutSpendingCreditsOrLeakingCandidate()
        {
            var store = new InMemoryGenerationSecretStore();
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody(
                """{"provider_name":"tripo","secret_key":"tripo.api_key","candidate_value":"tsk_secret_candidate"}""");

            using var http = new HttpClient(new CapturingHttpMessageHandler(request =>
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/v3/account/balance", request.RequestUri!.AbsolutePath);
                Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
                Assert.Equal("tsk_secret_candidate", request.Headers.Authorization.Parameter);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"code":0,"status":"success","data":{"balance":1500.0,"frozen":0.0}}"""),
                };
            }));
            handler.TripoBalanceClient = http;

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            Assert.Null(store.GetSecret(GenerationSecretKeys.TripoApiKey));
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal("valid", data["validation_state"]);
            var message = Assert.IsType<string>(data["message"]);
            Assert.Contains("1500.00 credits", message);
            Assert.DoesNotContain("tsk_secret_candidate", JsonSerializer.Serialize(response.Data));
        }

        [Theory]
        [InlineData(HttpStatusCode.Unauthorized, """{"code":2,"status":"error"}""", "invalid")]
        [InlineData(HttpStatusCode.Found, "{}", "inconclusive")]
        [InlineData(HttpStatusCode.InternalServerError, "{}", "inconclusive")]
        public async Task TripoKeyTest_MapsRejectedRedirectAndServerErrors(
            HttpStatusCode statusCode, string body, string expectedState)
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.TripoApiKey, "tsk_stored");
            var handler = NewHandlerWithSecrets(store);
            var args = VisionHandler.ParseObjectBody("""{"provider_name":"tripo","secret_key":"tripo.api_key"}""");

            using var http = new HttpClient(new CapturingHttpMessageHandler(_ =>
                new HttpResponseMessage(statusCode) { Content = new StringContent(body) }));
            handler.TripoBalanceClient = http;

            var response = await handler.TestProviderSecretAsync(args, CancellationToken.None);

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.Equal(expectedState, data["validation_state"]);
        }

        [Fact]
        public void GetSettingsOverview_PreservesLegacyAvailableModelsAlias()
        {
            var handler = NewHandlerWithSecrets(new InMemoryGenerationSecretStore());

            var response = handler.GetSettingsOverview(new Dictionary<string, JsonElement>());

            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.True(data.ContainsKey("available_models"));
            Assert.True(data.ContainsKey("has_api_key"));
            Assert.True(data.ContainsKey("api_key_preview"));
        }

        [Fact]
        public void GetSettingsOverview_WithLegacyVisionSecretStore_DoesNotThrow()
        {
            var root = CreateTempRoot("rook-vision-settings-legacy-provider-summary");
            var settingsPath = Path.Combine(root, "RookSettings.json");
            var secrets = new VisionSecretStore(new RookSettingsStore(settingsPath));
            secrets.SetGeminiApiKey("gemini-legacy-secret");
            var handler = new VisionHandler(
                new ArtifactStore(CreateTempRoot("rook-vision-settings-legacy-artifacts")),
                secrets,
                new PromptEnhancer(),
                new ViewportHandler());

            var response = handler.GetSettingsOverview(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            var credentials = AssertObjectList(data["provider_credentials"]);
            AssertProviderCredential(
                credentials,
                "gemini",
                "available_but_unverified",
                GenerationSecretKeys.GeminiApiKey,
                "present");
            AssertProviderCredential(
                credentials,
                "fal",
                "missing_required_secret",
                GenerationSecretKeys.FalApiKey,
                "missing");
            AssertProviderCredential(
                credentials,
                "replicate",
                "missing_required_secret",
                GenerationSecretKeys.ReplicateApiToken,
                "missing");
            AssertProviderCredential(
                credentials,
                "tripo",
                "missing_required_secret",
                GenerationSecretKeys.TripoApiKey,
                "missing");
        }

        [Fact]
        public void ListImageModels_ReturnsProviderDescriptorsWithCredentialPresenceAndSubmissionMode()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.GeminiApiKey, "gemini-secret");
            var handler = NewHandlerWithSecrets(store);

            var response = handler.ListImageModels(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            var models = AssertObjectList(data["models"]);
            AssertImageModel(
                models,
                GeminiImageCapabilities.NanoBanana2,
                "gemini",
                "available_but_unverified",
                "sync");
            AssertImageModel(
                models,
                FalImageCapabilities.FluxSchnell,
                "fal",
                "missing_required_secret",
                "sync");
            AssertImageModel(
                models,
                ReplicateImageCapabilities.FluxSchnell,
                "replicate",
                "missing_required_secret",
                "async_image_job");
        }

        [Fact]
        public void ListImageModels_ExposesFalGptImage2EditAsSourceImageAsyncModel()
        {
            var handler = NewHandlerWithSecrets(new InMemoryGenerationSecretStore());

            var response = handler.ListImageModels(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var json = JsonSerializer.Serialize(response.Data);
            Assert.Contains("openai/gpt-image-2/edit", json);
            Assert.Contains("\"provider_name\":\"fal\"", json);
            Assert.Contains("\"submission_mode\":\"async_image_job\"", json);
            Assert.Contains("\"supports_image_to_image\":true", json);
            Assert.Contains("\"supports_text_to_image\":false", json);
            Assert.Contains("\"max_reference_images\":0", json);
            Assert.DoesNotContain("openai/gpt-image-2\"", json);
        }

        [Fact]
        public void ListImageModels_ReplicatePresentTokenIsAvailableButUnverified()
        {
            var store = new InMemoryGenerationSecretStore();
            store.SetSecret(GenerationSecretKeys.ReplicateApiToken, "replicate-token");
            var handler = NewHandlerWithSecrets(store);

            var response = handler.ListImageModels(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            var models = AssertObjectList(data["models"]);
            AssertImageModel(
                models,
                ReplicateImageCapabilities.FluxSchnell,
                "replicate",
                "available_but_unverified",
                "async_image_job");
        }

        [Fact]
        public void ListImageModels_DoesNotDependOnSettingsOverviewAvailableModels()
        {
            var handler = NewHandlerWithSecrets(new InMemoryGenerationSecretStore());

            var response = handler.ListImageModels(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            Assert.True(data.ContainsKey("models"));
            Assert.False(data.ContainsKey("available_models"));
        }

        [Fact]
        public void ListImageModels_WithLegacyVisionSecretStore_DoesNotThrow()
        {
            var root = CreateTempRoot("rook-vision-list-image-models-legacy-provider-summary");
            var settingsPath = Path.Combine(root, "RookSettings.json");
            var secrets = new VisionSecretStore(new RookSettingsStore(settingsPath));
            secrets.SetGeminiApiKey("gemini-legacy-secret");
            var handler = new VisionHandler(
                new ArtifactStore(Path.Combine(root, "artifacts")),
                secrets,
                new PromptEnhancer(),
                new ViewportHandler());

            var response = handler.ListImageModels(new Dictionary<string, JsonElement>());

            Assert.True(response.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
            var models = AssertObjectList(data["models"]);
            AssertImageModel(
                models,
                GeminiImageCapabilities.NanoBanana2,
                "gemini",
                "available_but_unverified",
                "sync");
            AssertImageModel(
                models,
                FalImageCapabilities.FluxSchnell,
                "fal",
                "missing_required_secret",
                "sync");
            AssertImageModel(
                models,
                ReplicateImageCapabilities.FluxSchnell,
                "replicate",
                "missing_required_secret",
                "async_image_job");
        }

        [Fact]
        public void BuildRevealFileStartInfo_SelectsCanonicalFilePath()
        {
            var path = Path.Combine(Path.GetTempPath(), "rook vision image.png");

            var psi = VisionHandler.BuildRevealFileStartInfo(path);

            Assert.Equal("explorer.exe", psi.FileName);
            Assert.Equal($"/select,\"{Path.GetFullPath(path)}\"", psi.Arguments);
        }

        [Fact]
        public void ResolveArtifactFilePathForReveal_ReturnsCanonicalBlobPath()
        {
            var root = CreateTempRoot("rook-vision-reveal-success");
            try
            {
                var store = new ArtifactStore(root);
                var artifact = store.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
                var args = ParseArgs(
                    $"{{\"artifact_id\":\"{artifact.Id:D}\",\"role\":\"image\"}}");

                var path = VisionHandler.ResolveArtifactFilePathForReveal(store, args);

                Assert.Equal(Path.GetFullPath(Path.Combine(
                    root,
                    artifact.CreatedAt.ToString("yyyy-MM-dd"),
                    artifact.Id.ToString("D"),
                    "image.png")), path);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"artifact_id\":42,\"role\":\"image\"}")]
        [InlineData("{\"artifact_id\":\"\",\"role\":\"image\"}")]
        [InlineData("{\"artifact_id\":\"not-a-guid\",\"role\":\"image\"}")]
        public void ResolveArtifactFilePathForReveal_RequiresArtifactId(string json)
        {
            var root = CreateTempRoot("rook-vision-reveal-bad-id");
            try
            {
                var store = new ArtifactStore(root);
                var args = ParseArgs(json);

                Assert.Throws<ArgumentException>(() =>
                    VisionHandler.ResolveArtifactFilePathForReveal(store, args));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Theory]
        [InlineData("{\"artifact_id\":\"00000000-0000-0000-0000-000000000000\"}")]
        [InlineData("{\"artifact_id\":\"00000000-0000-0000-0000-000000000000\",\"role\":42}")]
        [InlineData("{\"artifact_id\":\"00000000-0000-0000-0000-000000000000\",\"role\":\"\"}")]
        [InlineData("{\"artifact_id\":\"00000000-0000-0000-0000-000000000000\",\"role\":\"   \"}")]
        public void ResolveArtifactFilePathForReveal_RequiresRole(string json)
        {
            var root = CreateTempRoot("rook-vision-reveal-bad-role");
            try
            {
                var store = new ArtifactStore(root);
                var args = ParseArgs(json);

                Assert.Throws<ArgumentException>(() =>
                    VisionHandler.ResolveArtifactFilePathForReveal(store, args));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResolveArtifactFilePathForReveal_MissingRole_ThrowsKeyNotFound()
        {
            var root = CreateTempRoot("rook-vision-reveal-missing-role");
            try
            {
                var store = new ArtifactStore(root);
                var artifact = store.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("thumbnail", new byte[] { 1 }, "png") });
                var args = ParseArgs(
                    $"{{\"artifact_id\":\"{artifact.Id:D}\",\"role\":\"image\"}}");

                Assert.Throws<KeyNotFoundException>(() =>
                    VisionHandler.ResolveArtifactFilePathForReveal(store, args));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResolveArtifactFilePathForReveal_MissingBlob_ThrowsFileNotFound()
        {
            var root = CreateTempRoot("rook-vision-reveal-missing-file");
            try
            {
                var store = new ArtifactStore(root);
                var artifact = store.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", new byte[] { 1 }, "png") });
                var blobPath = store.GetBlobAbsolutePath(artifact.Id, "image");
                File.Delete(blobPath);
                var args = ParseArgs(
                    $"{{\"artifact_id\":\"{artifact.Id:D}\",\"role\":\"image\"}}");

                Assert.Throws<FileNotFoundException>(() =>
                    VisionHandler.ResolveArtifactFilePathForReveal(store, args));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ResolveArtifactFilePathForReveal_TraversalManifest_SurfacesInvalidData()
        {
            var root = CreateTempRoot("rook-vision-reveal-traversal");
            try
            {
                var store = new ArtifactStore(root);
                var artifact = store.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", new byte[] { 1 }, "png") });
                var artifactDir = Path.GetDirectoryName(store.GetBlobAbsolutePath(artifact.Id, "image"))!;
                var manifestPath = Path.Combine(artifactDir, "manifest.json");
                var manifest = File.ReadAllText(manifestPath)
                    .Replace("\"path\": \"image.png\"", "\"path\": \"..\\\\outside.png\"");
                File.WriteAllText(manifestPath, manifest);
                var args = ParseArgs(
                    $"{{\"artifact_id\":\"{artifact.Id:D}\",\"role\":\"image\"}}");

                var ex = Assert.Throws<InvalidDataException>(() =>
                    VisionHandler.ResolveArtifactFilePathForReveal(store, args));
                Assert.Contains("path", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void TryMapRevealArtifactFileException_MapsMissingArtifactAndMissingBlob()
        {
            Assert.True(VisionHandler.TryMapRevealArtifactFileException(
                new KeyNotFoundException("missing"), out var keyMessage));
            Assert.Equal(VisionHandler.RevealFileUnavailableMessage, keyMessage);

            Assert.True(VisionHandler.TryMapRevealArtifactFileException(
                new FileNotFoundException("missing"), out var fileMessage));
            Assert.Equal(VisionHandler.RevealFileUnavailableMessage, fileMessage);
        }

        [Fact]
        public void TryMapRevealArtifactFileException_DoesNotMaskInvalidDataOrBadArgs()
        {
            Assert.False(VisionHandler.TryMapRevealArtifactFileException(
                new InvalidDataException("Manifest path escapes artifact directory."), out var invalidDataMessage));
            Assert.Null(invalidDataMessage);

            Assert.False(VisionHandler.TryMapRevealArtifactFileException(
                new ArgumentException("Missing role."), out var argumentMessage));
            Assert.Null(argumentMessage);
        }

        // ─── Model catalog + short-name resolution ──────────────────────

        [Fact]
        public void Models_AvailableCatalog_OffersFourPaidOnlyEntries()
        {
            // The UI dropdown is populated from AvailableModels. Changing
            // the count or the short-name set is a user-visible change —
            // surface it as a test diff, not a silent drop.
            var shortNames = GeminiImageCapabilities.AvailableModels
                .Select(m => (string?)m["short_name"])
                .ToList();
            Assert.Equal(4, shortNames.Count);
            Assert.Contains("nano-banana-2", shortNames);
            Assert.Contains("nano-banana-pro", shortNames);
            Assert.Contains("nano-banana-3", shortNames);
            Assert.Contains("nano-banana-3-layer-decomposition", shortNames);
        }

        [Fact]
        public void Models_AvailableCatalog_AdvertisesModelSpecificResolutions()
        {
            var byShortName = GeminiImageCapabilities.AvailableModels
                .ToDictionary(m => (string)m["short_name"]!);

            var flashResolutions = Assert.IsAssignableFrom<IEnumerable<string>>(
                byShortName["nano-banana-2"]["supported_resolutions"]);
            Assert.Contains("512", flashResolutions);
            Assert.Contains("1K", flashResolutions);
            Assert.Contains("2K", flashResolutions);
            Assert.Contains("4K", flashResolutions);

            var proResolutions = Assert.IsAssignableFrom<IEnumerable<string>>(
                byShortName["nano-banana-pro"]["supported_resolutions"]);
            Assert.DoesNotContain("512", proResolutions);
            Assert.Contains("1K", proResolutions);
            Assert.Contains("2K", proResolutions);
            Assert.Contains("4K", proResolutions);
        }

        [Fact]
        public void Models_ResolutionMetadata_SeparatesCommonFromModelSpecificValues()
        {
            Assert.Equal(new[] { "1K", "2K", "4K" }, VisionHandler.CommonResolutions);

            var byModel = VisionHandler.SupportedResolutionsByModelShortName();
            Assert.Equal(
                new[] { "512", "1K", "2K", "4K" },
                byModel["nano-banana-2"]);
            Assert.Equal(
                new[] { "1K", "2K", "4K" },
                byModel["nano-banana-pro"]);
        }

        [Fact]
        public void Models_AvailableCatalog_DoesNotExposeFreeTier()
        {
            // Regression: free-tier models are deliberately NOT exposed
            // because API keys can't invoke free-tier endpoints —
            // including them would only generate 429s. A future addition
            // must be an explicit decision documented on the catalog.
            var shortNames = GeminiImageCapabilities.AvailableModels
                .Select(m => (string?)m["short_name"] ?? "")
                .ToList();
            Assert.DoesNotContain(shortNames, n => n.Contains("2.5-flash"));
            Assert.DoesNotContain(shortNames, n => n.Contains("free"));
        }

        [Fact]
        public void Models_DefaultShortName_MatchesShortNameToIdEntry()
        {
            // The UI selects the "default" option by matching the
            // overview's default_model string against each option's
            // value. If DefaultShortName isn't in ShortNameToId the UI
            // never marks any option selected.
            Assert.Contains(GeminiImageCapabilities.DefaultShortName,
                GeminiImageCapabilities.ShortNameToId.Keys);
        }

        [Fact]
        public void Models_DefaultShortName_ResolvesToDefaultFullId()
        {
            Assert.Equal(
                GeminiImageCapabilities.DefaultModel,
                GeminiImageCapabilities.ResolveShortName(GeminiImageCapabilities.DefaultShortName));
        }

        [Theory]
        [InlineData("nano-banana-2", "gemini-3.1-flash-image")]
        [InlineData("nano-banana-pro", "gemini-3-pro-image")]
        [InlineData("nano-banana-3", "gemini-nano-banana-3")]
        [InlineData("nano-banana-3-layer-decomposition", "gemini-nano-banana-3/layer-decomposition")]
        public void Models_ResolveShortName_MapsKnownShortNames(string shortName, string expectedFullId)
        {
            Assert.Equal(expectedFullId, GeminiImageCapabilities.ResolveShortName(shortName));
        }

        [Fact]
        public void Models_ResolveShortName_NullOrEmpty_ReturnsDefault()
        {
            Assert.Equal(GeminiImageCapabilities.DefaultModel, GeminiImageCapabilities.ResolveShortName(null));
            Assert.Equal(GeminiImageCapabilities.DefaultModel, GeminiImageCapabilities.ResolveShortName(""));
        }

        [Fact]
        public void Models_ResolveShortName_UnknownValue_PassesThrough()
        {
            // Power users (and agents targeting a new Google release
            // before Rook catches up) need to be able to request a model
            // by full Gemini ID. The resolver must not clobber anything
            // that isn't a short-name entry.
            const string custom = "gemini-4-hypothetical-image-preview";
            Assert.Equal(custom, GeminiImageCapabilities.ResolveShortName(custom));
        }

        // ─── Input bound constants ──────────────────────────────────────

        [Fact]
        public void InputBounds_ArePinned()
        {
            Assert.Equal(16_000, VisionHandler.MaxPromptLength);
            Assert.Equal(4_000, VisionHandler.MaxContextLength);
            Assert.Equal(10L * 1024 * 1024, VisionHandler.MaxInputImageBytes);
            Assert.Equal(8, VisionHandler.MaxReferenceImages);
            Assert.Equal(15L * 1024 * 1024, VisionHandler.MaxAggregateImageBytes);
            Assert.Equal(4096, VisionHandler.MaxDepthMaxEdge);
            Assert.Equal(1024, VisionHandler.DefaultDepthMaxEdge);
        }

        [Fact]
        public void InlineBudget_BoundsBase64BeforeJsonEncoding()
        {
            long encoded = ((VisionHandler.MaxAggregateImageBytes + 2) / 3) * 4;
            Assert.True(encoded <= 20L * 1024 * 1024);
        }

        [Fact]
        public void AggregateCap_IsGreaterThanPerFileCap()
        {
            // Nonsense otherwise — aggregate must accommodate at least
            // one max-sized primary image.
            Assert.True(
                VisionHandler.MaxAggregateImageBytes >= VisionHandler.MaxInputImageBytes,
                "Aggregate cap must accommodate at least one max-sized image.");
        }

        // ─── Resolution validation ──────────────────────────────────────

        [Theory]
        [InlineData("512")]
        [InlineData("1K")]
        [InlineData("2K")]
        [InlineData("4K")]
        [InlineData("1k")]   // case-insensitive
        [InlineData("2k")]
        [InlineData("")]     // empty is "caller didn't specify"; allowed
        public void ValidateResolution_AllowedValues_NoThrow(string resolution)
        {
            VisionHandler.ValidateResolution(resolution);
        }

        [Fact]
        public void ValidateResolution_512RejectedForNanoBananaPro()
        {
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.ValidateResolution(
                    "512", GeminiImageCapabilities.NanoBananaPro));
            Assert.Contains("resolution", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("nano-banana-pro", ex.Message);
        }

        [Theory]
        [InlineData("8K")]
        [InlineData("HD")]
        [InlineData("1080p")]
        [InlineData("bogus")]
        public void ValidateResolution_RejectedValues_Throw(string resolution)
        {
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.ValidateResolution(resolution));
            Assert.Contains("resolution", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // ─── Aspect-ratio validation / normalization ───────────────────

        [Fact]
        public void AllowedAspectRatios_MatchesGeminiApiList()
        {
            Assert.Equal(
                new[]
                {
                    "1:1", "1:4", "4:1", "1:8", "8:1",
                    "2:3", "3:2", "3:4", "4:3", "4:5", "5:4",
                    "9:16", "16:9", "21:9",
                },
                VisionHandler.AllowedAspectRatios);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("auto")]
        [InlineData("AUTO")]
        [InlineData("current")]
        public void NormalizeAspectRatio_AutoValues_ReturnNull(string? raw)
        {
            Assert.Null(VisionHandler.NormalizeAspectRatio(raw));
        }

        [Theory]
        [InlineData("1:1")]
        [InlineData("1:4")]
        [InlineData("4:1")]
        [InlineData("1:8")]
        [InlineData("8:1")]
        [InlineData("2:3")]
        [InlineData("3:2")]
        [InlineData("3:4")]
        [InlineData("4:3")]
        [InlineData("4:5")]
        [InlineData("5:4")]
        [InlineData("9:16")]
        [InlineData("16:9")]
        [InlineData("21:9")]
        public void NormalizeAspectRatio_SupportedValues_ReturnRaw(string ratio)
        {
            Assert.Equal(ratio, VisionHandler.NormalizeAspectRatio(ratio));
        }

        [Theory]
        [InlineData("5:7")]
        [InlineData("square")]
        [InlineData("16/9")]
        public void NormalizeAspectRatio_UnsupportedValues_Throw(string ratio)
        {
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.NormalizeAspectRatio(ratio));
            Assert.Contains("aspect_ratio", ex.Message);
        }

        // ─── GenericizeProviderError: no secret leakage ─────────────────
        // If a provider error response echoes a URL containing ?key=...,
        // the key could leak into our envelope. These tests pin the
        // sanitizer so regressions are caught.

        [Fact]
        public void GenericizeProviderError_RedactsKeyInUrl()
        {
            var raw = "Error calling https://generativelanguage.googleapis.com/" +
                      "v1beta/models/gemini-3.1-flash-image-preview:generateContent" +
                      "?key=AIzaSyExample_SecretKey12345";
            var sanitized = VisionHandler.GenericizeProviderError(raw);
            Assert.DoesNotContain("AIzaSyExample_SecretKey12345", sanitized);
            Assert.Contains("REDACTED", sanitized);
        }

        [Fact]
        public void GenericizeProviderError_RedactsKeyInAmpersandUrl()
        {
            var raw = "URL: https://example.com/api?foo=bar&key=SECRET_12345&baz=qux";
            var sanitized = VisionHandler.GenericizeProviderError(raw);
            Assert.DoesNotContain("SECRET_12345", sanitized);
            Assert.Contains("REDACTED", sanitized);
        }

        [Fact]
        public void GenericizeProviderError_CaseInsensitiveKeyParam()
        {
            var raw = "Error: ?Key=SHOULD_ALSO_REDACT";
            var sanitized = VisionHandler.GenericizeProviderError(raw);
            Assert.DoesNotContain("SHOULD_ALSO_REDACT", sanitized);
        }

        [Fact]
        public void GenericizeProviderError_NullOrEmpty_ReturnsPlaceholder()
        {
            Assert.Equal("(no detail)", VisionHandler.GenericizeProviderError(null));
            Assert.Equal("(no detail)", VisionHandler.GenericizeProviderError(""));
        }

        [Fact]
        public void GenericizeProviderError_TruncatesLongMessages()
        {
            var raw = new string('x', 1000);
            var sanitized = VisionHandler.GenericizeProviderError(raw);
            Assert.True(sanitized.Length <= 520,
                $"Sanitized length {sanitized.Length} exceeded cap.");
            Assert.Contains("truncated", sanitized);
        }

        [Fact]
        public void GenericizeProviderError_NoKey_LeavesMessageAlone()
        {
            var raw = "plain error with no key parameter at all";
            var sanitized = VisionHandler.GenericizeProviderError(raw);
            Assert.Equal(raw, sanitized);
        }

        // ─── ParseObjectBody ────────────────────────────────────────────

        [Fact]
        public void ParseObjectBody_NullEmpty_ReturnsEmpty()
        {
            Assert.Empty(VisionHandler.ParseObjectBody(null));
            Assert.Empty(VisionHandler.ParseObjectBody(""));
        }

        [Fact]
        public void ParseObjectBody_MalformedJson_ThrowsArgumentException()
        {
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.ParseObjectBody("{not-json"));
            Assert.Contains("Invalid JSON", ex.Message);
        }

        [Fact]
        public void ParseObjectBody_ValidObject_ReturnsFields()
        {
            var body = JsonSerializer.Serialize(new { op = "generate", prompt = "x" });
            var args = VisionHandler.ParseObjectBody(body);
            Assert.Equal(2, args.Count);
            Assert.True(args.ContainsKey("op"));
            Assert.True(args.ContainsKey("prompt"));
        }

        // ─── RequireString ──────────────────────────────────────────────

        [Fact]
        public void RequireString_Present_ReturnsValue()
        {
            var args = VisionHandler.ParseObjectBody("{\"x\":\"hello\"}");
            Assert.Equal("hello", VisionHandler.RequireString(args, "x", 100));
        }

        [Fact]
        public void RequireString_Missing_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{}");
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireString(args, "x", 100));
            Assert.Contains("x", ex.Message);
        }

        [Fact]
        public void RequireString_WrongType_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{\"x\":42}");
            Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireString(args, "x", 100));
        }

        [Fact]
        public void RequireString_Empty_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{\"x\":\"\"}");
            Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireString(args, "x", 100));
        }

        [Fact]
        public void RequireString_OverLength_Throws()
        {
            var big = "\"" + new string('a', 101) + "\"";
            var args = VisionHandler.ParseObjectBody("{\"x\":" + big + "}");
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireString(args, "x", 100));
            Assert.Contains("length", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // ─── RequireArtifactId (PR-5b) ──────────────────────────────────

        [Fact]
        public void RequireArtifactId_Present_ReturnsGuid()
        {
            var id = Guid.NewGuid();
            var args = VisionHandler.ParseObjectBody(
                "{\"artifact_id\":\"" + id.ToString("D") + "\"}");
            Assert.Equal(id, VisionHandler.RequireArtifactId(args));
        }

        [Fact]
        public void RequireArtifactId_Missing_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{}");
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireArtifactId(args));
            Assert.Contains("artifact_id", ex.Message);
        }

        [Fact]
        public void RequireArtifactId_WrongType_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{\"artifact_id\":42}");
            Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireArtifactId(args));
        }

        [Fact]
        public void RequireArtifactId_Empty_Throws()
        {
            var args = VisionHandler.ParseObjectBody("{\"artifact_id\":\"\"}");
            Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireArtifactId(args));
        }

        [Theory]
        [InlineData("not-a-guid")]
        [InlineData("12345")]
        [InlineData("xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx")]
        public void RequireArtifactId_Malformed_Throws(string bad)
        {
            var args = VisionHandler.ParseObjectBody(
                "{\"artifact_id\":\"" + bad + "\"}");
            var ex = Assert.Throws<ArgumentException>(
                () => VisionHandler.RequireArtifactId(args));
            Assert.Contains("GUID", ex.Message);
        }

        // ─── GetBoolArg (PR-5b) ─────────────────────────────────────────

        [Theory]
        [InlineData("{\"approved\":true}", true)]
        [InlineData("{\"approved\":false}", false)]
        public void GetBoolArg_BooleanValue_Returned(string json, bool expected)
        {
            var args = VisionHandler.ParseObjectBody(json);
            Assert.Equal(expected, VisionHandler.GetBoolArg(args, "approved"));
        }

        [Theory]
        [InlineData("{}")]
        [InlineData("{\"approved\":\"true\"}")]       // string "true" is NOT bool
        [InlineData("{\"approved\":1}")]              // number 1 is NOT bool
        [InlineData("{\"approved\":null}")]
        public void GetBoolArg_NonBoolean_ReturnsNull(string json)
        {
            var args = VisionHandler.ParseObjectBody(json);
            Assert.Null(VisionHandler.GetBoolArg(args, "approved"));
        }

        // ─── IsApproved (PR-5b) ─────────────────────────────────────────

        [Fact]
        public void IsApproved_FlagTrue_ReturnsTrue()
        {
            var artifact = MakeArtifactWithFlags(
                new Dictionary<string, JsonNode?> { ["approved"] = JsonValue.Create(true) });
            Assert.True(VisionHandler.IsApproved(artifact));
        }

        [Fact]
        public void IsApproved_FlagFalse_ReturnsFalse()
        {
            var artifact = MakeArtifactWithFlags(
                new Dictionary<string, JsonNode?> { ["approved"] = JsonValue.Create(false) });
            Assert.False(VisionHandler.IsApproved(artifact));
        }

        [Fact]
        public void IsApproved_FlagMissing_ReturnsFalse()
        {
            var artifact = MakeArtifactWithFlags(new Dictionary<string, JsonNode?>());
            Assert.False(VisionHandler.IsApproved(artifact));
        }

        [Fact]
        public void IsApproved_FlagNotBool_ReturnsFalse()
        {
            // Defensive: a flag value of a non-bool type (e.g. string)
            // should not throw — a best-effort "false" is correct.
            var artifact = MakeArtifactWithFlags(
                new Dictionary<string, JsonNode?> { ["approved"] = JsonValue.Create("yes") });
            Assert.False(VisionHandler.IsApproved(artifact));
        }

        [Fact]
        public void IsApproved_FlagNull_ReturnsFalse()
        {
            var artifact = MakeArtifactWithFlags(
                new Dictionary<string, JsonNode?> { ["approved"] = null });
            Assert.False(VisionHandler.IsApproved(artifact));
        }

        private static Artifact MakeArtifactWithFlags(
            IReadOnlyDictionary<string, JsonNode?> flags)
        {
            return new Artifact(
                Id: Guid.NewGuid(),
                Kind: "generated_image",
                CreatedAt: DateTimeOffset.UtcNow,
                Files: new[] { new ArtifactFile("image", "image.png") },
                ParentIds: Array.Empty<Guid>(),
                Metadata: new Dictionary<string, JsonNode?>(),
                Flags: flags);
        }

        [Fact]
        public void ListArtifacts_ReconstructionPackage_IncludesCompactLineageScalarsOnly()
        {
            var root = CreateTempRoot("rook-vision-list-pkg-lineage");
            try
            {
                var artifactStore = new ArtifactStore(Path.Combine(root, "artifacts"));
                var pngBytes = new byte[]
                    { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
                var parentPkgId = Guid.NewGuid();
                var rootPkgId = Guid.NewGuid();
                var jobId = Guid.NewGuid();

                artifactStore.Create(
                    Rook.Services.Reconstruction.ReconstructionArtifactKinds.Package,
                    new[] { new BlobInput("thumbnail", pngBytes, "png") },
                    metadata: new Dictionary<string, JsonNode?>
                    {
                        ["parent_package_id"] = JsonValue.Create(parentPkgId.ToString("D")),
                        ["root_package_id"] = JsonValue.Create(rootPkgId.ToString("D")),
                        ["operation"] = JsonValue.Create("convert"),
                        ["topology"] = JsonValue.Create("quad"),
                        ["job_id"] = JsonValue.Create(jobId.ToString("D")),
                        ["large_note"] = JsonValue.Create("should-not-leak-into-list-summary"),
                    });

                artifactStore.Create(
                    VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") },
                    metadata: new Dictionary<string, JsonNode?>
                    {
                        ["operation"] = JsonValue.Create("generate"),
                        ["job_id"] = JsonValue.Create(Guid.NewGuid().ToString("D")),
                    });

                var handler = new VisionHandler(
                    artifactStore,
                    new InMemoryGenerationSecretStore(),
                    new PromptEnhancer(),
                    new ViewportHandler());

                var pkgResp = handler.ListArtifacts(ParseArgs("""{"kind":"reconstruction_package"}"""));
                Assert.True(pkgResp.Success);
                using var pkgDoc = JsonDocument.Parse(JsonSerializer.Serialize(pkgResp.Data));
                var pkgItem = Assert.Single(pkgDoc.RootElement.GetProperty("artifacts").EnumerateArray());
                Assert.Equal(parentPkgId.ToString("D"), pkgItem.GetProperty("parent_package_id").GetString());
                Assert.Equal(rootPkgId.ToString("D"), pkgItem.GetProperty("root_package_id").GetString());
                Assert.Equal("convert", pkgItem.GetProperty("operation").GetString());
                Assert.Equal("quad", pkgItem.GetProperty("topology").GetString());
                Assert.Equal(jobId.ToString("D"), pkgItem.GetProperty("job_id").GetString());
                Assert.False(pkgItem.TryGetProperty("metadata", out _));
                Assert.False(pkgItem.TryGetProperty("large_note", out _));

                var imgResp = handler.ListArtifacts(ParseArgs("""{"kind":"generated_image"}"""));
                Assert.True(imgResp.Success);
                using var imgDoc = JsonDocument.Parse(JsonSerializer.Serialize(imgResp.Data));
                var imgItem = Assert.Single(imgDoc.RootElement.GetProperty("artifacts").EnumerateArray());
                Assert.False(imgItem.TryGetProperty("operation", out _));
                Assert.False(imgItem.TryGetProperty("job_id", out _));
                Assert.False(imgItem.TryGetProperty("parent_package_id", out _));
                Assert.False(imgItem.TryGetProperty("root_package_id", out _));
                Assert.False(imgItem.TryGetProperty("topology", out _));
                Assert.False(imgItem.TryGetProperty("metadata", out _));
            }
            finally
            {
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

    }

    /// <summary>
    /// DPAPI roundtrip tests for <see cref="VisionSecretStore"/>. DPAPI is
    /// CurrentUser-scoped; these tests assume the test runner is the same
    /// user profile that would read the key in production (trivially true
    /// for a local test run).
    ///
    /// No RhinoCommon references — this class stays loadable in the bare
    /// xUnit host.
    /// </summary>
    public class VisionSecretStoreTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _settingsPath;
        private readonly RookSettingsStore _settings;
        private readonly VisionSecretStore _store;

        public VisionSecretStoreTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(),
                "rook-vision-secrets-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(_tempDir);
            _settingsPath = Path.Combine(_tempDir, "settings.json");
            _settings = new RookSettingsStore(_settingsPath);
            _store = new VisionSecretStore(_settings);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void NoKey_GetReturnsNull()
        {
            Assert.Null(_store.GetGeminiApiKey());
            Assert.False(_store.HasGeminiApiKey());
        }

        [Fact]
        public void SetThenGet_RoundtripsPlaintext()
        {
            const string plaintext = "AIzaSyExample_KeyForTestsOnly_12345";
            _store.SetGeminiApiKey(plaintext);
            Assert.True(_store.HasGeminiApiKey());
            Assert.Equal(plaintext, _store.GetGeminiApiKey());
        }

        [Fact]
        public void SetWithEmpty_Throws()
        {
            Assert.Throws<ArgumentException>(() => _store.SetGeminiApiKey(""));
            Assert.Throws<ArgumentException>(() => _store.SetGeminiApiKey(null!));
        }

        [Fact]
        public void PersistedCiphertext_IsNotPlaintext()
        {
            const string plaintext = "verysecretkey-should-not-appear-in-file";
            _store.SetGeminiApiKey(plaintext);

            var fileContent = File.ReadAllText(_settingsPath);
            Assert.DoesNotContain(plaintext, fileContent);
        }

        [Fact]
        public void Clear_RemovesKey()
        {
            _store.SetGeminiApiKey("whatever");
            Assert.True(_store.HasGeminiApiKey());
            _store.ClearGeminiApiKey();
            Assert.False(_store.HasGeminiApiKey());
            Assert.Null(_store.GetGeminiApiKey());
        }

        [Fact]
        public void Clear_WhenEmpty_NoThrow()
        {
            _store.ClearGeminiApiKey();
            Assert.False(_store.HasGeminiApiKey());
        }

        [Fact]
        public void MalformedBase64_GetThrowsGenericMessage()
        {
            var section = new VisionSettings { GeminiApiKeyEncrypted = "not!valid@base64===" };
            _settings.SaveSection("vision", section);

            var ex = Assert.Throws<InvalidOperationException>(
                () => _store.GetGeminiApiKey());
            Assert.Contains("base64", ex.Message, StringComparison.OrdinalIgnoreCase);
            // The stored (malformed) value must not appear in the error.
            Assert.DoesNotContain("not!valid@base64", ex.Message);
        }

        [Fact]
        public void ValidBase64ButWrongCiphertext_GetThrowsGenericMessage()
        {
            // Valid base64 but not DPAPI-produced ciphertext — exercises
            // the CryptographicException catch.
            var bogus = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 });
            var section = new VisionSettings { GeminiApiKeyEncrypted = bogus };
            _settings.SaveSection("vision", section);

            var ex = Assert.Throws<InvalidOperationException>(
                () => _store.GetGeminiApiKey());
            Assert.Contains("Unable to decrypt", ex.Message);
            // No raw exception detail must leak.
            Assert.DoesNotContain("CryptographicException", ex.Message);
        }

        [Fact]
        public void SetTwice_OverwritesExisting()
        {
            _store.SetGeminiApiKey("first");
            _store.SetGeminiApiKey("second");
            Assert.Equal("second", _store.GetGeminiApiKey());
        }

        // ─── API key preview (UI affordance) ────────────────────────────

        [Fact]
        public void Preview_NoKey_ReturnsNull()
        {
            Assert.Null(_store.GetApiKeyPreview());
        }

        [Fact]
        public void Preview_StoredOnSet_ReturnsTruncated()
        {
            // Arrange/Act
            _store.SetGeminiApiKey("AIzaSyExampleKeyForTesting-abcd1234");

            // Assert — first4…last4 shape
            var preview = _store.GetApiKeyPreview();
            Assert.NotNull(preview);
            Assert.StartsWith("AIza", preview);
            Assert.EndsWith("1234", preview);
            Assert.Contains("…", preview);
        }

        [Fact]
        public void Preview_IsPersistedInSettingsFile()
        {
            _store.SetGeminiApiKey("AIzaSyExampleKeyForTesting-abcd1234");

            var section = _settings.LoadSection<VisionSettings>("vision");
            Assert.NotNull(section);
            Assert.NotNull(section!.ApiKeyPreview);
            Assert.StartsWith("AIza", section.ApiKeyPreview);
            // The MIDDLE of the key must still not appear in the file.
            var fileContent = File.ReadAllText(_settingsPath);
            Assert.DoesNotContain("ExampleKey", fileContent);
        }

        [Fact]
        public void Preview_ShortKey_AllAsterisks()
        {
            // Keys <=8 chars get fully asterisked so we never echo the
            // bulk of a short credential. Defensive — real Gemini keys
            // are much longer; this guards against misuse.
            _store.SetGeminiApiKey("short");
            Assert.Equal("*****", _store.GetApiKeyPreview());
        }

        [Fact]
        public void Preview_ClearedOnClear()
        {
            _store.SetGeminiApiKey("AIzaSyExampleKeyForTesting-abcd1234");
            Assert.NotNull(_store.GetApiKeyPreview());

            _store.ClearGeminiApiKey();
            Assert.Null(_store.GetApiKeyPreview());
        }

        [Fact]
        public void Preview_RebuildOnReSave()
        {
            // User rotates the key — preview must reflect the new value,
            // not the first one that was saved.
            _store.SetGeminiApiKey("AIzaSyFirst--key---EndsHere1111");
            var first = _store.GetApiKeyPreview();
            _store.SetGeminiApiKey("AIzaSySecond-key---EndsHere2222");
            var second = _store.GetApiKeyPreview();

            Assert.NotEqual(first, second);
            Assert.EndsWith("1111", first);
            Assert.EndsWith("2222", second);
        }

        [Fact]
        public void Preview_LegacySettingsFile_ReturnsNull()
        {
            // A settings.json written by a previous companion build has
            // GeminiApiKeyEncrypted but no ApiKeyPreview. Reading must
            // return null (not throw); the UI falls back to the generic
            // "API key configured" placeholder, and the next save
            // rebuilds the preview field.
            var legacy = new VisionSettings
            {
                GeminiApiKeyEncrypted = "anything-looks-encrypted",
                ApiKeyPreview = null,
            };
            _settings.SaveSection("vision", legacy);

            Assert.Null(_store.GetApiKeyPreview());
            Assert.True(_store.HasGeminiApiKey());
        }
    }
}
