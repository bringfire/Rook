using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.InternalBridge;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;
using Rook.UI.Vision;
using Xunit;

namespace Rook.Tests.Services.Reconstruction;

public sealed class ReconstructionJobManagerTests : IDisposable
{
    private const string HunyuanModelId = "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d";
    private const string BirefnetModelId = "fal-ai/birefnet/v2";
    private const string NonPbrModelId = "fal-ai/non-pbr/image-to-3d";

    private readonly List<string> _roots = new();
    private readonly List<ReconstructionJobManager> _managers = new();

    public void Dispose()
    {
        // Drain background loops BEFORE deleting the temp dirs they write into.
        foreach (var manager in _managers)
        {
            try { manager.Dispose(); }
            catch { /* idempotent best-effort teardown */ }
        }

        foreach (var root in _roots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Submit_QueuesJobAndRecordsProviderPollingHandle()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(ReconstructionJobState.Queued, result.Job!.State);
        Assert.Single(fixture.Publisher.Published);
        Assert.Single(fixture.Provider.SubmitRequests);

        var status = fixture.Manager.Status(result.Job.JobId);
        Assert.True(status.Success);
        Assert.Equal(ReconstructionJobStage.Polling, status.Job!.Stage);
        Assert.Equal("req-123", status.Job.ProviderJobId);
        Assert.Equal("https://queue.fal.run/status/req-123", status.Job.ProviderStatusUrl);
        Assert.Equal("https://queue.fal.run/response/req-123", status.Job.ProviderResponseUrl);
        Assert.Equal("https://queue.fal.run/cancel/req-123", status.Job.ProviderCancelUrl);
        Assert.Equal("PUT", status.Job.ProviderCancelHttpMethod);
        Assert.False(status.ResultAvailable);
    }

    [Fact]
    public async Task Submit_ProviderFailedSubmit_RecordsTypedTerminalError()
    {
        var fixture = CreateFixture();
        fixture.Provider.SubmitOutcome = new FailedSubmitOutcome(new GenerationError(
            GenerationErrorCode.DependencyUnavailable, "fal request failed with HTTP 401.", Retryable: false));
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("provider_unavailable", result.Failure!.Code);
        var status = fixture.Manager.List(10).Jobs.Single();
        Assert.Equal(ReconstructionJobState.Error, status.State);
        Assert.Equal("provider_unavailable", status.Error!.Code);
    }

    [Fact]
    public async Task Submit_Publisher_ReceivesResolvedBytesAndMime_NotAPath()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        var published = Assert.Single(fixture.Publisher.Published);
        Assert.Equal(new byte[] { 1, 2, 3 }, published.Bytes); // resolved blob bytes, not a path
        Assert.Equal("image/png", published.Mime);             // derived from the validated .png extension
        Assert.EndsWith(".png", published.FileName);
    }

    [Fact]
    public async Task Cancel_PollingJob_ConfirmedCancel_RecordsCancelled()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        var cancel = await fixture.Manager.CancelAsync(submit.Job!.JobId, CancellationToken.None);

        Assert.Equal(ReconstructionJobState.Cancelled, cancel.State);
        Assert.Equal(new[] { "req-123" }, fixture.Provider.CancelCalls);
        var status = fixture.Manager.Status(submit.Job.JobId);
        Assert.Equal(ReconstructionJobState.Cancelled, status.Job!.State);
    }

    [Fact]
    public async Task StatusAsync_CancellationRequestedWithNonterminalProvider_PreservesCancellationRequested()
    {
        var fixture = CreateFixture();
        fixture.Provider.CancelOutcome = new FailedCancelOutcome(new GenerationError(
            GenerationErrorCode.ExecutionFailed,
            "Remote cancellation was requested.",
            Retryable: false,
            ProviderErrorCode: "fal_cancellation_requested"));
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        await fixture.Manager.CancelAsync(submit.Job!.JobId, CancellationToken.None);

        var status = await fixture.Manager.StatusAsync(submit.Job.JobId, CancellationToken.None);

        Assert.True(status.Success);
        Assert.Equal(ReconstructionJobState.CancellationRequested, status.Job!.State);
        Assert.Equal(ReconstructionJobStage.Polling, status.Job.Stage);
    }

    [Fact]
    public async Task Submit_MultiViewLabeledModel_IsSubmittable_ViaCapabilityGate()
    {
        // Pro's task is "multi_view_to_3d" in the test catalog — the old task-based gate would reject
        // it. The capability gate accepts it (stable + model_glb/obj output + view_slots input).
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(
            Request(source.Id) with
            {
                ModelId = "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d",
                Options = new JsonObject(),
            },
            CancellationToken.None);

        Assert.True(result.Success);
    }

    private const string ProModelId = "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d";

    [Fact]
    public async Task Submit_MultiView_PublishesAllSlots_FrontFirst()
    {
        var fixture = CreateFixture();
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var left = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 2 }, "png") });

        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[]
            {
                new ReconstructionViewRequest("front", front.Id, "image"),
                new ReconstructionViewRequest("left", left.Id, "image"),
            },
        };

        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, fixture.Publisher.Published.Count);                 // both slots published
        var submitted = Assert.Single(fixture.Provider.SubmitRequests);
        Assert.Equal("input_image_url", submitted.Views[0].Field);       // front first
        Assert.Equal("left_image_url", submitted.Views[1].Field);
    }

    [Fact]
    public async Task Submit_FrontView_DifferentArtifact_ConflictingFront()
    {
        var fixture = CreateFixture();
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var other = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 9 }, "png") });

        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[] { new ReconstructionViewRequest("front", other.Id, "image") },
        };

        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("conflicting_front", result.Failure!.Details["reason"]);
    }

    [Fact]
    public async Task Submit_FrontView_DifferentRole_ConflictingFront()
    {
        var fixture = CreateFixture();
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        // source_role defaults to "image"; an explicit differing role on the front view conflicts.
        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[] { new ReconstructionViewRequest("front", front.Id, "depth") },
        };

        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("conflicting_front", result.Failure!.Details["reason"]);
    }

    [Fact]
    public async Task Submit_UnsupportedSlot_Rejected()
    {
        var fixture = CreateFixture();
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var extra = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 2 }, "png") });

        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[] { new ReconstructionViewRequest("three_quarter", extra.Id, "image") },  // no Pro mapping
        };

        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("unsupported_slot", result.Failure!.Details["reason"]);
        Assert.Equal("views", result.Failure.Field);
    }

    [Fact]
    public async Task Submit_DuplicateNonFrontSlot_Rejected()
    {
        var fixture = CreateFixture();
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var a = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 2 }, "png") });
        var b = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 3 }, "png") });

        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[]
            {
                new ReconstructionViewRequest("left", a.Id, "image"),
                new ReconstructionViewRequest("left", b.Id, "image"),
            },
        };

        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("duplicate_slot", result.Failure!.Details["reason"]);
    }

    [Fact]
    public async Task Submit_ProUnknownOption_Rejected()
    {
        var fixture = CreateFixture();
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var req = Request(src.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject { ["bogus"] = 1 },
        };
        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("unknown_option", result.Failure!.Details["reason"]);
    }

    [Fact]
    public async Task Submit_ProDefaults_ForwardedToProvider()
    {
        var fixture = CreateFixture();
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var req = Request(src.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),   // empty → defaults filled
        };
        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.True(result.Success);
        var submitted = Assert.Single(fixture.Provider.SubmitRequests);
        Assert.Equal("Normal", submitted.Options["generate_type"]!.GetValue<string>());
        Assert.Equal(500000L, submitted.Options["face_count"]!.GetValue<long>());
    }

    [Fact]
    public async Task Submit_ProGeometry_OmitsEnablePbr_InProviderPayload()
    {
        var fixture = CreateFixture();
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var req = Request(src.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject { ["generate_type"] = "Geometry", ["enable_pbr"] = true },
        };
        var result = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.True(result.Success);
        var submitted = Assert.Single(fixture.Provider.SubmitRequests);
        Assert.False(submitted.Options.ContainsKey("enable_pbr"));
    }

    [Fact]
    public async Task PollActiveJob_MultiView_MaterializesPackageWithAllParentIds()
    {
        var fixture = CreateFixture();
        fixture.Provider.StatusComplete.Enqueue(true);
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var front = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var left = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 2 }, "png") });

        var req = Request(front.Id) with
        {
            ModelId = ProModelId,
            Options = new JsonObject(),
            Views = new[]
            {
                new ReconstructionViewRequest("front", front.Id, "image"),
                new ReconstructionViewRequest("left", left.Id, "image"),
            },
        };
        var submit = await fixture.Manager.SubmitAsync(req, CancellationToken.None);
        Assert.True(submit.Success);

        await fixture.Manager.PollActiveJobAsync(submit.Job!.JobId, CancellationToken.None);

        var status = fixture.Manager.Status(submit.Job.JobId);
        Assert.Equal(ReconstructionJobState.Complete, status.Job!.State);
        var package = fixture.Store.Get(status.Job.ResultArtifactId!.Value);
        Assert.NotNull(package);
        Assert.Contains(front.Id, package!.ParentIds);
        Assert.Contains(left.Id, package.ParentIds);
    }

    [Fact]
    public async Task PollActiveJob_StatusComplete_FetchesResultAndMaterializesPackage()
    {
        var fixture = CreateFixture();
        fixture.Provider.StatusComplete.Enqueue(true);
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        await fixture.Manager.PollActiveJobAsync(submit.Job!.JobId, CancellationToken.None);

        Assert.Equal(new[] { "req-123" }, fixture.Provider.ResultCalls);
        var status = fixture.Manager.Status(submit.Job.JobId);
        Assert.True(status.Success);
        Assert.Equal(ReconstructionJobState.Complete, status.Job!.State);
        Assert.Equal(ReconstructionJobStage.Complete, status.Job.Stage);
        Assert.True(status.ResultAvailable);
        Assert.NotNull(status.Job.ResultArtifactId);
        var package = fixture.Store.Get(status.Job.ResultArtifactId!.Value);
        Assert.NotNull(package);
        Assert.Equal(ReconstructionArtifactKinds.Package, package!.Kind);
    }

    [Fact]
    public async Task StatusAsync_PollingJob_PollsProviderAndMaterializesPackage()
    {
        var fixture = CreateFixture();
        fixture.Provider.StatusComplete.Enqueue(true);
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        await fixture.Manager.StatusAsync(submit.Job!.JobId, CancellationToken.None);
        var status = fixture.Manager.Status(submit.Job.JobId);

        Assert.True(status.Success);
        Assert.Equal(ReconstructionJobState.Complete, status.Job!.State);
        Assert.Equal(ReconstructionJobStage.Complete, status.Job.Stage);
        Assert.True(status.ResultAvailable);
        Assert.Equal(new[] { "req-123" }, fixture.Provider.ResultCalls);
    }

    [Fact]
    public async Task StatusAsync_DownloadFailure_RecordsTypedProviderError_NotOpaquePollFailed()
    {
        var fixture = CreateFixture();
        fixture.Provider.FixedStatusComplete = true;
        fixture.Provider.ResultJson = JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/missing.glb"}
          }
        }
        """)!;
        // No downloader entry for missing.glb → the disciplined downloader returns a typed failure.
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        await fixture.Manager.StatusAsync(submit.Job!.JobId, CancellationToken.None);
        var status = fixture.Manager.Status(submit.Job.JobId);

        Assert.True(status.Success);
        Assert.Equal(ReconstructionJobState.Error, status.Job!.State);
        Assert.Equal("provider_unavailable", status.Job.Error!.Code);   // typed, not opaque "poll_failed"
        Assert.True(status.Job.Error.Retryable);
    }

    [Fact]
    public async Task StatusAsync_ConcurrentCompletionPolls_MaterializesOnce()
    {
        var fixture = CreateFixture();
        fixture.Provider.FixedStatusComplete = true;
        fixture.Provider.ResultStarted = new TaskCompletionSource<bool>();
        fixture.Provider.ReleaseResult = new TaskCompletionSource<bool>();
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        var first = fixture.Manager.StatusAsync(submit.Job!.JobId, CancellationToken.None);
        var entered = await Task.WhenAny(fixture.Provider.ResultStarted.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(fixture.Provider.ResultStarted.Task, entered);
        var second = fixture.Manager.StatusAsync(submit.Job.JobId, CancellationToken.None);

        fixture.Provider.ReleaseResult.SetResult(true);
        var statuses = await Task.WhenAll(first, second);

        Assert.All(statuses, status => Assert.Equal(ReconstructionJobState.Complete, status.Job!.State));
        Assert.Equal(1, fixture.Provider.ResultCallCount);
        Assert.Single(fixture.Provider.ResultCalls);
    }

    [Fact]
    public async Task Submit_BackgroundLoop_DrivesJobToCompleteWithoutOnDemandPoll()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(5));
        fixture.Provider.StatusComplete.Enqueue(false);   // first poll: in-progress
        fixture.Provider.StatusComplete.Enqueue(true);    // second poll: completed
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        // No StatusAsync call here — the background loop alone must drive the job to completion.
        await WaitUntil(
            () => fixture.Manager.Status(submit.Job!.JobId).Job!.State == ReconstructionJobState.Complete,
            2000);

        var status = fixture.Manager.Status(submit.Job!.JobId);
        Assert.Equal(ReconstructionJobState.Complete, status.Job!.State);
        Assert.True(status.ResultAvailable);
        Assert.Equal(new[] { "req-123" }, fixture.Provider.ResultCalls);
    }

    [Fact]
    public async Task ConcurrentStatusAndBackgroundPoll_ProduceExactlyOneMaterialization()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(1));
        fixture.Provider.FixedStatusComplete = true;
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var jobId = submit.Job!.JobId;

        // Hammer on-demand polling concurrently with the background loop.
        await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => fixture.Manager.StatusAsync(jobId, CancellationToken.None)));
        await WaitUntil(
            () => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete,
            2000);

        Assert.Equal(ReconstructionJobState.Complete, fixture.Manager.Status(jobId).Job!.State);
        Assert.Equal(1, fixture.Provider.ResultCallCount);   // exactly one fetch
        Assert.Equal(1, fixture.Downloader.DownloadCount);   // exactly one materialization
    }

    [Fact]
    public async Task Dispose_CancellationAwareProvider_ReturnsPromptly_NoPostDisposeWork()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(5));
        fixture.Provider.BlockStatusUntilCancelled = true;   // GetStatus blocks on the token forever
        fixture.Provider.ResultJson = GlbResultJson;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var jobId = submit.Job!.JobId;
        await WaitUntil(() => fixture.Provider.StatusCallStarted, 1000);   // loop is blocked inside a poll

        var sw = Stopwatch.StartNew();
        fixture.Manager.Dispose();   // cancellation-aware loop must unblock fast and drain
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed}; cancellation was not observed promptly.");
        Assert.Equal(0, fixture.Downloader.DownloadCount);   // no materialization happened
        Assert.NotEqual(ReconstructionJobState.Complete, fixture.Manager.Status(jobId).Job!.State);
        await Task.Delay(50);
        Assert.NotEqual(ReconstructionJobState.Complete, fixture.Manager.Status(jobId).Job!.State);
    }

    [Fact]
    public async Task Submit_PublisherFailure_RecordsTerminalError()
    {
        var fixture = CreateFixture();
        fixture.Publisher.ThrowOnPublish = true;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("submit_failed", result.Failure!.Code);
        var status = fixture.Manager.List(10).Jobs.Single();
        Assert.Equal(ReconstructionJobState.Error, status.State);
        Assert.Equal(ReconstructionJobStage.Error, status.Stage);
        Assert.Equal("submit_failed", status.Error!.Code);
    }

    [Fact]
    public async Task Submit_RejectsExperimentalAndPreprocessingCatalogModels()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var meshy = await fixture.Manager.SubmitAsync(
            Request(source.Id) with { ModelId = "fal-ai/meshy/v6/image-to-3d" },
            CancellationToken.None);
        var birefnet = await fixture.Manager.SubmitAsync(
            Request(source.Id) with { ModelId = "fal-ai/birefnet/v2" },
            CancellationToken.None);

        Assert.False(meshy.Success);
        Assert.Equal("model_id", meshy.Failure!.Field);
        Assert.False(birefnet.Success);
        Assert.Equal("model_id", birefnet.Failure!.Field);
        Assert.Empty(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task SubmitAsync_RejectsRemoveBackgroundModel()
    {
        // Public submit_job stays 3D-only: a remove_background model must be rejected, never spending a
        // provider job, regardless of the dedicated bg-removal entry existing.
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(
            Request(source.Id) with { ModelId = BirefnetModelId },
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_request", result.Failure!.Code);
        Assert.Equal("model_id", result.Failure.Field);
        Assert.Empty(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task SubmitRemoveBackgroundAsync_RejectsSingleImageModel()
    {
        // The dedicated entry is remove_background-only: asking it to run a 3D model_id resolves no
        // remove_background model and fails, never spending a provider job.
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitRemoveBackgroundAsync(
            Request(source.Id) with { ModelId = HunyuanModelId },
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_request", result.Failure!.Code);
        Assert.Equal("model_id", result.Failure.Field);
        Assert.Empty(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task SubmitRemoveBackgroundAsync_AcceptsBirefnet_PersistsTask()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitRemoveBackgroundAsync(
            Request(source.Id) with { ModelId = BirefnetModelId },
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);
        var queued = fixture.Manager.Status(result.Job!.JobId).Job!;
        Assert.Equal("remove_background", queued.Task);
        Assert.Equal(BirefnetModelId, queued.ModelId);
    }

    [Fact]
    public async Task SubmitRemoveBackgroundAsync_DefaultsToCatalogRemoveBackgroundModel_WhenModelIdOmitted()
    {
        // No model_id supplied → resolves the first enabled remove_background catalog entry.
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitRemoveBackgroundAsync(
            Request(source.Id) with { ModelId = string.Empty },
            CancellationToken.None);

        Assert.True(result.Success);
        var queued = fixture.Manager.Status(result.Job!.JobId).Job!;
        Assert.Equal("remove_background", queued.Task);
        Assert.Equal(BirefnetModelId, queued.ModelId);
    }

    [Fact]
    public async Task ProviderQuotaFailure_SurfacesRetryableReconstructionFailure_EndToEnd()
    {
        // End-to-end through the REAL provider over a fake transport: submit 200, status 429 with the
        // fal needs-retry header. Exercises FalErrorMapper -> GenerationError(QuotaExceeded, retryable)
        // -> manager AppendError -> ReconstructionErrorMapping.ToFailure -> ReconstructionFailure.
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var transport = new FakeFalTransport();
        transport.Posts.Enqueue(new FalHttpResponse(
            200,
            @"{""request_id"":""req-1"",""status_url"":""https://queue.fal.run/status/req-1"",""response_url"":""https://queue.fal.run/response/req-1"",""cancel_url"":""https://queue.fal.run/cancel/req-1""}",
            EmptyHeaders()));
        for (var i = 0; i < 5; i++)
        {
            transport.Gets.Enqueue(new FalHttpResponse(
                429,
                "{}",
                new Dictionary<string, IReadOnlyList<string>> { ["x-fal-needs-retry"] = new[] { "true" } }));
        }
        var downloader = new FakeDownloader();
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(transport), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader),
            TimeSpan.FromMilliseconds(2));
        _managers.Add(manager);
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        await WaitUntil(
            () => manager.Status(submit.Job!.JobId).Job!.State == ReconstructionJobState.Error,
            2000);

        var rec = manager.Status(submit.Job!.JobId).Job!;
        Assert.Equal("quota_exceeded", rec.Error!.Code);
        Assert.True(rec.Error.Retryable);
    }

    [Fact]
    public async Task RemoveBackground_RealProvider_DrivesPollToComplete_LinkedPreprocessedImage()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var transport = new FakeFalTransport();
        transport.Posts.Enqueue(new FalHttpResponse(
            200,
            @"{""request_id"":""req-1"",""status_url"":""https://queue.fal.run/status/req-1"",""response_url"":""https://queue.fal.run/response/req-1"",""cancel_url"":""https://queue.fal.run/cancel/req-1""}",
            EmptyHeaders()));
        transport.Gets.Enqueue(new FalHttpResponse(
            200, @"{""status"":""COMPLETED"",""request_id"":""req-1""}", EmptyHeaders()));
        transport.Gets.Enqueue(new FalHttpResponse(
            200,
            @"{""image"":{""url"":""https://example.test/out.png""},""mask_image"":{""url"":""https://example.test/mask.png""}}",
            EmptyHeaders()));
        var downloader = new FakeDownloader();
        downloader.Files["https://example.test/out.png"] = new byte[] { 10, 11 };
        downloader.Files["https://example.test/mask.png"] = new byte[] { 20, 21 };
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(transport), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader),
            TimeSpan.FromMilliseconds(2));
        _managers.Add(manager);
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await manager.SubmitRemoveBackgroundAsync(
            Request(source.Id) with { ModelId = BirefnetModelId },
            CancellationToken.None);
        Assert.True(submit.Success);

        await WaitUntil(
            () => manager.Status(submit.Job!.JobId).Job!.State == ReconstructionJobState.Complete,
            2000);

        var status = manager.Status(submit.Job!.JobId);
        Assert.Equal(ReconstructionJobState.Complete, status.Job!.State);
        Assert.True(status.ResultAvailable);
        Assert.NotNull(status.Job.ResultArtifactId);

        var artifact = store.Get(status.Job.ResultArtifactId!.Value)!;
        Assert.Equal(ReconstructionArtifactKinds.PreprocessedImage, artifact.Kind);
        Assert.Contains(artifact.Files, f => f.Role == ReconstructionFileRoles.Image);
        Assert.Contains(artifact.Files, f => f.Role == ReconstructionFileRoles.Mask);
        Assert.Equal(new[] { source.Id }, artifact.ParentIds.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderTransportFailure_DuringSubmit_PreservesUncertainJob(bool cancelDuringPost)
    {
        using var deadline = new CancellationTokenSource();
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var transport = cancelDuringPost
            ? new FakeFalTransport { OnPost = deadline.Cancel }
            : new FakeFalTransport { PostException = new HttpRequestException("connection reset") };
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(transport), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, new FakeDownloader()),
            new ReconstructionPreprocessMaterializer(store, new FakeDownloader()),
            TimeSpan.FromMilliseconds(2));
        _managers.Add(manager);
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await manager.SubmitAsync(Request(source.Id), deadline.Token);

        Assert.False(submit.Success);
        Assert.Equal("provider_unavailable", submit.Failure!.Code);
        Assert.False(submit.Failure.Retryable);
        var terminal = manager.List(10).Jobs.Single();
        Assert.Equal(ReconstructionJobState.Interrupted, terminal.State);
        Assert.Equal(terminal.JobId.ToString("D"), submit.Failure.Details["job_id"]);
        Assert.Equal("unknown", submit.Failure.Details["disposition"]);
        Assert.False(terminal.Error!.Retryable);
        Assert.Equal("fal_submission_unknown", terminal.Error.Details["provider_error_code"]);
        Assert.Equal("provider_unavailable", terminal.Error!.Code);
    }

    [Fact]
    public async Task ProviderTransportFailure_DuringStatusPoll_SurfacesProviderUnavailable_NotPollFailed()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var transport = new FakeFalTransport { GetException = new HttpRequestException("connection reset") };
        transport.Posts.Enqueue(new FalHttpResponse(
            200,
            @"{""request_id"":""req-1"",""status_url"":""https://queue.fal.run/status/req-1"",""response_url"":""https://queue.fal.run/response/req-1"",""cancel_url"":""https://queue.fal.run/cancel/req-1""}",
            EmptyHeaders()));
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(transport), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, new FakeDownloader()),
            new ReconstructionPreprocessMaterializer(store, new FakeDownloader()),
            TimeSpan.FromMilliseconds(2));
        _managers.Add(manager);
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var submit = await manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        await WaitUntil(
            () => manager.Status(submit.Job!.JobId).Job!.State == ReconstructionJobState.Error,
            2000);

        var rec = manager.Status(submit.Job!.JobId).Job!;
        Assert.Equal("provider_unavailable", rec.Error!.Code);
        Assert.True(rec.Error.Retryable);
    }

    [Fact]
    public async Task Submit_MissingApiKey_RecordsMissingCredential_NotSubmitFailed()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FakeReconstructionProvider(), new FalReconstructionSourceImagePublisher(new FalApiClient(), new NullSecretStore())),
            new ReconstructionPackageMaterializer(store, new FakeDownloader()),
            new ReconstructionPreprocessMaterializer(store, new FakeDownloader()));
        _managers.Add(manager);
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("missing_credential", result.Failure!.Code);
        Assert.False(result.Failure.Retryable);
        var terminal = manager.List(10).Jobs.Single();
        Assert.Equal(ReconstructionJobState.Error, terminal.State);
        Assert.Equal("missing_credential", terminal.Error!.Code);
    }

    [Fact]
    public async Task Submit_FalUploadFailure_RecordsProviderUnavailable_NotSubmitFailed()
    {
        // The source-image CDN upload failing (FalApiException) is a provider dependency failure, not a
        // local source-read/IO fault — it must be distinguished from the generic submit_failed path.
        var fixture = CreateFixture();
        fixture.Publisher.ThrowFalApiException = true;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });

        var result = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("provider_unavailable", result.Failure!.Code);
        Assert.True(result.Failure.Retryable);
        var status = fixture.Manager.List(10).Jobs.Single();
        Assert.Equal(ReconstructionJobState.Error, status.State);
        Assert.Equal("provider_unavailable", status.Error!.Code);
    }

    [Fact]
    public async Task Cancel_MissingApiKey_ReturnsCancellationRequestedWithMissingCredential_NoThrow()
    {
        // Real provider over a transport with no key. Seed a polling job, then cancel → remote cancel
        // hits Key() → typed missing_credential returned (not an unhandled throw). CancellationRequested
        // is still recorded first.
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(new FalApiTransport(new FalApiClient(), () => null)), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, new FakeDownloader()),
            new ReconstructionPreprocessMaterializer(store, new FakeDownloader()));
        _managers.Add(manager);

        var jobId = Guid.NewGuid();
        ledger.Append(ReconstructionJobLedgerRecord.Queued(jobId, HunyuanModelId, Guid.NewGuid(), "image") with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Polling,
            ProviderJobId = "req-1",
            ProviderStatusUrl = "https://queue.fal.run/status/req-1",
            ProviderResponseUrl = "https://queue.fal.run/response/req-1",
            ProviderCancelUrl = "https://queue.fal.run/cancel/req-1",
            ProviderCancelHttpMethod = "PUT",
        });

        var cancel = await manager.CancelAsync(jobId, CancellationToken.None);

        Assert.Equal(ReconstructionJobState.CancellationRequested, cancel.State);
        Assert.Equal("missing_credential", cancel.Failure!.Code);
        Assert.False(cancel.Failure.Retryable);
    }

    [Fact]
    public async Task Poll_MissingApiKey_RecordsMissingCredential_NotPollFailed()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            MakeFalRegistry(new FalReconstructionProvider(new FalApiTransport(new FalApiClient(), () => null)), new FakeSourceImagePublisher()),
            new ReconstructionPackageMaterializer(store, new FakeDownloader()),
            new ReconstructionPreprocessMaterializer(store, new FakeDownloader()));
        _managers.Add(manager);

        var jobId = Guid.NewGuid();
        ledger.Append(ReconstructionJobLedgerRecord.Queued(jobId, HunyuanModelId, Guid.NewGuid(), "image") with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Polling,
            ProviderJobId = "req-1",
            ProviderStatusUrl = "https://queue.fal.run/status/req-1",
            ProviderResponseUrl = "https://queue.fal.run/response/req-1",
            ProviderCancelUrl = "https://queue.fal.run/cancel/req-1",
            ProviderCancelHttpMethod = "PUT",
        });

        await manager.PollActiveJobAsync(jobId, CancellationToken.None);

        var rec = manager.Status(jobId).Job!;
        Assert.Equal(ReconstructionJobState.Error, rec.State);
        Assert.Equal("missing_credential", rec.Error!.Code);   // typed, not opaque "poll_failed"
        Assert.False(rec.Error.Retryable);
    }

    [Fact]
    public async Task Reconcile_skips_live_reconstruction_until_owner_exits()
    {
        var owner = CreateFixture();
        owner.Provider.BlockStatusUntilCancelled = true;
        var source = owner.Store.Create("generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submitted = await owner.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var id = submitted.Job!.JobId;
        await WaitUntil(() => owner.Provider.StatusCallStarted, 5000);

        var other = CreateFixture(sharedLedger: owner.Ledger.FilePath);
        other.Provider.FixedStatusComplete = true;
        other.Manager.ReconcileInterruptedJobs();
        var status = await other.Manager.StatusAsync(id, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Running, status.Job!.State);
        Assert.Equal(0, other.Provider.ResultCallCount);
        Assert.NotNull((await other.Manager.CancelAsync(id, CancellationToken.None)).Failure);
        Assert.Empty(other.Provider.CancelCalls);

        owner.Manager.Dispose();
        other.Manager.ReconcileInterruptedJobs();
        Assert.Equal(ReconstructionJobState.Interrupted, other.Manager.Status(id).Job!.State);
    }

    [Fact]
    public void ReconcileInterruptedJobs_NonTerminalBecomeInterrupted_PreserveProviderFields_TerminalUntouched()
    {
        var fixture = CreateFixture();

        var runningId = Guid.NewGuid();
        fixture.Ledger.Append(
            ReconstructionJobLedgerRecord.Queued(runningId, HunyuanModelId, Guid.NewGuid(), "image") with
            {
                State = ReconstructionJobState.Running,
                Stage = ReconstructionJobStage.Polling,
                ProviderJobId = "req-9",
                ProviderStatusUrl = "https://queue.fal.run/status/req-9",
                ProviderResponseUrl = "https://queue.fal.run/response/req-9",
                ProviderCancelUrl = "https://queue.fal.run/cancel/req-9",
                ProviderCancelHttpMethod = "PUT",
            });

        var completeId = Guid.NewGuid();
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(completeId, Guid.NewGuid()));

        fixture.Manager.ReconcileInterruptedJobs();

        var running = fixture.Manager.Status(runningId).Job!;
        Assert.Equal(ReconstructionJobState.Interrupted, running.State);
        Assert.Equal("req-9", running.ProviderJobId);                                  // provider id preserved
        Assert.Equal("https://queue.fal.run/status/req-9", running.ProviderStatusUrl);
        Assert.Equal("https://queue.fal.run/response/req-9", running.ProviderResponseUrl);
        Assert.Equal("https://queue.fal.run/cancel/req-9", running.ProviderCancelUrl);
        Assert.Equal("PUT", running.ProviderCancelHttpMethod);
        Assert.Equal("interrupted", running.Error!.Code);
        Assert.False(running.Error.Retryable);

        var complete = fixture.Manager.Status(completeId).Job!;
        Assert.Equal(ReconstructionJobState.Complete, complete.State);                 // terminal left untouched
    }

    [Fact]
    public void Result_CompleteJobWithDeletedPackage_ReturnsMissingArtifactWarning()
    {
        var fixture = CreateFixture();
        var jobId = Guid.NewGuid();
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, Guid.NewGuid()));

        var result = fixture.Manager.Result(jobId);

        Assert.True(result.Success);
        Assert.False(result.ResultAvailable);
        Assert.Contains(result.Warnings, w => w.Code == "result_artifact_missing");
    }

    [Fact]
    public async Task Submit_PbrAndGeometryBothTrue_RejectedBeforeSourceLookup_ProviderAndPublisherNotInvoked()
    {
        var fixture = CreateFixture();
        // Deliberately do NOT create the source artifact. The guard runs before source lookup, so a
        // contradictory request must fail with field "options" (not "source_artifact_id"). That field
        // value is the proof the guard precedes the source check.
        var request = Request(Guid.NewGuid()) with
        {
            Options = JsonNode.Parse(@"{""enable_pbr"":true,""enable_geometry"":true}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_request", result.Failure!.Code);
        Assert.Equal("options", result.Failure.Field);
        Assert.False(result.Failure.Retryable);
        Assert.Equal(
            "enable_geometry=true requests geometry-only output and cannot be combined with "
            + "enable_pbr=true. Remove enable_geometry to request textured output, or remove "
            + "enable_pbr to request geometry-only output.",
            result.Failure.Message);
        Assert.Empty(fixture.Provider.SubmitRequests);   // no fal job spent
        Assert.Empty(fixture.Publisher.Published);         // no source-image upload
        Assert.Empty(fixture.Manager.List(10).Jobs);       // no ledger record for an invalid request
    }

    [Fact]
    public async Task Submit_EnablePbrTrueOnly_PassesGuard_ReachesProvider()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var request = Request(source.Id) with
        {
            Options = JsonNode.Parse(@"{""enable_pbr"":true}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);    // next fake boundary reached
    }

    [Fact]
    public async Task Submit_EnablePbrTrueForNonPbrModel_RejectedBeforeSourceLookup_ProviderAndPublisherNotInvoked()
    {
        var fixture = CreateFixture();
        var request = Request(Guid.NewGuid()) with
        {
            ModelId = NonPbrModelId,
            Options = JsonNode.Parse(@"{""enable_pbr"":true}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("invalid_request", result.Failure!.Code);
        Assert.Equal("options", result.Failure.Field);
        Assert.Contains("does not support reliable PBR output", result.Failure.Message);
        Assert.Empty(fixture.Provider.SubmitRequests);
        Assert.Empty(fixture.Publisher.Published);
        Assert.Empty(fixture.Manager.List(10).Jobs);
    }

    [Fact]
    public async Task Submit_EnableGeometryTrueOnly_PassesGuard_ReachesProvider()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var request = Request(source.Id) with
        {
            Options = JsonNode.Parse(@"{""enable_pbr"":false,""enable_geometry"":true}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task Submit_StringTrueOptions_DoNotTriggerGuard_ReachesProvider()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        // Strings, not JSON booleans — must NOT be coerced into the guard.
        var request = Request(source.Id) with
        {
            Options = JsonNode.Parse(@"{""enable_pbr"":""true"",""enable_geometry"":""true""}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task Submit_NumericOneOptions_DoNotTriggerGuard_ReachesProvider()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        // Numbers, not JSON booleans — must NOT be coerced into the guard.
        var request = Request(source.Id) with
        {
            Options = JsonNode.Parse(@"{""enable_pbr"":1,""enable_geometry"":1}")!.AsObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task Submit_EmptyOptions_DoNotTriggerGuard_ReachesProvider()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var request = Request(source.Id) with
        {
            Options = new JsonObject(),
        };

        var result = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(fixture.Provider.SubmitRequests);
    }

    private static ReconstructionModelEntry ModelEntry(bool defaultTextureExpected, bool supportsPbr = true)
    {
        var json = $$"""
        {"schema_version":1,"models":[{
          "model_id":"fal-ai/test","provider":"fal","task":"single_image_to_3d","status":"stable","enabled":true,
          "pipeline_roles":["single_image_to_3d"],"input_types":["image_url"],"output_roles":["model_glb"],
          "preferred_asset_role":"model_glb","fallback_order":["model_glb"],"supports_pbr":{{(supportsPbr ? "true" : "false")}},
          "default_texture_expected":{{(defaultTextureExpected ? "true" : "false")}},
          "preprocessing":{"recommended":false,"required":false},"docs_url":"x"}]}
        """;
        return ReconstructionModelCatalog.FromJson(json).Find("fal-ai/test")!;
    }

    private static JsonObject Opts(string json) => JsonNode.Parse(json)!.AsObject();

    // ReconstructionModelEntry/InputMetadata/PreprocessingMetadata are POSITIONAL records
    // (ReconstructionModelCatalog.cs:10-46). Ctor order: (ModelId, Provider, Task, Status, Enabled,
    // PipelineRoles, InputTypes, OutputRoles, PreferredAssetRole, FallbackOrder, SupportsPbr,
    // Preprocessing, DocsUrl, DefaultTextureExpected, Input=null, Prompt=null, Options=null).
    private static ReconstructionModelEntry GateEntry(string status, params string[] outputRoles)
        => new(
            "fal-ai/test/model", "fal", "single_image_to_3d", status, true,
            new[] { "single_image_to_3d" }, new[] { "image_url" }, outputRoles,
            "model_glb", new[] { "model_glb" }, false,
            new ReconstructionPreprocessingMetadata(false, false), "https://example/docs",
            true, new ReconstructionInputMetadata("single_image", "image_url"));

    [Fact]
    public void IsSubmittable3DModel_Experimental_RejectedByDefault()
        => Assert.False(ReconstructionJobManager.IsSubmittable3DModel(GateEntry("experimental", "model_glb")));

    [Fact]
    public void IsSubmittable3DModel_Experimental_AllowedWithFlag()
        => Assert.True(ReconstructionJobManager.IsSubmittable3DModel(GateEntry("experimental", "model_glb"), allowExperimental: true));

    [Fact]
    public void IsSubmittable3DModel_Stable_AllowedRegardlessOfFlag()
    {
        Assert.True(ReconstructionJobManager.IsSubmittable3DModel(GateEntry("stable", "model_glb")));
        Assert.True(ReconstructionJobManager.IsSubmittable3DModel(GateEntry("stable", "model_glb"), allowExperimental: true));
    }

    [Fact]
    public void IsSubmittable3DModel_Experimental_WithFlag_StillNeedsImportableRole()
        => Assert.False(ReconstructionJobManager.IsSubmittable3DModel(GateEntry("experimental", "thumbnail"), allowExperimental: true));

    [Fact]
    public void Parse_ReadsAllowExperimentalModel_DefaultsFalse()
    {
        var withFlag = ReconstructionSubmitRequestParser.Parse(
            @"{""source_artifact_id"":""" + Guid.NewGuid() + @""",""model_id"":""m"",""allow_experimental_model"":true}");
        Assert.True(withFlag.Success);
        Assert.True(withFlag.Request!.AllowExperimentalModel);

        var without = ReconstructionSubmitRequestParser.Parse(
            @"{""source_artifact_id"":""" + Guid.NewGuid() + @""",""model_id"":""m""}");
        Assert.True(without.Success);
        Assert.False(without.Request!.AllowExperimentalModel);
    }

    [Fact]
    public void Parse_RejectsNonBoolAllowExperimentalModel()
    {
        var result = ReconstructionSubmitRequestParser.Parse(
            @"{""source_artifact_id"":""" + Guid.NewGuid() + @""",""model_id"":""m"",""allow_experimental_model"":""true""}");
        Assert.False(result.Success);
        Assert.Equal("allow_experimental_model", result.Failure!.Field);
    }

    [Fact]
    public void DeriveTextureExpected_GeometryTrue_IsFalse()
        => Assert.False(ReconstructionJobManager.DeriveTextureExpected(Opts(@"{""enable_geometry"":true}"), ModelEntry(true)));

    [Fact]
    public void DeriveTextureExpected_PbrTrue_IsTrue()
        => Assert.True(ReconstructionJobManager.DeriveTextureExpected(Opts(@"{""enable_pbr"":true}"), ModelEntry(false)));

    [Fact]
    public void DeriveTextureExpected_PbrFalse_IsFalse()
        => Assert.False(ReconstructionJobManager.DeriveTextureExpected(Opts(@"{""enable_pbr"":false}"), ModelEntry(true)));

    [Fact]
    public void DeriveTextureExpected_Omitted_UsesCatalogDefaultTrue()
        => Assert.True(ReconstructionJobManager.DeriveTextureExpected(Opts("{}"), ModelEntry(true)));

    [Fact]
    public void DeriveTextureExpected_Omitted_UsesCatalogDefaultFalse()
        => Assert.False(ReconstructionJobManager.DeriveTextureExpected(Opts("{}"), ModelEntry(false)));

    [Fact]
    public void DeriveTextureExpected_NonBool_TreatedAsOmitted_UsesCatalogDefault()
        => Assert.True(ReconstructionJobManager.DeriveTextureExpected(Opts(@"{""enable_pbr"":""true""}"), ModelEntry(true)));

    // Meshy family: declares should_texture, so that option owns texture expectation (enable_pbr ignored).
    private static ReconstructionModelEntry ShouldTextureModel(bool defaultTextureExpected)
        => GateEntry("experimental", "model_glb") with
        {
            DefaultTextureExpected = defaultTextureExpected,
            Options = new[]
            {
                new ReconstructionOptionDescriptor("should_texture", "Should Texture", "boolean",
                    Default: JsonValue.Create(true)),
                new ReconstructionOptionDescriptor("enable_pbr", "Enable PBR", "boolean",
                    Default: JsonValue.Create(false)),
            },
        };

    [Fact]
    public void DeriveTextureExpected_ShouldTextureFalse_IsFalse_EvenIfPbrTrue()
        => Assert.False(ReconstructionJobManager.DeriveTextureExpected(
            Opts(@"{""should_texture"":false,""enable_pbr"":true}"), ShouldTextureModel(true)));

    [Fact]
    public void DeriveTextureExpected_ShouldTextureTrue_IsTrue()
        => Assert.True(ReconstructionJobManager.DeriveTextureExpected(
            Opts(@"{""should_texture"":true}"), ShouldTextureModel(false)));

    [Fact]
    public void DeriveTextureExpected_ShouldTextureAbsent_UsesCatalogDefault()
    {
        Assert.True(ReconstructionJobManager.DeriveTextureExpected(Opts("{}"), ShouldTextureModel(true)));
        Assert.False(ReconstructionJobManager.DeriveTextureExpected(Opts("{}"), ShouldTextureModel(false)));
    }

    [Fact]
    public void DeriveTextureExpected_ShouldTextureModel_IgnoresEnablePbrFalse()
        => Assert.True(ReconstructionJobManager.DeriveTextureExpected(
            Opts(@"{""should_texture"":true,""enable_pbr"":false}"), ShouldTextureModel(true)));

    [Fact]
    public async Task Submit_OmittedOptions_PersistsTextureExpectedFromCatalogDefault()
    {
        var fixture = CreateFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var request = Request(source.Id) with { Options = new JsonObject() };   // omitted → Hunyuan default true

        var submit = await fixture.Manager.SubmitAsync(request, CancellationToken.None);

        Assert.True(submit.Success);
        Assert.True(fixture.Manager.Status(submit.Job!.JobId).Job!.TextureExpected);
    }

    private static string[] WarningCodes(IReadOnlyList<ReconstructionWarning> ws)
    {
        var codes = new List<string>();
        foreach (var w in ws) codes.Add(w.Code);
        return codes.ToArray();
    }

    [Fact]
    public void BuildTextureWarnings_NotExpected_NoWarning()
        => Assert.Empty(ReconstructionJobManager.BuildTextureWarnings(false, ModelEntry(true, supportsPbr: true), new[] { "model_glb" }));

    [Fact]
    public void BuildTextureWarnings_NullModel_NoWarning()
        => Assert.Empty(ReconstructionJobManager.BuildTextureWarnings(true, null, new[] { "model_glb" }));

    [Fact]
    public void BuildTextureWarnings_Expected_NoPbrSupport_TexturePresent_NoWarning()
        => Assert.Empty(ReconstructionJobManager.BuildTextureWarnings(true, ModelEntry(true, supportsPbr: false), new[] { "model_glb", "texture" }));

    [Fact]
    public void BuildTextureWarnings_Expected_NoPbrSupport_BareRoles_EmitsMissingTexture()
    {
        var ws = ReconstructionJobManager.BuildTextureWarnings(true, ModelEntry(true, supportsPbr: false), new[] { "model_glb" });
        Assert.Equal(new[] { "result_missing_texture" }, WarningCodes(ws));
    }

    [Fact]
    public void BuildTextureWarnings_Expected_PbrSupported_BareRoles_EmitsMissingTexture()
    {
        var ws = ReconstructionJobManager.BuildTextureWarnings(true, ModelEntry(true, supportsPbr: true), new[] { "model_glb", "model_obj" });
        Assert.Equal(new[] { "result_missing_texture" }, WarningCodes(ws));
    }

    [Fact]
    public void BuildTextureWarnings_Expected_PbrSupported_TexturePresent_NoWarning()
        => Assert.Empty(ReconstructionJobManager.BuildTextureWarnings(true, ModelEntry(true, supportsPbr: true), new[] { "model_glb", "texture_base_color" }));

    [Fact]
    public void BuildTextureWarnings_Expected_PbrSupported_MaterialOnly_NoWarning()
        => Assert.Empty(ReconstructionJobManager.BuildTextureWarnings(true, ModelEntry(true, supportsPbr: true), new[] { "model_obj", "material_mtl" }));

    [Fact]
    public async Task Result_TextureExpected_BarePackage_EmitsMissingTexture()
    {
        var fixture = CreateFixture();
        fixture.Provider.StatusComplete.Enqueue(true);
        fixture.Provider.ResultJson = GlbResultJson;                 // model_glb only → no texture/material
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);   // enable_pbr:true → expected
        await fixture.Manager.PollActiveJobAsync(submit.Job!.JobId, CancellationToken.None);

        var result = fixture.Manager.Result(submit.Job.JobId);

        Assert.True(result.Success);
        Assert.Contains(result.Warnings, w => w.Code == "result_missing_texture");
    }

    [Fact]
    public void Result_MissingPackage_EmitsArtifactMissingOnly_NoTextureWarning()
    {
        var fixture = CreateFixture();
        var jobId = Guid.NewGuid();
        // Complete job pointing at a non-existent package, with TextureExpected true.
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, Guid.NewGuid()) with { TextureExpected = true });

        var result = fixture.Manager.Result(jobId);

        Assert.Contains(result.Warnings, w => w.Code == "result_artifact_missing");
        Assert.DoesNotContain(result.Warnings, w => w.Code == "result_missing_texture");
        Assert.DoesNotContain(result.Warnings, w => w.Code == "pbr_unsupported_by_model");
    }

    // MTL content with 4 map references: map_Kd (base color), map_Ks (metallic),
    // map_Ns (roughness), map_Bump (normal) — as produced by Hunyuan rapid.
    private const string FourMapMtl = """
        newmtl material0
        map_Kd texture_pbr_v128.png
        map_Ks texture_pbr_v128_metallic.png
        map_Ns texture_pbr_v128_roughness.png
        map_Bump texture_pbr_v128_normal.png
        """;

    // Provider result JSON that matches the post-fix layout: metallic is the only delivered texture.
    private const string MetallicOnlyProviderResultJson = """
        {
          "model_obj": {"url": "https://example.test/model.obj", "file_name": "model.obj"},
          "material_mtl": {"url": "https://example.test/material.mtl", "file_name": "material.mtl"},
          "texture": {"url": "https://example.test/texture_pbr_v128_metallic.png", "file_name": "texture_pbr_v128_metallic.png"}
        }
        """;

    // Creates a reconstruction_package artifact with the post-fix layout:
    // model_obj + material_mtl (4-map MTL) + texture_metallic (only one delivered) + provider_result_json.
    private Artifact CreateMissingMapsPackage(ArtifactStore store)
    {
        var mtlBytes = System.Text.Encoding.UTF8.GetBytes(FourMapMtl);
        var objBytes = new byte[] { 1, 2, 3 };
        var metallicBytes = new byte[] { 10, 11, 12 };
        var providerJsonBytes = System.Text.Encoding.UTF8.GetBytes(MetallicOnlyProviderResultJson);
        return store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelObj,         objBytes,           "obj"),
                new BlobInput(ReconstructionFileRoles.MaterialMtl,      mtlBytes,           "mtl"),
                new BlobInput("texture_metallic",                       metallicBytes,      "png"),
                new BlobInput(ReconstructionFileRoles.ProviderResultJson, providerJsonBytes, "json"),
            });
    }

    [Fact]
    public void Result_ObjPackageWithMissingMtlMaps_EmitsMaterialMapsMissingWarning()
    {
        // Post-fix layout: model_obj + material_mtl (4-map) + texture_metallic (only one delivered)
        // + provider_result_json. Metallic is delivered, so base-color/roughness/normal are missing.
        var fixture = CreateFixture();
        var package = CreateMissingMapsPackage(fixture.Store);
        var jobId = Guid.NewGuid();
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id) with
        {
            TextureExpected = true,
            ModelId = HunyuanModelId,
        });

        var result = fixture.Manager.Result(jobId);

        Assert.True(result.ResultAvailable);
        Assert.NotNull(result.ResultArtifactId);

        var w = result.Warnings.Single(x => x.Code == "material_maps_missing");
        Assert.Equal(true, w.Details!["missing_base_color"]);
        Assert.Equal(
            new[] { "texture_pbr_v128.png", "texture_pbr_v128_roughness.png", "texture_pbr_v128_normal.png" },
            ((System.Collections.Generic.IEnumerable<object?>)w.Details["missing_maps"]!).Cast<string>().ToArray());
        Assert.Equal("material_mtl", w.Details["material_role"]);
        Assert.Equal("model_obj", w.Details["asset_role"]);
    }

    [Fact]
    public void Result_ObjPackageWithAllMtlMapsDelivered_NoMaterialMapsMissingWarning()
    {
        // No-false-positive: all four maps referenced in the MTL are present in the package.
        // texture_pbr_v128.png classifies to the generic "texture" role (no base/color/albedo/
        // metallic/roughness/normal keyword in the name); the other three classify to their
        // respective detailed roles. The package carries the matching blob role for each so
        // ProviderFileNamesByRole resolves all four filenames → missing set is empty → no warning.
        var fixture = CreateFixture();
        var mtlBytes = System.Text.Encoding.UTF8.GetBytes(FourMapMtl);
        // ClassifyTextureRole: "texture_pbr_v128.png" has no keyword → "texture" (generic).
        // The other three carry keyword suffixes → texture_metallic / texture_roughness / texture_normal.
        var providerJson = """
            {
              "model_obj": {"url": "https://example.test/model.obj", "file_name": "model.obj"},
              "material_mtl": {"url": "https://example.test/material.mtl", "file_name": "material.mtl"},
              "texture":         {"url": "https://example.test/texture_pbr_v128.png",           "file_name": "texture_pbr_v128.png"},
              "texture_urls": {
                "metallic":    {"url": "https://example.test/texture_pbr_v128_metallic.png",  "file_name": "texture_pbr_v128_metallic.png"},
                "roughness":   {"url": "https://example.test/texture_pbr_v128_roughness.png", "file_name": "texture_pbr_v128_roughness.png"},
                "normal":      {"url": "https://example.test/texture_pbr_v128_normal.png",    "file_name": "texture_pbr_v128_normal.png"}
              }
            }
            """;
        var package = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelObj,           new byte[] { 1, 2, 3 }, "obj"),
                new BlobInput(ReconstructionFileRoles.MaterialMtl,        mtlBytes,               "mtl"),
                // blob roles must match what ClassifyTextureRole assigns for each filename:
                new BlobInput(ReconstructionFileRoles.Texture,            new byte[] { 1 },       "png"),  // generic role
                new BlobInput("texture_metallic",                         new byte[] { 2 },       "png"),
                new BlobInput("texture_roughness",                        new byte[] { 3 },       "png"),
                new BlobInput("texture_normal",                           new byte[] { 4 },       "png"),
                new BlobInput(ReconstructionFileRoles.ProviderResultJson, System.Text.Encoding.UTF8.GetBytes(providerJson), "json"),
            });
        var jobId = Guid.NewGuid();
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id) with
        {
            TextureExpected = true,
            ModelId = HunyuanModelId,
        });

        var result = fixture.Manager.Result(jobId);

        Assert.True(result.ResultAvailable);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "material_maps_missing");
    }

    [Fact]
    public async Task Cancel_LosingRaceToComplete_DoesNotOverwriteCompletedWithCancelled()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(5));
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Provider.CancelStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.ReleaseCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var jobId = submit.Job!.JobId;

        var cancelTask = Task.Run(() => fixture.Manager.CancelAsync(jobId, CancellationToken.None));
        var started = await Task.WhenAny(fixture.Provider.CancelStarted.Task, Task.Delay(5000));
        Assert.Same(fixture.Provider.CancelStarted.Task, started);

        // While remote cancel is in flight, background poll completes the job
        fixture.Provider.FixedStatusComplete = true;
        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete, 5000);

        fixture.Provider.ReleaseCancel.SetResult(true);
        var cancelResult = await cancelTask;

        Assert.Equal(ReconstructionJobState.Complete, cancelResult.State);
        Assert.Equal(ReconstructionJobState.Complete, fixture.Manager.Status(jobId).Job!.State);
    }

    [Fact]
    public async Task Cancel_Fal202CancellationRequested_ContinuesPollingToComplete()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(5));
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Provider.CancelOutcome = new FailedCancelOutcome(new GenerationError(
            GenerationErrorCode.ExecutionFailed,
            "Remote cancellation requested.",
            Retryable: false,
            ProviderErrorCode: "fal_cancellation_requested"));

        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var jobId = submit.Job!.JobId;

        var cancel = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.CancellationRequested, cancel.State);
        Assert.Null(cancel.Failure);

        fixture.Provider.FixedStatusComplete = true;
        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete, 5000);
        Assert.True(fixture.Manager.Status(jobId).ResultAvailable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancel_LocalStopOnlyOutcome_RecordsCancelledWithLocalStopDetails_IncludingTakeover(bool runningLocally)
    {
        var fixture = CreateFixture();
        fixture.Provider.CancelOutcome = new LocalStopOnlyOutcome();
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        Guid jobId;
        if (runningLocally)
        {
            fixture.Provider.BlockStatusUntilCancelled = true;
            var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
            jobId = submit.Job!.JobId;
            await WaitUntil(() => fixture.Provider.StatusCallStarted, 5000);
        }
        else
        {
            // Simulated crash takeover: job exists in ledger with no entry in _runningJobs
            jobId = Guid.NewGuid();
            fixture.Ledger.Append(ReconstructionJobLedgerRecord.Queued(
                jobId, HunyuanModelId, source.Id, "image", provider: "fal") with
            {
                State = ReconstructionJobState.Running,
                Stage = ReconstructionJobStage.Polling,
                ProviderJobId = "takeover-req",
                ProviderStatusUrl = "https://queue.fal.run/status/takeover-req",
            });
        }

        var cancel = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);

        Assert.Equal(ReconstructionJobState.Cancelled, cancel.State);
        Assert.Null(cancel.Failure);
        var rec = fixture.Manager.Status(jobId).Job!;
        Assert.Equal(ReconstructionJobState.Cancelled, rec.State);
        Assert.Equal(ReconstructionJobStage.Cancelled, rec.Stage);
        Assert.NotNull(rec.Error);
        Assert.Equal(true, rec.Error!.Details["local_stop_only"]);
    }

    [Theory]
    [InlineData("reconstruction_package", "single_image_to_3d")]
    [InlineData("preprocessed_image", "remove_background")]
    public async Task CrashAfterCommitRecovery_AcrossMidnight_ViaCancelStatusAndStartupReconcile(
        string artifactKind,
        string task)
    {
        // Create an artifact inside a yesterday YYYY-MM-DD day directory under pre-allocated IntendedResultArtifactId
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledgerPath = Path.Combine(root, "ledger.jsonl");
        var source = store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2 }, "png") });

        var blobs = artifactKind == ReconstructionArtifactKinds.Package
            ? new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelGlb, new byte[] { 1, 2, 3 }, "glb"),
                new BlobInput(ReconstructionFileRoles.ProviderResultJson, System.Text.Encoding.UTF8.GetBytes("{}"), "json"),
                new BlobInput(ReconstructionFileRoles.ImportManifest, System.Text.Encoding.UTF8.GetBytes("{}"), "json"),
            }
            : new[]
            {
                new BlobInput(ReconstructionFileRoles.Image, new byte[] { 4, 5, 6 }, "png"),
            };

        var committed = store.Create(artifactKind, blobs, parentIds: new[] { source.Id });
        // Move committed artifact directory into a yesterday YYYY-MM-DD day bucket to prove across-midnight discovery
        var todayDir = Directory.GetDirectories(Path.Combine(root, "artifacts"))
            .Single(d => Guid.TryParse(Path.GetFileName(Directory.GetDirectories(d).FirstOrDefault() ?? ""), out _));
        var artifactSubdir = Directory.GetDirectories(todayDir).Single(d => Path.GetFileName(d) == committed.Id.ToString("D"));
        var yesterdayBucket = Path.Combine(root, "artifacts", DateTimeOffset.UtcNow.AddDays(-1).ToString("yyyy-MM-dd"));
        Directory.CreateDirectory(yesterdayBucket);
        Directory.Move(artifactSubdir, Path.Combine(yesterdayBucket, committed.Id.ToString("D")));

        // 1. Recovery via CancelAsync (cancel-first-after-crash)
        var f1 = CreateFixture(sharedLedger: ledgerPath, sharedStore: store);
        var j1 = Guid.NewGuid();
        f1.Ledger.Append(ReconstructionJobLedgerRecord.Queued(
            j1, HunyuanModelId, source.Id, "image", task: task, intendedResultArtifactId: committed.Id) with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Materializing,
            ProviderJobId = "req-cancel-first",
        });
        var cancelResult = await f1.Manager.CancelAsync(j1, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Complete, cancelResult.State);
        Assert.Equal(committed.Id, f1.Manager.Status(j1).Job!.ResultArtifactId);

        // 2. Recovery via StatusAsync takeover (including when previously marked Interrupted with IntendedResultArtifactId)
        var j2 = Guid.NewGuid();
        f1.Ledger.Append(ReconstructionJobLedgerRecord.Queued(
            j2, HunyuanModelId, source.Id, "image", task: task, intendedResultArtifactId: committed.Id) with
        {
            State = ReconstructionJobState.Interrupted,
            Stage = ReconstructionJobStage.Error,
            ProviderJobId = "req-status",
        });
        var statusResult = await f1.Manager.StatusAsync(j2, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Complete, statusResult.Job!.State);
        Assert.True(statusResult.ResultAvailable);
        Assert.Equal(committed.Id, statusResult.Job.ResultArtifactId);

        // 3. Recovery via startup ReconcileInterruptedJobs
        var j3 = Guid.NewGuid();
        f1.Ledger.Append(ReconstructionJobLedgerRecord.Queued(
            j3, HunyuanModelId, source.Id, "image", task: task, intendedResultArtifactId: committed.Id) with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Materializing,
            ProviderJobId = "req-reconcile",
        });
        f1.Manager.ReconcileInterruptedJobs();
        Assert.Equal(ReconstructionJobState.Complete, f1.Manager.Status(j3).Job!.State);
    }

    [Fact]
    public async Task TimeoutWrappers_EmitStructuredReconstructionFailure_WithoutClobberingInnerStructuredErrors()
    {
        var context = new ReconstructionExecutionContext();
        var allocated = Guid.NewGuid();
        context.SetAllocatedJobId(allocated);

        // 1. WebView timeout emits structured provider_unavailable + job_id + disposition=unknown
        var webTimeout = await VisionWebSurface.DispatchWithTimeoutAsync(
            "submit_job",
            TimeSpan.FromMilliseconds(20),
            async ct => { await Task.Delay(5000, ct); return new ApiResponse { Success = true }; },
            "Reconstruction",
            reconContext: context);
        Assert.False(webTimeout.Success);
        Assert.Equal(503, webTimeout.HttpStatus);
        var webData = Assert.IsAssignableFrom<IDictionary<string, object?>>(webTimeout.Data);
        Assert.Equal("provider_unavailable", webData["code"]);
        Assert.Equal(false, webData["retryable"]);
        var webDetails = Assert.IsAssignableFrom<IDictionary<string, object?>>(webData["details"]);
        Assert.Equal(allocated.ToString("D"), webDetails["job_id"]);
        Assert.Equal("unknown", webDetails["disposition"]);

        // 2. Native bridge timeout emits same structured envelope
        var nativeTimeout = NativeGhBridgeRegistrar.RunVisionAsyncWithTimeout(
            "{}",
            async (_, ct) => { await Task.Delay(5000, ct); return new ApiResponse { Success = true }; },
            TimeSpan.FromMilliseconds(20),
            reconContext: context);
        Assert.False(nativeTimeout.Success);
        var nativeData = Assert.IsAssignableFrom<IDictionary<string, object?>>(nativeTimeout.Data);
        var nativeDetails = Assert.IsAssignableFrom<IDictionary<string, object?>>(nativeData["details"]);
        Assert.Equal(allocated.ToString("D"), nativeDetails["job_id"]);
        Assert.Equal("unknown", nativeDetails["disposition"]);

        // 3. Inner structured error returned BEFORE deadline elapsed is NOT clobbered
        var innerError = new ApiResponse
        {
            Success = false,
            HttpStatus = 400,
            Data = new Dictionary<string, object?> { ["code"] = "invalid_request", ["message"] = "preserved" },
        };
        var preserved = await VisionWebSurface.DispatchWithTimeoutAsync(
            "submit_job",
            TimeSpan.FromMilliseconds(500),
            async ct =>
            {
                await Task.Delay(10);
                return innerError;
            },
            "Reconstruction",
            reconContext: context);
        var preservedData = Assert.IsAssignableFrom<IDictionary<string, object?>>(preserved.Data);
        Assert.Equal("invalid_request", preservedData["code"]);

        // 4. Stalled dispatch that ignores CancellationToken still times out at the deadline
        var stalledSw = Stopwatch.StartNew();
        var stalled = await VisionWebSurface.DispatchWithTimeoutAsync(
            "submit_job",
            TimeSpan.FromMilliseconds(30),
            async _ =>
            {
                await Task.Delay(5000);
                return new ApiResponse { Success = true };
            },
            "Reconstruction",
            reconContext: context);
        stalledSw.Stop();
        Assert.False(stalled.Success);
        Assert.Equal(503, stalled.HttpStatus);
        Assert.True(stalledSw.ElapsedMilliseconds < 2000);
    }

    [Fact]
    public async Task Cancel_DuringSourceUploadBeforePost_PreventsPaidPostAndRecordsCancelled()
    {
        var fixture = CreateFixture();
        fixture.Publisher.UploadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Publisher.WaitUntilCancelled = true;
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        var submitTask = fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var started = await Task.WhenAny(fixture.Publisher.UploadStarted.Task, Task.Delay(5000));
        Assert.Same(fixture.Publisher.UploadStarted.Task, started);

        var jobId = Assert.Single(fixture.Manager.List(10).Jobs).JobId;
        var cancel = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);
        var submit = await submitTask;

        Assert.Equal(ReconstructionJobState.Cancelled, cancel.State);
        Assert.False(submit.Success);
        Assert.Empty(fixture.Provider.SubmitRequests);
        Assert.Equal(ReconstructionJobState.Cancelled, fixture.Manager.Status(jobId).Job!.State);
    }

    [Fact]
    public async Task Cancel_ProviderRejectsCancel_SurfacesErrorWhileContinuingPoll()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(5));
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Provider.CancelOutcome = new FailedCancelOutcome(new GenerationError(
            GenerationErrorCode.DependencyUnavailable,
            "Cancel endpoint returned HTTP 500.",
            Retryable: true));

        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var submit = await fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var jobId = submit.Job!.JobId;

        var cancel = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);
        Assert.NotNull(cancel.Failure);
        Assert.Equal("provider_unavailable", cancel.Failure!.Code);
        Assert.Equal(ReconstructionJobState.CancellationRequested, cancel.State);

        fixture.Provider.FixedStatusComplete = true;
        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete, 5000);
    }

    [Fact]
    public async Task Poll_LegacyJobWithoutIntendedId_PersistsIntendedIdBeforeMaterialize()
    {
        var fixture = CreateFixture();
        var jobId = Guid.NewGuid();
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Queued(jobId, HunyuanModelId, src.Id, "image") with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Polling,
            ProviderJobId = "legacy-req",
            IntendedResultArtifactId = null,
        });

        fixture.Provider.FixedStatusComplete = true;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        await fixture.Manager.PollActiveJobAsync(jobId, CancellationToken.None);

        var completed = fixture.Manager.Status(jobId).Job!;
        Assert.Equal(ReconstructionJobState.Complete, completed.State);
        Assert.NotNull(completed.IntendedResultArtifactId);
        Assert.Equal(completed.ResultArtifactId, completed.IntendedResultArtifactId);
    }

    [Fact]
    public async Task Dispose_DuringInFlightSourceUpload_CancelsBeforePostAndDrainsCleanly()
    {
        var fixture = CreateFixture();
        fixture.Publisher.UploadStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Publisher.WaitUntilCancelled = true;
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        var submitTask = fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var started = await Task.WhenAny(fixture.Publisher.UploadStarted.Task, Task.Delay(5000));
        Assert.Same(fixture.Publisher.UploadStarted.Task, started);

        fixture.Manager.Dispose();
        var result = await submitTask;
        Assert.False(result.Success);
        Assert.Equal("cancelled", result.Failure?.Code);
        Assert.Empty(fixture.Provider.SubmitRequests);
        var recorded = Assert.Single(fixture.Ledger.List(10).Jobs);
        Assert.Equal(ReconstructionJobState.Cancelled, recorded.State);
    }

    [Fact]
    public async Task Cancel_WhenSubmitWaitTimesOutBeforeHandle_StaysCancellationRequestedAndCancelsArrivingHandle()
    {
        var fixture = CreateFixture();
        fixture.Manager.InFlightCancelWaitForTests = TimeSpan.FromMilliseconds(50);
        fixture.Provider.SubmitStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.ReleaseSubmit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        var submitTask = fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var started = await Task.WhenAny(fixture.Provider.SubmitStarted.Task, Task.Delay(5000));
        Assert.Same(fixture.Provider.SubmitStarted.Task, started);

        var jobId = Assert.Single(fixture.Ledger.List(10).Jobs).JobId;
        var cancelResult = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.CancellationRequested, cancelResult.State);
        Assert.Equal("cancellation_pending", cancelResult.Failure?.Code);

        // Release SubmitAsync with QueuedSubmitOutcome after CancelAsync timed out waiting for the handle.
        fixture.Provider.ReleaseSubmit.TrySetResult(true);
        var submitResult = await submitTask;
        Assert.True(submitResult.Success);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && fixture.Manager.Status(jobId).Job?.State != ReconstructionJobState.Cancelled)
            await Task.Delay(25);

        Assert.Equal(ReconstructionJobState.Cancelled, fixture.Manager.Status(jobId).Job?.State);
        Assert.Single(fixture.Provider.CancelCalls);
    }

    [Fact]
    public async Task Cancel_SubmittingRecordWithoutProviderHandle_ReturnsInterruptedInsteadOfCancelled()
    {
        var fixture = CreateFixture();
        var jobId = Guid.NewGuid();
        var queued = ReconstructionJobLedgerRecord.Queued(
            jobId,
            "fal-ai/tripo3d/tripo/v2.5/image-to-3d",
            Guid.NewGuid(),
            "image",
            false,
            "single_image_to_3d",
            provider: "fal");
        fixture.Ledger.Append(queued with
        {
            State = ReconstructionJobState.Running,
            Stage = ReconstructionJobStage.Submitting,
            ProviderJobId = null,
            UpdatedAt = DateTimeOffset.UtcNow,
        });

        var result = await fixture.Manager.CancelAsync(jobId, CancellationToken.None);

        Assert.Equal(ReconstructionJobState.Interrupted, result.State);
        Assert.Equal("interrupted", result.Failure?.Code);
        Assert.False(result.Failure?.Retryable);
        Assert.Equal(ReconstructionJobState.Interrupted, fixture.Manager.Status(jobId).Job?.State);
    }

    [Fact]
    public async Task Cancel_CallerCancelsWaitDuringInFlightSubmit_ArrivingHandleStillCancelsViaBackground()
    {
        var fixture = CreateFixture();
        fixture.Provider.SubmitStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.ReleaseSubmit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });

        var submitTask = fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        var started = await Task.WhenAny(fixture.Provider.SubmitStarted.Task, Task.Delay(5000));
        Assert.Same(fixture.Provider.SubmitStarted.Task, started);

        var jobId = Assert.Single(fixture.Ledger.List(10).Jobs).JobId;
        using var callerCts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Manager.CancelAsync(jobId, callerCts.Token));

        // Now resolve SubmitAsync with QueuedSubmitOutcome; deferred background cancel must still
        // cancel the arriving provider handle without dropping it.
        fixture.Provider.ReleaseSubmit.TrySetResult(true);
        var submitResult = await submitTask;
        Assert.True(submitResult.Success);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && fixture.Manager.Status(jobId).Job?.State != ReconstructionJobState.Cancelled)
            await Task.Delay(25);

        Assert.Equal(ReconstructionJobState.Cancelled, fixture.Manager.Status(jobId).Job?.State);
        Assert.Single(fixture.Provider.CancelCalls);
    }

    private static readonly JsonNode GlbResultJson = JsonNode.Parse("""
    {
      "model_urls": {
        "glb": {"url": "https://example.test/model.glb"}
      }
    }
    """)!;

    private static ReconstructionProviderRegistry MakeFalRegistry(
        IReconstructionProvider provider,
        IReconstructionSourceImagePublisher publisher)
        => new(new[]
        {
            new ReconstructionProviderRegistration(
                "fal",
                provider,
                publisher,
                _ => true,
                FalReconstructionProvider.SupportedExtensions),
        });

    private Fixture CreateFixture(TimeSpan? pollInterval = null, string? sharedLedger = null, ArtifactStore? sharedStore = null)
    {
        var root = NewTempRoot();
        var store = sharedStore ?? new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(sharedLedger ?? Path.Combine(root, "ledger.jsonl"));
        var provider = new FakeReconstructionProvider();
        var downloader = new FakeDownloader();
        var publisher = new FakeSourceImagePublisher();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);
        var preprocessMaterializer = new ReconstructionPreprocessMaterializer(store, downloader);
        var registry = MakeFalRegistry(provider, publisher);
        var manager = new ReconstructionJobManager(
            store,
            ReconstructionModelCatalog.FromJson(CatalogJson),
            ledger,
            registry,
            materializer,
            preprocessMaterializer,
            pollInterval);
        _managers.Add(manager);
        return new Fixture(store, ledger, provider, downloader, publisher, manager);
    }

    private static async Task WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return;
            await Task.Delay(10);
        }

        Assert.True(condition(), "Condition was not satisfied within the timeout.");
    }

    private string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rook-reconstruction-manager-{Guid.NewGuid():N}");
        _roots.Add(root);
        return root;
    }

    private static ReconstructionModelEntry ProStableModelEntry()
        => ReconstructionModelCatalog.FromJson(CatalogJson).Find(ProModelId)!;

    private static ReconstructionModelEntry RapidStableModelEntry()
        => ReconstructionModelCatalog.FromJson(CatalogJson).Find(HunyuanModelId)!;

    [Theory]
    [InlineData("Normal", true, true)]
    [InlineData("Normal", false, true)]   // Normal expects texture even without PBR — the Pro fix
    [InlineData("Geometry", true, false)]
    [InlineData("Geometry", false, false)]
    public void DeriveTextureExpected_GenerateTypeDriven(string generateType, bool enablePbr, bool expected)
    {
        var model = ProStableModelEntry();
        var options = new JsonObject { ["generate_type"] = generateType, ["enable_pbr"] = enablePbr };
        Assert.Equal(expected, ReconstructionJobManager.DeriveTextureExpected(options, model));
    }

    [Fact]
    public void DeriveTextureExpected_LegacyModel_UsesEnableFlags()
    {
        var model = RapidStableModelEntry();
        Assert.False(ReconstructionJobManager.DeriveTextureExpected(
            new JsonObject { ["enable_geometry"] = true }, model));
        Assert.True(ReconstructionJobManager.DeriveTextureExpected(
            new JsonObject { ["enable_pbr"] = true }, model));
    }

    [Fact]
    public async Task PollActiveJobAsync_TransientRetryableStatusAndResultErrors_RetryWithoutAbandoningPaidJob()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(2));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Provider.StatusOutcomes.Enqueue(new FailedStatusOutcome(
            new GenerationError(GenerationErrorCode.QuotaExceeded, "429", Retryable: true, ProviderErrorCode: "http_429")));
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));
        fixture.Provider.ResultOutcomes.Enqueue(new FailedResultOutcome(
            new GenerationError(GenerationErrorCode.DependencyUnavailable, "503", Retryable: true, ProviderErrorCode: "http_503")));

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        await WaitUntil(
            () => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete,
            2000);

        var completed = fixture.Manager.Status(jobId);
        Assert.Equal(ReconstructionJobState.Complete, completed.Job!.State);
        Assert.Empty(fixture.Provider.StatusOutcomes);
        Assert.Empty(fixture.Provider.ResultOutcomes);
        Assert.Equal(2, fixture.Provider.ResultCalls.Count);
    }

    [Fact]
    public async Task SubmitAsync_ProviderSubmitThrowsUnexpectedException_RecordedAsNonRetryableUnknown()
    {
        var fixture = CreateFixture();
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        fixture.Provider.OnSubmit = _ => throw new ArgumentException("duplicate key");

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.False(submit.Success);
        Assert.NotNull(submit.Failure);
        Assert.False(submit.Failure!.Retryable);
        Assert.Equal("unknown", submit.Failure.Details["disposition"]);
        Assert.True(submit.Failure.Details.ContainsKey("job_id"));
    }

    [Fact]
    public async Task PostprocessAsync_TexturedObjWithoutTaskId_RejectedBeforeBilling()
    {
        var store = new ArtifactStore(NewTempRoot());
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(NewTempRoot(), "ledger.jsonl"));
        var tripo = new FakePostprocessTripoProvider();
        var catalog = ReconstructionModelCatalog.FromJson("""
        {
          "schema_version": 1,
          "models": [
            {
              "model_id": "tripo/convert",
              "provider": "tripo",
              "task": "postprocess_3d",
              "operation_kind": "convert",
              "status": "stable",
              "enabled": true,
              "pipeline_roles": ["postprocess_convert"],
              "input_types": ["model_package"],
              "output_roles": ["model_glb"],
              "preferred_asset_role": "model_glb",
              "fallback_order": ["model_glb"],
              "supports_pbr": true,
              "input": { "mode": "single_image", "source_field": "input" },
              "preprocessing": { "recommended": false, "required": false },
              "options": [
                { "key": "target_format", "label": "Target Format", "kind": "enum", "default": "GLB", "allowed_values": ["GLB"] }
              ]
            }
          ]
        }
        """);
        var downloader = new FakeDownloader();
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            new ReconstructionProviderRegistry(new[]
            {
                new ReconstructionProviderRegistration("tripo", tripo, new FakeSourceImagePublisher(), _ => true, new[] { ".png" }, ModelAssetPublisher: tripo),
            }),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader));
        _managers.Add(manager);

        var objPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelObj, System.Text.Encoding.UTF8.GetBytes("v 0 0 0"), "obj"),
                new BlobInput(ReconstructionFileRoles.MaterialMtl, System.Text.Encoding.UTF8.GetBytes("newmtl m"), "mtl"),
                new BlobInput("texture_base_color", new byte[] { 1, 2, 3 }, "png"),
            },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["provider"] = JsonValue.Create("tripo"),
                ["operation"] = JsonValue.Create(ReconstructionOperationKind.Convert),
            });

        var result = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(objPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("postprocess_source_ineligible", result.Failure!.Code);
        Assert.Empty(ledger.List(10).Jobs);
    }

    [Fact]
    public async Task StatusAsync_RecoverableRetryablePollErrorWithProviderHandle_RecoversToComplete()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(2));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        for (var i = 0; i < 5; i++)
        {
            fixture.Provider.StatusOutcomes.Enqueue(new FailedStatusOutcome(
                new GenerationError(GenerationErrorCode.QuotaExceeded, "429", Retryable: true, ProviderErrorCode: "http_429")));
        }

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Error, 2000);
        var err = fixture.Manager.Status(jobId).Job!;
        Assert.Equal("quota_exceeded", err.Error!.Code);
        Assert.True(err.Error.Retryable);
        Assert.False(string.IsNullOrWhiteSpace(err.ProviderJobId));

        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));
        var recovered = await fixture.Manager.StatusAsync(jobId, CancellationToken.None);
        Assert.True(recovered.Success);
        Assert.Equal(ReconstructionJobState.Complete, recovered.Job!.State);
        Assert.True(recovered.ResultAvailable);
    }

    [Fact]
    public async Task PollActiveJobAsync_RepeatedResultFetchFailures_HitRetryLimitAndDoNotLoopForever()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(2));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        for (var i = 0; i < 6; i++)
        {
            fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));
            fixture.Provider.ResultOutcomes.Enqueue(new FailedResultOutcome(
                new GenerationError(GenerationErrorCode.DependencyUnavailable, "503", Retryable: true, ProviderErrorCode: "http_503")));
        }

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Error, 3000);
        var err = fixture.Manager.Status(jobId).Job!;
        Assert.Equal(ReconstructionJobState.Error, err.State);
        Assert.Equal("provider_unavailable", err.Error!.Code);
        Assert.Equal(1, fixture.Provider.StatusOutcomes.Count);
        Assert.Equal(1, fixture.Provider.ResultOutcomes.Count);
    }

    [Fact]
    public async Task CancelAsync_RepeatedCancelOnTripoJob_PreservesLocalStopOnlyTrue()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var downloader = new FakeDownloader();
        var tripo = new FakePostprocessTripoProvider();
        var catalog = ReconstructionModelCatalog.FromJson("""
        {
          "schema_version": 1,
          "models": [
            {
              "model_id": "tripo/v3.1/image-to-model",
              "provider": "tripo",
              "task": "single_image_to_3d",
              "status": "stable",
              "enabled": true,
              "pipeline_roles": ["single_image_to_3d"],
              "input_types": ["image_url"],
              "output_roles": ["model_glb"],
              "preferred_asset_role": "model_glb",
              "fallback_order": ["model_glb"],
              "supports_pbr": true,
              "input": { "mode": "single_image", "source_field": "input" },
              "preprocessing": { "recommended": false, "required": false }
            }
          ]
        }
        """);
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            new ReconstructionProviderRegistry(new[]
            {
                new ReconstructionProviderRegistration("tripo", tripo, new FakeSourceImagePublisher(), _ => true, new[] { ".png" }, ModelAssetPublisher: tripo),
            }),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader));
        _managers.Add(manager);

        var src = store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var submit = await manager.SubmitAsync(
            new ReconstructionSubmitRequest(src.Id, "image", "tripo/v3.1/image-to-model", Array.Empty<ReconstructionPreprocessingStageRequest>(), new JsonObject(), false),
            CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        var first = await manager.CancelAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Cancelled, first.State);
        Assert.True(first.LocalStopOnly);

        var second = await manager.CancelAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Cancelled, second.State);
        Assert.True(second.LocalStopOnly);
    }

    [Fact]
    public async Task Result_EmbeddedTexturedFbx_DoesNotEmitFalseMissingTextureWarning()
    {
        var fixture = CreateFixture();
        var jobId = Guid.NewGuid();
        byte[] minimalEmbeddedFbx;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write(new byte[] { 0x1A, 0x00 });
            bw.Write(7400u);
            void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
            {
                var start = ms.Position;
                var nb = System.Text.Encoding.ASCII.GetBytes(nodeName);
                using var pm = new MemoryStream();
                using var pb = new BinaryWriter(pm);
                if (props is not null)
                    foreach (var (t, d) in props) { pb.Write((byte)t); pb.Write((uint)d.Length); pb.Write(d); }
                bw.Write(0u);
                bw.Write((uint)(props?.Length ?? 0));
                bw.Write((uint)pm.Length);
                bw.Write((byte)nb.Length);
                bw.Write(nb);
                bw.Write(pm.ToArray());
                if (children is not null) { children((c, p, a) => WriteNode(c, p, a is null ? null : _ => a())); bw.Write(new byte[13]); }
                var end = ms.Position;
                ms.Position = start;
                bw.Write((uint)end);
                ms.Position = end;
            }
            WriteNode("Objects", null, addObj =>
            {
                addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("v0\0\x01Video")) }, () =>
                {
                    WriteNode("Content", new[] { ('R', new byte[] { 0x89, 0x50, 0x4E, 0x47 }) }, null);
                });
            });
            bw.Write(new byte[13]);
            minimalEmbeddedFbx = ms.ToArray();
        }

        var mat = await new ReconstructionPackageMaterializer(fixture.Store, fixture.Downloader).MaterializeAsync(
            jobId,
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            HunyuanModelId,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(minimalEmbeddedFbx), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "textured.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None);
        Assert.True(mat.Success);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Queued(jobId, HunyuanModelId, Guid.NewGuid(), "image", textureExpected: true) with
        {
            State = ReconstructionJobState.Complete,
            Stage = ReconstructionJobStage.Complete,
            ResultArtifactId = mat.Package!.Id,
            ResultAvailable = true,
        });

        var result = fixture.Manager.Result(jobId);
        Assert.True(result.Success);
        Assert.DoesNotContain(result.Warnings, w => w.Code == "result_missing_texture");
    }

    [Fact]
    public async Task StatusAsync_DuringActiveBackoffWindow_DoesNotBurnRetryBudget()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(200));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        for (var i = 0; i < 4; i++)
        {
            fixture.Provider.StatusOutcomes.Enqueue(new FailedStatusOutcome(
                new GenerationError(GenerationErrorCode.QuotaExceeded, "429", Retryable: true, ProviderErrorCode: "http_429")));
        }

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        // Wait for the background worker to consume its first transient failure (creating a ~400ms backoff window)
        await WaitUntil(() => fixture.Provider.StatusOutcomes.Count <= 3, 2000);
        for (var i = 0; i < 6; i++)
        {
            var s = await fixture.Manager.StatusAsync(jobId, CancellationToken.None);
            Assert.Equal(ReconstructionJobState.Running, s.Job!.State);
        }

        // Rapid UI polls during the backoff window must NOT burn through all remaining 3 retries.
        Assert.True(fixture.Provider.StatusOutcomes.Count >= 1);
    }

    [Fact]
    public async Task StatusAsync_RecoverableErrorHitsCompleteThenTransientResultFetchFailure_ResumesBackgroundPollingAndCompletes()
    {
        var fixture = CreateFixture(pollInterval: TimeSpan.FromMilliseconds(2));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        for (var i = 0; i < 5; i++)
        {
            fixture.Provider.StatusOutcomes.Enqueue(new FailedStatusOutcome(
                new GenerationError(GenerationErrorCode.QuotaExceeded, "429", Retryable: true, ProviderErrorCode: "http_429")));
        }

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Error, 2000);

        // Next on-demand poll observes provider Complete, but result fetch transiently fails once;
        // background polling must automatically resume and finish on the next poll.
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));
        fixture.Provider.ResultOutcomes.Enqueue(new FailedResultOutcome(
            new GenerationError(GenerationErrorCode.DependencyUnavailable, "503", Retryable: true, ProviderErrorCode: "http_503")));
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-123")));

        var mid = await fixture.Manager.StatusAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Running, mid.Job!.State);

        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Complete, 2000);
        Assert.Equal(ReconstructionJobState.Complete, fixture.Manager.Status(jobId).Job!.State);
    }

    [Fact]
    public async Task Retryable_MaterializationDownloadFailure_MarksPollRecoverable_AndRecoversWithSingleSubmit()
    {
        var fixture = CreateFixture(TimeSpan.FromMilliseconds(20));
        var src = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        // Model GLB URL is NOT populated yet in FakeDownloader, so download fails with Retryable: true.
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-cdn-503")));

        var submit = await fixture.Manager.SubmitAsync(Request(src.Id), CancellationToken.None);
        Assert.True(submit.Success);
        var jobId = submit.Job!.JobId;

        await WaitUntil(() => fixture.Manager.Status(jobId).Job!.State == ReconstructionJobState.Error, 2000);
        var failed = fixture.Manager.Status(jobId).Job!;
        Assert.NotNull(failed.Error);
        Assert.True(failed.Error!.Retryable);
        Assert.NotNull(failed.Error.Details);
        Assert.Equal(true, failed.Error.Details!["poll_recoverable"]);
        Assert.Single(fixture.Provider.SubmitRequests);

        // Once the CDN recovers, StatusAsync resumes against the existing provider job ID without resubmitting.
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Provider.StatusOutcomes.Enqueue(new ProviderCompleteStatusOutcome(new ProviderJobHandle("req-cdn-503")));

        var resumed = await fixture.Manager.StatusAsync(jobId, CancellationToken.None);
        Assert.Equal(ReconstructionJobState.Complete, resumed.Job!.State);
        Assert.Single(fixture.Provider.SubmitRequests);
    }

    [Fact]
    public async Task Cancel_WhenDeferredCancelSettlesAsLocalStopOnlyDuringWait_PreservesLocalStopOnlyFlag()
    {
        var fixture = CreateFixture();
        fixture.Manager.InFlightCancelWaitForTests = TimeSpan.FromSeconds(5);
        fixture.Provider.SubmitStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.ReleaseSubmit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Provider.CancelOutcome = new LocalStopOnlyOutcome();
        var source = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2 }, "png") });

        var submitTask = fixture.Manager.SubmitAsync(Request(source.Id), CancellationToken.None);
        Assert.Same(fixture.Provider.SubmitStarted.Task, await Task.WhenAny(fixture.Provider.SubmitStarted.Task, Task.Delay(5000)));
        var jobId = Assert.Single(fixture.Ledger.List(10).Jobs).JobId;

        var cancelTask = fixture.Manager.CancelAsync(jobId, CancellationToken.None);
        await WaitUntil(() => fixture.Manager.Status(jobId).Job?.State == ReconstructionJobState.CancellationRequested, 5000);
        fixture.Provider.ReleaseSubmit.TrySetResult(true);

        var cancelResult = await cancelTask;
        await submitTask;

        Assert.Equal(ReconstructionJobState.Cancelled, cancelResult.State);
        Assert.True(cancelResult.LocalStopOnly);
    }

    [Fact]
    public async Task PostprocessAsync_ExternalFbxAndCorruptedManifest_RejectBeforeBilling_AndEmbeddedFbxSucceeds()
    {
        var store = new ArtifactStore(NewTempRoot());
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(NewTempRoot(), "ledger.jsonl"));
        var tripo = new FakePostprocessTripoProvider();
        var catalog = ReconstructionModelCatalog.FromJson("""
        {
          "schema_version": 1,
          "models": [
            {
              "model_id": "tripo/convert",
              "provider": "tripo",
              "task": "postprocess_3d",
              "operation_kind": "convert",
              "status": "stable",
              "enabled": true,
              "pipeline_roles": ["postprocess_convert"],
              "input_types": ["model_package"],
              "output_roles": ["model_glb"],
              "preferred_asset_role": "model_glb",
              "fallback_order": ["model_glb"],
              "supports_pbr": true,
              "input": { "mode": "single_image", "source_field": "input" },
              "preprocessing": { "recommended": false, "required": false },
              "options": [
                { "key": "target_format", "label": "Target Format", "kind": "enum", "default": "GLB", "allowed_values": ["GLB"] }
              ]
            }
          ]
        }
        """);
        var downloader = new FakeDownloader();
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            new ReconstructionProviderRegistry(new[]
            {
                new ReconstructionProviderRegistration("tripo", tripo, new FakeSourceImagePublisher(), _ => true, new[] { ".png" }, ModelAssetPublisher: tripo),
            }),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader));
        _managers.Add(manager);

        static byte[] MakeBinaryFbx(bool embeddedVideo)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write(new byte[] { 0x1A, 0x00 });
            bw.Write(7400u);
            void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
            {
                var start = ms.Position;
                var nb = System.Text.Encoding.ASCII.GetBytes(nodeName);
                using var pm = new MemoryStream();
                using var pb = new BinaryWriter(pm);
                if (props is not null)
                {
                    foreach (var p in props)
                    {
                        pb.Write((byte)p.Type);
                        if (p.Type == 'S' || p.Type == 'R') { pb.Write((uint)p.Data.Length); pb.Write(p.Data); }
                    }
                }
                bw.Write(0u);
                bw.Write((uint)(props?.Length ?? 0));
                bw.Write((uint)pm.Length);
                bw.Write((byte)nb.Length);
                bw.Write(nb);
                bw.Write(pm.ToArray());
                if (children is not null) { children((c, pp, a) => WriteNode(c, pp, a is null ? null : _ => a())); bw.Write(new byte[13]); }
                var end = ms.Position;
                ms.Position = start;
                bw.Write((uint)end);
                ms.Position = end;
            }
            WriteNode("Objects", null, addObj =>
            {
                if (embeddedVideo)
                {
                    addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("v0\0\x01Video")) }, () =>
                        WriteNode("Content", new[] { ('R', new byte[] { 0x89, 0x50, 0x4E, 0x47 }) }, null));
                }
                addObj("Texture", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("t0\0\x01Texture")) }, () =>
                {
                    if (embeddedVideo)
                        WriteNode("Media", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("v0\0\x01Video")) }, null);
                    WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes(embeddedVideo ? "missing_ignored.png" : "sidecar_albedo.png")) }, null);
                });
            });
            bw.Write(new byte[13]);
            return ms.ToArray();
        }

        // 1. Non-self-contained FBX referencing an external texture companion must be rejected before billing.
        var externalFbxPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelFbx, MakeBinaryFbx(embeddedVideo: false), "fbx"),
                new BlobInput("texture_base_color", new byte[] { 1, 2, 3 }, "png"),
            },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["provider"] = JsonValue.Create("tripo"),
                ["operation"] = JsonValue.Create(ReconstructionOperationKind.Convert),
            });

        var rejected = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(externalFbxPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.False(rejected.Success);
        Assert.Equal("postprocess_source_ineligible", rejected.Failure!.Code);
        Assert.Empty(ledger.List(10).Jobs);

        // 2. Corrupted manifest.json on the source package must return postprocess_source_ineligible (no HTTP 500).
        var corruptPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        var corruptDir = store.TryFindFinalizedDir(corruptPkg.Id)!;
        File.WriteAllText(Path.Combine(corruptDir, "manifest.json"), "{not valid json");

        var corruptResult = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(corruptPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.False(corruptResult.Success);
        Assert.Equal("postprocess_source_ineligible", corruptResult.Failure!.Code);

        // 3. Self-contained embedded FBX succeeds.
        var embeddedFbxPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelFbx, MakeBinaryFbx(embeddedVideo: true), "fbx") },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["provider"] = JsonValue.Create("tripo"),
                ["operation"] = JsonValue.Create(ReconstructionOperationKind.Convert),
            });
        var accepted = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(embeddedFbxPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.True(accepted.Success);
    }

    [Fact]
    public async Task SubmitAsync_TripoUpload401_RecordsNonRetryableCredentialFailure()
    {
        var store = new ArtifactStore(NewTempRoot());
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(NewTempRoot(), "ledger.jsonl"));
        var transport = new Reject401TripoTransport();
        var publisher = new Rook.Services.Reconstruction.Tripo.TripoSourceAssetPublisher(transport);
        var tripo = new Rook.Services.Reconstruction.Tripo.TripoReconstructionProvider(transport);
        var catalog = ReconstructionModelCatalog.FromJson("""
        {
          "schema_version": 1,
          "models": [
            {
              "model_id": "tripo/v3.1/image-to-model",
              "provider": "tripo",
              "task": "single_image_to_3d",
              "operation_kind": "image_to_model",
              "status": "stable",
              "enabled": true,
              "pipeline_roles": ["single_image_to_3d"],
              "input_types": ["image_url"],
              "output_roles": ["model_glb"],
              "preferred_asset_role": "model_glb",
              "fallback_order": ["model_glb"],
              "supports_pbr": true,
              "input": { "mode": "single_image", "source_field": "file" },
              "preprocessing": { "recommended": false, "required": false }
            }
          ]
        }
        """);
        var downloader = new FakeDownloader();
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            new ReconstructionProviderRegistry(new[]
            {
                new ReconstructionProviderRegistration("tripo", tripo, publisher, Rook.Services.Reconstruction.Tripo.TripoReconstructionProvider.IsAllowedDownloadUri, new[] { ".png" }),
            }),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader));
        _managers.Add(manager);

        var src = store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await manager.SubmitAsync(
            new ReconstructionSubmitRequest(src.Id, "image", "tripo/v3.1/image-to-model", Array.Empty<ReconstructionPreprocessingStageRequest>(), new JsonObject(), false),
            CancellationToken.None);

        Assert.False(submit.Success);
        Assert.Equal("provider_unavailable", submit.Failure!.Code);
        Assert.False(submit.Failure.Retryable);
        Assert.Contains("API key", submit.Failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("http_401", submit.Failure.Details!["provider_error_code"]);
    }

    [Fact]
    public async Task PostprocessAsync_BrokenGlbAndObjMtllibAndDuplicateKeyManifest_EnforcesConfinement()
    {
        var store = new ArtifactStore(NewTempRoot());
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(NewTempRoot(), "ledger.jsonl"));
        var tripo = new FakePostprocessTripoProvider();
        var catalog = ReconstructionModelCatalog.FromJson("""
        {
          "schema_version": 1,
          "models": [
            {
              "model_id": "tripo/convert",
              "provider": "tripo",
              "task": "postprocess_3d",
              "operation_kind": "convert",
              "status": "stable",
              "enabled": true,
              "pipeline_roles": ["postprocess_convert"],
              "input_types": ["model_package"],
              "output_roles": ["model_glb"],
              "preferred_asset_role": "model_glb",
              "fallback_order": ["model_glb"],
              "supports_pbr": true,
              "input": { "mode": "single_image", "source_field": "input" },
              "preprocessing": { "recommended": false, "required": false },
              "options": [
                { "key": "target_format", "label": "Target Format", "kind": "enum", "default": "GLB", "allowed_values": ["GLB"] }
              ]
            }
          ]
        }
        """);
        var downloader = new FakeDownloader();
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            new ReconstructionProviderRegistry(new[]
            {
                new ReconstructionProviderRegistration("tripo", tripo, new FakeSourceImagePublisher(), _ => true, new[] { ".png" }, ModelAssetPublisher: tripo),
            }),
            new ReconstructionPackageMaterializer(store, downloader),
            new ReconstructionPreprocessMaterializer(store, downloader));
        _managers.Add(manager);

        static byte[] MakeGlbWithJsonOnly(string rawJson)
        {
            var json = System.Text.Encoding.UTF8.GetBytes(rawJson);
            var pad = (4 - (json.Length % 4)) % 4;
            var padded = new byte[json.Length + pad];
            Buffer.BlockCopy(json, 0, padded, 0, json.Length);
            for (var i = json.Length; i < padded.Length; i++) padded[i] = 0x20;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(0x46546C67u);
            bw.Write(2u);
            bw.Write((uint)(20 + padded.Length));
            bw.Write((uint)padded.Length);
            bw.Write(0x4E4F534Au);
            bw.Write(padded);
            return ms.ToArray();
        }

        static byte[] MakeValidEmbeddedFbx()
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write(new byte[] { 0x1A, 0x00 });
            bw.Write(7400u);
            void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
            {
                var start = ms.Position;
                var nb = System.Text.Encoding.ASCII.GetBytes(nodeName);
                using var pm = new MemoryStream();
                using var pb = new BinaryWriter(pm);
                if (props is not null)
                    foreach (var p in props) { pb.Write((byte)p.Type); pb.Write((uint)p.Data.Length); pb.Write(p.Data); }
                bw.Write(0u);
                bw.Write((uint)(props?.Length ?? 0));
                bw.Write((uint)pm.Length);
                bw.Write((byte)nb.Length);
                bw.Write(nb);
                bw.Write(pm.ToArray());
                if (children is not null) { children((c, pp, a) => WriteNode(c, pp, a is null ? null : _ => a())); bw.Write(new byte[13]); }
                var end = ms.Position;
                ms.Position = start;
                bw.Write((uint)end);
                ms.Position = end;
            }
            WriteNode("Objects", null, addObj =>
                addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("v0\0\x01Video")) }, () =>
                    WriteNode("Content", new[] { ('R', new byte[] { 0x89, 0x50, 0x4E, 0x47 }) }, null)));
            bw.Write(new byte[13]);
            return ms.ToArray();
        }

        var brokenGlb = MakeGlbWithJsonOnly("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":36}]}""");

        // 1. GLB declaring embedded buffer without BIN chunk is rejected as sole candidate before billing.
        var glbOnlyPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, brokenGlb, "glb") },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        var brokenGlbRes = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(glbOnlyPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.False(brokenGlbRes.Success);
        Assert.Equal("postprocess_source_ineligible", brokenGlbRes.Failure!.Code);
        Assert.Empty(tripo.PublishedFileNames);

        // 2. Broken GLB + valid embedded FBX falls back to uploading FBX.
        var fallbackPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelGlb, brokenGlb, "glb"),
                new BlobInput(ReconstructionFileRoles.ModelFbx, MakeValidEmbeddedFbx(), "fbx"),
            },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        var fallbackRes = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(fallbackPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.True(fallbackRes.Success);
        Assert.Single(tripo.PublishedFileNames);
        Assert.EndsWith(".fbx", tripo.PublishedFileNames[0], StringComparison.OrdinalIgnoreCase);

        // 3. Standalone OBJ referencing missing mtllib is rejected before billing; geometry-only OBJ succeeds.
        var objMissingMtlPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelObj, System.Text.Encoding.UTF8.GetBytes("mtllib mesh.mtl\nv 0 0 0\n"), "obj") },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        var objRejected = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(objMissingMtlPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.False(objRejected.Success);
        Assert.Equal("postprocess_source_ineligible", objRejected.Failure!.Code);

        var objCleanPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelObj, System.Text.Encoding.UTF8.GetBytes("v 0 0 0\n"), "obj") },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        var objAccepted = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(objCleanPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.True(objAccepted.Success);

        // 4. Duplicate JSON key in manifest.json triggers ArgumentException -> postprocess_source_ineligible.
        var dupKeyPkg = store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") },
            metadata: new Dictionary<string, JsonNode?> { ["provider"] = JsonValue.Create("tripo") });
        File.WriteAllText(
            Path.Combine(store.TryFindFinalizedDir(dupKeyPkg.Id)!, "manifest.json"),
            """{"schema_version":1,"schema_version":1,"id":"00000000-0000-0000-0000-000000000001"}""");
        var dupRes = await manager.PostprocessAsync(
            new ReconstructionPostprocessRequest(dupKeyPkg.Id, ReconstructionOperationKind.Convert, "tripo/convert", new JsonObject { ["target_format"] = "GLB" }),
            CancellationToken.None);
        Assert.False(dupRes.Success);
        Assert.Equal("postprocess_source_ineligible", dupRes.Failure!.Code);
    }

    private sealed class Reject401TripoTransport : Rook.Services.Reconstruction.Tripo.ITripoTransport
    {
        public Task<Rook.Services.Reconstruction.Tripo.TripoHttpResponse> PostJsonAsync(string relativePath, string bodyJson, CancellationToken ct)
            => throw new InvalidOperationException("Submit should not run after upload 401.");
        public Task<Rook.Services.Reconstruction.Tripo.TripoHttpResponse> GetAsync(string relativePath, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<Rook.Services.Reconstruction.Tripo.TripoHttpResponse> UploadFileAsync(byte[] bytes, string mimeType, string fileName, CancellationToken ct)
            => Task.FromResult(new Rook.Services.Reconstruction.Tripo.TripoHttpResponse(401, "{\"code\":2,\"message\":\"unauthorized\"}", new Dictionary<string, IReadOnlyList<string>>()));
        public Task<Rook.Services.Reconstruction.Tripo.TripoHttpResponse> UploadFileFromPathAsync(string localPath, string mimeType, string fileName, CancellationToken ct)
            => UploadFileAsync(Array.Empty<byte>(), mimeType, fileName, ct);
    }

    private sealed class FakePostprocessTripoProvider : IReconstructionProvider, IReconstructionModelAssetPublisher
    {
        public List<string> PublishedFileNames { get; } = new();
        public Task<ProviderSubmitOutcome> SubmitAsync(ReconstructionProviderSubmitRequest request, CancellationToken cancellationToken)
            => Task.FromResult<ProviderSubmitOutcome>(new QueuedSubmitOutcome(new ProviderJobHandle("tripo-1")));
        public Task<ProviderStatusOutcome> GetStatusAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderStatusOutcome>(new InFlightStatusOutcome(GenerationLifecycleState.Running, null));
        public Task<ProviderResultOutcome> FetchResultAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderResultOutcome>(new FailedResultOutcome(new GenerationError(GenerationErrorCode.ExecutionFailed, "unused", false)));
        public Task<ProviderCancelOutcome> CancelAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderCancelOutcome>(new LocalStopOnlyOutcome());
        public Task<PublishedSourceAsset> PublishModelAsync(string localPath, string mimeType, string fileName, CancellationToken ct)
        {
            PublishedFileNames.Add(fileName);
            return Task.FromResult(new PublishedSourceAsset("tripo_file_token", null, "tok", "glb"));
        }
    }

    private static readonly byte[] MinimalValidGlbBytes = BuildMinimalGlbBytes();

    private static byte[] BuildMinimalGlbBytes()
    {
        var json = System.Text.Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"}}");
        var pad = (4 - (json.Length % 4)) % 4;
        var padded = new byte[json.Length + pad];
        Buffer.BlockCopy(json, 0, padded, 0, json.Length);
        for (var i = json.Length; i < padded.Length; i++) padded[i] = 0x20;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x46546C67u);
        bw.Write(2u);
        bw.Write((uint)(20 + padded.Length));
        bw.Write((uint)padded.Length);
        bw.Write(0x4E4F534Au);
        bw.Write(padded);
        return ms.ToArray();
    }

    private static ReconstructionSubmitRequest Request(Guid sourceId)
        => new(
            SourceArtifactId: sourceId,
            SourceRole: "image",
            ModelId: HunyuanModelId,
            PreprocessingChain: Array.Empty<ReconstructionPreprocessingStageRequest>(),
            Options: JsonNode.Parse(@"{""enable_pbr"":true,""enable_geometry"":false}")!.AsObject(),
            EstimateRequested: false);

    private sealed record Fixture(
        ArtifactStore Store,
        JsonlReconstructionJobLedger Ledger,
        FakeReconstructionProvider Provider,
        FakeDownloader Downloader,
        FakeSourceImagePublisher Publisher,
        ReconstructionJobManager Manager);

    private sealed class FakeReconstructionProvider : IReconstructionProvider
    {
        private int _resultCallCount;

        public List<ReconstructionProviderSubmitRequest> SubmitRequests { get; } = new();
        public Queue<bool> StatusComplete { get; } = new();   // true → ProviderComplete, else InFlight
        public Queue<ProviderStatusOutcome> StatusOutcomes { get; } = new();
        public Queue<ProviderResultOutcome> ResultOutcomes { get; } = new();
        public Func<ReconstructionProviderSubmitRequest, ProviderSubmitOutcome>? OnSubmit { get; set; }
        public bool FixedStatusComplete { get; set; }
        public List<string> CancelCalls { get; } = new();
        public List<string> ResultCalls { get; } = new();
        public int ResultCallCount => _resultCallCount;
        public ProviderSubmitOutcome? SubmitOutcome { get; set; }
        public ProviderCancelOutcome? CancelOutcome { get; set; }
        public TaskCompletionSource<bool>? SubmitStarted { get; set; }
        public TaskCompletionSource<bool>? ReleaseSubmit { get; set; }
        public TaskCompletionSource<bool>? CancelStarted { get; set; }
        public TaskCompletionSource<bool>? ReleaseCancel { get; set; }
        public TaskCompletionSource<bool>? ResultStarted { get; set; }
        public TaskCompletionSource<bool>? ReleaseResult { get; set; }
        // Block GetStatus on the cancellation token (never completes on its own); used to prove the
        // background loop observes shutdown cancellation promptly.
        public bool BlockStatusUntilCancelled { get; set; }
        public volatile bool StatusCallStarted;
        public JsonNode ResultJson { get; set; } =
            JsonNode.Parse(@"{""model_urls"":{""glb"":{""url"":""https://example.test/model.glb""}}}")!;

        public async Task<ProviderSubmitOutcome> SubmitAsync(
            ReconstructionProviderSubmitRequest request,
            CancellationToken cancellationToken)
        {
            SubmitRequests.Add(request);
            SubmitStarted?.TrySetResult(true);
            if (ReleaseSubmit is not null)
                await ReleaseSubmit.Task.ConfigureAwait(false);
            if (OnSubmit is not null)
                return OnSubmit(request);
            return SubmitOutcome ?? new QueuedSubmitOutcome(new ProviderJobHandle(
                "req-123",
                statusUrl: new Uri("https://queue.fal.run/status/req-123"),
                responseUrl: new Uri("https://queue.fal.run/response/req-123"),
                cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"),
                cancelHttpMethod: "PUT"));
        }

        public async Task<ProviderStatusOutcome> GetStatusAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
        {
            if (BlockStatusUntilCancelled)
            {
                StatusCallStarted = true;
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }

            var complete = FixedStatusComplete || (StatusComplete.Count > 0 && StatusComplete.Dequeue());
            if (StatusOutcomes.Count > 0)
                return StatusOutcomes.Dequeue();
            return complete
                ? new ProviderCompleteStatusOutcome(handle)
                : new InFlightStatusOutcome(GenerationLifecycleState.Running, null);
        }

        public async Task<ProviderResultOutcome> FetchResultAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _resultCallCount);
            lock (ResultCalls)
            {
                ResultCalls.Add(handle.ProviderJobId);
            }

            ResultStarted?.TrySetResult(true);
            if (ReleaseResult is not null)
                await ReleaseResult.Task.ConfigureAwait(false);
            if (ResultOutcomes.Count > 0)
                return ResultOutcomes.Dequeue();
            return new SuccessResultOutcome(FalReconstructionResultMapper.ToEnvelope(ResultJson));
        }

        public async Task<ProviderCancelOutcome> CancelAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
        {
            CancelCalls.Add(handle.ProviderJobId);
            CancelStarted?.TrySetResult(true);
            if (ReleaseCancel is not null)
                await ReleaseCancel.Task.ConfigureAwait(false);
            return CancelOutcome ?? new CanceledOutcome();
        }
    }

    private sealed class FakeDownloader : IReconstructionRemoteAssetDownloader
    {
        private int _downloadCount;

        public Dictionary<string, byte[]> Files { get; } = new();
        public int DownloadCount => _downloadCount;

        public Task<ReconstructionFileDownloadResult> DownloadToFileAsync(
            Uri url,
            string providerId,
            string role,
            string destinationPath,
            long remainingPackageBudgetBytes,
            CancellationToken ct)
        {
            Interlocked.Increment(ref _downloadCount);
            if (Files.TryGetValue(url.ToString(), out var bytes))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                File.WriteAllBytes(destinationPath, bytes);
                return Task.FromResult(new ReconstructionFileDownloadResult(true, destinationPath, bytes.Length, "application/octet-stream", null));
            }
            return Task.FromResult(new ReconstructionFileDownloadResult(
                false,
                null,
                0,
                null,
                new GenerationError(GenerationErrorCode.DependencyUnavailable, $"missing {url}", Retryable: true)));
        }

        public Task<ReconstructionDownloadResult> DownloadBytesAsync(Uri url, string providerId, string role, CancellationToken ct)
        {
            Interlocked.Increment(ref _downloadCount);
            if (Files.TryGetValue(url.ToString(), out var bytes))
                return Task.FromResult(new ReconstructionDownloadResult(true, bytes, "application/octet-stream", null));
            return Task.FromResult(new ReconstructionDownloadResult(
                false,
                null,
                null,
                new GenerationError(GenerationErrorCode.DependencyUnavailable, $"missing {url}", Retryable: true)));
        }
    }

    private static Dictionary<string, IReadOnlyList<string>> EmptyHeaders()
        => new();

    // Minimal IFalTransport so the real FalReconstructionProvider can be exercised end-to-end against
    // scripted HTTP responses (used by the GenerationError -> ReconstructionFailure boundary test).
    private sealed class FakeFalTransport : IFalTransport
    {
        public Queue<FalHttpResponse> Posts { get; } = new();
        public Queue<FalHttpResponse> Gets { get; } = new();
        public Queue<FalHttpResponse> Sends { get; } = new();
        // When set, the call throws a raw transport fault (socket/timeout) — the kind FalApiClient's
        // JSON path does not wrap, exercising the provider's typed-failure conversion end-to-end.
        public Exception? PostException { get; set; }
        public Exception? GetException { get; set; }
        public Exception? SendException { get; set; }

        public Action? OnPost { get; set; }
        public Task<FalHttpResponse> PostJsonAsync(Uri url, string bodyJson, CancellationToken ct)
        {
            OnPost?.Invoke();
            ct.ThrowIfCancellationRequested();
            return PostException is not null ? throw PostException : Task.FromResult(Posts.Dequeue());
        }

        public Task<FalHttpResponse> GetAsync(Uri url, CancellationToken ct)
            => GetException is not null ? throw GetException : Task.FromResult(Gets.Dequeue());

        public Task<FalHttpResponse> SendAsync(HttpMethod method, Uri url, string? bodyJson, CancellationToken ct)
            => SendException is not null ? throw SendException : Task.FromResult(Sends.Dequeue());
    }

    private sealed class NullSecretStore : IGenerationSecretStore
    {
        public string? GetSecret(string secretKey) => null;
        public void SetSecret(string secretKey, string value) { }
        public void RemoveSecret(string secretKey) { }
        public bool HasSecret(string secretKey) => false;
        public string? GetPreview(string secretKey) => null;
    }

    private sealed class FakeSourceImagePublisher : IReconstructionSourceImagePublisher
    {
        public List<(byte[] Bytes, string Mime, string FileName)> Published { get; } = new();
        public bool ThrowOnPublish { get; set; }
        public bool ThrowFalApiException { get; set; }
        public TaskCompletionSource<bool>? UploadStarted { get; set; }
        public bool WaitUntilCancelled { get; set; }

        public async Task<PublishedSourceAsset> PublishAsync(
            byte[] bytes,
            string mimeType,
            string fileName,
            CancellationToken ct)
        {
            UploadStarted?.TrySetResult(true);
            if (WaitUntilCancelled)
                await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            if (ThrowFalApiException)
                throw new FalApiException("fal CDN upload failed");
            if (ThrowOnPublish)
                throw new InvalidOperationException("publisher failed");

            Published.Add((bytes, mimeType, fileName));
            return new PublishedSourceAsset("url", new Uri("https://rook.local/source.png"), null, "png");
        }
    }

    private const string CatalogJson = """
    {
      "schema_version": 1,
      "models": [
        {
          "model_id": "fal-ai/meshy/v6/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "experimental",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb"],
          "supports_pbr": true,
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/meshy/v6/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/birefnet/v2",
          "provider": "fal",
          "task": "remove_background",
          "status": "experimental",
          "enabled": true,
          "pipeline_roles": ["preprocess_remove_background"],
          "input_types": ["image_url"],
          "output_roles": ["image", "mask"],
          "preferred_asset_role": "image",
          "fallback_order": ["image"],
          "supports_pbr": false,
          "input": {"mode": "single_image", "source_field": "image_url"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/birefnet/v2/api"
        },
        {
          "model_id": "fal-ai/non-pbr/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "stable",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_obj", "material_mtl", "texture"],
          "preferred_asset_role": "model_obj",
          "fallback_order": ["model_obj"],
          "supports_pbr": false,
          "default_texture_expected": true,
          "input": {"mode": "single_image", "source_field": "input_image_url"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/non-pbr/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "stable",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb", "model_obj", "material_mtl", "texture", "thumbnail"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb", "model_obj"],
          "supports_pbr": true,
          "default_texture_expected": true,
          "input": {"mode": "single_image", "source_field": "input_image_url"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d",
          "provider": "fal",
          "task": "multi_view_to_3d",
          "status": "stable",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb", "model_obj", "material_mtl", "model_fbx", "model_usdz", "texture", "thumbnail"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb", "model_obj"],
          "supports_pbr": true,
          "default_texture_expected": true,
          "input": {
            "mode": "multi_view_labeled",
            "source_field": "input_image_url",
            "view_slots": [
              { "role": "front",       "field": "input_image_url",       "required": true  },
              { "role": "back",        "field": "back_image_url",        "required": false },
              { "role": "left",        "field": "left_image_url",        "required": false },
              { "role": "right",       "field": "right_image_url",       "required": false },
              { "role": "top",         "field": "top_image_url",         "required": false },
              { "role": "bottom",      "field": "bottom_image_url",      "required": false },
              { "role": "left_front",  "field": "left_front_image_url",  "required": false },
              { "role": "right_front", "field": "right_front_image_url", "required": false }
            ]
          },
          "options": [
            { "key": "generate_type", "label": "Generate Type", "kind": "enum",
              "default": "Normal", "allowed_values": ["Normal", "Geometry"] },
            { "key": "enable_pbr", "label": "Enable PBR", "kind": "boolean",
              "default": false, "ignored_when": { "key": "generate_type", "equals": "Geometry" } },
            { "key": "face_count", "label": "Face Count", "kind": "integer",
              "default": 500000, "min": 40000, "max": 1500000, "step": 10000 }
          ],
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/hunyuan-3d/v3.1/pro/image-to-3d/api"
        }
      ]
    }
    """;
}
