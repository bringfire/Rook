using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class UpstreamCascadePlannerTests
    {
        private sealed class FakeExecutableNode : IRookExecutableNode
        {
            public Guid NodeId { get; } = Guid.NewGuid();
            public string DisplayName { get; init; } = "node";
            public bool IsFrozen { get; init; }
            public bool HasValidationError { get; init; }
            public bool HasStaleOrUncachedWork { get; init; } = true;
            public int PendingUncachedItemCount { get; init; } = 1;
            public decimal? EstimatedPendingCostUsd { get; init; }
            public int UnknownCostItemCount { get; init; }
            public List<IRookExecutableNode> Upstream { get; } = new();
            public List<string>? ExecutionLog { get; init; }
            public bool CancelRequested { get; private set; }

            public IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies() => Upstream;

            public Task ExecuteNodeAsync(CancellationToken ct)
            {
                ExecutionLog?.Add(DisplayName);
                return Task.CompletedTask;
            }

            public Task CancelActiveRemoteWorkAsync(CancellationToken ct)
            {
                CancelRequested = true;
                return Task.CompletedTask;
            }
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
                "veo-3.1-generate-preview", "i2v", 6, "1080p", "16:9", 0, out var veoErr));
            Assert.Contains("Duration = 8", veoErr);

            Assert.True(VideoModelCapabilities.Validate(
                "veo-3.1-generate-preview", "i2v", 8, "1080p", "16:9", 1, out _));

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/pixverse/v6", "i2v", 5, "720p", "16:9", 0, out var pixErr));
            Assert.Contains("t2v", pixErr, StringComparison.OrdinalIgnoreCase);

            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "4k", "16:9", 0, out var lite4kErr));
            Assert.Contains("720p or 1080p", lite4kErr);

            Assert.False(VideoModelCapabilities.Validate(
                "fal-ai/veo3.1/lite", "i2v", 8, "4k", "16:9", 0, out var falLite4kErr));
            Assert.Contains("720p or 1080p", falLite4kErr);

            Assert.False(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "1080p", "16:9", 1, out var liteRefErr));
            Assert.Contains("Reference frames", liteRefErr);

            Assert.True(VideoModelCapabilities.Validate(
                "fal-ai/veo3.1/lite", "i2v", 4, "720p", "16:9", 0, out _));
            Assert.True(VideoModelCapabilities.Validate(
                "veo-3.1-lite-generate-preview", "t2v", 8, "1080p", "16:9", 0, out _));
        }
    }
}
