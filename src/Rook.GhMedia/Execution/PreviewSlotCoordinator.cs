using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Execution
{
    /// <summary>
    /// Isolates per-slot preview worker cancellation &amp; generation tracking across a shared
    /// 2-worker SemaphoreSlim pool so rapid replacement of one slot cancels stale work on that
    /// slot without dropping active sibling slots.
    /// </summary>
    public sealed class PreviewSlotCoordinator : IDisposable
    {
        private sealed class SlotState
        {
            private readonly object _lock = new();
            private long _generation;
            private CancellationTokenSource? _cts;

            public (long Generation, CancellationToken Token) BeginNext()
            {
                lock (_lock)
                {
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _cts = new CancellationTokenSource();
                    _generation++;
                    return (_generation, _cts.Token);
                }
            }

            public bool IsCurrent(long generation)
            {
                lock (_lock)
                {
                    return _generation == generation && _cts is { IsCancellationRequested: false };
                }
            }

            public void CancelAndDispose()
            {
                lock (_lock)
                {
                    _generation++;
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _cts = null;
                }
            }
        }

        private readonly SemaphoreSlim _workerPool;
        private readonly ConcurrentDictionary<int, SlotState> _slots = new();
        private volatile bool _disposed;

        public PreviewSlotCoordinator(int maxConcurrency = 2)
        {
            _workerPool = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
        }

        public Task ScheduleAsync(
            int slotIndex,
            Func<CancellationToken, Func<bool>, Task> workAsync,
            Action<Exception>? onError = null)
        {
            if (_disposed) return Task.CompletedTask;

            var slot = _slots.GetOrAdd(slotIndex, _ => new SlotState());
            var (generation, slotCt) = slot.BeginNext();

            return Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    await _workerPool.WaitAsync(slotCt).ConfigureAwait(false);
                    entered = true;
                    slotCt.ThrowIfCancellationRequested();
                    if (_disposed || !slot.IsCurrent(generation))
                        return;

                    await workAsync(slotCt, () => !_disposed && slot.IsCurrent(generation)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    if (!_disposed && slot.IsCurrent(generation))
                    {
                        try { onError?.Invoke(ex); } catch { }
                    }
                }
                finally
                {
                    if (entered)
                        _workerPool.Release();
                }
            }, CancellationToken.None);
        }

        public void CancelSlot(int slotIndex)
        {
            if (_slots.TryRemove(slotIndex, out var slot))
                slot.CancelAndDispose();
        }

        public void PruneTrailingSlots(int activeSlotCount)
        {
            foreach (var key in _slots.Keys.ToArray())
            {
                if (key >= activeSlotCount && _slots.TryRemove(key, out var slot))
                    slot.CancelAndDispose();
            }
        }

        public void Dispose()
        {
            _disposed = true;
            foreach (var key in _slots.Keys.ToArray())
            {
                if (_slots.TryRemove(key, out var slot))
                    slot.CancelAndDispose();
            }
        }
    }
}
