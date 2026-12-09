using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.UI;
using Grasshopper2.Undo.Actions;
using Rhino;
using Rhino.PlugIns;

namespace Rook.Gh2
{
    public sealed class MutationScopeLease
    {
        private int _released;

        internal bool TryClaimRelease() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    /// <summary>
    /// Thread-safe re-entrant gate for global <see cref="SolutionServer.EnableSolutions"/> suspension across Rook mutations.
    /// Enforces idempotent at-most-once release per acquired <see cref="MutationScopeLease"/> and restores solutions independently of bookkeeping.
    /// </summary>
    public sealed class GlobalMutationScopeGate
    {
        private readonly object _sync = new();
        private int _depth;
        private bool? _savedEnableSolutions;

        public int Depth
        {
            get { lock (_sync) return _depth; }
        }

        public bool HasSavedState
        {
            get { lock (_sync) return _savedEnableSolutions.HasValue; }
        }

        public MutationScopeLease Enter(Action bookkeep, Func<bool> readEnable, Action<bool> setEnable)
        {
            bookkeep();
            bool outermost;
            lock (_sync)
            {
                _depth++;
                outermost = _depth == 1;
            }

            if (outermost)
            {
                try
                {
                    var prevEnable = readEnable();
                    lock (_sync)
                    {
                        _savedEnableSolutions = prevEnable;
                    }
                    if (prevEnable)
                    {
                        setEnable(false);
                    }
                }
                catch
                {
                }
            }

            return new MutationScopeLease();
        }

        public void Exit(MutationScopeLease? lease, Action bookkeep, Action<bool> setEnable)
        {
            if (lease == null || !lease.TryClaimRelease())
            {
                return;
            }

            try
            {
                bookkeep();
            }
            finally
            {
                bool? restoreEnable = null;
                lock (_sync)
                {
                    if (_depth > 0)
                    {
                        _depth--;
                    }
                    if (_depth == 0)
                    {
                        restoreEnable = _savedEnableSolutions;
                        _savedEnableSolutions = null;
                    }
                }

                if (restoreEnable.HasValue)
                {
                    try
                    {
                        setEnable(restoreEnable.Value);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    /// <summary>
    /// Retains event unsubscription callbacks until UI execution actually completes every detachment so
    /// partial or failed fallbacks never vanish from quiescence tracking.
    /// </summary>
    public sealed class PendingUnsubscribeCoordinator
    {
        private readonly object _sync = new();
        private readonly List<Func<bool>> _pending = new();

        public int PendingCount
        {
            get { lock (_sync) return _pending.Count; }
        }

        public void EnqueueRange(IEnumerable<Func<bool>?> unsubscribers)
        {
            lock (_sync)
            {
                foreach (var act in unsubscribers)
                {
                    if (act != null && !_pending.Contains(act))
                    {
                        _pending.Add(act);
                    }
                }
            }
        }

        public bool TryDrain(
            Func<Func<bool>, int, bool> runTracked,
            Action<Action> postToUiThread,
            Action enterUiWork,
            Action exitUiWork,
            int timeoutMs)
        {
            List<Func<bool>> snapshot;
            lock (_sync)
            {
                if (_pending.Count == 0)
                {
                    return true;
                }
                snapshot = _pending.ToList();
            }

            void ExecuteAndRemoveSucceeded()
            {
                var succeeded = new List<Func<bool>>();
                foreach (var item in snapshot)
                {
                    try
                    {
                        if (item())
                        {
                            succeeded.Add(item);
                        }
                    }
                    catch
                    {
                    }
                }

                if (succeeded.Count > 0)
                {
                    lock (_sync)
                    {
                        foreach (var doneItem in succeeded)
                        {
                            _pending.Remove(doneItem);
                        }
                    }
                }
            }

            try
            {
                runTracked(() =>
                {
                    ExecuteAndRemoveSucceeded();
                    return true;
                }, timeoutMs);
                return PendingCount == 0;
            }
            catch (UiDispatchInProgressException)
            {
                // Already running ExecuteAndRemoveSucceeded on the UI thread under quiescence tracking.
                return PendingCount == 0;
            }
            catch
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                enterUiWork();
                try
                {
                    postToUiThread(() =>
                    {
                        try
                        {
                            ExecuteAndRemoveSucceeded();
                        }
                        finally
                        {
                            done.TrySetResult(true);
                            exitUiWork();
                        }
                    });
                    done.Task.Wait(Math.Max(1, Math.Min(timeoutMs, 2000)));
                }
                catch
                {
                    exitUiWork();
                }

                return PendingCount == 0;
            }
        }
    }

}
