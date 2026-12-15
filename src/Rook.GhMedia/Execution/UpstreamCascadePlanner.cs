using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Execution
{
    public sealed record NodeExecutionPlan(
        Func<CancellationToken, Task> ExecuteSnapshotAsync,
        int UncachedItems,
        decimal EstimatedCostUsd,
        int UnknownCostItems,
        string? FailureSignature = null);

    public interface IRookExecutableNode
    {
        Guid NodeId { get; }
        string DisplayName { get; }
        bool IsFrozen { get; }
        bool IsLocked => false;
        bool SupportsRunAndFreeze => true;
        bool IsDisposed => false;
        bool HasValidationError => false;
        bool HasValidationErrorForOutputs(IReadOnlySet<string>? requiredOutputKeys) => HasValidationError;
        bool HasStaleOrUncachedWork { get; }
        int PendingUncachedItemCount { get; }
        decimal? EstimatedPendingCostUsd { get; }
        int UnknownCostItemCount => 0;
        bool IsPaidGenerationNode => false;
        IReadOnlyCollection<string> PendingOutputRecipeHashes => Array.Empty<string>();
        IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null) => null;
        string? CaptureFailureSignature() => null;
        IReadOnlyList<IRookExecutableNode> GetUpstreamDependencies();
        Task ExecuteNodeAsync(CancellationToken ct);

        Func<CancellationToken, Task> CaptureExecutionSnapshot() => ExecuteNodeAsync;

        NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
            => new(
                CaptureExecutionSnapshot(),
                Math.Max(0, PendingUncachedItemCount),
                EstimatedPendingCostUsd is > 0m ? EstimatedPendingCostUsd.Value : 0m,
                Math.Max(0, UnknownCostItemCount),
                CaptureFailureSignature());

        async Task ExecuteStepAsync(
            CascadeCancellationHandle? cascadeHandle,
            Func<CancellationToken, Task> executeSnapshotAsync,
            string? capturedFailureSignature,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (IsDisposed)
                throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");
            if (IsLocked)
                throw new OperationCanceledException($"Node '{DisplayName}' is locked.");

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
        private IRookExecutableNode? _targetNode;
        private Guid? _currentJobId;
        private bool _cancelled;

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public void SetTargetNode(IRookExecutableNode? target)
        {
            lock (_lock)
            {
                _targetNode = target;
            }
        }

        public bool IsTargetLockedOrDisposed()
        {
            lock (_lock)
            {
                return _targetNode is { IsDisposed: true } || _targetNode is { IsLocked: true };
            }
        }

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
        int TotalPaidUncachedItems = 0,
        IRookExecutableNode? Target = null)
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

            if (target.IsFrozen || target.IsLocked || target.HasValidationError || !target.HasStaleOrUncachedWork)
            {
                return new CascadePlan(
                    Array.Empty<IRookExecutableNode>(),
                    Array.Empty<CascadeStep>(),
                    0,
                    0m,
                    0,
                    0);
            }

            var postOrder = new List<IRookExecutableNode>();
            var depsByNode = new Dictionary<Guid, IReadOnlyList<IRookExecutableNode>>();
            var visited = new HashSet<Guid>();
            var visiting = new HashSet<Guid>();

            void CollectDag(IRookExecutableNode node)
            {
                if (visited.Contains(node.NodeId))
                    return;

                if (node.IsFrozen)
                {
                    visited.Add(node.NodeId);
                    return;
                }

                if (!visiting.Add(node.NodeId))
                    throw new InvalidOperationException($"Cycle detected in Rook media graph at '{node.DisplayName}'.");

                var rawDeps = node.GetUpstreamDependencies();
                var validDeps = new List<IRookExecutableNode>(rawDeps.Count);
                foreach (var dep in rawDeps)
                {
                    if (dep != null)
                    {
                        validDeps.Add(dep);
                        CollectDag(dep);
                    }
                }

                visiting.Remove(node.NodeId);
                visited.Add(node.NodeId);
                depsByNode[node.NodeId] = validDeps;
                postOrder.Add(node);
            }

            CollectDag(target);

            // Propagate downstream output demand in reverse topological order (consumers before producers)
            // so selecting a subset via List Item / Stream Filter scopes both execution and Batch Guard.
            // null value means all pending outputs of that node are required.
            var requiredKeysByNode = new Dictionary<Guid, HashSet<string>?>
            {
                [target.NodeId] = null
            };

            void RequireAll(Guid nodeId)
                => requiredKeysByNode[nodeId] = null;

            void RequireKeys(Guid nodeId, HashSet<string> keys)
            {
                if (keys.Count == 0)
                    return;
                if (!requiredKeysByNode.TryGetValue(nodeId, out var existing))
                {
                    requiredKeysByNode[nodeId] = new HashSet<string>(keys, StringComparer.Ordinal);
                }
                else if (existing != null)
                {
                    existing.UnionWith(keys);
                }
            }

            for (int i = postOrder.Count - 1; i >= 0; i--)
            {
                var node = postOrder[i];
                if (!requiredKeysByNode.TryGetValue(node.NodeId, out var requiredOutputs))
                    continue;

                if (!depsByNode.TryGetValue(node.NodeId, out var deps) || deps.Count == 0)
                    continue;

                var consumedKeys = node.GetConsumedUpstreamRecipeHashes(requiredOutputs);
                HashSet<string>? consumedSet = consumedKeys != null
                    ? (consumedKeys as HashSet<string> ?? new HashSet<string>(consumedKeys, StringComparer.Ordinal))
                    : null;

                foreach (var dep in deps)
                {
                    if (dep.IsFrozen)
                        continue;

                    if (consumedSet == null)
                    {
                        RequireAll(dep.NodeId);
                        continue;
                    }

                    if (consumedSet.Count == 0)
                        continue;

                    var matched = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var outHash in dep.PendingOutputRecipeHashes)
                    {
                        if (consumedSet.Contains(outHash))
                            matched.Add(outHash);
                    }

                    if (matched.Count > 0)
                        RequireKeys(dep.NodeId, matched);
                }
            }

            var ordered = new List<IRookExecutableNode>();
            var steps = new List<CascadeStep>();

            foreach (var node in postOrder)
            {
                if (!requiredKeysByNode.TryGetValue(node.NodeId, out var requiredOutputs))
                    continue;
                if (node.HasValidationErrorForOutputs(requiredOutputs))
                    throw new InvalidOperationException($"Upstream node '{node.DisplayName}' has a validation error.");
                if (!node.HasStaleOrUncachedWork)
                    continue;

                var scopedPlan = node.CaptureScopedExecutionPlan(requiredOutputs);
                if (scopedPlan.UncachedItems <= 0)
                    continue;
                if (node.IsLocked)
                    throw new InvalidOperationException($"Upstream node '{node.DisplayName}' is locked and has uncached work.");

                ordered.Add(node);
                steps.Add(new CascadeStep(
                    node,
                    scopedPlan.ExecuteSnapshotAsync,
                    Math.Max(0, scopedPlan.UncachedItems),
                    scopedPlan.EstimatedCostUsd > 0m ? scopedPlan.EstimatedCostUsd : 0m,
                    Math.Max(0, scopedPlan.UnknownCostItems),
                    scopedPlan.FailureSignature));
            }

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

            return new CascadePlan(ordered, steps, totalItems, totalCost, totalUnknown, totalPaidItems, target);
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

            if (plan.Target is { IsDisposed: true } || plan.Target is { IsLocked: true })
                throw new OperationCanceledException($"Cascade target '{plan.Target.DisplayName}' is locked or removed.");

            if (plan.RequiresBatchConfirmation(batchGuardThreshold, localBatchGuardThreshold))
            {
                var approved = confirmBatch?.Invoke(plan) ?? false;
                if (!approved)
                {
                    throw new OperationCanceledException(
                        $"Batch execution of {plan.TotalUncachedItems} uncached items was cancelled by batch guard.");
                }
            }

            if (plan.Target is { IsDisposed: true } || plan.Target is { IsLocked: true })
                throw new OperationCanceledException($"Cascade target '{plan.Target.DisplayName}' is locked or removed.");

            CascadeCancellationHandle? ownedHandle = null;
            var activeHandle = cascadeHandle;
            if (activeHandle == null && plan.Target != null)
            {
                ownedHandle = new CascadeCancellationHandle();
                activeHandle = ownedHandle;
            }
            activeHandle?.SetTargetNode(plan.Target);

            // Attach upfront across all planned nodes so deleting or locking a target/queued node cancels before submission.
            if (activeHandle != null)
            {
                foreach (var step in plan.Steps)
                    step.Node.AttachCascadeHandle(activeHandle);
            }

            using var linkedCts = activeHandle != null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, activeHandle.Token)
                : null;
            var execCt = linkedCts?.Token ?? ct;
            using var aliasScope = RecipeCacheStore.BeginTransientAliasScope();
            try
            {
                foreach (var step in plan.Steps)
                {
                    execCt.ThrowIfCancellationRequested();
                    if (plan.Target is { IsDisposed: true } || plan.Target is { IsLocked: true })
                        throw new OperationCanceledException($"Cascade target '{plan.Target.DisplayName}' is locked or removed.");
                    if (step.Node.IsDisposed)
                        throw new OperationCanceledException($"Node '{step.Node.DisplayName}' was removed from the document.");
                    if (step.Node.IsLocked)
                        throw new OperationCanceledException($"Node '{step.Node.DisplayName}' is locked.");

                    await step.Node.ExecuteStepAsync(
                        activeHandle,
                        step.ExecuteSnapshotAsync,
                        step.FailureSignature,
                        execCt).ConfigureAwait(false);
                }
            }
            finally
            {
                if (activeHandle != null)
                {
                    foreach (var step in plan.Steps)
                        step.Node.DetachCascadeHandle(activeHandle);
                }
                activeHandle?.SetTargetNode(null);
                activeHandle?.SetActiveStep(null);
                ownedHandle?.Dispose();
            }
        }
    }
}
