using System;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Rhino;

namespace RookCad.AutoCad
{
    internal enum CadDispatchTimeoutPhase
    {
        BeforeExecutionStarted,
        WhileExecuting,
    }

    internal sealed class CadDispatchTimeoutException : TimeoutException
    {
        public CadDispatchTimeoutException(string message, CadDispatchTimeoutPhase phase)
            : base(message)
        {
            Phase = phase;
        }

        public CadDispatchTimeoutPhase Phase { get; }
    }

    internal sealed class AutoCadApiDispatcher
    {
        private const int StatePending = 0;
        private const int StateExecuting = 1;
        private const int StateTimedOut = 2;
        private const int StateCompleted = 3;

        private readonly SemaphoreSlim concurrencyGate;
        private readonly Action<Action> uiInvoker;
        private readonly Func<bool> isApplicationContext;
        private readonly Action<Action> applicationContextInvoker;

        public AutoCadApiDispatcher()
            : this(
                uiInvoker: null,
                isApplicationContext: null,
                applicationContextInvoker: null)
        {
        }

        internal AutoCadApiDispatcher(
            Action<Action>? uiInvoker = null,
            Func<bool>? isApplicationContext = null,
            Action<Action>? applicationContextInvoker = null,
            int maxConcurrency = 4)
        {
            concurrencyGate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
            this.uiInvoker = uiInvoker ?? (action => RhinoApp.InvokeOnUiThread(action));
            this.isApplicationContext = isApplicationContext ?? (() =>
            {
                var docs = Application.DocumentManager;
                return docs == null || docs.IsApplicationContext;
            });
            this.applicationContextInvoker = applicationContextInvoker ?? (action =>
            {
                var docs = Application.DocumentManager;
                if (docs == null || docs.IsApplicationContext)
                {
                    action();
                    return;
                }

                docs.ExecuteInApplicationContext(_ => action(), null);
            });
        }

        internal int AvailableSlots => concurrencyGate.CurrentCount;

        public async Task<T> InvokeOnApplicationContextAsync<T>(
            Func<T> work,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            try
            {
                return await InvokeOnApplicationContextWithPhaseAsync(work, timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (CadDispatchTimeoutException ex)
            {
                throw new TimeoutException(ex.Message, ex);
            }
        }

        public async Task<T> InvokeOnApplicationContextWithPhaseAsync<T>(
            Func<T> work,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            if (work == null)
            {
                throw new ArgumentNullException(nameof(work));
            }

            var deadline = Stopwatch.StartNew();
            if (!await concurrencyGate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
            {
                throw new CadDispatchTimeoutException(
                    "RookCAD concurrency gate timed out waiting for an available AutoCAD dispatch slot.",
                    CadDispatchTimeoutPhase.BeforeExecutionStarted);
            }

            var gateReleased = 0;
            void ReleaseGateOnce()
            {
                if (Interlocked.Exchange(ref gateReleased, 1) == 0)
                {
                    concurrencyGate.Release();
                }
            }

            var remaining = timeout - deadline.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                ReleaseGateOnce();
                cancellationToken.ThrowIfCancellationRequested();
                throw new CadDispatchTimeoutException(
                    $"AutoCAD UI dispatch budget exhausted after {(int)timeout.TotalMilliseconds} ms while waiting for a dispatch slot.",
                    CadDispatchTimeoutPhase.BeforeExecutionStarted);
            }

            var state = StatePending;
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            _ = Task.Run(() =>
            {
                if (Volatile.Read(ref state) == StateTimedOut)
                {
                    ReleaseGateOnce();
                    return;
                }

                try
                {
                    uiInvoker(() =>
                    {
                        try
                        {
                            if (Volatile.Read(ref state) == StateTimedOut)
                            {
                                ReleaseGateOnce();
                                return;
                            }

                            if (isApplicationContext())
                            {
                                try
                                {
                                    ExecuteGuarded(work, tcs, ref state);
                                }
                                finally
                                {
                                    ReleaseGateOnce();
                                }

                                return;
                            }

                            var scheduled = false;
                            try
                            {
                                applicationContextInvoker(() =>
                                {
                                    try
                                    {
                                        ExecuteGuarded(work, tcs, ref state);
                                    }
                                    finally
                                    {
                                        ReleaseGateOnce();
                                    }
                                });
                                scheduled = true;
                            }
                            finally
                            {
                                if (!scheduled)
                                {
                                    ReleaseGateOnce();
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref state, StateCompleted, StatePending);
                            tcs.TrySetException(ex);
                            ReleaseGateOnce();
                        }
                    });
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    ReleaseGateOnce();
                }
            }, CancellationToken.None);

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var completed = await Task.WhenAny(
                tcs.Task,
                Task.Delay(remaining, delayCts.Token)).ConfigureAwait(false);

            if (completed != tcs.Task)
            {
                var previousState = Interlocked.CompareExchange(ref state, StateTimedOut, StatePending);
                if (previousState == StateCompleted)
                {
                    delayCts.Cancel();
                    return await tcs.Task.ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                var phaseEnum = previousState == StateExecuting
                    ? CadDispatchTimeoutPhase.WhileExecuting
                    : CadDispatchTimeoutPhase.BeforeExecutionStarted;
                var phaseText = phaseEnum == CadDispatchTimeoutPhase.WhileExecuting
                    ? "while executing on AutoCAD UI thread"
                    : "before AutoCAD execution started";
                throw new CadDispatchTimeoutException(
                    $"AutoCAD UI dispatch timed out after {(int)timeout.TotalMilliseconds} ms ({phaseText}).",
                    phaseEnum);
            }

            delayCts.Cancel();
            return await tcs.Task.ConfigureAwait(false);
        }

        private static void ExecuteGuarded<T>(
            Func<T> work,
            TaskCompletionSource<T> tcs,
            ref int state)
        {
            if (Interlocked.CompareExchange(ref state, StateExecuting, StatePending) != StatePending)
            {
                return;
            }

            try
            {
                var result = work();
                tcs.TrySetResult(result);
                Interlocked.Exchange(ref state, StateCompleted);
            }
            catch (Exception ex)
            {
                var dispatch = ExceptionDispatchInfo.Capture(ex);
                try
                {
                    dispatch.Throw();
                }
                catch (Exception captured)
                {
                    tcs.TrySetException(captured);
                }

                Interlocked.Exchange(ref state, StateCompleted);
            }
        }
    }
}
