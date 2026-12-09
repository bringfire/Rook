using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Rook.Gh2
{
    public sealed class Gh2OperationRecord
    {
        public string OperationId { get; }
        public string Op { get; }
        public Guid? DocIdentity { get; set; }
        public string State { get; set; } = "running";
        public bool EditCommitted { get; set; }
        public string? SolveState { get; set; }
        public string? Message { get; set; }
        public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CompletedUtc { get; set; }
        public CancellationTokenSource Cts { get; } = new();
        public object? Extra { get; set; }
        public string? ExecutionId { get; set; }
        public bool? ReceiptComplete { get; set; }

        public Gh2OperationRecord(string operationId, string op, Guid? docIdentity)
        {
            OperationId = operationId;
            Op = op;
            DocIdentity = docIdentity;
        }

        public Gh2OperationSummary ToSummary() => new(
            OperationId,
            Op,
            DocIdentity?.ToString(),
            State,
            EditCommitted,
            SolveState,
            Message,
            StartedUtc.ToString("O"),
            CompletedUtc?.ToString("O"),
            Extra,
            ExecutionId,
            ReceiptComplete);
    }

    public sealed record Gh2OperationSummary(
        string OperationId,
        string Op,
        string? DocIdentity,
        string State,
        bool EditCommitted,
        string? SolveState,
        string? Message,
        string StartedUtc,
        string? CompletedUtc,
        object? Extra = null,
        string? ExecutionId = null,
        bool? ReceiptComplete = null);

    /// <summary>
    /// Thread-safe registry separating strict active capacity (cap = 4 so the 8-worker
    /// native HTTP pool retains headroom for /gh2/status, /ping, and /capabilities)
    /// from an evictable ring buffer of 64 completed operation receipts.
    /// </summary>
    public sealed class Gh2OperationRegistry
    {
        public const int MaxActiveOperations = 4;
        public const int MaxCompletedReceipts = 64;

        private readonly object _sync = new();
        private readonly Dictionary<string, Gh2OperationRecord> _active = new(StringComparer.Ordinal);
        private readonly LinkedList<Gh2OperationSummary> _completed = new();
        private readonly Dictionary<string, Gh2OperationSummary> _completedById = new(StringComparer.Ordinal);

        public int ActiveCount
        {
            get { lock (_sync) return _active.Count; }
        }

        public bool TryReserve(string op, Guid? docIdentity, out Gh2OperationRecord? record) =>
            TryReserveWithExecutionId(op, docIdentity, executionId: null, out record, out _);

        public bool TryReserveWithExecutionId(
            string op,
            Guid? docIdentity,
            string? executionId,
            out Gh2OperationRecord? record,
            out Gh2OperationSummary? existingInFlight)
        {
            lock (_sync)
            {
                existingInFlight = null;
                if (!string.IsNullOrWhiteSpace(executionId))
                {
                    foreach (var activeRec in _active.Values)
                    {
                        if (string.Equals(activeRec.ExecutionId, executionId, StringComparison.OrdinalIgnoreCase))
                        {
                            existingInFlight = activeRec.ToSummary();
                            record = null;
                            return false;
                        }
                    }
                }

                if (_active.Count >= MaxActiveOperations)
                {
                    record = null;
                    return false;
                }

                var id = Guid.NewGuid().ToString("D");
                record = new Gh2OperationRecord(id, op, docIdentity)
                {
                    ExecutionId = executionId,
                };
                _active[id] = record;
                return true;
            }
        }

        public void SetReceiptStatus(string operationId, string? executionId, bool? receiptComplete)
        {
            if (string.IsNullOrWhiteSpace(operationId))
            {
                return;
            }

            lock (_sync)
            {
                if (_active.TryGetValue(operationId, out var activeRec))
                {
                    if (!string.IsNullOrWhiteSpace(executionId)) activeRec.ExecutionId = executionId;
                    if (receiptComplete.HasValue) activeRec.ReceiptComplete = receiptComplete.Value;
                    return;
                }

                if (_completedById.TryGetValue(operationId, out var done))
                {
                    var updated = done with
                    {
                        ExecutionId = !string.IsNullOrWhiteSpace(executionId) ? executionId : done.ExecutionId,
                        ReceiptComplete = receiptComplete ?? done.ReceiptComplete,
                    };
                    _completedById[operationId] = updated;
                    var node = _completed.First;
                    while (node != null)
                    {
                        if (string.Equals(node.Value.OperationId, operationId, StringComparison.Ordinal))
                        {
                            node.Value = updated;
                            break;
                        }
                        node = node.Next;
                    }
                }
            }
        }

        public void SetDocIdentity(string operationId, Guid docIdentity)
        {
            lock (_sync)
            {
                if (_active.TryGetValue(operationId, out var rec))
                {
                    rec.DocIdentity = docIdentity;
                }
            }
        }

        public void MarkTimedOutCancelling(string operationId, bool editCommitted, string message, string state = "timed_out_cancelling")
        {
            lock (_sync)
            {
                if (_active.TryGetValue(operationId, out var rec))
                {
                    rec.State = state;
                    rec.EditCommitted = editCommitted;
                    rec.SolveState = state;
                    rec.Message = message;
                    try
                    {
                        rec.Cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }
        }

        public void Complete(
            string operationId,
            string state,
            bool editCommitted,
            string? solveState = null,
            string? message = null,
            object? extra = null,
            string? executionId = null,
            bool? receiptComplete = null)
        {
            lock (_sync)
            {
                if (!_active.TryGetValue(operationId, out var rec))
                {
                    return;
                }

                _active.Remove(operationId);
                rec.State = state;
                rec.EditCommitted = editCommitted;
                if (solveState != null) rec.SolveState = solveState;
                if (message != null) rec.Message = message;
                if (extra != null) rec.Extra = extra;
                if (!string.IsNullOrWhiteSpace(executionId)) rec.ExecutionId = executionId;
                if (receiptComplete.HasValue) rec.ReceiptComplete = receiptComplete.Value;
                rec.CompletedUtc = DateTimeOffset.UtcNow;

                var summary = rec.ToSummary();
                try
                {
                    rec.Cts.Dispose();
                }
                catch
                {
                }

                _completed.AddFirst(summary);
                _completedById[operationId] = summary;
                while (_completed.Count > MaxCompletedReceipts)
                {
                    var last = _completed.Last!;
                    _completedById.Remove(last.Value.OperationId);
                    _completed.RemoveLast();
                }
            }
        }

        public Gh2OperationSummary? TryGet(string operationId)
        {
            if (string.IsNullOrWhiteSpace(operationId))
            {
                return null;
            }

            lock (_sync)
            {
                if (_active.TryGetValue(operationId, out var activeRec))
                {
                    return activeRec.ToSummary();
                }

                return _completedById.TryGetValue(operationId, out var done) ? done : null;
            }
        }

        public IReadOnlyList<Gh2OperationSummary> SnapshotActive()
        {
            lock (_sync)
            {
                return _active.Values.Select(r => r.ToSummary()).ToList();
            }
        }

        public void CancelAllActive()
        {
            List<Gh2OperationRecord> activeSnapshot;
            lock (_sync)
            {
                activeSnapshot = _active.Values.ToList();
            }

            foreach (var rec in activeSnapshot)
            {
                try
                {
                    rec.Cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void Shutdown()
        {
            CancelAllActive();
        }
    }
}
