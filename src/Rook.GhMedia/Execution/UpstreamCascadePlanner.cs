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
        bool IsDisposed => false;
        bool HasValidationError => false;
        bool HasStaleOrUncachedWork { get; }
        int PendingUncachedItemCount { get; }
        decimal? EstimatedPendingCostUsd { get; }
        int UnknownCostItemCount => 0;
        IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies();
        Task ExecuteNodeAsync(CancellationToken ct);

        Func<CancellationToken, Task> CaptureExecutionSnapshot() => ExecuteNodeAsync;

        async Task ExecuteStepAsync(
            CascadeCancellationHandle? cascadeHandle,
            Func<CancellationToken, Task> executeSnapshotAsync,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDisposed)
                throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");

            cascadeHandle?.SetActiveStep(this);
            try
            {
                await executeSnapshotAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                cascadeHandle?.SetActiveStep(null);
            }
        }

        void NotifyCascadeStepCompleted() { }
        void NotifyCascadeStepFailed(string errorMessage) { }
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

        public void SetActiveJob(IRookExecutableNode node, Guid? jobId)
        {
            lock (_lock)
            {
                if (_currentStepNode == null || _currentStepNode.NodeId == node.NodeId)
                {
                    _currentJobId = jobId;
                }
            }
        }

        public (IRookExecutableNode? Node, Guid? JobId) CancelAndSnapshot()
        {
            IRookExecutableNode? current;
            Guid? jobId;
            lock (_lock)
            {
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
        int UnknownCostItems);

    public sealed record CascadePlan(
        IReadOnlyList<IRookExecutableNode> ExecutionOrder,
        IReadOnlyList<CascadeStep> Steps,
        int TotalUncachedItems,
        decimal TotalEstimatedCostUsd,
        int TotalUnknownCostItems)
    {
        public bool RequiresBatchConfirmation(int threshold = UpstreamCascadePlanner.DefaultBatchGuardThreshold)
            => TotalUncachedItems > threshold;
    }

    /// <summary>
    /// Resolves topological execution order across upstream Rook media nodes,
    /// rejects invalid targets or invalid non-frozen ancestors before running any step,
    /// tracks unknown-cost items honestly, and attaches cascade cancellation by identity.
    /// </summary>
    public static class UpstreamCascadePlanner
    {
        public const int DefaultBatchGuardThreshold = 4;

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
                    steps.Add(new CascadeStep(node, node.CaptureExecutionSnapshot(), count, cost, unknown));
                }
            }

            Visit(target);

            int totalItems = 0;
            decimal totalCost = 0m;
            int totalUnknown = 0;
            foreach (var step in steps)
            {
                totalItems += step.UncachedItems;
                totalCost += step.EstimatedCostUsd;
                totalUnknown += step.UnknownCostItems;
            }

            return new CascadePlan(ordered, steps, totalItems, totalCost, totalUnknown);
        }

        public static async Task ExecutePlanAsync(
            CascadePlan plan,
            Func<CascadePlan, bool>? confirmBatch,
            int batchGuardThreshold = DefaultBatchGuardThreshold,
            CascadeCancellationHandle? cascadeHandle = null,
            CancellationToken ct = default)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (plan.Steps.Count == 0)
                return;

            if (plan.RequiresBatchConfirmation(batchGuardThreshold))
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

                    try
                    {
                        await step.Node.ExecuteStepAsync(cascadeHandle, step.ExecuteSnapshotAsync, ct).ConfigureAwait(false);
                        step.Node.NotifyCascadeStepCompleted();
                    }
                    catch (OperationCanceledException)
                    {
                        step.Node.NotifyCascadeStepCancelled();
                        throw;
                    }
                    catch (Exception ex)
                    {
                        step.Node.NotifyCascadeStepFailed(ex.Message);
                        throw;
                    }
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
            }
        }
    }
}
