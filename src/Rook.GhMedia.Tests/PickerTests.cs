using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class PickerTests
    {
        private sealed class RecordingMockMediaClient : IRookMediaClient
        {
            public List<ImageJobStartRequestDto> StartedImageJobs { get; } = new();
            public List<VideoJobStartRequestDto> StartedVideoJobs { get; } = new();
            public List<ViewportCaptureRequestDto> CaptureCalls { get; } = new();
            public int ImageCatalogCalls { get; private set; }
            public int VideoCatalogCalls { get; private set; }

            public Func<CancellationToken, Task<IReadOnlyList<ImageModelInfoDto>>>? ImageCatalogHandler { get; set; }
            public Func<CancellationToken, Task<IReadOnlyList<VideoModelInfoDto>>>? VideoCatalogHandler { get; set; }

            public Task<IReadOnlyList<ImageModelInfoDto>> ListImageModelInfosAsync(CancellationToken ct = default)
            {
                ImageCatalogCalls++;
                return ImageCatalogHandler != null
                    ? ImageCatalogHandler(ct)
                    : Task.FromResult<IReadOnlyList<ImageModelInfoDto>>(RookPickerCatalogService.OfflineImageModels);
            }

            public Task<IReadOnlyList<VideoModelInfoDto>> ListVideoModelInfosAsync(CancellationToken ct = default)
            {
                VideoCatalogCalls++;
                return VideoCatalogHandler != null
                    ? VideoCatalogHandler(ct)
                    : Task.FromResult<IReadOnlyList<VideoModelInfoDto>>(RookPickerCatalogService.OfflineVideoModels);
            }

            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default)
            {
                CaptureCalls.Add(request);
                return Task.FromResult(new ArtifactEnvelopeDto(Guid.NewGuid(), "viewport", null, new Dictionary<string, string>(), Array.Empty<Guid>(), new Dictionary<string, string?>()));
            }

            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(
                    artifactId,
                    "generated_media",
                    null,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["image"] = Path.GetTempFileName(),
                        ["video"] = Path.GetTempFileName(),
                    },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>(StringComparer.Ordinal)));
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => Task.FromResult(new MediaEstimateDto(true, 0.04m, 0.04m, "q", "e", request.Model));
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) { StartedImageJobs.Add(request); return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued")); }
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 100.0, "Done", Guid.NewGuid(), null));
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", Guid.NewGuid(), new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => Task.FromResult(new MediaEstimateDto(true, 0.25m, 0.25m, "q", "e", request.Model));
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) { StartedVideoJobs.Add(request); return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued")); }
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 100.0, "Done", Guid.NewGuid(), null));
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", Guid.NewGuid(), new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
        }

        private sealed class FakePickerDocumentAdapter : IPickerDocumentAdapter
        {
            public List<IGH_DocumentObject> AddedObjects { get; } = new();
            public int ModifiedCount { get; set; }
            public int RecordAddObjectCount { get; private set; }
            public int RecordPersistentDataCount { get; private set; }
            private readonly Stack<(Action Undo, Action Redo)> _undoStack = new();
            private readonly Stack<(Action Undo, Action Redo)> _redoStack = new();

            public void AddObject(IGH_DocumentObject obj, bool update) => AddedObjects.Add(obj);

            public void RecordAddObjectEvent(string name, IGH_DocumentObject obj)
            {
                RecordAddObjectCount++;
                var recipients = (obj is IGH_Param p ? p.Recipients.ToList() : new List<IGH_Param>());
                void Undo()
                {
                    foreach (var r in recipients) r.RemoveSource(obj as IGH_Param);
                    AddedObjects.Remove(obj);
                    ModifiedCount++;
                }
                void Redo()
                {
                    if (!AddedObjects.Contains(obj)) AddedObjects.Add(obj);
                    foreach (var r in recipients) r.AddSource(obj as IGH_Param);
                    ModifiedCount++;
                }
                _undoStack.Push((Undo, Redo));
                _redoStack.Clear();
            }

            public void RecordPersistentDataEvent<T>(string name, GH_PersistentParam<T> param) where T : class, IGH_Goo
            {
                RecordPersistentDataCount++;
                var before = param.PersistentData.Duplicate();
                GH_Structure<T>? after = null;

                void Undo()
                {
                    after ??= param.PersistentData.Duplicate();
                    param.PersistentData.Clear();
                    param.PersistentData.MergeStructure(before);
                    param.OnObjectChanged(GH_ObjectEventType.PersistentData);
                    ModifiedCount++;
                }
                void Redo()
                {
                    if (after == null) return;
                    param.PersistentData.Clear();
                    param.PersistentData.MergeStructure(after);
                    param.OnObjectChanged(GH_ObjectEventType.PersistentData);
                    ModifiedCount++;
                }
                _undoStack.Push((Undo, Redo));
                _redoStack.Clear();
            }

            public void Modified() => ModifiedCount++;

            public void PerformUndo()
            {
                if (_undoStack.Count == 0) return;
                var entry = _undoStack.Pop();
                entry.Undo();
                _redoStack.Push(entry);
            }

            public void PerformRedo()
            {
                if (_redoStack.Count == 0) return;
                var entry = _redoStack.Pop();
                entry.Redo();
                _undoStack.Push(entry);
            }
        }

        private sealed class PickerTestDataAccess : IGH_DataAccess
        {
            private readonly Dictionary<int, object?> _inputs;
            public Dictionary<int, object?> Outputs { get; } = new();
            public Dictionary<int, List<object?>> ListOutputs { get; } = new();
            public int Iteration => 0;

            public PickerTestDataAccess(Dictionary<int, object?>? inputs = null)
                => _inputs = inputs ?? new Dictionary<int, object?>();

            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;
            public bool GetData<T>(int index, ref T destination)
            {
                if (_inputs.TryGetValue(index, out var val) && val is T typed)
                {
                    destination = typed;
                    return true;
                }
                return false;
            }
            public bool GetData<T>(string name, ref T destination) => false;
            public bool GetDataList<T>(int index, List<T> list)
            {
                if (!_inputs.TryGetValue(index, out var val) || val == null) return false;
                if (val is System.Collections.IEnumerable seq)
                {
                    foreach (var item in seq)
                        if (item is T t) list.Add(t);
                    return list.Count > 0;
                }
                return false;
            }
            public bool GetDataList<T>(string name, List<T> list) => false;
            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool SetData(int paramIndex, object? data) { Outputs[paramIndex] = data; return true; }
            public bool SetData(int paramIndex, object? data, int itemIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data)
            {
                var list = new List<object?>();
                foreach (var item in data) list.Add(item);
                ListOutputs[paramIndex] = list;
                Outputs[paramIndex] = list;
                return true;
            }
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int itemIndexOverride) => SetDataList(paramIndex, data);
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;
            public bool SetDataTree(int paramIndex, IGH_DataTree tree) => true;
            public bool SetDataTree(int paramIndex, IGH_Structure tree) => true;
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> list) => 0;
            public int Util_CountNonNullRefs<T>(List<T> list) => list.Count;
            public int Util_FirstNonNullItem<T>(List<T> list) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> list, int count) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> list) => list;
        }

        [Fact]
        public void ParseImageModelInfos_ClassifiesAllowlist_AutoFalReadiness_Fallback_And_RootOptions()
        {
            const string json = @"{
                ""models"": [
                    {
                        ""model_id"": ""gemini-nano-banana-3"",
                        ""provider_name"": ""gemini"",
                        ""model_alias"": ""nano-banana-3"",
                        ""credential_availability"": ""available_but_unverified"",
                        ""supported_options"": [""background"", ""output_format"", ""thinking_level""],
                        ""capability"": { ""name"": ""Nano Banana 3"", ""status"": ""stable"", ""resolutions"": [""1K"", ""2K"", ""4K"", ""8K""], ""aspect_ratios"": [""1:1"", ""16:9""], ""max_reference_images"": 8 }
                    },
                    {
                        ""model_id"": ""replicate/flux-pro"",
                        ""provider_name"": ""replicate"",
                        ""credential_availability"": ""available_with_inconclusive_validation"",
                        ""capability"": { ""name"": ""Replicate Flux"", ""status"": ""available"", ""resolutions"": [""1K""], ""aspect_ratios"": [""1:1""] }
                    },
                    {
                        ""model_id"": ""vertex_ai/imagen-4"",
                        ""provider_name"": ""vertex_ai"",
                        ""credential_availability"": ""available_but_unverified"",
                        ""capability"": { ""name"": ""Vertex Imagen"", ""status"": ""stable"" }
                    },
                    {
                        ""model_id"": ""custom_unregistered/model"",
                        ""provider_name"": ""unregistered_vendor"",
                        ""credential_availability"": ""available_but_unverified"",
                        ""capability"": { ""name"": ""Custom"", ""status"": ""stable"" }
                    },
                    {
                        ""model_id"": ""fal-ai/flux-2"",
                        ""provider_name"": ""fal"",
                        ""credential_availability"": ""missing_required_secret"",
                        ""credential_message"": ""Missing required credential: fal.ai API key."",
                        ""capability"": { ""name"": ""FLUX.2"", ""status"": ""available"", ""resolutions"": [""1K""], ""aspect_ratios"": [""1:1"", ""16:9""] }
                    },
                    {
                        ""model_id"": ""gemini-3.1-flash-image"",
                        ""provider_name"": ""gemini"",
                        ""credential_availability"": ""missing_required_secret"",
                        ""fallback_available"": { ""provider_name"": ""fal"", ""model_id"": ""fal-ai/nano-banana-2"", ""credential_availability"": ""available"" },
                        ""capability"": { ""name"": ""NB2"", ""status"": ""stable"", ""resolutions"": [""512"", ""1K"", ""2K""], ""aspect_ratios"": [""1:1""] }
                    },
                    {
                        ""model_id"": ""legacy-image-model"",
                        ""provider_name"": ""gemini"",
                        ""credential_availability"": ""available"",
                        ""capability"": { ""name"": ""Retired"", ""status"": ""retired"" }
                    }
                ]
            }";

            using var doc = JsonDocument.Parse(json);
            var list = RookMediaHttpClient.ParseImageModelInfos(doc.RootElement);

            var geminiNb3 = list.Single(m => m.ModelId == "gemini-nano-banana-3");
            Assert.Equal(ModelAvailabilityState.Ready, geminiNb3.Availability);
            Assert.Equal(new[] { "background", "output_format", "thinking_level" }, geminiNb3.SupportedOptions);
            Assert.Contains("8K", geminiNb3.Resolutions);

            Assert.Equal(ModelAvailabilityState.Ready, list.Single(m => m.ModelId == "replicate/flux-pro").Availability);
            Assert.Equal(ModelAvailabilityState.Unknown, list.Single(m => m.ModelId == "vertex_ai/imagen-4").Availability);
            Assert.Equal(ModelAvailabilityState.Unknown, list.Single(m => m.ModelId == "custom_unregistered/model").Availability);
            Assert.Equal(ModelAvailabilityState.Ready, list.Single(m => m.ModelId == "gemini-3.1-flash-image").Availability);
            Assert.Equal(ModelAvailabilityState.EndpointUnavailable, list.Single(m => m.ModelId == "legacy-image-model").Availability);

            // "auto" derives strictly from Fal (fal-ai/flux-2 is missing key while gemini is ready -> MissingCredentials!).
            var auto = list.Single(m => m.ModelId == "auto");
            Assert.Equal(ModelAvailabilityState.MissingCredentials, auto.Availability);
            Assert.True(auto.IsPreferredAlias);
            Assert.Contains(list, m => m.ModelId == "nano-banana-3" && m.IsPreferredAlias);
        }

        [Fact]
        public void ParseVideoModelInfos_EnforcesPrecedence_Must8sWith_FalCrossRef_And_OmniAlias()
        {
            const string json = @"{
                ""models"": [
                    {
                        ""model_id"": ""veo-3.1-generate-preview"",
                        ""provider_name"": ""gemini"",
                        ""credential_configured"": false,
                        ""new_submission_available"": true,
                        ""can_generate"": true,
                        ""capability"": { ""name"": ""Veo 3.1"", ""status"": ""stable"", ""must_8s_with"": [""1080p"", ""4k"", ""reference_images""], ""durations"": [4, 6, 8] }
                    },
                    {
                        ""model_id"": ""veo-secret-error"",
                        ""provider_name"": ""gemini"",
                        ""can_generate"": false,
                        ""generation_unavailable_detail_code"": ""secret_access_failed"",
                        ""generation_unavailable_reason"": ""Generation credential store could not be read."",
                        ""capability"": { ""status"": ""stable"" }
                    },
                    {
                        ""model_id"": ""fal-ai/veo3.1/fast"",
                        ""provider_name"": ""fal"",
                        ""credential_configured"": true,
                        ""new_submission_available"": false,
                        ""can_generate"": false,
                        ""availability_reason"": ""endpoint_continuity_unverified"",
                        ""generation_unavailable_reason"": ""Fal Veo disabled until continuity verified."",
                        ""capability"": { ""status"": ""available"" }
                    },
                    {
                        ""model_id"": ""fal-ai/kling-video/v3/standard/image-to-video"",
                        ""provider_name"": ""fal"",
                        ""capability"": { ""status"": ""preview"", ""resolutions"": [""auto""], ""aspect_ratios"": [""auto""], ""durations"": [3, 5, 10] }
                    },
                    {
                        ""model_id"": ""unlisted-provider/vid"",
                        ""provider_name"": ""other"",
                        ""capability"": { ""status"": ""preview"" }
                    },
                    {
                        ""model_id"": ""gemini-omni-1.2-flash"",
                        ""provider_name"": ""gemini"",
                        ""model_alias"": ""omni"",
                        ""can_generate"": true,
                        ""source_video_modes"": [""edit"", ""extend""],
                        ""capability"": { ""status"": ""stable"", ""modes"": [""t2v"", ""i2v"", ""interp"", ""edit"", ""extend""] }
                    }
                ]
            }";

            using var doc = JsonDocument.Parse(json);
            var list = RookMediaHttpClient.ParseVideoModelInfos(doc.RootElement, ModelAvailabilityState.Ready);

            // Fallback can_generate == true overrides credential_configured == false.
            var veoFallback = list.Single(m => m.ModelId == "veo-3.1-generate-preview");
            Assert.Equal(ModelAvailabilityState.Ready, veoFallback.Availability);
            Assert.Contains("reference_images", veoFallback.Must8sWith);

            Assert.Equal(ModelAvailabilityState.CredentialStoreError, list.Single(m => m.ModelId == "veo-secret-error").Availability);
            Assert.Equal(ModelAvailabilityState.EndpointUnavailable, list.Single(m => m.ModelId == "fal-ai/veo3.1/fast").Availability);
            Assert.Equal(ModelAvailabilityState.Ready, list.Single(m => m.ModelId == "fal-ai/kling-video/v3/standard/image-to-video").Availability);
            Assert.Equal(ModelAvailabilityState.Unknown, list.Single(m => m.ModelId == "unlisted-provider/vid").Availability);
            Assert.Contains(list, m => m.ModelId == "omni" && m.Availability == ModelAvailabilityState.Ready && m.IsPreferredAlias);
        }

        [Fact]
        public void ParseCatalogs_ResilientToMalformedAndEmptyJson()
        {
            using var empty = JsonDocument.Parse("{}");
            Assert.Empty(RookMediaHttpClient.ParseImageModelInfos(empty.RootElement));
            Assert.Empty(RookMediaHttpClient.ParseVideoModelInfos(empty.RootElement));

            using var nonArray = JsonDocument.Parse(@"{""models"": ""invalid""}");
            Assert.Empty(RookMediaHttpClient.ParseImageModelInfos(nonArray.RootElement));
            Assert.Empty(RookMediaHttpClient.ParseVideoModelInfos(nonArray.RootElement));
        }

        [Theory]
        [InlineData(null, false, "fal-ai/flux-2")]
        [InlineData("", false, "fal-ai/flux-2")]
        [InlineData("   ", true, "fal-ai/nano-banana-2")]
        [InlineData("AUTO", false, "fal-ai/flux-2")]
        [InlineData(" Auto ", true, "fal-ai/nano-banana-2")]
        [InlineData("nano-banana-3", false, "nano-banana-3")]
        public void ImageResolveEffectiveModel_PreservesExactTrimmingAndOrdinalIgnoreCase(string? raw, bool hasRef, string expected)
        {
            Assert.Equal(expected, ImageGenerateComponent.ResolveEffectiveModel(raw, hasRef));
        }

        [Fact]
        public async Task CatalogService_HandlesConcurrentSingleFlight_Ttl_SupersedingForceRefresh_Backoff_AndIndependentFailures()
        {
            var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
            var slowTcs = new TaskCompletionSource<IReadOnlyList<ImageModelInfoDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var fastTcs = new TaskCompletionSource<IReadOnlyList<ImageModelInfoDto>>(TaskCreationOptions.RunContinuationsAsynchronously);
            int call = 0;

            var client = new RecordingMockMediaClient
            {
                ImageCatalogHandler = ct =>
                {
                    int c = Interlocked.Increment(ref call);
                    if (c == 1) return slowTcs.Task;
                    if (c == 2) return fastTcs.Task;
                    if (c >= 4 && c <= 99 && c == 4)
                    {
                        return Task.FromResult<IReadOnlyList<ImageModelInfoDto>>(new[]
                        {
                            new ImageModelInfoDto("recovered-model", "gemini", null, "Recovered", ModelAvailabilityState.Ready, null, new[] { "1K" }, new[] { "1:1" }, Array.Empty<string>(), 0)
                        });
                    }
                    throw new InvalidOperationException("Simulated image server outage");
                },
                VideoCatalogHandler = _ => Task.FromResult<IReadOnlyList<VideoModelInfoDto>>(new[]
                {
                    new VideoModelInfoDto("live-video-ok", "gemini", null, "Live Video", null, ModelAvailabilityState.Ready, null, Array.Empty<string>(), Array.Empty<int>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), false, 0)
                }),
            };

            using var svc = new RookPickerCatalogService(client, utcNow: () => now, ttl: TimeSpan.FromSeconds(30), timeout: TimeSpan.FromSeconds(5));

            // 1. Immediate non-blocking snapshot returns offline fallback while refresh is in flight.
            var snap1 = svc.GetImageCatalogSnapshot(out var meta1);
            var snap2 = svc.GetImageCatalogSnapshot(out _);
            Assert.False(meta1.IsFromLiveServer);
            Assert.True(meta1.IsRefreshing);
            Assert.Equal(RookPickerCatalogService.OfflineImageModels.Count, snap1.Count);
            Assert.Same(snap1, snap2);
            await Task.Delay(30);
            Assert.Equal(1, client.ImageCatalogCalls); // Coalesced single-flight!

            // 2. Forced refresh supersedes older slow response cleanly.
            var forceTask = svc.ForceRefreshImageAsync();
            var newerList = new ImageModelInfoDto[]
            {
                new("fresh-model", "gemini", null, "Fresh", ModelAvailabilityState.Ready, null, new[] { "1K" }, new[] { "1:1" }, Array.Empty<string>(), 0)
            };
            fastTcs.SetResult(newerList);
            await forceTask;

            // Now complete old slow request with stale payload — MUST be dropped!
            slowTcs.SetResult(new ImageModelInfoDto[]
            {
                new("stale-old-model", "gemini", null, "Old", ModelAvailabilityState.Ready, null, new[] { "1K" }, new[] { "1:1" }, Array.Empty<string>(), 0)
            });
            await Task.Delay(30);

            var current = svc.GetImageCatalogSnapshot(out var liveMeta);
            Assert.True(liveMeta.IsFromLiveServer);
            Assert.False(liveMeta.IsStale);
            Assert.Single(current);
            Assert.Equal("fresh-model", current[0].ModelId);

            // 3. Advance clock past TTL; image failure preserves last-known-good snapshot as Stale AND activates 5s retry backoff!
            now = now.AddSeconds(35);
            await svc.ForceRefreshImageAsync();
            int callsAfterFail = client.ImageCatalogCalls;
            var afterFail = svc.GetImageCatalogSnapshot(out var staleMeta);
            Assert.True(staleMeta.IsFromLiveServer);
            Assert.True(staleMeta.IsStale);
            Assert.Equal("fresh-model", afterFail[0].ModelId);

            // Repeated caption/render snapshot reads within 5s backoff MUST NOT trigger retries.
            now = now.AddSeconds(2);
            _ = svc.GetImageCatalogSnapshot(out _);
            _ = svc.GetImageCatalogSnapshot(out _);
            await Task.Delay(30);
            Assert.Equal(callsAfterFail, client.ImageCatalogCalls);

            // Advancing past 5s backoff permits automatic retry and succeeds!
            now = now.AddSeconds(4);
            _ = svc.GetImageCatalogSnapshot(out _);
            await Task.Delay(40);
            Assert.Equal(callsAfterFail + 1, client.ImageCatalogCalls);
            Assert.Equal("recovered-model", svc.GetImageCatalogSnapshot(out _)[0].ModelId);

            // Independent video refresh continues working.
            await svc.ForceRefreshVideoAsync();
            var vids = svc.GetVideoCatalogSnapshot(out var vidMeta);
            Assert.True(vidMeta.IsFromLiveServer);
            Assert.False(vidMeta.IsStale);
            Assert.Single(vids);
            Assert.Equal("live-video-ok", vids[0].ModelId);
        }

        [Fact]
        public async Task CatalogRefreshCompletion_PreservesSolvedOutputs_IsolatedFromWorkerThread_AndRejectsStaleGenerations()
        {
            var fakeDoc = new FakePickerDocumentAdapter();
            var client = new RecordingMockMediaClient();
            using var svc = new RookPickerCatalogService(client);

            var picker = new ImageModelPickerComponent();
            PickerDocumentHooks.AttachForTest(picker, fakeDoc);
            picker.SetCatalogServiceForTest(svc);
            var queuedCallbacks = new Queue<Action>();
            int workerThreadId = Environment.CurrentManagedThreadId;
            picker.TestUiDispatcherOverride = act =>
            {
                // Capture without executing immediately so we can test lifecycle-generation invalidation.
                queuedCallbacks.Enqueue(act);
            };
            picker.SimulateAddedToDocumentForTest();

            int pickerDisplayExpired = 0;
            int pickerSolutionExpired = 0;
            picker.DisplayExpired += (_, _) => pickerDisplayExpired++;
            picker.SolutionExpired += (_, _) => pickerSolutionExpired++;

            var downstream = new Param_String { NickName = "Out" };
            downstream.AddSource(picker.Params.Output[0]);
            int downstreamSolutionExpired = 0;
            downstream.SolutionExpired += (_, _) => downstreamSolutionExpired++;

            picker.RunTestSolve(new PickerTestDataAccess());
            picker.OnDisplayExpired(true);
            int displayBaseline = pickerDisplayExpired;

            // Live catalog refresh queues UI callback; draining on UI thread fires OnDisplayExpired WITHOUT invalidating solution or downstream!
            await svc.ForceRefreshImageAsync();
            Assert.True(queuedCallbacks.Count >= 1);
            while (queuedCallbacks.Count > 0) queuedCallbacks.Dequeue()();
            Assert.True(pickerDisplayExpired > displayBaseline);
            Assert.Equal(0, pickerSolutionExpired);
            Assert.Equal(0, downstreamSolutionExpired);

            // Queue a callback before Unloaded -> Loaded transition: running the stale pre-unload callback MUST be a no-op!
            await svc.ForceRefreshImageAsync();
            Assert.Single(queuedCallbacks);
            int beforeStaleDrain = pickerDisplayExpired;
            picker.SimulateDocumentContextChangedForTest(GH_DocumentContext.Unloaded);
            picker.SimulateDocumentContextChangedForTest(GH_DocumentContext.Loaded);
            queuedCallbacks.Dequeue()(); // Stale generation callback!
            Assert.Equal(beforeStaleDrain, pickerDisplayExpired);

            // Close/Remove ignores late callbacks cleanly.
            picker.SimulateDocumentContextChangedForTest(GH_DocumentContext.Close);
            picker.SimulateRemovedFromDocumentForTest();
            PickerDocumentHooks.DetachForTest(picker);
            await svc.ForceRefreshImageAsync();
            while (queuedCallbacks.Count > 0) queuedCallbacks.Dequeue()();
            Assert.Equal(beforeStaleDrain, pickerDisplayExpired);
            _ = workerThreadId;
        }

        [Theory]
        [InlineData("")]
        [InlineData("Studio \"A\"")]
        [InlineData("16:9")]
        [InlineData("X-Ray")]
        [InlineData("nano-banana-3")]
        [InlineData("fal-ai/veo3.1/fast")]
        public void QuoteStringExpression_RoundTripsEvaluatedGHValueListItemValue(string raw)
        {
            string expr = RookValueListSpawner.QuoteStringExpression(raw);
            var item = new GH_ValueListItem("TestLabel", expr);
            var evaluated = Assert.IsType<GH_String>(item.Value);
            Assert.Equal(raw, evaluated.Value);
        }

        [Fact]
        public void ValueListSpawner_EnforcesRecipeTreeAndEmptyGuards_AndSupportsAtomicUndo()
        {
            var fakeDoc = new FakePickerDocumentAdapter();
            var client = new RecordingMockMediaClient();
            using var svc = new RookPickerCatalogService(client);

            var img = new ImageGenerateComponent { TestPickerCatalogServiceOverride = svc };
            img.TestMediaClientOverride = client;
            img.CreateAttributes();
            img.Attributes.Pivot = new PointF(300f, 300f);
            PickerDocumentHooks.AttachForTest(img, fakeDoc);

            // Set layer decomposition explicitly (zero paid jobs even if Run held high!).
            var specs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, img.GetSolvedContextsForMenu(), svc);
            var modelSpec = specs.Single(s => s.DisplayName == "Model");
            Assert.True(RookComponentPickerMenu.TryApplyPinChoice(img, modelSpec, "nano-banana-3-layer-decomposition", clear: false));
            Assert.Empty(client.StartedImageJobs);

            // Unset NumLayers MUST reject ValueList spawning so RecipeHasher doesn't gain implicit 3 or 4!
            specs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, img.GetSolvedContextsForMenu(), svc);
            var numLayersSpec = specs.Single(s => s.DisplayName == "NumLayers");
            Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, numLayersSpec, out _, out var unsetReason));
            Assert.Contains("explicit", unsetReason!, StringComparison.OrdinalIgnoreCase);

            // Set explicit NumLayers = 4, solve real ImageGenerateComponent to capture actual RecipeHash, spawn ValueList, re-solve and verify identical RecipeHash!
            Assert.True(RookComponentPickerMenu.TryApplyPinChoice(img, numLayersSpec, "4", clear: false));
            var refTok = new MediaToken(MediaKind.Image, "parent-hash", Guid.NewGuid());
            var daBefore = new PickerTestDataAccess(new Dictionary<int, object?>
            {
                [0] = "Layer room",
                [1] = "nano-banana-3-layer-decomposition",
                [2] = new[] { new MediaTokenGoo(refTok) },
                [10] = 4,
            });
            img.RunTestSolvePass(new[] { daBefore });
            var beforeGoo = Assert.IsType<ImageTokenGoo>(daBefore.Outputs[0]);
            string beforeRecipe = beforeGoo.Value!.RecipeHash;

            specs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, img.GetSolvedContextsForMenu(), svc);
            numLayersSpec = specs.Single(s => s.DisplayName == "NumLayers");
            Assert.True(RookComponentPickerMenu.TrySpawnForSpec(img, numLayersSpec, out var spawned, out _));
            Assert.NotNull(spawned);
            Assert.Equal(4, spawned!.ListItems.Count);
            Assert.NotNull(spawned.Attributes);
            Assert.True(spawned.Attributes.Pivot.X < img.Attributes.Pivot.X);
            Assert.Single(img.Params.Input[10].Sources);

            var selectedLayerGoo = Assert.IsType<GH_Integer>(spawned.SelectedItems[0].Value);
            var daAfter = new PickerTestDataAccess(new Dictionary<int, object?>
            {
                [0] = "Layer room",
                [1] = "nano-banana-3-layer-decomposition",
                [2] = new[] { new MediaTokenGoo(refTok) },
                [10] = selectedLayerGoo.Value,
            });
            img.RunTestSolvePass(new[] { daAfter });
            var afterGoo = Assert.IsType<ImageTokenGoo>(daAfter.Outputs[0]);
            Assert.Equal(beforeRecipe, afterGoo.Value!.RecipeHash);

            // Atomic undo removes both wire and ValueList cleanly, and redo restores both.
            fakeDoc.PerformUndo();
            Assert.Empty(img.Params.Input[10].Sources);
            Assert.DoesNotContain(spawned, fakeDoc.AddedObjects);
            fakeDoc.PerformRedo();
            Assert.Single(img.Params.Input[10].Sources);
            Assert.Contains(spawned, fakeDoc.AddedObjects);

            // Multi-value item param rejection & single non-{0} branch {7} rejection.
            var aspectParam = (Param_String)img.Params.Input[4];
            aspectParam.PersistentData.Clear();
            aspectParam.PersistentData.Append(new GH_String("16:9"), new GH_Path(7));
            Assert.False(RookValueListSpawner.CanSpawnValueList(img, aspectParam, allowEmptyUnset: true, out var nonRootReason));
            Assert.Contains("{7}", nonRootReason!, StringComparison.Ordinal);

            aspectParam.PersistentData.Clear();
            aspectParam.PersistentData.Append(new GH_String("16:9"), new GH_Path(0));
            aspectParam.PersistentData.Append(new GH_String("1:1"), new GH_Path(0));
            Assert.False(RookValueListSpawner.CanSpawnValueList(img, aspectParam, allowEmptyUnset: true, out var multiReason));
            Assert.Contains("Multiple", multiReason!, StringComparison.Ordinal);
        }

        [Fact]
        public void ValueListSpawner_ExtraModesCheckList_StartsEmpty_AndPreservesSavedOrder()
        {
            var fakeDoc = new FakePickerDocumentAdapter();
            using var svc = new RookPickerCatalogService(new RecordingMockMediaClient());
            var view = new ViewportCaptureComponentV2 { TestPickerCatalogServiceOverride = svc };
            view.CreateAttributes();
            PickerDocumentHooks.AttachForTest(view, fakeDoc);

            var menu = new System.Windows.Forms.ContextMenuStrip();
            RookComponentPickerMenu.AppendViewportMenus(menu, view, svc);

            var emParam = (Param_String)view.Params.Input[8];
            var modes = svc.GetDisplayModes();
            var choices = modes.Select(m => new ValueListChoiceEntry(m, m)).ToList();

            // Empty ExtraModes -> CheckList starts with ZERO selected items.
            Assert.True(RookValueListSpawner.TrySpawnValueList(
                view, emParam, choices, isCheckList: true, allowEmptyUnset: true, Array.Empty<string>(), hasExplicitSavedValue: false, out var vlEmpty, out _));
            Assert.All(vlEmpty!.ListItems, item => Assert.False(item.Selected));
            fakeDoc.PerformUndo();

            // Ordered saved items -> preserved exact saved order first & selected.
            emParam.PersistentData.Clear();
            emParam.PersistentData.Append(new GH_String("Raytraced"), new GH_Path(0));
            emParam.PersistentData.Append(new GH_String("CustomMode"), new GH_Path(0));
            emParam.PersistentData.Append(new GH_String("Arctic"), new GH_Path(0));
            var saved = RookComponentPickerMenu.ReadPersistentStringList(emParam);
            Assert.True(RookValueListSpawner.TrySpawnValueList(
                view, emParam, choices, isCheckList: true, allowEmptyUnset: true, saved, hasExplicitSavedValue: true, out var vlOrdered, out _));

            var selectedNames = vlOrdered!.ListItems.Where(i => i.Selected)
                .Select(i => ((GH_String)i.Value).Value)
                .ToArray();
            Assert.Equal(new[] { "Raytraced", "CustomMode", "Arctic" }, selectedNames);
            fakeDoc.PerformUndo();

            // Duplicate persistent entries in ExtraModes MUST reject CheckList spawning!
            emParam.PersistentData.Clear();
            emParam.PersistentData.Append(new GH_String("Rendered"), new GH_Path(0));
            emParam.PersistentData.Append(new GH_String("rendered"), new GH_Path(0));
            Assert.False(RookValueListSpawner.CanSpawnValueList(view, emParam, allowEmptyUnset: true, out var dupReason));
            Assert.Contains("Duplicate", dupReason!, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ComponentPickerMenus_EnforceCrossPinConstraints_MixedIntersection_ExecTimeGuards_AndDocumentModifiedUndo()
        {
            var fakeDoc = new FakePickerDocumentAdapter();
            using var svc = new RookPickerCatalogService(new RecordingMockMediaClient());
            var img = new ImageGenerateComponent { TestPickerCatalogServiceOverride = svc };
            var vid = new VideoGenerateComponent { TestPickerCatalogServiceOverride = svc };
            PickerDocumentHooks.AttachForTest(img, fakeDoc);
            PickerDocumentHooks.AttachForTest(vid, fakeDoc);

            Assert.False(((Param_Integer)img.Params.Input[10]).HasNamedValues);
            Assert.False(((Param_Integer)vid.Params.Input[5]).HasNamedValues);

            // Track ObjectChanged(PersistentData) notification + doc Modified + Undo/Redo restore.
            GH_ObjectEventType? lastEvent = null;
            img.Params.Input[4].ObjectChanged += (_, args) => lastEvent = args.Type;
            fakeDoc.ModifiedCount = 0;

            var imgSpecs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, img.GetSolvedContextsForMenu(), svc);
            var arSpec = imgSpecs.Single(s => s.DisplayName == "AspectRatio");
            Assert.True(RookComponentPickerMenu.TryApplyPinChoice(img, arSpec, "16:9", clear: false));
            Assert.True(fakeDoc.ModifiedCount > 0);
            Assert.Equal(GH_ObjectEventType.PersistentData, lastEvent);
            var persistedAr = Assert.IsType<GH_String>(((Param_String)img.Params.Input[4]).PersistentData.AllData(true).First());
            Assert.Equal("16:9", persistedAr.Value);

            fakeDoc.PerformUndo();
            Assert.Equal(0, ((Param_String)img.Params.Input[4]).PersistentData.DataCount);
            fakeDoc.PerformRedo();
            Assert.Equal("16:9", ((GH_String)((Param_String)img.Params.Input[4]).PersistentData.AllData(true).First()).Value);

            // Switch away from decomposition after setting NumLayers = 5 -> "(Clear / Unset)" MUST stay enabled!
            var layersParam = (Param_Integer)img.Params.Input[10];
            layersParam.PersistentData.Append(new GH_Integer(5), new GH_Path(0));
            var nonDecompSpecs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, new[]
            {
                new ImageSolveContext("nano-banana-3", false, "nano-banana-3", null, null)
            }, svc);
            var clearChoice = nonDecompSpecs.Single(s => s.DisplayName == "NumLayers").Choices.Single(c => c.ClearPersistent);
            Assert.True(clearChoice.IsEnabled);

            // Flux 2 & upsample & mixed-branch intersection
            var fluxSpecs = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, new[]
            {
                new ImageSolveContext("fal-ai/flux-2", false, "auto", null, null),
                new ImageSolveContext("fal-ai/nano-banana-2", true, "auto", null, null),
            }, svc);
            var fluxResSpec = fluxSpecs.Single(s => s.DisplayName == "Resolution");
            Assert.NotNull(fluxResSpec.WholePinDisabledReason); // Intersected out by Flux 2!
            var fluxAspectChoices = fluxSpecs.Single(s => s.DisplayName == "AspectRatio").Choices.Where(c => !c.ClearPersistent).Select(c => c.RawValue).ToArray();
            Assert.Equal(new[] { "1:1", "4:3", "3:4", "16:9", "9:16" }, fluxAspectChoices);

            // Execution-time guards: attach upstream source OR lock AFTER building spec -> must refuse cleanly!
            var srcPanel = new Param_String();
            img.Params.Input[4].AddSource(srcPanel);
            Assert.False(RookComponentPickerMenu.TryApplyPinChoice(img, arSpec, "1:1", clear: false));
            Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, arSpec, out _, out _));

            img.Params.Input[4].RemoveSource(srcPanel);
            img.Locked = true;
            Assert.False(RookComponentPickerMenu.TryApplyPinChoice(img, arSpec, "1:1", clear: false));
            Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, arSpec, out _, out _));
            img.Locked = false;

            // Video cross-pin rules: SourceVideo excludes "auto"; Omni interp <= 10s; VertexPeople gated to vertex_ai; Veo 1080p -> 8s; Kling unset blocks VL.
            var srcVidSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vid, new[]
            {
                new VideoSolveContext("omni", "t2v", HasSourceVideo: true, ReferenceCount: 0, "interp", 8, "720p", "16:9")
            }, svc);
            var vidModes = srcVidSpecs.Single(s => s.DisplayName == "Mode").Choices.Select(c => c.RawValue).ToArray();
            Assert.DoesNotContain("auto", vidModes, StringComparer.OrdinalIgnoreCase);
            Assert.Equal(new[] { "edit", "extend" }, vidModes);
            Assert.All(srcVidSpecs.Single(s => s.DisplayName == "Duration").Choices, c => Assert.InRange(int.Parse(c.RawValue), 3, 10));
            Assert.All(srcVidSpecs.Single(s => s.DisplayName == "VertexPeople").Choices, c => Assert.False(c.IsEnabled));

            // Omni with Reference + StartFrame (i2v) rejects "auto" and frame modes cleanly.
            var omniConflictSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vid, new[]
            {
                new VideoSolveContext("omni", "i2v", HasSourceVideo: false, ReferenceCount: 1, "i2v", 5, "720p", "16:9")
            }, svc);
            Assert.Empty(omniConflictSpecs.Single(s => s.DisplayName == "Mode").Choices);

            var vertexSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vid, new[]
            {
                new VideoSolveContext("vertex_ai/veo-3.1-fast-generate-001", "t2v", false, 0, "t2v", 8, "1080p", "16:9")
            }, svc);
            Assert.All(vertexSpecs.Single(s => s.DisplayName == "VertexPeople").Choices, c => Assert.True(c.IsEnabled));
            Assert.Equal(new[] { "8" }, vertexSpecs.Single(s => s.DisplayName == "Duration").Choices.Select(c => c.RawValue));
            Assert.DoesNotContain("4k", vertexSpecs.Single(s => s.DisplayName == "Resolution").Choices.Select(c => c.RawValue));

            var klingSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vid, new[]
            {
                new VideoSolveContext("fal-ai/kling-video/v3/standard/image-to-video", "i2v", false, 0, "i2v", 5, "auto", "auto")
            }, svc);
            Assert.False(klingSpecs.Single(s => s.DisplayName == "AspectRatio").AllowEmptyUnsetSpawn);
            Assert.Contains("auto", klingSpecs.Single(s => s.DisplayName == "AspectRatio").Choices.Select(c => c.RawValue));
            ((Param_String)vid.Params.Input[6]).PersistentData.Clear();
            Assert.False(RookComponentPickerMenu.TrySpawnForSpec(vid, klingSpecs.Single(s => s.DisplayName == "AspectRatio"), out _, out _));

            // P0 Guard: Non-Kling required Video defaults ("16:9 (Default)", "720p (Default)") persist explicit values, NEVER ClearPersistent!
            var veoSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vid, new[]
            {
                new VideoSolveContext("fal-ai/veo3.1/fast", "t2v", false, 0, "t2v", 4, "720p", "16:9")
            }, svc);
            var veoArDefault = veoSpecs.Single(s => s.DisplayName == "AspectRatio").Choices.Single(c => c.Label.Contains("Default"));
            var veoResDefault = veoSpecs.Single(s => s.DisplayName == "Resolution").Choices.Single(c => c.Label.Contains("Default"));
            Assert.False(veoArDefault.ClearPersistent);
            Assert.Equal("16:9", veoArDefault.RawValue);
            Assert.False(veoResDefault.ClearPersistent);
            Assert.Equal("720p", veoResDefault.RawValue);
            Assert.True(RookComponentPickerMenu.TryApplyPinChoice(vid, veoSpecs.Single(s => s.DisplayName == "AspectRatio"), veoArDefault.RawValue, veoArDefault.ClearPersistent));
            Assert.Equal(1, ((Param_String)vid.Params.Input[6]).PersistentData.DataCount);

            // P1 #2 Guard: Wired Omni + SourceVideo + Mode=auto validation failure STILL retains solved context so Edit/Extend appear!
            var vidWired = new VideoGenerateComponent { TestPickerCatalogServiceOverride = svc };
            var srcClip = new MediaToken(MediaKind.Video, "clip-hash", Guid.NewGuid(), Role: "video");
            vidWired.RunTestSolvePass(new[]
            {
                new PickerTestDataAccess(new Dictionary<int, object?>
                {
                    [0] = "Extend smoothly",
                    [1] = "omni",
                    [5] = 5,
                    [6] = "16:9",
                    [7] = "720p",
                    [8] = false,
                    [10] = "auto",
                    [11] = new VideoTokenGoo(srcClip),
                })
            });
            Assert.True(vidWired.HasValidationError);
            var postErrSpecs = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vidWired, vidWired.GetSolvedContextsForMenu(), svc);
            Assert.Equal(new[] { "edit", "extend" }, postErrSpecs.Single(s => s.DisplayName == "Mode").Choices.Select(c => c.RawValue));
        }

        [Fact]
        public void FormatPicker_Enumerated32Combos_WithinBoundsMultipleOf8_AndLowRatioError()
        {
            var fmt = new FormatPickerComponent();
            Assert.Equal("16:9", fmt.Aspect);
            Assert.Equal(FormatQualityTier.Draft, fmt.QualityTier); // Veo 4s default compatible!

            var da = new PickerTestDataAccess();
            fmt.RunTestSolve(da);
            Assert.Equal("16:9", da.Outputs[0]);
            Assert.Equal("1K", da.Outputs[1]);
            Assert.Equal("720p", da.Outputs[2]);
            Assert.Equal(1280, da.Outputs[3]);
            Assert.Equal(720, da.Outputs[4]);

            // Explicit 21:9 4K proportional clamp = 4000 x 1712
            Assert.Equal((4000, 1712), FormatPickerComponent.ComputePixelDimensions("21:9", FormatQualityTier.Ultra4K));

            foreach (var aspect in FormatPickerComponent.SupportedAspects)
            {
                var parts = aspect.Split(':');
                double targetRatio = double.Parse(parts[0]) / double.Parse(parts[1]);

                foreach (FormatQualityTier tier in Enum.GetValues(typeof(FormatQualityTier)))
                {
                    var (w, h) = FormatPickerComponent.ComputePixelDimensions(aspect, tier);
                    Assert.InRange(w, 100, 4000);
                    Assert.InRange(h, 100, 4000);
                    Assert.Equal(0, w % 8);
                    Assert.Equal(0, h % 8);

                    double actualRatio = w / (double)h;
                    double relError = Math.Abs(actualRatio - targetRatio) / targetRatio;
                    Assert.True(relError <= 0.02, $"Aspect {aspect} @ {tier} produced {w}x{h} (err={relError:P2})");
                }
            }
        }

        [Fact]
        public async Task Pickers_PreserveCustomOfflineAndEmptySelectionsOnReopen_UndoCleanly_AndZeroPaidJobsUnderHeldHighRun()
        {
            var fakeDoc = new FakePickerDocumentAdapter();
            var client = new RecordingMockMediaClient();
            using var svc = new RookPickerCatalogService(client);

            var imgPicker = new ImageModelPickerComponent();
            var vidPicker = new VideoModelPickerComponent();
            var dmPicker = new DisplayModePickerComponent();
            var fmtPicker = new FormatPickerComponent();
            PickerDocumentHooks.AttachForTest(imgPicker, fakeDoc);
            PickerDocumentHooks.AttachForTest(vidPicker, fakeDoc);
            PickerDocumentHooks.AttachForTest(dmPicker, fakeDoc);
            PickerDocumentHooks.AttachForTest(fmtPicker, fakeDoc);
            imgPicker.SetCatalogServiceForTest(svc);
            vidPicker.SetCatalogServiceForTest(svc);

            // Set custom / unavailable / ordered multi-select values and serialize -> deserialize (Reopen!).
            imgPicker.CommitPickerChange("Custom", new[] { "custom/offline-model" }, false);
            dmPicker.CommitPickerChange("Multi", new[] { "Raytraced", "MissingStudioMode", "Arctic" }, true);
            fmtPicker.CommitPickerChange("4K", new[] { "21:9", "3" }, false);

            var archive = new GH_Archive();
            Assert.True(archive.AppendObject(imgPicker, "ImgPicker"));
            Assert.True(archive.AppendObject(dmPicker, "DmPicker"));
            Assert.True(archive.AppendObject(fmtPicker, "FmtPicker"));

            var imgReopened = new ImageModelPickerComponent();
            var dmReopened = new DisplayModePickerComponent();
            var fmtReopened = new FormatPickerComponent();
            imgReopened.SetCatalogServiceForTest(svc);
            Assert.True(archive.ExtractObject(imgReopened, "ImgPicker"));
            Assert.True(archive.ExtractObject(dmReopened, "DmPicker"));
            Assert.True(archive.ExtractObject(fmtReopened, "FmtPicker"));

            Assert.Equal("custom/offline-model", imgReopened.SelectedModel);
            Assert.True(dmReopened.IsMultiSelect);
            Assert.Equal(new[] { "Raytraced", "MissingStudioMode", "Arctic" }, dmReopened.SelectedModes);
            Assert.Equal("21:9", fmtReopened.Aspect);
            Assert.Equal(FormatQualityTier.Ultra4K, fmtReopened.QualityTier);

            // Also verify explicit empty multi-select survives save/reopen without reverting to ["Rendered"]!
            dmReopened.CommitPickerChange("Clear", Array.Empty<string>(), true);
            var archiveEmpty = new GH_Archive();
            archiveEmpty.AppendObject(dmReopened, "DmEmpty");
            var dmEmptyReopened = new DisplayModePickerComponent();
            Assert.True(archiveEmpty.ExtractObject(dmEmptyReopened, "DmEmpty"));
            Assert.True(dmEmptyReopened.IsMultiSelect);
            Assert.Empty(dmEmptyReopened.SelectedModes);

            // Verify DisplayModePicker multi-select ItemClicked suppresses close on mode toggle, allows close on "Done".
            using (var dmPopup = dmPicker.BuildDisplayModePopupForTest())
            {
                var modeItem = dmPopup.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().First(i => i.Text == "Rendered");
                var doneItem = dmPopup.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().First(i => i.Text == "Done");

                // Simulate WinForms ItemClicked -> Closing sequence before OnClick!
                var onItemClicked = typeof(System.Windows.Forms.ToolStripDropDown).GetMethod(
                    "OnItemClicked",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                var onClosing = typeof(System.Windows.Forms.ToolStripDropDown).GetMethod(
                    "OnClosing",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

                onItemClicked!.Invoke(dmPopup, new object[] { new System.Windows.Forms.ToolStripItemClickedEventArgs(modeItem) });
                var cancelArgsMode = new System.Windows.Forms.ToolStripDropDownClosingEventArgs(System.Windows.Forms.ToolStripDropDownCloseReason.ItemClicked);
                onClosing!.Invoke(dmPopup, new object[] { cancelArgsMode });
                Assert.True(cancelArgsMode.Cancel);

                onItemClicked.Invoke(dmPopup, new object[] { new System.Windows.Forms.ToolStripItemClickedEventArgs(doneItem) });
                var cancelArgsDone = new System.Windows.Forms.ToolStripDropDownClosingEventArgs(System.Windows.Forms.ToolStripDropDownCloseReason.ItemClicked);
                onClosing.Invoke(dmPopup, new object[] { cancelArgsDone });
                Assert.False(cancelArgsDone.Cancel);
            }

            // Undo action serialization + single-solve verification.
            var action = new RookPickerUndoAction(imgPicker.InstanceGuid, new[] { "nano-banana-3" }, new[] { "custom/offline-model" }, false, false);
            Assert.True(action.ExpiresSolution);
            action.ApplyUndoToComponentForTest(imgPicker);
            Assert.Equal("nano-banana-3", imgPicker.SelectedModel);
            action.ApplyRedoToComponentForTest(imgPicker);
            Assert.Equal("custom/offline-model", imgPicker.SelectedModel);

            // Locked gating + LOD rendering parity (Transform + ClipBounds restored, < 0.35f skips interaction, and 0.25f vs 1.0f differ visibly).
            imgPicker.CreateAttributes();
            var attrs = Assert.IsType<RookPickerAttributes>(imgPicker.Attributes);
            attrs.PerformLayout();
            Assert.Single(attrs.PillRectsForTest);
            var pillPt = new PointF(attrs.PillRectsForTest[0].X + 4f, attrs.PillRectsForTest[0].Y + 4f);
            bool popupFired = false;
            Assert.False(attrs.TryHandleLeftClickForTest(pillPt, 0.25f, _ => popupFired = true));
            imgPicker.Locked = true;
            Assert.False(attrs.TryHandleLeftClickForTest(pillPt, 1.0f, _ => popupFired = true));
            imgPicker.Locked = false;
            Assert.True(attrs.TryHandleLeftClickForTest(pillPt, 1.0f, _ => popupFired = true));
            Assert.True(popupFired);

            byte[] RenderAndCaptureBytes(float z)
            {
                using var bmp = new Bitmap(280, 180, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.Transparent);
                    var origTransform = new Matrix(1f, 0f, 0f, 1f, 12f, 8f);
                    g.Transform = origTransform;
                    var origClip = new RectangleF(4f, 6f, 250f, 160f);
                    g.SetClip(origClip);
                    attrs.RenderForTest(g, z);
                    Assert.Equal(origTransform.Elements, g.Transform.Elements);
                    Assert.Equal(origClip, g.ClipBounds);
                }

                var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                try
                {
                    var bytes = new byte[Math.Abs(data.Stride) * bmp.Height];
                    Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                    return bytes;
                }
                finally
                {
                    bmp.UnlockBits(data);
                }
            }

            var bytesLowLod = RenderAndCaptureBytes(0.25f);
            _ = RenderAndCaptureBytes(0.40f);
            var bytesFullLod = RenderAndCaptureBytes(1.0f);
            int diffPixels = 0;
            for (int i = 0; i < bytesLowLod.Length; i += 4)
            {
                if (bytesLowLod[i] != bytesFullLod[i]
                    || bytesLowLod[i + 1] != bytesFullLod[i + 1]
                    || bytesLowLod[i + 2] != bytesFullLod[i + 2]
                    || bytesLowLod[i + 3] != bytesFullLod[i + 3])
                {
                    diffPixels++;
                }
            }
            Assert.True(diffPixels > 100, $"Expected visible pixel differences between zoom 0.25f and 1.0f LOD, saw {diffPixels}");

            // Multi-pass Held-High Run Regression + Positive Control (both Image & Video)!
            var tempCachePath = Path.Combine(Path.GetTempPath(), $"rook-picker-held-{Guid.NewGuid():N}.json");
            try
            {
                var isolatedStore = new RecipeCacheStore(tempCachePath);
                var imgGen = new ImageGenerateComponent { TestMediaClientOverride = client, TestPickerCatalogServiceOverride = svc, TestCacheStoreOverride = isolatedStore };
                var vidGen = new VideoGenerateComponent { TestMediaClientOverride = client, TestPickerCatalogServiceOverride = svc, TestCacheStoreOverride = isolatedStore };
                imgGen.TestUiDispatcherOverride = act => act();
                vidGen.TestUiDispatcherOverride = act => act();
                PickerDocumentHooks.AttachForTest(imgGen, fakeDoc);
                PickerDocumentHooks.AttachForTest(vidGen, fakeDoc);

                Dictionary<int, object?> ImgArgs(bool run, string model = "nano-banana-3", string? ar = "16:9", string? res = "1K", int? layers = null)
                {
                    var d = new Dictionary<int, object?> { [0] = "Studio pavilion", [1] = model, [4] = ar, [5] = res, [7] = run };
                    if (layers.HasValue) d[10] = layers.Value;
                    return d;
                }
                Dictionary<int, object?> VidArgs(bool run, string ar = "16:9", string res = "720p", int dur = 4) => new()
                {
                    [0] = "Slow dolly shot",
                    [1] = "fal-ai/veo3.1/fast",
                    [5] = dur,
                    [6] = ar,
                    [7] = res,
                    [8] = run,
                    [10] = "auto",
                };

                // Image transitions with Run STILL held high after EVERY step:
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true)) });
                var imgArSpec = RookComponentPickerMenu.BuildImageChoicePinSpecs(imgGen, imgGen.GetSolvedContextsForMenu(), svc).Single(s => s.DisplayName == "AspectRatio");
                Assert.True(RookComponentPickerMenu.TryApplyPinChoice(imgGen, imgArSpec, "4:3", clear: false));
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "4:3")) });
                Assert.True(RookComponentPickerMenu.TrySpawnForSpec(imgGen, imgArSpec, out _, out _));
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "4:3")) });
                fakeDoc.PerformUndo();
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "4:3")) });
                fakeDoc.PerformRedo();
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "4:3")) });
                imgGen.RunTestSolvePass(Array.Empty<IGH_DataAccess>());
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "4:3")) });
                Assert.Null(imgGen.TestLastExecutionTask);
                Assert.Empty(client.StartedImageJobs);

                // Video transitions with Run STILL held high after EVERY step:
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true)) });
                var vidArSpec = RookComponentPickerMenu.BuildVideoChoicePinSpecs(vidGen, vidGen.GetSolvedContextsForMenu(), svc).Single(s => s.DisplayName == "AspectRatio");
                Assert.True(RookComponentPickerMenu.TryApplyPinChoice(vidGen, vidArSpec, "9:16", clear: false));
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16")) });
                Assert.True(RookComponentPickerMenu.TrySpawnForSpec(vidGen, vidArSpec, out _, out _));
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16")) });
                fakeDoc.PerformUndo();
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16")) });
                fakeDoc.PerformRedo();
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16")) });
                vidGen.RunTestSolvePass(Array.Empty<IGH_DataAccess>());
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16", res: "1080p", dur: 8)) });
                Assert.Null(vidGen.TestLastExecutionTask);
                Assert.Empty(client.StartedVideoJobs);
                Assert.Empty(client.CaptureCalls);

                // Genuine false -> true rising-edge POSITIVE CONTROL on both generators + deterministic task settlement!
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(false, ar: "1:1")) });
                imgGen.RunTestSolvePass(new[] { new PickerTestDataAccess(ImgArgs(true, ar: "1:1")) });
                Assert.NotNull(imgGen.TestLastExecutionTask);
                await imgGen.TestLastExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(client.StartedImageJobs);

                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(false, ar: "9:16", res: "1080p", dur: 8)) });
                vidGen.RunTestSolvePass(new[] { new PickerTestDataAccess(VidArgs(true, ar: "9:16", res: "1080p", dur: 8)) });
                Assert.NotNull(vidGen.TestLastExecutionTask);
                await vidGen.TestLastExecutionTask!.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Single(client.StartedVideoJobs);
            }
            finally
            {
                try { if (File.Exists(tempCachePath)) File.Delete(tempCachePath); } catch { }
            }
        }

        [Fact]
        public async Task EmptyModelsArray_RetainsPreviousCatalog_AndIgnoredPinsDisableSetPinMenu_AndPixVerseMatchesFallback()
        {
            using var emptyImgDoc = JsonDocument.Parse(@"{""models"": []}");
            Assert.Empty(RookMediaHttpClient.ParseImageModelInfos(emptyImgDoc.RootElement));

            var now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);
            int stage = 0;
            var client = new RecordingMockMediaClient
            {
                ImageCatalogHandler = _ =>
                {
                    if (stage == 0)
                    {
                        stage = 1;
                        return Task.FromResult<IReadOnlyList<ImageModelInfoDto>>(new[]
                        {
                            new ImageModelInfoDto("valid-model", "gemini", null, "Valid", ModelAvailabilityState.Ready, null, new[] { "1K" }, new[] { "1:1" }, Array.Empty<string>(), 0)
                        });
                    }
                    return Task.FromResult<IReadOnlyList<ImageModelInfoDto>>(Array.Empty<ImageModelInfoDto>());
                }
            };

            using var svc = new RookPickerCatalogService(client, utcNow: () => now);
            await svc.ForceRefreshImageAsync();
            await svc.ForceRefreshImageAsync(); // Empty result MUST preserve "valid-model" and mark IsStale!
            var retained = svc.GetImageCatalogSnapshot(out var meta);
            Assert.Single(retained);
            Assert.Equal("valid-model", retained[0].ModelId);
            Assert.True(meta.IsStale);

            // Offline PixVerse capabilities include 1..15s durations and 2:3, 3:2, 21:9 aspects.
            var pixverse = RookPickerCatalogService.OfflineVideoModels.Single(m => m.ModelId == "fal-ai/pixverse/v6");
            Assert.Equal(Enumerable.Range(1, 15), pixverse.Durations);
            Assert.Contains("2:3", pixverse.AspectRatios);
            Assert.Contains("3:2", pixverse.AspectRatios);
            Assert.Contains("21:9", pixverse.AspectRatios);

            // Ignored pins (Flux 2 Resolution & Upsample AspectRatio) render disabled items under "Set Pin Value".
            var fakeDoc = new FakePickerDocumentAdapter();
            var img = new ImageGenerateComponent { TestPickerCatalogServiceOverride = svc };
            PickerDocumentHooks.AttachForTest(img, fakeDoc);

            var menuFlux = new System.Windows.Forms.ContextMenuStrip();
            RookComponentPickerMenu.AppendImageMenus(menuFlux, img, new[] { new ImageSolveContext("fal-ai/flux-2", false, "auto", null, null) }, svc);
            var setRootFlux = menuFlux.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => i.Text == "Set Pin Value");
            var resItemFlux = setRootFlux.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => (i.Text ?? string.Empty).StartsWith("Resolution", StringComparison.Ordinal));
            Assert.False(resItemFlux.Enabled);

            var menuUpsample = new System.Windows.Forms.ContextMenuStrip();
            RookComponentPickerMenu.AppendImageMenus(menuUpsample, img, new[] { new ImageSolveContext("google/nano-banana-3/upsample", true, "google/nano-banana-3/upsample", null, null) }, svc);
            var setRootUpsample = menuUpsample.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => i.Text == "Set Pin Value");
            var arItemUpsample = setRootUpsample.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => (i.Text ?? string.Empty).StartsWith("AspectRatio", StringComparison.Ordinal));
            Assert.False(arItemUpsample.Enabled);
        }

        [Theory]
        [InlineData("openai/gpt-image-2.6/flare")]
        [InlineData("openai/gpt-image-2.6/sunburst")]
        public async Task BundledGptImage26Models_SuppressUnsupportedAspectAndResolution_WhileAllowingClearOfPersistedValues(string modelId)
        {
            string liveJson = @"{
                ""models"": [
                    {
                        ""model_id"": """ + modelId + @""",
                        ""provider_name"": ""fal"",
                        ""credential_availability"": ""available"",
                        ""supported_options"": [""image_size""],
                        ""capability"": { ""name"": ""GPT Image 2.6"", ""status"": ""available"", ""resolutions"": [], ""aspect_ratios"": [], ""max_reference_images"": 0 }
                    }
                ]
            }";
            using var parsedDoc = JsonDocument.Parse(liveJson);
            var liveModels = RookMediaHttpClient.ParseImageModelInfos(parsedDoc.RootElement);
            var liveClient = new RecordingMockMediaClient { ImageCatalogHandler = _ => Task.FromResult(liveModels) };
            using var liveSvc = new RookPickerCatalogService(liveClient);
            await liveSvc.ForceRefreshImageAsync();

            using var offlineSvc = new RookPickerCatalogService(new RecordingMockMediaClient());

            foreach (var svc in new[] { offlineSvc, liveSvc })
            {
                var fakeDoc = new FakePickerDocumentAdapter();
                var img = new ImageGenerateComponent { TestPickerCatalogServiceOverride = svc };
                PickerDocumentHooks.AttachForTest(img, fakeDoc);

                var ctx = new[] { new ImageSolveContext(modelId, false, modelId, null, null) };

                // 1. Unset pins: zero generic choices, WholePinDisabledReason set, menu items disabled, Spawn & Apply rejected.
                var specsUnset = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, ctx, svc);
                var arSpec = specsUnset.Single(s => s.DisplayName == "AspectRatio");
                var resSpec = specsUnset.Single(s => s.DisplayName == "Resolution");
                Assert.NotNull(arSpec.WholePinDisabledReason);
                Assert.NotNull(resSpec.WholePinDisabledReason);
                Assert.Empty(arSpec.Choices);
                Assert.Empty(resSpec.Choices);
                Assert.False(RookComponentPickerMenu.TryApplyPinChoice(img, arSpec, "16:9", clear: false));
                Assert.False(RookComponentPickerMenu.TryApplyPinChoice(img, resSpec, "2K", clear: false));
                Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, arSpec, out _, out _));
                Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, resSpec, out _, out _));

                var unsetMenu = new System.Windows.Forms.ContextMenuStrip();
                RookComponentPickerMenu.AppendImageMenus(unsetMenu, img, ctx, svc);
                var setRoot = unsetMenu.Items.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => i.Text == "Set Pin Value");
                Assert.False(setRoot.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => (i.Text ?? string.Empty).StartsWith("AspectRatio", StringComparison.Ordinal)).Enabled);
                Assert.False(setRoot.DropDownItems.OfType<System.Windows.Forms.ToolStripMenuItem>().Single(i => (i.Text ?? string.Empty).StartsWith("Resolution", StringComparison.Ordinal)).Enabled);

                // 2. Previously persisted incompatible values ("16:9", "2K") can ONLY be cleared, never set/spawned.
                ((Param_String)img.Params.Input[4]).PersistentData.Append(new GH_String("16:9"), new GH_Path(0));
                ((Param_String)img.Params.Input[5]).PersistentData.Append(new GH_String("2K"), new GH_Path(0));

                var specsPersisted = RookComponentPickerMenu.BuildImageChoicePinSpecs(img, ctx, svc);
                var arPersisted = specsPersisted.Single(s => s.DisplayName == "AspectRatio");
                var resPersisted = specsPersisted.Single(s => s.DisplayName == "Resolution");
                Assert.Single(arPersisted.Choices);
                Assert.True(arPersisted.Choices[0].ClearPersistent);
                Assert.True(arPersisted.Choices[0].IsEnabled);
                Assert.Single(resPersisted.Choices);
                Assert.True(resPersisted.Choices[0].ClearPersistent);
                Assert.True(resPersisted.Choices[0].IsEnabled);

                Assert.False(RookComponentPickerMenu.TryApplyPinChoice(img, arPersisted, "1:1", clear: false));
                Assert.False(RookComponentPickerMenu.TrySpawnForSpec(img, arPersisted, out _, out _));
                Assert.True(RookComponentPickerMenu.TryApplyPinChoice(img, arPersisted, string.Empty, clear: true));
                Assert.True(RookComponentPickerMenu.TryApplyPinChoice(img, resPersisted, string.Empty, clear: true));
                Assert.Equal(0, ((Param_String)img.Params.Input[4]).PersistentData.DataCount);
                Assert.Equal(0, ((Param_String)img.Params.Input[5]).PersistentData.DataCount);
            }
        }
    }

    internal static class PickerComponentTestExtensions
    {
        internal static void RunTestSolve(this GH_Component comp, IGH_DataAccess da)
        {
            var before = comp.GetType().GetMethod("BeforeSolveInstance", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            var solve = comp.GetType().GetMethod("SolveInstance", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            before?.Invoke(comp, null);
            solve!.Invoke(comp, new object[] { da });
        }
    }
}
