using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Execution
{
    public interface IRookExecutableNode
    {
        Guid NodeId { get; }
        string DisplayName { get; }
        bool IsFrozen { get; }
        bool SupportsRunAndFreeze => true;
        bool IsDisposed => false;
        bool HasValidationError => false;
        bool HasStaleOrUncachedWork { get; }
        int PendingUncachedItemCount { get; }
        decimal? EstimatedPendingCostUsd { get; }
        int UnknownCostItemCount => 0;
        bool IsPaidGenerationNode => false;
        IReadOnlyCollection<string> PendingOutputRecipeHashes => Array.Empty<string>();
        string? CaptureFailureSignature() => null;
        IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies();
        Task ExecuteNodeAsync(CancellationToken ct);

        Func<CancellationToken, Task> CaptureExecutionSnapshot() => ExecuteNodeAsync;

        async Task ExecuteStepAsync(
            CascadeCancellationHandle? cascadeHandle,
            Func<CancellationToken, Task> executeSnapshotAsync,
            string? capturedFailureSignature,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDisposed)
                throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");

            cascadeHandle?.SetActiveStep(this);
            try
            {
                await executeSnapshotAsync(ct).ConfigureAwait(false);
                NotifyCascadeStepCompleted();
            }
            catch (OperationCanceledException)
            {
                NotifyCascadeStepCancelled();
                throw;
            }
            catch (Exception ex)
            {
                NotifyCascadeStepFailed(capturedFailureSignature, ex.Message);
                throw;
            }
            finally
            {
                cascadeHandle?.SetActiveStep(null);
            }
        }

        void NotifyCascadeStepCompleted() { }
        void NotifyCascadeStepFailed(string? failureSignature, string errorMessage) { }
        void NotifyCascadeStepCancelled() { }
        void AttachCascadeHandle(CascadeCancellationHandle handle) { }
        void DetachCascadeHandle(CascadeCancellationHandle handle) { }
        Guid? GetActiveJobIdSnapshot() => null;
        Task CancelRemoteJobByIdAsync(Guid jobId, CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>
    /// Shared cancellation handle across a clicked target node and whichever
    /// upstream producer step is currently executing in the cascade.
    /// Captures the active node + job ID atomically before cancelling CTS.
    /// </summary>
    public sealed class CascadeCancellationHandle : IDisposable
    {
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cts = new();
        private IRookExecutableNode? _currentStepNode;
        private Guid? _currentJobId;
        private bool _cancelled;

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public void SetActiveStep(IRookExecutableNode? node)
        {
            lock (_lock)
            {
                _currentStepNode = node;
                _currentJobId = null;
            }
        }

        public bool SetActiveJobAndCheckCancelled(IRookExecutableNode node, Guid? jobId)
        {
            lock (_lock)
            {
                if (jobId == null)
                {
                    if (_currentStepNode == null || _currentStepNode.NodeId == node.NodeId)
                        _currentJobId = null;
                    return _cancelled;
                }

                if (_cancelled)
                    return true;

                if (_currentStepNode == null || _currentStepNode.NodeId == node.NodeId)
                    _currentJobId = jobId;

                return false;
            }
        }

        public void SetActiveJob(IRookExecutableNode node, Guid? jobId)
            => _ = SetActiveJobAndCheckCancelled(node, jobId);

        public (IRookExecutableNode? Node, Guid? JobId) CancelAndSnapshot()
        {
            IRookExecutableNode? current;
            Guid? jobId;
            lock (_lock)
            {
                _cancelled = true;
                current = _currentStepNode;
                jobId = _currentJobId;
                try { _cts.Cancel(); } catch { }
            }
            return (current, jobId);
        }

        public void Dispose()
        {
            lock (_lock)
            {
                _currentStepNode = null;
                _currentJobId = null;
                _cts.Dispose();
            }
        }
    }

    public sealed record CascadeStep(
        IRookExecutableNode Node,
        Func<CancellationToken, Task> ExecuteSnapshotAsync,
        int UncachedItems,
        decimal EstimatedCostUsd,
        int UnknownCostItems,
        string? FailureSignature = null);

    public sealed record CascadePlan(
        IReadOnlyList<IRookExecutableNode> ExecutionOrder,
        IReadOnlyList<CascadeStep> Steps,
        int TotalUncachedItems,
        decimal TotalEstimatedCostUsd,
        int TotalUnknownCostItems,
        int TotalPaidUncachedItems = 0)
    {
        public bool RequiresBatchConfirmation(
            int threshold = UpstreamCascadePlanner.DefaultBatchGuardThreshold,
            int localThreshold = UpstreamCascadePlanner.DefaultLocalBatchGuardThreshold)
            => TotalPaidUncachedItems > threshold || TotalUncachedItems > localThreshold;
    }

    /// <summary>
    /// Resolves topological execution order across upstream Rook media nodes,
    /// rejects invalid targets or invalid non-frozen ancestors before running any step,
    /// tracks unknown-cost items honestly, and attaches cascade cancellation by identity.
    /// </summary>
    public static class UpstreamCascadePlanner
    {
        public const int DefaultBatchGuardThreshold = 4;
        public const int DefaultLocalBatchGuardThreshold = 20;

        public static CascadePlan BuildPlan(IRookExecutableNode target)
        {
            if (target == null) throw new ArgumentNullException(nameof(target));

            if (target.IsFrozen || target.HasValidationError || !target.HasStaleOrUncachedWork)
            {
                return new CascadePlan(
                    Array.Empty<IRookExecutableNode>(),
                    Array.Empty<CascadeStep>(),
                    0,
                    0m,
                    0,
                    0);
            }

            var ordered = new List<IRookExecutableNode>();
            var steps = new List<CascadeStep>();
            var visited = new HashSet<Guid>();
            var visiting = new HashSet<Guid>();

            void Visit(IRookExecutableNode node)
            {
                if (visited.Contains(node.NodeId))
                    return;

                if (node.IsFrozen)
                {
                    visited.Add(node.NodeId);
                    return;
                }

                if (node.HasValidationError)
                    throw new InvalidOperationException($"Upstream node '{node.DisplayName}' has a validation error.");

                if (!visiting.Add(node.NodeId))
                    throw new InvalidOperationException($"Cycle detected in Rook media graph at '{node.DisplayName}'.");

                foreach (var dep in node.GetUpstreamDependencies())
                {
                    if (dep != null)
                        Visit(dep);
                }

                visiting.Remove(node.NodeId);
                visited.Add(node.NodeId);

                if (node.HasStaleOrUncachedWork)
                {
                    var count = Math.Max(0, node.PendingUncachedItemCount);
                    var cost = node.EstimatedPendingCostUsd is > 0m ? node.EstimatedPendingCostUsd.Value : 0m;
                    var unknown = Math.Max(0, node.UnknownCostItemCount);
                    ordered.Add(node);
                    steps.Add(new CascadeStep(
                        node,
                        node.CaptureExecutionSnapshot(),
                        count,
                        cost,
                        unknown,
                        node.CaptureFailureSignature()));
                }
            }

            Visit(target);

            int totalItems = 0;
            decimal totalCost = 0m;
            int totalUnknown = 0;
            int totalPaidItems = 0;
            foreach (var step in steps)
            {
                totalItems += step.UncachedItems;
                totalCost += step.EstimatedCostUsd;
                totalUnknown += step.UnknownCostItems;
                if (step.Node.IsPaidGenerationNode || step.EstimatedCostUsd > 0m || step.UnknownCostItems > 0)
                    totalPaidItems += step.UncachedItems;
            }

            return new CascadePlan(ordered, steps, totalItems, totalCost, totalUnknown, totalPaidItems);
        }

        internal static IReadOnlyList<IRookExecutableNode> FilterDependenciesByConsumedHashes(
            IReadOnlyList<IRookExecutableNode> candidates,
            IReadOnlyCollection<string>? consumedUpstreamRecipeHashes)
        {
            if (consumedUpstreamRecipeHashes == null)
                return candidates;
            if (consumedUpstreamRecipeHashes.Count == 0)
                return Array.Empty<IRookExecutableNode>();

            var needed = consumedUpstreamRecipeHashes as HashSet<string>
                ?? new HashSet<string>(consumedUpstreamRecipeHashes, StringComparer.Ordinal);
            var filtered = new List<IRookExecutableNode>(candidates.Count);
            foreach (var candidate in candidates)
            {
                foreach (var hash in candidate.PendingOutputRecipeHashes)
                {
                    if (needed.Contains(hash))
                    {
                        filtered.Add(candidate);
                        break;
                    }
                }
            }
            return filtered;
        }

        public static async Task ExecutePlanAsync(
            CascadePlan plan,
            Func<CascadePlan, bool>? confirmBatch,
            int batchGuardThreshold = DefaultBatchGuardThreshold,
            CascadeCancellationHandle? cascadeHandle = null,
            CancellationToken ct = default,
            int localBatchGuardThreshold = DefaultLocalBatchGuardThreshold)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (plan.Steps.Count == 0)
                return;

            if (plan.RequiresBatchConfirmation(batchGuardThreshold, localBatchGuardThreshold))
            {
                var approved = confirmBatch?.Invoke(plan) ?? false;
                if (!approved)
                {
                    throw new OperationCanceledException(
                        $"Batch execution of {plan.TotalUncachedItems} uncached items was cancelled by batch guard.");
                }
            }

            // Attach upfront across all planned nodes so deleting or closing a queued node cancels before submission.
            if (cascadeHandle != null)
            {
                foreach (var step in plan.Steps)
                    step.Node.AttachCascadeHandle(cascadeHandle);
            }

            try
            {
                foreach (var step in plan.Steps)
                {
                    ct.ThrowIfCancellationRequested();
                    if (step.Node.IsDisposed)
                        throw new OperationCanceledException($"Node '{step.Node.DisplayName}' was removed from the document.");

                    await step.Node.ExecuteStepAsync(
                        cascadeHandle,
                        step.ExecuteSnapshotAsync,
                        step.FailureSignature,
                        ct).ConfigureAwait(false);
                }
            }
            finally
            {
                if (cascadeHandle != null)
                {
                    foreach (var step in plan.Steps)
                        step.Node.DetachCascadeHandle(cascadeHandle);
                }
                cascadeHandle?.SetActiveStep(null);
                RecipeCacheStore.Shared.ClearTransientAliases();
            }
        }
    }
}
