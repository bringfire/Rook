using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class UpstreamCascadePlannerTests
    {
        private sealed class FakeExecutableNode : IRookExecutableNode
        {
            private readonly List<CascadeCancellationHandle> _attachedHandles = new();

            public Guid NodeId { get; } = Guid.NewGuid();
            public string DisplayName { get; init; } = "node";
            public bool IsFrozen { get; init; }
            public bool IsDisposed { get; set; }
            public bool HasValidationError { get; init; }
            public bool HasStaleOrUncachedWork { get; init; } = true;
            public int PendingUncachedItemCount { get; init; } = 1;
            public decimal? EstimatedPendingCostUsd { get; init; }
            public int UnknownCostItemCount { get; init; }
            public bool IsPaidGenerationNode { get; init; }
            public List<IRookExecutableNode> Upstream { get; } = new();
            public List<string> PendingHashes { get; } = new();
            public string? CurrentFailureSignature { get; set; }
            public List<string>? ExecutionLog { get; init; }
            public Func<CancellationToken, Task>? ExecuteOverrideAsync { get; init; }
            public Guid? SimulatedActiveJobId { get; set; }
            public string? FailedMessage { get; private set; }
            public string? FailedSignature { get; private set; }
            public bool CancelledNotified { get; private set; }
            public bool CompletedNotified { get; private set; }
            public int AttachedHandleCount => _attachedHandles.Count;

            public IReadOnlyCollection<string>? ConsumedHashes { get; set; }
            public IReadOnlyCollection<string> PendingOutputRecipeHashes => PendingHashes;
            public IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null) => ConsumedHashes;
            public string? CaptureFailureSignature() => CurrentFailureSignature;
            public IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies() => Upstream;
            public Guid? GetActiveJobIdSnapshot() => SimulatedActiveJobId;

            public void AttachCascadeHandle(CascadeCancellationHandle handle)
            {
                if (!_attachedHandles.Contains(handle))
                    _attachedHandles.Add(handle);
            }

            public void DetachCascadeHandle(CascadeCancellationHandle handle)
                => _attachedHandles.Remove(handle);

            public Task ExecuteNodeAsync(CancellationToken ct)
            {
                if (ExecuteOverrideAsync != null)
                    return ExecuteOverrideAsync(ct);

                ExecutionLog?.Add(DisplayName);
                return Task.CompletedTask;
            }

            public void NotifyCascadeStepCompleted() => CompletedNotified = true;
            public void NotifyCascadeStepFailed(string? failureSignature, string errorMessage)
            {
                FailedSignature = failureSignature;
                FailedMessage = errorMessage;
            }
            public void NotifyCascadeStepCancelled() => CancelledNotified = true;
        }

        [Fact]
        public async Task BuildAndExecutePlan_OrdersUpstreamBeforeTarget_AndSkipsCachedAndFrozenSubgraphs()
        {
            var log = new List<string>();
            var staleAncestorBehindFrozen = new FakeExecutableNode { DisplayName = "ancestor-behind-frozen", HasStaleOrUncachedWork = true, PendingUncachedItemCount = 2, EstimatedPendingCostUsd = 0.50m, ExecutionLog = log };
            var cachedVp = new FakeExecutableNode { DisplayName = "vp-cached", HasStaleOrUncachedWork = false, ExecutionLog = log };
            var frozenMask = new FakeExecutableNode { DisplayName = "mask-frozen", IsFrozen = true, HasStaleOrUncachedWork = true, ExecutionLog = log };
            frozenMask.Upstream.Add(staleAncestorBehindFrozen);

            var staleMask = new FakeExecutableNode { DisplayName = "mask-stale", HasStaleOrUncachedWork = true, PendingUncachedItemCount = 1, EstimatedPendingCostUsd = 0m, UnknownCostItemCount = 1, ExecutionLog = log };
            var imgNode = new FakeExecutableNode { DisplayName = "image-gen", HasStaleOrUncachedWork = true, PendingUncachedItemCount = 2, EstimatedPendingCostUsd = 0.04m, ExecutionLog = log };
            var vidNode = new FakeExecutableNode { DisplayName = "video-gen", HasStaleOrUncachedWork = true, PendingUncachedItemCount = 1, EstimatedPendingCostUsd = 0.20m, ExecutionLog = log };

            imgNode.Upstream.Add(cachedVp);
            imgNode.Upstream.Add(frozenMask);
            imgNode.Upstream.Add(staleMask);
            vidNode.Upstream.Add(imgNode);

            var plan = UpstreamCascadePlanner.BuildPlan(vidNode);

            Assert.Equal(3, plan.ExecutionOrder.Count);
            Assert.Equal(4, plan.TotalUncachedItems);
            Assert.Equal(0.24m, plan.TotalEstimatedCostUsd);
            Assert.Equal(1, plan.TotalUnknownCostItems);
            Assert.False(plan.RequiresBatchConfirmation());

            using var handle = new CascadeCancellationHandle();
            await UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null, cascadeHandle: handle);
            Assert.Equal(new[] { "mask-stale", "image-gen", "video-gen" }, log);
        }

        [Fact]
        public void BuildPlan_SkipsUpstreamTraversal_WhenTargetHasValidationError()
        {
            var log = new List<string>();
            var paidUpstream = new FakeExecutableNode { DisplayName = "paid-upstream", HasStaleOrUncachedWork = true, PendingUncachedItemCount = 2, EstimatedPendingCostUsd = 0.50m, ExecutionLog = log };
            var invalidTarget = new FakeExecutableNode { DisplayName = "invalid-target", HasValidationError = true, HasStaleOrUncachedWork = true, ExecutionLog = log };
            invalidTarget.Upstream.Add(paidUpstream);

            var plan = UpstreamCascadePlanner.BuildPlan(invalidTarget);
            Assert.Empty(plan.Steps);
            Assert.Equal(0, plan.TotalUncachedItems);
        }

        [Fact]
        public void CascadeCancellationHandle_ReturnsActiveUpstreamProducerForCancel()
        {
            var producer = new FakeExecutableNode { DisplayName = "upstream-producer" };
            using var handle = new CascadeCancellationHandle();
            handle.SetActiveStep(producer);

            var (active, _) = handle.CancelAndSnapshot();
            Assert.Same(producer, active);
            Assert.True(handle.IsCancellationRequested);
        }

        [Fact]
        public async Task BatchGuard_CancelsWhenUncachedItemsExceedThresholdAndDeclined()
        {
            var node = new FakeExecutableNode
            {
                DisplayName = "batch-image",
                PendingUncachedItemCount = 6,
                EstimatedPendingCostUsd = 0.12m,
            };

            var plan = UpstreamCascadePlanner.BuildPlan(node);
            Assert.True(plan.RequiresBatchConfirmation());

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: _ => false));
        }

        [Fact]
        public async Task BatchGuard_AllowsUpTo20FreeLocalItemsWithoutPrompt_AndGuardsPaidOrOver20()
        {
            // 5 free local items across 3 nodes (matches multi-pass RookView -> Composite -> ContactSheet): no prompt
            var localView = new FakeExecutableNode { DisplayName = "view", PendingUncachedItemCount = 3 };
            var localComp = new FakeExecutableNode { DisplayName = "comp", PendingUncachedItemCount = 1 };
            localComp.Upstream.Add(localView);
            var localSheet = new FakeExecutableNode { DisplayName = "sheet", PendingUncachedItemCount = 1 };
            localSheet.Upstream.Add(localComp);

            var localPlan5 = UpstreamCascadePlanner.BuildPlan(localSheet);
            Assert.Equal(5, localPlan5.TotalUncachedItems);
            Assert.Equal(0, localPlan5.TotalPaidUncachedItems);
            Assert.False(localPlan5.RequiresBatchConfirmation());
            await UpstreamCascadePlanner.ExecutePlanAsync(localPlan5, confirmBatch: null);

            // 20 local items allowed; 21 local items triggers batch guard
            var local20 = new FakeExecutableNode { DisplayName = "local20", PendingUncachedItemCount = 20 };
            Assert.False(UpstreamCascadePlanner.BuildPlan(local20).RequiresBatchConfirmation());

            var local21 = new FakeExecutableNode { DisplayName = "local21", PendingUncachedItemCount = 21 };
            var localPlan21 = UpstreamCascadePlanner.BuildPlan(local21);
            Assert.True(localPlan21.RequiresBatchConfirmation());
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                UpstreamCascadePlanner.ExecutePlanAsync(localPlan21, confirmBatch: _ => false));

            // Paid generation node with 5 items requires confirmation even before cost estimate arrives
            var paidUnestimated = new FakeExecutableNode { DisplayName = "paid5", PendingUncachedItemCount = 5, IsPaidGenerationNode = true };
            var paidPlan5 = UpstreamCascadePlanner.BuildPlan(paidUnestimated);
            Assert.Equal(5, paidPlan5.TotalPaidUncachedItems);
            Assert.True(paidPlan5.RequiresBatchConfirmation());

            // Mixed cascade: 4 paid + 4 local = 8 total -> no confirmation; 5 paid + 2 local = 7 total -> confirmation
            var paid4 = new FakeExecutableNode { DisplayName = "paid4", PendingUncachedItemCount = 4, IsPaidGenerationNode = true };
            var local4 = new FakeExecutableNode { DisplayName = "local4", PendingUncachedItemCount = 4 };
            local4.Upstream.Add(paid4);
            Assert.False(UpstreamCascadePlanner.BuildPlan(local4).RequiresBatchConfirmation());

            var paid5 = new FakeExecutableNode { DisplayName = "paid5mix", PendingUncachedItemCount = 5, IsPaidGenerationNode = true };
            var local2 = new FakeExecutableNode { DisplayName = "local2", PendingUncachedItemCount = 2 };
            local2.Upstream.Add(paid5);
            Assert.True(UpstreamCascadePlanner.BuildPlan(local2).RequiresBatchConfirmation());
        }

        [Fact]
        public void BuildPlan_ThrowsWhenUpstreamHasValidationError()
        {
            var invalidUpstream = new FakeExecutableNode { DisplayName = "invalid-upstream", HasValidationError = true, HasStaleOrUncachedWork = true };
            var downstreamTarget = new FakeExecutableNode { DisplayName = "downstream-target", HasStaleOrUncachedWork = true };
            downstreamTarget.Upstream.Add(invalidUpstream);

            Assert.Throws<InvalidOperationException>(() => UpstreamCascadePlanner.BuildPlan(downstreamTarget));
        }

        [Fact]
        public void CascadeCancellationHandle_CancelAndSnapshotCapturesJobIdAtomically()
        {
            var producer = new FakeExecutableNode { DisplayName = "producer" };
            var jobId = Guid.NewGuid();
            using var handle = new CascadeCancellationHandle();
            handle.SetActiveStep(producer);
            handle.SetActiveJob(producer, jobId);

            var (node, capturedJobId) = handle.CancelAndSnapshot();
            Assert.Same(producer, node);
            Assert.Equal(jobId, capturedJobId);
            Assert.True(handle.IsCancellationRequested);
        }

        [Fact]
        public void VideoValidateModelCapabilities_EnforcesVeo31AndPixverseConstraints()
        {
            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-generate-preview", "i2v", 6, "1080p", "16:9", 0, "animate", out var veoErr));
            Assert.Contains("Duration = 8", veoErr);

            Assert.True(VideoModelCapabilities.Validate(
                "veo-3.1-generate-preview", "i2v", 8, "1080p", "16:9", 1, "", out _));

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/pixverse/v6", "i2v", 5, "720p", "16:9", 0, "animate", out var pixErr));
            Assert.Contains("t2v", pixErr, StringComparison.OrdinalIgnoreCase);

            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "4k", "16:9", 0, "animate", out var lite4kErr));
            Assert.Contains("720p or 1080p", lite4kErr);

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/veo3.1/lite", "i2v", 8, "4k", "16:9", 0, "animate", out var falLite4kErr));
            Assert.Contains("720p or 1080p", falLite4kErr);

            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "1080p", "16:9", 1, "animate", out var liteRefErr));
            Assert.Contains("Reference frames", liteRefErr);

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/veo3.1/fast", "i2v", 4, "720p", "16:9", 0, "", out var emptyFalErr));
            Assert.Contains("Prompt", emptyFalErr);

            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-generate-preview", "t2v", 4, "720p", "16:9", 0, "   ", out var emptyT2vErr));
            Assert.Contains("Prompt", emptyT2vErr);

            Assert.True(VideoModelCapabilities.Validate(
                "fal-ai/veo3.1/lite", "i2v", 4, "720p", "16:9", 0, "animate", out _));
            Assert.True(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "1080p", "16:9", 0, "animate", out _));

            Assert.True(VideoModelCapabilities.IsSupportedFrameRole(null));
            Assert.True(VideoModelCapabilities.IsSupportedFrameRole("image"));
            Assert.True(VideoModelCapabilities.IsSupportedFrameRole("start_frame"));
            Assert.True(VideoModelCapabilities.IsSupportedFrameRole("end_frame"));
            Assert.False(VideoModelCapabilities.IsSupportedFrameRole("poster"));
            Assert.False(VideoModelCapabilities.IsSupportedFrameRole("video"));
        }

        [Fact]
        public async Task ExecutePlanAsync_DetectsDeletedQueuedNodeBeforeExecution_AndAttachesHandlesUpfront()
        {
            var log = new List<string>();
            FakeExecutableNode step2 = new()
            {
                DisplayName = "step2-queued",
                ExecutionLog = log,
            };
            var step1 = new FakeExecutableNode
            {
                DisplayName = "step1-running",
                ExecuteOverrideAsync = _ =>
                {
                    Assert.Equal(1, step2.AttachedHandleCount);
                    step2.IsDisposed = true;
                    return Task.CompletedTask;
                }
            };
            step2.Upstream.Add(step1);

            var plan = UpstreamCascadePlanner.BuildPlan(step2);
            using var handle = new CascadeCancellationHandle();

            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null, cascadeHandle: handle));

            Assert.Empty(log);
            Assert.True(step1.CompletedNotified);
            Assert.Equal(0, step2.AttachedHandleCount);
        }

        [Fact]
        public async Task MediaNodeRuntimeState_ClearingThumbnail_DisposesOldBitmapAndNotifiesUi()
        {
            var tmpPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_thumb_test_{Guid.NewGuid():N}.png");
            try
            {
                using (var bmp = new System.Drawing.Bitmap(4, 4))
                {
                    bmp.Save(tmpPng, System.Drawing.Imaging.ImageFormat.Png);
                }

                using var state = new MediaNodeRuntimeState();
                var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                state.EnsureThumbnailLoadedAsync(tmpPng, a => a(), () => loaded.TrySetResult(true));

                Assert.True(await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.NotNull(state.GetThumbnailForUiThread());

                int clearedCalls = 0;
                state.EnsureThumbnailLoadedAsync(null, a => a(), () => clearedCalls++);

                Assert.Null(state.GetThumbnailForUiThread());
                Assert.Equal(1, clearedCalls);
            }
            finally
            {
                try { System.IO.File.Delete(tmpPng); } catch { }
            }
        }

        [Fact]
        public async Task ExecutePlanAsync_NotifiesFailedStep_AndSkipsDownstream()
        {
            var log = new List<string>();
            var step1 = new FakeExecutableNode
            {
                DisplayName = "step1-fail",
                ExecuteOverrideAsync = _ => throw new InvalidOperationException("provider 400"),
            };
            var step2 = new FakeExecutableNode
            {
                DisplayName = "step2-downstream",
                ExecutionLog = log,
            };
            step2.Upstream.Add(step1);

            var plan = UpstreamCascadePlanner.BuildPlan(step2);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null));

            Assert.Equal("provider 400", step1.FailedMessage);
            Assert.False(step1.CompletedNotified);
            Assert.Empty(log);
        }

        [Fact]
        public void CascadeCancellationHandle_DoesNotLeakOtherCascadeActiveJobId()
        {
            var sharedNode = new FakeExecutableNode
            {
                DisplayName = "shared",
                SimulatedActiveJobId = Guid.NewGuid(),
            };
            using var handleA = new CascadeCancellationHandle();
            handleA.SetActiveStep(sharedNode);

            // Handle A has not submitted a job yet even though sharedNode holds a different job ID.
            var (_, jobId) = handleA.CancelAndSnapshot();
            Assert.Null(jobId);
        }

        [Fact]
        public void CascadeCancellationHandle_SetActiveJobAndCheckCancelled_DetectsMidPostCancel()
        {
            var node = new FakeExecutableNode { DisplayName = "img-gen" };
            var jobId = Guid.NewGuid();
            using var handle = new CascadeCancellationHandle();
            handle.SetActiveStep(node);

            var (_, beforePostJobId) = handle.CancelAndSnapshot();
            Assert.Null(beforePostJobId);

            // Late HTTP submit response arrives after CancelAndSnapshot().
            Assert.True(handle.SetActiveJobAndCheckCancelled(node, jobId));
        }

        [Fact]
        public void FilterDependenciesByConsumedHashes_ExcludesInactiveStreamFilterBranches()
        {
            var activeProducer = new FakeExecutableNode { DisplayName = "active-branch" };
            activeProducer.PendingHashes.Add("hash-active");
            var unusedProducer = new FakeExecutableNode { DisplayName = "unused-branch", HasValidationError = true };
            unusedProducer.PendingHashes.Add("hash-unused");

            var filtered = UpstreamCascadePlanner.FilterDependenciesByConsumedHashes(
                new IRookExecutableNode[] { activeProducer, unusedProducer },
                new[] { "hash-active" });

            var kept = Assert.Single(filtered);
            Assert.Same(activeProducer, kept);

            var noneConsumed = UpstreamCascadePlanner.FilterDependenciesByConsumedHashes(
                new IRookExecutableNode[] { activeProducer, unusedProducer },
                Array.Empty<string>());
            Assert.Empty(noneConsumed);
        }

        [Fact]
        public async Task ExecutePlanAsync_UsesCapturedFailureSignature_WhenPromptEditedMidRun()
        {
            var gatedNode = new FakeExecutableNode
            {
                DisplayName = "img-gen-run",
                CurrentFailureSignature = "sig-prompt-A",
                ExecuteOverrideAsync = _ => throw new InvalidOperationException("provider failed"),
            };

            var plan = UpstreamCascadePlanner.BuildPlan(gatedNode);
            // Simulate user editing prompt from A -> B while running before failure lands.
            gatedNode.CurrentFailureSignature = "sig-prompt-B";

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null));

            Assert.Equal("sig-prompt-A", gatedNode.FailedSignature);
            Assert.Equal("provider failed", gatedNode.FailedMessage);
        }

        [Fact]
        public async Task MediaNodeRuntimeState_RapidPagingSamePath_InvalidatesQueuedSlowLoad()
        {
            var tmpA = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_thumb_a_{Guid.NewGuid():N}.png");
            var tmpB = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_thumb_b_{Guid.NewGuid():N}.png");
            try
            {
                using (var bmp = new System.Drawing.Bitmap(4, 4))
                    bmp.Save(tmpA, System.Drawing.Imaging.ImageFormat.Png);
                using (var bmp = new System.Drawing.Bitmap(8, 8))
                    bmp.Save(tmpB, System.Drawing.Imaging.ImageFormat.Png);

                using var state = new MediaNodeRuntimeState();
                var loadedA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                state.EnsureThumbnailLoadedAsync(tmpA, a => a(), () => loadedA.TrySetResult(true));
                Assert.True(await loadedA.Task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(4, state.GetThumbnailForUiThread()!.Width);

                // Defer B's UI callback, then rapidly switch back to A before B applies on UI thread.
                var uiQueue = new Queue<Action>();
                state.EnsureThumbnailLoadedAsync(tmpB, uiQueue.Enqueue, () => { });
                state.EnsureThumbnailLoadedAsync(tmpA, a => a(), () => { });

                // Wait briefly for B's background Task.Run to enqueue its UI callback.
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (uiQueue.Count == 0 && sw.Elapsed < TimeSpan.FromSeconds(5))
                    await Task.Delay(20);

                Assert.Single(uiQueue);
                uiQueue.Dequeue()(); // Stale B callback must be ignored because A incremented _thumbLoadVersion.

                Assert.Equal(4, state.GetThumbnailForUiThread()!.Width);
            }
            finally
            {
                try { System.IO.File.Delete(tmpA); } catch { }
                try { System.IO.File.Delete(tmpB); } catch { }
            }
        }

        [Fact]
        public void VideoValidateModelCapabilities_RequiresPromptForSeedanceAndKlingI2v()
        {
            Assert.False(VideoModelCapabilities.Validate(
                "bytedance/seedance-2.0/image-to-video", "i2v", 5, "720p", "16:9", 0, "", out var seedErr));
            Assert.Contains("Prompt", seedErr);
            Assert.True(VideoModelCapabilities.Validate(
                "bytedance/seedance-2.0/image-to-video", "i2v", 5, "720p", "16:9", 0, "camera pan", out _));

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/kling-video/v3/standard/image-to-video", "interp", 5, "720p", "16:9", 0, "   ", out var klingErr));
            Assert.Contains("Prompt", klingErr);
            Assert.True(VideoModelCapabilities.Validate(
                "fal-ai/kling-video/v3/standard/image-to-video", "i2v", 5, "720p", "16:9", 0, "orbit", out _));
        }

        [Fact]
        public async Task TransientAliasScopes_ConcurrentInterleavedCascadesDoNotClearEachOthersAliases()
        {
            var tmpA = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_scope_a_{Guid.NewGuid():N}.png");
            var tmpB = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_scope_b_{Guid.NewGuid():N}.png");
            var tmpCache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_scope_cache_{Guid.NewGuid():N}.json");
            try
            {
                System.IO.File.WriteAllBytes(tmpA, new byte[] { 1, 2, 3, 4 });
                System.IO.File.WriteAllBytes(tmpB, new byte[] { 5, 6, 7, 8 });
                var store = new RecipeCacheStore(tmpCache);

                var c1Entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var c2ReadyToCheck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var allowC2Finish = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                var tokA = new Tokens.MediaToken(Tokens.MediaKind.Image, "rec-a", ArtifactId: Guid.NewGuid(), Role: "image", FilePath: tmpA);
                var tokB = new Tokens.MediaToken(Tokens.MediaKind.Image, "rec-b", ArtifactId: Guid.NewGuid(), Role: "image", FilePath: tmpB);

                var node1 = new FakeExecutableNode
                {
                    DisplayName = "cascade1",
                    ExecuteOverrideAsync = async ct =>
                    {
                        store.PutTransientAlias("alias-1", tokA);
                        c1Entered.TrySetResult(true);
                        await c2ReadyToCheck.Task;
                        await allowC2Finish.Task;
                        Assert.True(store.TryGetForExecution("alias-1", out var hit1));
                        Assert.Equal(tokA.ArtifactId, hit1!.Token.ArtifactId);
                        Assert.False(store.TryGetForExecution("alias-2", out _));
                    }
                };
                var node2 = new FakeExecutableNode
                {
                    DisplayName = "cascade2",
                    ExecuteOverrideAsync = async ct =>
                    {
                        await c1Entered.Task;
                        store.PutTransientAlias("alias-2", tokB);
                        c2ReadyToCheck.TrySetResult(true);
                        Assert.True(store.TryGetForExecution("alias-2", out _));
                        Assert.False(store.TryGetForExecution("alias-1", out _));
                    }
                };

                var t1 = UpstreamCascadePlanner.ExecutePlanAsync(UpstreamCascadePlanner.BuildPlan(node1), confirmBatch: null);
                var t2 = UpstreamCascadePlanner.ExecutePlanAsync(UpstreamCascadePlanner.BuildPlan(node2), confirmBatch: null);

                await t2;
                allowC2Finish.TrySetResult(true);
                await t1;

                Assert.False(store.TryGetForExecution("alias-1", out _));
            }
            finally
            {
                try { System.IO.File.Delete(tmpA); } catch { }
                try { System.IO.File.Delete(tmpB); } catch { }
                try { System.IO.File.Delete(tmpCache); } catch { }
            }
        }

        [Fact]
        public void BuildPlan_UnusedBranchWithValidationError_DoesNotBlockValidCascade()
        {
            var validBranch = new FakeExecutableNode
            {
                DisplayName = "valid-branch",
                PendingHashes = { "key-valid" },
            };
            var brokenBranch = new FakeExecutableNode
            {
                DisplayName = "broken-branch",
                HasValidationError = true,
                PendingHashes = { "key-broken" },
            };

            var targetConsumingValidOnly = new FakeExecutableNode
            {
                DisplayName = "target-valid-only",
                Upstream = { validBranch, brokenBranch },
                ConsumedHashes = new[] { "key-valid" },
            };

            var plan = UpstreamCascadePlanner.BuildPlan(targetConsumingValidOnly);
            Assert.Equal(2, plan.ExecutionOrder.Count);
            Assert.Contains(validBranch, plan.ExecutionOrder);
            Assert.DoesNotContain(brokenBranch, plan.ExecutionOrder);

            var targetConsumingBroken = new FakeExecutableNode
            {
                DisplayName = "target-broken",
                Upstream = { validBranch, brokenBranch },
                ConsumedHashes = new[] { "key-broken" },
            };

            Assert.Throws<InvalidOperationException>(() =>
                UpstreamCascadePlanner.BuildPlan(targetConsumingBroken));
        }

        [Fact]
        public void BuildPlan_SingleProducerWithValidAndInvalidPaths_AllowsScopedValidBranchAndBlocksUnrestrictedRun()
        {
            var tmpCache = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_single_split_cache_{Guid.NewGuid():N}.json");
            var tmpImg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_single_split_img_{Guid.NewGuid():N}.png");
            var missingImg = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_missing_{Guid.NewGuid():N}.png");
            try
            {
                using (var bmp = new System.Drawing.Bitmap(8, 8))
                {
                    bmp.Save(tmpImg, System.Drawing.Imaging.ImageFormat.Png);
                }

                var loadImg = new Components.LoadImageComponent
                {
                    TestCacheStoreOverride = new RecipeCacheStore(tmpCache),
                    TestUiDispatcherOverride = a => a(),
                };
                loadImg.CreateAttributes();

                var daValid = new TestItemDataAccess(new Dictionary<int, object?> { [0] = tmpImg });
                var daInvalid = new TestItemDataAccess(new Dictionary<int, object?> { [0] = missingImg });
                loadImg.RunTestSolvePass(new[] { daValid, daInvalid });

                Assert.True(loadImg.HasValidationError);
                var validHash = Assert.Single(loadImg.PendingOutputRecipeHashes);

                // Direct Run on LoadImageComponent itself must remain blocked (empty plan),
                // and an unrestricted downstream consumer must throw.
                Assert.Empty(UpstreamCascadePlanner.BuildPlan(loadImg).Steps);
                var targetAllBranches = new FakeExecutableNode
                {
                    DisplayName = "target-all-branches",
                    Upstream = { loadImg },
                    ConsumedHashes = null,
                };
                Assert.Throws<InvalidOperationException>(() => UpstreamCascadePlanner.BuildPlan(targetAllBranches));

                // Downstream consumer demanding only the valid branch proceeds cleanly.
                var target = new FakeExecutableNode
                {
                    DisplayName = "target-valid-branch",
                    Upstream = { loadImg },
                    ConsumedHashes = new[] { validHash },
                };

                var plan = UpstreamCascadePlanner.BuildPlan(target);
                Assert.Equal(2, plan.ExecutionOrder.Count);
                Assert.Contains(loadImg, plan.ExecutionOrder);
                Assert.Equal(1, plan.Steps[0].UncachedItems);
            }
            finally
            {
                try { System.IO.File.Delete(tmpCache); } catch { }
                try { System.IO.File.Delete(tmpImg); } catch { }
            }
        }

        private sealed class TestItemDataAccess : IGH_DataAccess
        {
            private readonly Dictionary<int, object?> _inputs;
            public TestItemDataAccess(Dictionary<int, object?> inputs) => _inputs = inputs;
            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;
            public int Iteration => 0;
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
            public bool GetDataList<T>(int index, List<T> list) => false;
            public bool GetDataList<T>(string name, List<T> list) => false;
            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool SetData(int paramIndex, object? data) => true;
            public bool SetData(int paramIndex, object? data, int itemIndexOverride) => true;
            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) => true;
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;
            public bool SetDataTree(int paramIndex, Grasshopper.Kernel.Data.IGH_DataTree tree) => true;
            public bool SetDataTree(int paramIndex, IGH_Structure tree) => true;
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
        }
    }
}
