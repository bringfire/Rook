using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Jobs;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class ImageJobOpHandlerTests
    {
        private static readonly Guid SampleJobId =
            Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly Guid SampleResultArtifactId =
            Guid.Parse("22222222-2222-2222-2222-222222222222");

        [Fact]
        public async Task DispatchAsync_Start_ReturnsJobIdAndQueuedState()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });

            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(
                        SampleJobId,
                        ImageJobState.Queued);
                },
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var body = $$"""
                {
                  "op": "image_generate_start",
                  "prompt": "a brass rook",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "model": "nano-banana-2",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """;

            var response = await handler.DispatchAsync(body);

            AssertOk(response);
            var data = AssertDataDict(response);
            Assert.Equal(SampleJobId.ToString("D"), data["job_id"]);
            Assert.Equal("queued", data["state"]);
            Assert.NotNull(captured);
            Assert.Equal(GeminiImageCapabilities.NanoBanana2, captured!.Request.Model);
            Assert.NotNull(captured.ResolvedModel);
            Assert.NotEmpty(captured.ResolvedMedia);
        }

        [Fact]
        public async Task DispatchAsync_Start_SubmitsArtifactRefsAndParentIds()
        {
            using var temp = TempDir.Create();
            var artifactStore = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var pngBytes = new byte[]
                { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            var input = artifactStore.Create(
                VisionHandler.ArtifactKindCapturedViewport,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
            var reference = artifactStore.Create(
                VisionHandler.ArtifactKindCapturedViewport,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });

            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(
                        SampleJobId,
                        ImageJobState.Queued);
                },
            };
            var visionHandler = new VisionHandler(
                artifactStore,
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler(),
                new DefaultImageProviderRegistry(new IImageProviderRegistration[]
                {
                    new SingleImageProviderRegistration(
                        new FakeAsyncTextToImageProvider(),
                        "replicate",
                        "black-forest-labs/flux-2-pro",
                        ImageSubmissionMode.AsyncImageJob,
                        supportsImageToImage: true,
                        supportsTextToImage: false,
                        maxReferenceImages: 2,
                        resolutions: new[] { "1MP" },
                        aspectRatios: new[] { "match_input_image" }),
                }));
            var handler = new ImageJobOpHandler(manager, visionHandler);

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "enhance this viewport",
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
                  "model": "black-forest-labs/flux-2-pro",
                  "resolution": "1MP",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertOk(response);
            Assert.NotNull(captured);
            Assert.Contains(input.Id, captured!.ParentArtifactIds);
            Assert.Contains(reference.Id, captured.ParentArtifactIds);
            Assert.Equal(2, captured.ParentArtifactIds.Distinct().Count());
            Assert.Contains(
                captured.ResolvedMedia,
                kvp => kvp.Key.Kind == MediaRefKind.Artifact
                    && kvp.Key.ArtifactId == input.Id
                    && kvp.Key.Role == ImageMediaRoles.InputImage);
            var refMedia = Assert.Single(captured.Request.ReferenceImages!);
            Assert.Equal(MediaRefKind.Artifact, refMedia.Kind);
            Assert.Equal(reference.Id, refMedia.ArtifactId);
            Assert.Equal(ImageMediaRoles.ReferenceImage, refMedia.Role);
        }

        [Fact]
        public async Task DispatchAsync_Start_AllowsPromptOnlyForAsyncTextToImageModel()
        {
            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(SampleJobId, ImageJobState.Queued);
                },
            };
            var provider = new FakeAsyncTextToImageProvider();
            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    provider,
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertOk(response);
            Assert.NotNull(captured);
            Assert.Equal("black-forest-labs/flux-schnell", captured!.Request.Model);
            Assert.Empty(captured.ResolvedMedia);
            Assert.Null(captured.Request.ReferenceImages);
            Assert.Equal(ImageSubmissionMode.AsyncImageJob, captured.ResolvedModel!.SubmissionMode);
        }

        [Fact]
        public async Task DispatchAsync_Start_AllowsPromptOnlyForFalSchnellThroughJobEndpoint()
        {
            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(SampleJobId, ImageJobState.Queued);
                },
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());
            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "model": "fal-ai/flux/schnell",
                  "prompt": "sunlit courtyard",
                  "resolution": "1K",
                  "aspect_ratio": "16:9"
                }
                """);

            AssertOk(response);
            Assert.Equal("fal-ai/flux/schnell", captured!.Request.Model);
            Assert.Empty(captured.ResolvedMedia);
            Assert.Equal(ImageSubmissionMode.Sync, captured.ResolvedModel!.SubmissionMode);
        }

        [Fact]
        public async Task DispatchAsync_Start_AllowsSourceImageForAsyncImageToImageModel()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });

            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(SampleJobId, ImageJobState.Queued);
                },
            };

            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-2-pro",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: true,
                    supportsTextToImage: false,
                    maxReferenceImages: 0,
                    resolutions: new[] { "1MP" },
                    aspectRatios: new[] { "match_input_image" }));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "enhance this viewport",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "model": "black-forest-labs/flux-2-pro",
                  "resolution": "1MP",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertOk(response);
            Assert.NotNull(captured);
            Assert.Equal("black-forest-labs/flux-2-pro", captured!.Request.Model);
            Assert.NotEmpty(captured.ResolvedMedia);
            Assert.Contains(
                captured.ResolvedMedia,
                kvp => kvp.Key.Role == ImageMediaRoles.InputImage
                    && kvp.Value.MimeType == "image/png");
            Assert.Null(captured.Request.ReferenceImages);
        }

        [Fact]
        public async Task DispatchAsync_Start_GptImage2EditWithSource_UsesImageJobPathAndResolvedFalModel()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });

            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(SampleJobId, ImageJobState.Queued);
                },
            };
            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider("fal"),
                    "fal",
                    "openai/gpt-image-2/edit",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: true,
                    supportsTextToImage: false,
                    maxReferenceImages: 0,
                    resolutions: new[] { "auto" },
                    aspectRatios: new[] { "match_input_image" }));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "make this model more photoreal",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "model": "openai/gpt-image-2/edit",
                  "resolution": "auto",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertOk(response);
            Assert.NotNull(captured);
            Assert.Equal("openai/gpt-image-2/edit", captured!.Request.Model);
            Assert.Equal("fal", captured.ResolvedModel!.ProviderName);
            Assert.Equal(
                ImageSubmissionMode.AsyncImageJob,
                captured.ResolvedModel.SubmissionMode);
            Assert.Contains(
                captured.ResolvedMedia,
                kvp => kvp.Key.Role == ImageMediaRoles.InputImage);
            Assert.Null(captured.Request.ReferenceImages);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsPromptOnlyForAsyncImageToImageModel()
        {
            var manager = new StubImageJobManager();
            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-2-pro",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: true,
                    supportsTextToImage: false,
                    maxReferenceImages: 0,
                    resolutions: new[] { "1MP" },
                    aspectRatios: new[] { "match_input_image" }));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "enhance this viewport",
                  "model": "black-forest-labs/flux-2-pro",
                  "resolution": "1MP",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsReferencesForAsyncImageToImageModelWhenMaxReferenceImagesIsZero()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            var referencePath = Path.Combine(temp.Path, "ref.png");
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            File.WriteAllBytes(inputPath, png);
            File.WriteAllBytes(referencePath, png);

            var manager = new StubImageJobManager();
            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-2-pro",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: true,
                    supportsTextToImage: false,
                    maxReferenceImages: 0,
                    resolutions: new[] { "1MP" },
                    aspectRatios: new[] { "match_input_image" }));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "enhance this viewport",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "reference_image_paths": [ "{{Escape(referencePath)}}" ],
                  "model": "black-forest-labs/flux-2-pro",
                  "resolution": "1MP",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_GptImage2EditWithReferenceImage_FailsBeforeManagerSubmit()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            var referencePath = Path.Combine(temp.Path, "ref.png");
            var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            File.WriteAllBytes(inputPath, png);
            File.WriteAllBytes(referencePath, png);
            var manager = new StubImageJobManager
            {
                SubmitImpl = (_, _) => throw new InvalidOperationException(
                    "Invalid references must fail before manager submit."),
            };
            var handler = new ImageJobOpHandler(
                manager,
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider("fal"),
                    "fal",
                    "openai/gpt-image-2/edit",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: true,
                    supportsTextToImage: false,
                    maxReferenceImages: 0,
                    resolutions: new[] { "auto" },
                    aspectRatios: new[] { "match_input_image" }));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "make this model more photoreal",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "reference_image_paths": [ "{{Escape(referencePath)}}" ],
                  "model": "openai/gpt-image-2/edit",
                  "resolution": "auto",
                  "aspect_ratio": "match_input_image"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
            var json = JsonSerializer.Serialize(response.Data);
            Assert.Contains("reference_image_paths", json);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsSourceMediaForTextToImageOnlyAsyncModel()
        {
            using var temp = TempDir.Create();
            var inputPath = Path.Combine(temp.Path, "input.png");
            File.WriteAllBytes(inputPath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "input_image_path": "{{Escape(inputPath)}}",
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsNonStringSourceFieldForTextToImageOnlyAsyncModel()
        {
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "input_image_path": 123,
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsWhitespaceSourceFieldForTextToImageOnlyAsyncModel()
        {
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "input_image_path": "   ",
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsReferencesForTextToImageOnlyAsyncModel()
        {
            using var temp = TempDir.Create();
            var referencePath = Path.Combine(temp.Path, "ref.png");
            File.WriteAllBytes(referencePath, new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 });
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "reference_image_paths": [ "{{Escape(referencePath)}}" ],
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsNonArrayReferencesForTextToImageOnlyAsyncModel()
        {
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "reference_image_paths": 123,
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Start_RejectsEmptyReferencesForTextToImageOnlyAsyncModel()
        {
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandlerWithImageProvider(
                    new FakeAsyncTextToImageProvider(),
                    "replicate",
                    "black-forest-labs/flux-schnell",
                    ImageSubmissionMode.AsyncImageJob,
                    supportsImageToImage: false,
                    supportsTextToImage: true));

            var response = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "prompt": "sunlit massing study",
                  "reference_image_paths": [],
                  "model": "black-forest-labs/flux-schnell",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);

            AssertFail(response, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public void DispatchOffUi_Status_ReturnsSnakeCaseState()
        {
            var manager = new StubImageJobManager
            {
                StatusImpl = _ => ImageJobStatusResult.InFlight(
                    ImageJobState.Materializing,
                    new GenerationProgress(PercentComplete: 75, Message: "saving")),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi(StatusBody());

            AssertOk(response);
            var data = AssertDataDict(response);
            Assert.Equal(SampleJobId.ToString("D"), data["job_id"]);
            Assert.Equal("materializing", data["state"]);
            var progress = Assert.IsType<Dictionary<string, object?>>(data["progress"]);
            Assert.Equal(75.0, progress["pct"]);
            Assert.Equal("saving", progress["message"]);
            Assert.False(progress.ContainsKey("percent_complete"));
            Assert.Null(data["result_artifact_id"]);
            Assert.Null(data["error"]);
        }

        [Fact]
        public void DispatchOffUi_Result_ReturnsBlobFilePath()
        {
            var filePath = @"C:\tmp\rook-image-output.png";
            var manager = new StubImageJobManager
            {
                FetchImpl = _ => ImageJobFetchResult.Complete(
                    SampleResultArtifactId,
                    new[] { new ImageJobResultFile("image", filePath) }),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi(ResultBody());

            AssertOk(response);
            var data = AssertDataDict(response);
            Assert.Equal(SampleJobId.ToString("D"), data["job_id"]);
            Assert.Equal("complete", data["state"]);
            Assert.Equal(SampleResultArtifactId.ToString("D"), data["result_artifact_id"]);
            var files = Assert.IsType<List<Dictionary<string, object?>>>(data["files"]);
            var file = Assert.Single(files);
            Assert.Equal("image", file["role"]);
            Assert.Equal(filePath, file["path"]);
        }

        [Fact]
        public async Task DispatchAsync_StatusOpRejectedOnAsyncDispatcher()
        {
            var handler = new ImageJobOpHandler(
                new StubImageJobManager(),
                NewVisionHandler());

            var response = await handler.DispatchAsync(StatusBody());

            AssertFail(
                response,
                GenerationErrorCode.InvalidRequest,
                expectedHttp: 400);
        }

        [Fact]
        public async Task DispatchAsync_Cancel_ReturnsCancelledState()
        {
            var manager = new StubImageJobManager
            {
                CancelImpl = (_, _) => ImageJobCancelResult.Ok(ImageJobState.Cancelled),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = await handler.DispatchAsync(CancelBody());

            AssertOk(response);
            var data = AssertDataDict(response);
            Assert.Equal(SampleJobId.ToString("D"), data["job_id"]);
            Assert.Equal("cancelled", data["state"]);
        }

        [Fact]
        public void DispatchOffUi_List_ReturnsJobsAndAppliedLimit()
        {
            var updatedAt = new DateTimeOffset(
                2026, 4, 30, 12, 0, 0, TimeSpan.Zero);
            var manager = new StubImageJobManager
            {
                ListImpl = limit => new ImageJobListResult(
                    new[]
                    {
                        new ImageJobRecord(
                            SampleJobId,
                            ImageJobState.Polling,
                            "nano-banana-2",
                            "gemini",
                            updatedAt,
                            updatedAt,
                            resultArtifactId: null),
                    },
                    appliedLimit: limit),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi("""{"op":"image_jobs","limit":5}""");

            AssertOk(response);
            var data = AssertDataDict(response);
            Assert.Equal(5, data["applied_limit"]);
            var jobs = Assert.IsType<List<Dictionary<string, object?>>>(data["jobs"]);
            var job = Assert.Single(jobs);
            Assert.Equal(SampleJobId.ToString("D"), job["job_id"]);
            Assert.Equal("polling", job["state"]);
            Assert.Equal("nano-banana-2", job["model"]);
            Assert.Equal("gemini", job["provider_name"]);
            Assert.Equal("gemini", job["provider"]);
            Assert.Null(job["result_artifact_id"]);
        }

        [Fact]
        public void DispatchOffUi_List_DoesNotExposeProviderHandleOrWarnings()
        {
            var updatedAt = new DateTimeOffset(
                2026, 4, 30, 12, 0, 0, TimeSpan.Zero);
            var manager = new StubImageJobManager
            {
                ListImpl = limit => new ImageJobListResult(
                    new[]
                    {
                        new ImageJobRecord(
                            SampleJobId,
                            ImageJobState.Polling,
                            "black-forest-labs/flux-schnell",
                            "replicate",
                            updatedAt,
                            updatedAt,
                            providerHandle: new ProviderJobHandle(
                                providerJobId: "pred-123",
                                statusUrl: new Uri("https://api.replicate.com/v1/predictions/pred-123"),
                                responseUrl: new Uri("https://replicate.delivery/output.png"),
                                cancelUrl: new Uri("https://api.replicate.com/v1/predictions/pred-123/cancel"),
                                cancelHttpMethod: "POST",
                                providerResultToken: "https://replicate.delivery/output.png",
                                providerMetadata: new Dictionary<string, JsonNode>
                                {
                                    ["urls"] = JsonValue.Create("https://api.replicate.com/v1/predictions/pred-123")!,
                                })),
                    },
                    appliedLimit: limit),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi("""{"op":"image_jobs"}""");

            AssertOk(response);
            var payload = JsonSerializer.Serialize(response.Data);
            Assert.DoesNotContain("provider_job_id", payload);
            Assert.DoesNotContain("pred-123", payload);
            Assert.DoesNotContain("replicate.delivery", payload);
            Assert.DoesNotContain("api.replicate.com", payload);
            Assert.DoesNotContain("warnings", payload);
            Assert.DoesNotContain("urls", payload);
        }

        [Fact]
        public void DispatchOffUi_StatusInvalidRequest_ReturnsFailure()
        {
            var manager = new StubImageJobManager
            {
                StatusImpl = _ => ImageJobStatusResult.Failed(
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.InvalidRequest,
                        "unknown job",
                        Retryable: false,
                        Field: "job_id")),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi(StatusBody());

            AssertFail(
                response,
                GenerationErrorCode.InvalidRequest,
                expectedHttp: 400);
        }

        [Fact]
        public void DispatchOffUi_Status_DoesNotExposeDataUriInError()
        {
            var manager = new StubImageJobManager
            {
                StatusImpl = _ => ImageJobStatusResult.Failed(
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Provider rejected data:image/png;base64,abcdef",
                        Retryable: false)),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi(StatusBody());

            var payload = JsonSerializer.Serialize(response);
            Assert.DoesNotContain(
                "data:image/",
                payload,
                StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void DispatchOffUi_Status_DoesNotExposeFalTransportInError()
        {
            var manager = new StubImageJobManager
            {
                StatusImpl = _ => ImageJobStatusResult.Failed(
                    ImageJobState.Error,
                    new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "fal failed with {\"image_urls\":[\"data:image/png;base64,AAAA\"],\"status_url\":\"https://queue.fal.run/x\"}",
                        Retryable: false)),
            };
            var handler = new ImageJobOpHandler(manager, NewVisionHandler());

            var response = handler.DispatchOffUi(StatusBody());
            var payload = JsonSerializer.Serialize(response.Data);

            Assert.DoesNotContain("image_urls", payload);
            Assert.DoesNotContain("data:image/", payload);
            Assert.DoesNotContain("queue.fal.run", payload);
            Assert.Contains("redacted", payload, StringComparison.OrdinalIgnoreCase);
        }

        private static VisionHandler WithBundledImageModels(string root, IGenerationSecretStore secrets)
        {
            var catalog = new Rook.Services.Vision.Fal.Models.FalCatalogCompiler().Compile(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Rook", "Services", "Vision", "Fal", "Models"),
                VisionProviderRegistrations.GetLegacyModelIds()).Catalog!;
            var executor = new Rook.Services.Vision.Fal.FalConfiguredExecutor(new Rook.Services.Vision.Fal.FalApiClient(), () => null);
            var adapters = new Rook.Services.Vision.Fal.Models.FalAdapterRegistry();
            var registry = new DefaultImageProviderRegistry(
                VisionProviderRegistrations.CreateImageRegistrations(
                    () => null, () => null, () => null, null, catalog, executor, adapters),
                catalog);
            return new VisionHandler(new ArtifactStore(Path.Combine(root, "artifacts")),
                secrets, new PromptEnhancer(), new ViewportHandler(), registry);
        }

        [Theory]
        [InlineData("nano-banana-2", "gemini-3.1-flash-image", "512", "0.5K")]
        [InlineData("nano-banana-pro", "gemini-3-pro-image", "1K", "1K")]
        public void AutoAlias_UsesFalLimitsBeforeValidationWhenOnlyFalIsConfigured(
            string alias, string googleModel, string resolution, string falResolution)
        {
            using var temp = TempDir.Create();
            var bytes = new byte[16 * 1024 * 1024];
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
            var store = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var image = store.Create(Rook.Services.Vision.MediaImport.MediaImportConstants.ImportedImageKind,
                new[] { new BlobInput(ImageMediaRoles.Image, bytes, "png") });
            var secrets = new InMemoryGenerationSecretStore();
            secrets.SetSecret(GenerationSecretKeys.FalApiKey, "test");
            var vision = WithBundledImageModels(temp.Path, secrets);
            var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new {
                model = alias, resolution, prompt = "Revisit the facade",
                input_image = new { kind = "artifact_id", artifact_id = image.Id, role = "image" }
            }))!;
            var result = vision.BuildImageGenerationWorkItem(args, VisionHandler.ImageGenerationWorkItemOptions.AsyncImageJob);
            Assert.True(result.Success, JsonSerializer.Serialize(result.Failure?.Data));
            Assert.Equal("fal-ai/" + alias, result.WorkItem!.Request.Model);
            Assert.Equal(falResolution, vision.ResolveImageAlias(args)["resolution"].GetString());
            Assert.Equal(bytes.Length, Assert.Single(result.WorkItem.ResolvedMedia).Value.Bytes.Length);

            var explicitGoogle = new Dictionary<string, JsonElement>(args) { ["model"] = JsonSerializer.SerializeToElement(googleModel) };
            Assert.Same(explicitGoogle, vision.ResolveImageAlias(explicitGoogle));
            secrets.SetSecret(GenerationSecretKeys.GeminiApiKey, "test");
            Assert.Equal(googleModel, vision.ResolveImageAlias(args)["model"].GetString());
        }

        [Fact]
        public void ReuseLargeGeneratedPngAcrossImageTransports()
        {
            using var temp = TempDir.Create();
            var bytes = new byte[10_914_608];
            new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
            var store = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var image = store.Create(Rook.Services.Vision.MediaImport.MediaImportConstants.ImportedImageKind,
                new[] { new BlobInput(ImageMediaRoles.Image, bytes, "png") });
            var secrets = new InMemoryGenerationSecretStore();
            secrets.SetSecret(GenerationSecretKeys.FalApiKey, "test");
            var vision = WithBundledImageModels(temp.Path, secrets);
            foreach (var model in new[] { "gemini-3.1-flash-image", "gemini-3-pro-image", "gemini-nano-banana-3",
                "gemini-nano-banana-3/layer-decomposition", "fal-ai/nano-banana-2", "fal-ai/nano-banana-pro",
                "openai/gpt-image-2/edit", "vertex_ai/gemini-3.1-flash-image" })
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(new {
                    model, prompt = "Revisit the facade", operation = "image_to_image",
                    input_image = new { kind = "artifact_id", artifact_id = image.Id, role = "image" }
                }))!;
                var result = vision.BuildImageGenerationWorkItem(args, VisionHandler.ImageGenerationWorkItemOptions.AsyncImageJob);
                Assert.True(result.Success, model + " " + JsonSerializer.Serialize(result.Failure?.Data));
                Assert.Equal(model, result.WorkItem!.Request.Model);
                Assert.True(bytes.SequenceEqual(Assert.Single(result.WorkItem.ResolvedMedia).Value.Bytes));
            }
        }

        [Fact]
        public void FalOnly_NanoBanana3Alias_QuotesTransparentImageWithoutGoogleKey()
        {
            using var temp = TempDir.Create();
            var secrets = new InMemoryGenerationSecretStore();
            secrets.SetSecret(GenerationSecretKeys.FalApiKey, "fal-test-key");
            var handler = new ImageJobOpHandler(new StubImageJobManager(), WithBundledImageModels(temp.Path, secrets));
            var response = handler.DispatchOffUi("""
                {"op":"image_estimate","model":"nano-banana-3","prompt":"A pavilion",
                 "options":{"background":"transparent","output_format":"png"}}
                """);
            Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
            var quote = JsonSerializer.SerializeToElement(response.Data);
            Assert.True(quote.GetProperty("requires_quote_confirmation").GetBoolean());
            Assert.False(string.IsNullOrEmpty(quote.GetProperty("quote_fingerprint").GetString()));
            Assert.Contains("google/nano-banana-3", quote.GetRawText());
        }

        [Theory]
        [InlineData("\"seed\":42")]
        [InlineData("\"options\":{\"safety_tolerance\":\"4\"}")]
        [InlineData("\"options\":{\"output_format\":\"webp\"}")]
        public void NanoBanana3Alias_QuotesFalForSettingsGoogleCannotHonor(string settings)
        {
            using var temp = TempDir.Create();
            var secrets = new InMemoryGenerationSecretStore();
            secrets.SetSecret(GenerationSecretKeys.GeminiApiKey, "google-test-key");
            secrets.SetSecret(GenerationSecretKeys.FalApiKey, "fal-test-key");
            var handler = new ImageJobOpHandler(new StubImageJobManager(), WithBundledImageModels(temp.Path, secrets));
            var body = $$"""
                {"op":"image_estimate","model":"nano-banana-3","prompt":"A pavilion",{{settings}}}
                """;
            var response = handler.DispatchOffUi(body);
            Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
            var quote = JsonSerializer.SerializeToElement(response.Data);
            Assert.Contains("google/nano-banana-3", quote.GetRawText());
            Assert.True(quote.GetProperty("requires_quote_confirmation").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(quote.GetProperty("quote_fingerprint").GetString()));
            Assert.False(handler.DispatchOffUi(body.Replace("nano-banana-3", "gemini-nano-banana-3")).Success);
        }

        [Fact]
        public void NanoBanana2Alias_SelectsVertexOnlyWhenConfiguredWithoutOtherKeys()
        {
            using var temp = TempDir.Create();
            var tokens = new Rook.Tests.Services.Vision.Generation.VertexTestTokenSource();
            var registry = new DefaultImageProviderRegistry(VisionProviderRegistrations.CreateImageRegistrations(
                () => null, () => null, () => null, tokens));
            var vision = new VisionHandler(new ArtifactStore(Path.Combine(temp.Path, "artifacts")),
                new InMemoryGenerationSecretStore(), new PromptEnhancer(), new ViewportHandler(), registry);
            var handler = new ImageJobOpHandler(new StubImageJobManager(), vision);
            const string body = """{"op":"image_estimate","model":"nano-banana-2","prompt":"A pavilion"}""";
            var response = handler.DispatchOffUi(body);
            Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
            Assert.Equal("vertex_ai", AssertDataDict(response)["provider_name"]);
            tokens.Failure = new("vertex_signed_out", "Signed out.", false);
            Assert.Equal("gemini", AssertDataDict(handler.DispatchOffUi(body))["provider_name"]);
        }

        [Fact]
        public void ListImageModels_ExposesRequiresQuoteConfirmationForLegacyAndConfigured()
        {
            using var temp = TempDir.Create();
            var visionHandler = WithBundledImageModels(temp.Path, new InMemoryGenerationSecretStore());
            var response = visionHandler.ListImageModels(new Dictionary<string, JsonElement>());
            Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
            var data = AssertDataDict(response);
            var models = Assert.IsType<List<Dictionary<string, object?>>>(data["models"]);

            var nano = models.Single(m => (string?)m["model_id"] == GeminiImageCapabilities.NanoBanana2);
            Assert.Equal(false, nano["requires_quote_confirmation"]);

            var gpt2Edit = models.Single(m => (string?)m["model_id"] == "openai/gpt-image-2/edit");
            Assert.Equal(false, gpt2Edit["requires_quote_confirmation"]);

            var gpt26Flare = models.Single(m => (string?)m["model_id"] == "openai/gpt-image-2.6/flare");
            Assert.Equal(true, gpt26Flare["requires_quote_confirmation"]);
        }

        [Fact]
        public void DispatchOffUi_Estimate_ValidatesLegacyModelsWithoutQuoteConfirmation()
        {
            using var temp = TempDir.Create();
            var artifactStore = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            var primary = artifactStore.Create(
                VisionHandler.ArtifactKindCapturedViewport,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });

            var visionHandler = new VisionHandler(
                artifactStore,
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler());
            var handler = new ImageJobOpHandler(new StubImageJobManager(), visionHandler);

            // Legacy sync-backed model (nano-banana-2) succeeds dry-run estimate with requires_quote_confirmation=false.
            var nanoEstimate = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "sunlit concrete facade",
                  "resolution": "1K",
                  "aspect_ratio": "1:1",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertOk(nanoEstimate);
            var nanoData = AssertDataDict(nanoEstimate);
            Assert.Equal(false, nanoData["requires_quote_confirmation"]);
            Assert.Equal("unavailable", nanoData["pricing_status"]);
            Assert.Equal(true, nanoData["valid"]);
            Assert.Equal(GeminiImageCapabilities.NanoBanana2, nanoData["model"]);

            // Legacy async image-to-image model (openai/gpt-image-2/edit) succeeds with media array.
            var gptEstimate = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "openai/gpt-image-2/edit",
                  "prompt": "make warmer",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertOk(gptEstimate);
            var gptData = AssertDataDict(gptEstimate);
            Assert.Equal(false, gptData["requires_quote_confirmation"]);
            Assert.Equal("openai/gpt-image-2/edit", gptData["model"]);

            // Invalid resolution fails cleanly with 400.
            var badRes = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "resolution": "99K",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            Assert.False(badRes.Success);
            Assert.Equal(400, badRes.HttpStatus);

            // Missing required primary_image on image-to-image-only model fails with 400.
            var missingPrimary = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "openai/gpt-image-2/edit",
                  "prompt": "test"
                }
                """);
            AssertFail(missingPrimary, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // Unknown model fails with 400 model_unavailable.
            var unknown = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "does/not/exist",
                  "prompt": "test"
                }
                """);
            Assert.False(unknown.Success);
            Assert.Equal(400, unknown.HttpStatus);
            Assert.Equal("model_unavailable", AssertDataDict(unknown)["code"]);
        }

        [Fact]
        public async Task DispatchAsync_Start_AcceptsMediaArrayForLegacyModelsAndRejectsMixing()
        {
            using var temp = TempDir.Create();
            var artifactStore = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            var primary = artifactStore.Create(
                VisionHandler.ArtifactKindCapturedViewport,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
            var reference = artifactStore.Create(
                VisionHandler.ArtifactKindGeneratedImage,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
            var gifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x03, 0x00 };
            var gifArtifact = artifactStore.Create(
                VisionHandler.ArtifactKindImportedImage,
                new[] { new BlobInput(ImageMediaRoles.Image, gifBytes, "gif") });

            ImageJobStartRequest? captured = null;
            var manager = new StubImageJobManager
            {
                SubmitImpl = (request, _) =>
                {
                    captured = request;
                    return ImageJobSubmitResult.Ok(SampleJobId, ImageJobState.Queued);
                },
            };
            var visionHandler = new VisionHandler(
                artifactStore,
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler());
            var handler = new ImageJobOpHandler(manager, visionHandler);

            // 1. Legacy openai/gpt-image-2/edit accepts media array with primary_image.
            var gptStart = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "model": "openai/gpt-image-2/edit",
                  "prompt": "convert to timber facade",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertOk(gptStart);
            Assert.NotNull(captured);
            Assert.Equal("openai/gpt-image-2/edit", captured!.Request.Model);
            Assert.Contains(captured.ResolvedMedia, kvp => kvp.Key.Role == ImageMediaRoles.InputImage);
            Assert.Equal(new[] { primary.Id }, captured.ParentArtifactIds);

            // 2. Legacy nano-banana-2 accepts media array with primary_image + reference_image.
            captured = null;
            var nanoStart = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "model": "nano-banana-2",
                  "prompt": "match style of reference",
                  "resolution": "1K",
                  "media": [
                    {"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"},
                    {"semantic_role": "reference_image", "artifact_id": "{{reference.Id:D}}", "artifact_role": "image"}
                  ]
                }
                """);
            AssertOk(nanoStart);
            Assert.NotNull(captured);
            Assert.Equal(GeminiImageCapabilities.NanoBanana2, captured!.Request.Model);
            Assert.Single(captured.Request.ReferenceImages!);
            Assert.Equal(new[] { primary.Id, reference.Id }, captured.ParentArtifactIds);

            // 3. Legacy nano-banana-2 allows prompt-only text-to-image via image_generate_start.
            captured = null;
            var nanoT2I = await handler.DispatchAsync("""
                {
                  "op": "image_generate_start",
                  "model": "nano-banana-2",
                  "prompt": "sunlit courtyard",
                  "resolution": "1K",
                  "aspect_ratio": "1:1"
                }
                """);
            AssertOk(nanoT2I);
            Assert.Empty(captured!.ResolvedMedia);

            // 4. Rejects combining media with legacy input_image_path.
            var mixed = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "input_image_path": "C:\\temp\\input.png",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(mixed, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // 5. Rejects GIF media on Gemini in image_generate_start.
            var gifGeminiSubmit = await handler.DispatchAsync($$"""
                {
                  "op": "image_generate_start",
                  "model": "gemini-3.1-flash-image-preview",
                  "prompt": "edit this",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{gifArtifact.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(gifGeminiSubmit, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        [Fact]
        public void DispatchOffUi_Estimate_ValidatesOperationsUnsupportedFieldsMimeAndLegacyPricing()
        {
            using var temp = TempDir.Create();
            var artifactStore = new ArtifactStore(Path.Combine(temp.Path, "artifacts"));
            var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00 };
            var gifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x02, 0x00, 0x03, 0x00 };
            var primary = artifactStore.Create(
                VisionHandler.ArtifactKindCapturedViewport,
                new[] { new BlobInput(ImageMediaRoles.Image, pngBytes, "png") });
            var gifArtifact = artifactStore.Create(
                VisionHandler.ArtifactKindImportedImage,
                new[] { new BlobInput(ImageMediaRoles.Image, gifBytes, "gif") });

            var manager = new StubImageJobManager();
            var visionHandler = new VisionHandler(
                artifactStore,
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler());
            var handler = new ImageJobOpHandler(manager, visionHandler);

            // Explicit operation=image_to_image without primary_image fails even when model supports text_to_image.
            var missingPrimaryForI2I = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "operation": "image_to_image",
                  "prompt": "test"
                }
                """);
            AssertFail(missingPrimaryForI2I, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // Explicit operation=text_to_image with primary_image fails.
            var mediaWithT2I = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "operation": "text_to_image",
                  "prompt": "test",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(mediaWithT2I, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // Unsupported seed and duration_seconds fields fail cleanly.
            var withSeed = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "seed": 42
                }
                """);
            AssertFail(withSeed, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            var withDuration = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "duration_seconds": 5
                }
                """);
            AssertFail(withDuration, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // GIF rejected by openai/gpt-image-2/edit in image_estimate.
            var gifGptEdit = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "openai/gpt-image-2/edit",
                  "prompt": "edit this",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{gifArtifact.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(gifGptEdit, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // GIF rejected by fal-ai/nano-banana-2 in image_estimate.
            var gifFalNano = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "fal-ai/nano-banana-2",
                  "prompt": "edit this",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{gifArtifact.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(gifFalNano, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // GIF rejected by Gemini (primary and reference) in both image_estimate and image_generate_start.
            var gifGeminiEstimate = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "gemini-3.1-flash-image-preview",
                  "prompt": "edit this",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{gifArtifact.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(gifGeminiEstimate, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            var gifGeminiRefEstimate = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "gemini-3.1-flash-image-preview",
                  "prompt": "edit this",
                  "media": [
                    {"semantic_role": "primary_image", "artifact_id": "{{primary.Id:D}}", "artifact_role": "image"},
                    {"semantic_role": "reference_image", "artifact_id": "{{gifArtifact.Id:D}}", "artifact_role": "image"}
                  ]
                }
                """);
            AssertFail(gifGeminiRefEstimate, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // fal-ai/flux/schnell returns real pricing bounds from FalFluxSchnellPricingModel.
            var fluxEstimate = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "fal-ai/flux/schnell",
                  "prompt": "sunlit courtyard"
                }
                """);
            AssertOk(fluxEstimate);
            var fluxData = AssertDataDict(fluxEstimate);
            Assert.Equal("available", fluxData["pricing_status"]);
            Assert.Equal("USD", fluxData["currency"]);
            Assert.Equal(0.003m, fluxData["estimated_min_cost_usd"]);
            Assert.Equal(0.006m, fluxData["estimated_max_cost_usd"]);
            Assert.Equal(0.006m, fluxData["max_estimated_cost_usd"]);
            Assert.Equal(false, fluxData["requires_quote_confirmation"]);

            // image_estimate rejects raw filesystem path fields for read-only safety.
            var rawInputPathEstimate = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "input_image_path": "C:\\temp\\input.png"
                }
                """);
            AssertFail(rawInputPathEstimate, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            var rawRefPathsEstimate = handler.DispatchOffUi("""
                {
                  "op": "image_estimate",
                  "model": "nano-banana-2",
                  "prompt": "test",
                  "reference_image_paths": ["C:\\temp\\ref.png"]
                }
                """);
            AssertFail(rawRefPathsEstimate, GenerationErrorCode.InvalidRequest, expectedHttp: 400);

            // Replicate black-forest-labs/flux-2-pro rejects oversized 4000x3000 source (> 9,000,000 px) in image_estimate.
            var oversizedPng = new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x0F, 0xA0, 0x00, 0x00, 0x0B, 0xB8,
                0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            };
            var oversizedArtifact = artifactStore.Create(
                VisionHandler.ArtifactKindImportedImage,
                new[] { new BlobInput(ImageMediaRoles.Image, oversizedPng, "png") });
            var flux2ProOversized = handler.DispatchOffUi($$"""
                {
                  "op": "image_estimate",
                  "model": "black-forest-labs/flux-2-pro",
                  "prompt": "make brighter",
                  "media": [{"semantic_role": "primary_image", "artifact_id": "{{oversizedArtifact.Id:D}}", "artifact_role": "image"}]
                }
                """);
            AssertFail(flux2ProOversized, GenerationErrorCode.InvalidRequest, expectedHttp: 400);
        }

        private static VisionHandler NewVisionHandler() => new();

        private static VisionHandler NewVisionHandlerWithImageProvider(
            IImageProvider provider,
            string providerName,
            string modelId,
            ImageSubmissionMode submissionMode,
            bool supportsImageToImage,
            bool supportsTextToImage,
            int maxReferenceImages = 0,
            string[]? resolutions = null,
            string[]? aspectRatios = null)
        {
            var registry = new DefaultImageProviderRegistry(new IImageProviderRegistration[]
            {
                new SingleImageProviderRegistration(
                    provider,
                    providerName,
                    modelId,
                    submissionMode,
                    supportsImageToImage,
                    supportsTextToImage,
                    maxReferenceImages,
                    resolutions,
                    aspectRatios),
            });
            var artifactRoot = Path.Combine(
                Path.GetTempPath(),
                "rook-image-job-op-artifacts-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(artifactRoot);
            return new VisionHandler(
                new ArtifactStore(artifactRoot),
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler(),
                registry);
        }

        private static string StatusBody() =>
            $$"""{"op":"image_job_status","job_id":"{{SampleJobId:D}}"}""";

        private static string ResultBody() =>
            $$"""{"op":"image_job_result","job_id":"{{SampleJobId:D}}"}""";

        private static string CancelBody() =>
            $$"""{"op":"image_job_cancel","job_id":"{{SampleJobId:D}}"}""";

        private static string Escape(string value) =>
            value.Replace("\\", "\\\\");

        private static void AssertOk(ApiResponse response)
        {
            Assert.True(
                response.Success,
                "expected success=true; data: " +
                JsonSerializer.Serialize(response.Data));
            Assert.Equal(200, response.HttpStatus);
        }

        private static void AssertFail(
            ApiResponse response,
            GenerationErrorCode expectedCode,
            int expectedHttp)
        {
            Assert.False(
                response.Success,
                "expected success=false; data: " +
                JsonSerializer.Serialize(response.Data));
            Assert.Equal(expectedHttp, response.HttpStatus);
            var data = AssertDataDict(response);
            Assert.Equal(CodeString(expectedCode), data["code"]);
        }

        private static Dictionary<string, object?> AssertDataDict(ApiResponse response)
        {
            Assert.NotNull(response.Data);
            var dict = response.Data as Dictionary<string, object?>;
            Assert.NotNull(dict);
            return dict!;
        }

        private static string CodeString(GenerationErrorCode code) => code switch
        {
            GenerationErrorCode.InvalidRequest => "invalid_request",
            GenerationErrorCode.UnsupportedMedia => "unsupported_media",
            GenerationErrorCode.DependencyUnavailable => "dependency_unavailable",
            GenerationErrorCode.ExecutionFailed => "execution_failed",
            GenerationErrorCode.Cancelled => "cancelled",
            GenerationErrorCode.Interrupted => "interrupted",
            GenerationErrorCode.QuotaExceeded => "quota_exceeded",
            GenerationErrorCode.ContentPolicy => "content_policy",
            _ => code.ToString().ToLowerInvariant(),
        };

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

        private sealed class FakeAsyncTextToImageProvider : IImageProvider
        {
            private readonly string _providerName;

            public FakeAsyncTextToImageProvider(string providerName = "replicate")
            {
                _providerName = providerName;
            }

            public string ProviderName => _providerName;

            public Task<ProviderSubmitOutcome> SubmitAsync(
                ImageGenerationRequest request,
                IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
                CancellationToken ct) =>
                Task.FromResult<ProviderSubmitOutcome>(
                    new QueuedSubmitOutcome(new ProviderJobHandle(
                        providerJobId: "pred-1",
                        statusUrl: null,
                        responseUrl: null,
                        cancelUrl: null,
                        cancelHttpMethod: null,
                        providerResultToken: null,
                        providerMetadata: null)));

            public Task<ProviderStatusOutcome> GetStatusAsync(
                ProviderJobHandle handle,
                CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderCancelOutcome> CancelAsync(
                ProviderJobHandle handle,
                CancellationToken ct) =>
                throw new InvalidOperationException();

            public Task<ProviderResultOutcome> FetchResultAsync(
                ProviderJobHandle handle,
                CancellationToken ct) =>
                throw new InvalidOperationException();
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

        private sealed class SingleImageProviderRegistration : IImageProviderRegistration
        {
            private readonly IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> _models;

            public SingleImageProviderRegistration(
                IImageProvider provider,
                string providerName,
                string modelId,
                ImageSubmissionMode submissionMode,
                bool supportsImageToImage,
                bool supportsTextToImage,
                int maxReferenceImages = 0,
                string[]? resolutions = null,
                string[]? aspectRatios = null)
            {
                Provider = provider;
                ProviderName = providerName;
                SubmissionMode = submissionMode;
                _models = new Dictionary<string, (ImageCapability, IPricingModel<ImageGenerationRequest, ImageCapability>)>
                {
                    [modelId] = (
                        new ImageCapability(
                            Id: modelId,
                            Name: modelId,
                            Status: "preview",
                            Resolutions: resolutions ?? new[] { "1K" },
                            AspectRatios: aspectRatios ?? new[] { "1:1" },
                            MaxReferenceImages: maxReferenceImages,
                            SupportsImageToImage: supportsImageToImage,
                            SupportsTextToImage: supportsTextToImage),
                        new FakeImagePricingModel()),
                };
            }

            public string ProviderName { get; }
            public ImageSubmissionMode SubmissionMode { get; }
            public IImageProvider Provider { get; }
            public IProviderOptionsCodec<ImageGenerationRequest, ImageCapability> OptionsCodec { get; } =
                new FakeImageOptionsCodec();
            public IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> Models => _models;
            public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; } = Array.Empty<ProviderSecretRequirement>();
        }

        private sealed class StubImageJobManager : IImageJobManager
        {
            public Func<ImageJobStartRequest, CancellationToken, ImageJobSubmitResult>?
                SubmitImpl { get; set; }
            public Func<Guid, ImageJobStatusResult>? StatusImpl { get; set; }
            public Func<Guid, CancellationToken, ImageJobCancelResult>? CancelImpl { get; set; }
            public Func<Guid, ImageJobFetchResult>? FetchImpl { get; set; }
            public Func<int, ImageJobListResult>? ListImpl { get; set; }

            public Task<ImageJobSubmitResult> SubmitAsync(
                ImageJobStartRequest request,
                CancellationToken ct)
            {
                return Task.FromResult(SubmitImpl?.Invoke(request, ct)
                    ?? ImageJobSubmitResult.Fail(new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Stub: SubmitImpl not configured.",
                        Retryable: false)));
            }

            public Task<ImageJobStatusResult> GetStatusAsync(
                Guid jobId,
                CancellationToken ct)
            {
                return Task.FromResult(StatusImpl?.Invoke(jobId)
                    ?? ImageJobStatusResult.Failed(
                        ImageJobState.Error,
                        new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            "Stub: StatusImpl not configured.",
                            Retryable: false)));
            }

            public Task<ImageJobCancelResult> CancelAsync(
                Guid jobId,
                CancellationToken ct)
            {
                return Task.FromResult(CancelImpl?.Invoke(jobId, ct)
                    ?? ImageJobCancelResult.Fail(new GenerationError(
                        GenerationErrorCode.ExecutionFailed,
                        "Stub: CancelImpl not configured.",
                        Retryable: false)));
            }

            public Task<ImageJobFetchResult> FetchResultAsync(
                Guid jobId,
                CancellationToken ct)
            {
                return Task.FromResult(FetchImpl?.Invoke(jobId)
                    ?? ImageJobFetchResult.Failed(
                        ImageJobState.Error,
                        new GenerationError(
                            GenerationErrorCode.ExecutionFailed,
                            "Stub: FetchImpl not configured.",
                            Retryable: false)));
            }

            public Task<ImageJobListResult> ListJobsAsync(
                int limit,
                CancellationToken ct)
            {
                return Task.FromResult(ListImpl?.Invoke(limit)
                    ?? new ImageJobListResult(
                        Array.Empty<ImageJobRecord>(),
                        appliedLimit: limit));
            }

            public void ReconcileInterruptedJobs() { }
        }

        private sealed class TempDir : IDisposable
        {
            private TempDir(string path)
            {
                Path = path;
            }

            public string Path { get; }

            public static TempDir Create()
            {
                var path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "rook-image-job-op-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(path);
                return new TempDir(path);
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                        Directory.Delete(Path, recursive: true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
