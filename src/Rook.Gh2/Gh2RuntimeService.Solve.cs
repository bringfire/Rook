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
    /// Owns GH2 runtime bootstrap, Rhino UI-thread marshaling, K1 catalogue caching,
    /// Step 1b.2-grounded document epoch tracking, and Step 1b.3 async solve correlation.
    /// </summary>
    public sealed partial class Gh2RuntimeService
    {
        public static bool ShouldUpdateSolveStateOnStartException(long enteredSolveSeq) => enteredSolveSeq > 0;

        public static SolveSettlementResult BuildStartExceptionSettlement(
            Exception startException,
            bool handlersDetached,
            string? matchedSolutionId)
        {
            if (handlersDetached)
            {
                return new SolveSettlementResult(
                    SolveState: "task_faulted",
                    SolutionId: matchedSolutionId,
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: false,
                    ErrorMessage: startException.Message);
            }

            return new SolveSettlementResult(
                SolveState: "indeterminate",
                SolutionId: matchedSolutionId,
                Phase: null,
                SupersededBySolutionId: null,
                ConcurrentEditDuringSolve: null,
                PostEpoch: null,
                TimedOut: false,
                ErrorMessage: $"{startException.Message} (UI solve-handler detachment failed; retry queued.)");
        }

        public SolveSettlementResult ExecuteSolveAndWait(
            Document doc,
            Gh2OperationRecord opRecord,
            bool editCommitted,
            int timeoutMs,
            Action<SolveSettlementResult>? onLateCompletion = null,
            long? expectedPreSolveEpoch = null,
            uint? expectedRhinoSerial = null,
            Func<Document, (int Status, string Code, string Message, string NextAction)?>? validateTargetsOnUiThread = null,
            Gh2Deadline? deadline = null)
        {
            if (deadline != null && deadline.IsExpired)
            {
                return new SolveSettlementResult(
                    SolveState: "unsolved_deadline_exhausted",
                    SolutionId: null,
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: true,
                    ErrorMessage: $"Request deadline ({deadline.TotalTimeoutMs} ms) exhausted before solve dispatch.");
            }
            long preEpoch = expectedPreSolveEpoch ?? 0;
            long preStartGen = 0;
            long solveSeq = 0;
            bool callingStart = false;
            bool aboutToStartFired = false;
            bool startedFired = false;
            bool completedFired = false;
            bool cancelledFired = false;
            bool faultedFired = false;
            bool stoppedFired = false;
            SolutionId? matchedId = null;
            SolutionId? laterStartedId = null;
            string? faultMsg = null;
            int solveScopeReleased = 0;
            bool solutionsEnabled = false;

            EventHandler<SolutionIdEventArgs> onAboutToStart = (_, args) =>
            {
                if (callingStart && matchedId == null)
                {
                    matchedId = args.Id;
                    aboutToStartFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onStarted = (_, args) =>
            {
                if (!callingStart && matchedId == null)
                {
                    return;
                }
                matchedId ??= args.SolutionId;
                if (args.SolutionId == matchedId.Value)
                {
                    startedFired = true;
                }
                else
                {
                    laterStartedId = args.SolutionId;
                }
            };
            EventHandler<SolutionEventArgs> onCompleted = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    completedFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onCancelled = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    cancelledFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onStopped = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    stoppedFired = true;
                }
            };
            EventHandler<SolutionExceptionEventArgs> onFaulted = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    faultedFired = true;
                    faultMsg = args.Exception?.Message;
                }
            };

            var detachTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var solveDetachQueued = 0;
            var startCatchDetached = 1;
            Action?[] solveDetachSteps =
            {
                () => doc.Solution.SolutionAboutToStart -= onAboutToStart,
                () => doc.Solution.SolutionStarted -= onStarted,
                () => doc.Solution.SolutionCompleted -= onCompleted,
                () => doc.Solution.SolutionCancelled -= onCancelled,
                () => doc.Solution.SolutionStopped -= onStopped,
                () => doc.Solution.SolutionFaulted -= onFaulted,
            };

            bool DetachHandlersDirect()
            {
                var allDetached = false;
                try
                {
                    allDetached = DetachAllIndependent(solveDetachSteps, out _);
                    if (!allDetached && Interlocked.Exchange(ref solveDetachQueued, 1) == 0)
                    {
                        _pendingUnsub.EnqueueRange(new Func<bool>[] { () => DetachAllIndependent(solveDetachSteps, out _) });
                    }
                }
                finally
                {
                    try
                    {
                        if (Interlocked.Exchange(ref solveScopeReleased, 1) == 0)
                        {
                            ExitRookSolveScope(doc);
                        }
                    }
                    finally
                    {
                        detachTcs.TrySetResult(allDetached);
                    }
                }
                return allDetached;
            }

            int GetCleanupBudgetMs()
                => deadline != null ? Math.Max(250, Math.Min(5000, deadline.RemainingMs)) : 5000;

            bool DetachHandlersOnUiThread()
            {
                var cleanupBudgetMs = GetCleanupBudgetMs();
                try
                {
                    return RunOnUiThreadTracked(DetachHandlersDirect, onLateComplete: null, timeoutMs: cleanupBudgetMs);
                }
                catch (UiDispatchInProgressException)
                {
                    // Wait for the already-running UI delegate to finish detaching and exit solve scope.
                    return detachTcs.Task.Wait(cleanupBudgetMs) && detachTcs.Task.Result;
                }
                catch
                {
                    EnterQuiescenceWork(isUi: true);
                    try
                    {
                        RhinoApp.InvokeOnUiThread(new Action(() =>
                        {
                            try
                            {
                                DetachHandlersDirect();
                            }
                            finally
                            {
                                ExitQuiescenceWork(isUi: true);
                            }
                        }));
                        return detachTcs.Task.Wait(cleanupBudgetMs) && detachTcs.Task.Result;
                    }
                    catch
                    {
                        ExitQuiescenceWork(isUi: true);
                        return false;
                    }
                }
            }

            (bool? ConcurrentEdit, long? PostEpoch) TryReadPostEpoch(long baselineEpoch)
            {
                try
                {
                    var observed = RunOnUiThreadTracked(() => GetCurrentEpoch(doc), onLateComplete: null, timeoutMs: GetCleanupBudgetMs());
                    return (observed != baselineEpoch, observed);
                }
                catch
                {
                    return (null, null);
                }
            }

            (string SolveState, string? SolId, string? Phase, string? ErrMsg) ClassifyOutcome(Task<Solution> task)
            {
                if (task.IsCanceled)
                {
                    if (!solutionsEnabled) return ("disabled", matchedId?.ToString(), null, null);
                    if (laterStartedId.HasValue) return ("superseded", matchedId?.ToString(), null, null);
                    return ("cancelled", matchedId?.ToString(), null, null);
                }

                if (task.IsFaulted)
                {
                    return ("task_faulted", matchedId?.ToString(), null, faultMsg ?? task.Exception?.GetBaseException().Message);
                }

                if (!task.IsCompletedSuccessfully)
                {
                    return ("indeterminate", matchedId?.ToString(), null, faultMsg);
                }

                var sol = task.Result;
                var solIdStr = sol.Id.ToString();
                var phaseStr = sol.Phase.ToString();
                if (matchedId.HasValue && sol.Id != matchedId.Value)
                {
                    return ("indeterminate", solIdStr, phaseStr, $"Solution ID mismatch ({sol.Id} != {matchedId.Value}).");
                }

                if (sol.Phase == SolutionPhase.Completed)
                {
                    if (laterStartedId.HasValue)
                    {
                        return ("superseded", solIdStr, phaseStr, $"Solution {solIdStr} was superseded by later solution {laterStartedId.Value}.");
                    }
                    if (startedFired && completedFired)
                    {
                        return ("settled", solIdStr, phaseStr, faultMsg);
                    }
                    if (aboutToStartFired && !startedFired)
                    {
                        return ("no_op", solIdStr, phaseStr, faultMsg);
                    }
                    return ("indeterminate", solIdStr, phaseStr, faultMsg);
                }

                if (sol.Phase == SolutionPhase.Cancelled || cancelledFired || stoppedFired)
                {
                    return (laterStartedId.HasValue ? "superseded" : "cancelled", solIdStr, phaseStr, faultMsg);
                }

                if (sol.Phase == SolutionPhase.Faulted || faultedFired)
                {
                    return ("faulted", solIdStr, phaseStr, faultMsg);
                }

                return ("indeterminate", solIdStr, phaseStr, faultMsg);
            }

            void AttachLateSolveContinuation(Task<Solution> lateTask, long startEpoch, long seq)
            {
                EnterQuiescenceWork(isUi: false);
                _ = lateTask.ContinueWith(completedTask =>
                {
                    try
                    {
                        var detached = DetachHandlersOnUiThread();
                        var (lateState, lateSolId, latePhase, lateErr) = ClassifyOutcome(completedTask);
                        if (!detached)
                        {
                            lateState = "indeterminate";
                            lateErr = string.IsNullOrWhiteSpace(lateErr)
                                ? "UI solve-handler detachment failed or timed out."
                                : $"{lateErr} (UI solve-handler detachment failed or timed out.)";
                        }

                        var (lateConcurrent, latePostEpoch) = TryReadPostEpoch(startEpoch);
                        UpdateLastSolveState(doc.Identity, lateState, seq);
                        onLateCompletion?.Invoke(new SolveSettlementResult(
                            lateState, lateSolId, latePhase, laterStartedId?.ToString(),
                            lateConcurrent, latePostEpoch, TimedOut: false, lateErr));
                    }
                    finally
                    {
                        ExitQuiescenceWork(isUi: false);
                    }
                }, TaskScheduler.Default);
            }

            var uiStartTimeout = deadline != null
                ? Math.Min(deadline.RemainingMs, 30_000)
                : Math.Clamp(timeoutMs, 1000, 30_000);
            if (deadline != null && uiStartTimeout <= 0)
            {
                return new SolveSettlementResult(
                    SolveState: "unsolved_deadline_exhausted",
                    SolutionId: null,
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: true,
                    ErrorMessage: $"Request deadline ({deadline.TotalTimeoutMs} ms) exhausted before UI solve dispatch.");
            }
            var startOutcome = RunOnUiThreadTracked<(bool Started, SolveSettlementResult? Blocked, Task<Solution>? Task, long Epoch, long Seq)>(
                () =>
                {
                    var curEpoch = GetCurrentEpoch(doc);
                    preEpoch = curEpoch;
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return (false, new SolveSettlementResult(
                                "blocked", null, null, null, null, null, false,
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                BlockedStatus: 409,
                                BlockedCode: "rhino_doc_serial_mismatch",
                                BlockedNextAction: "Refresh rhino_sessions / gh2_status and rebind before retrying."),
                                null, curEpoch, 0L);
                        }
                    }

                    if (expectedPreSolveEpoch.HasValue && curEpoch != expectedPreSolveEpoch.Value)
                    {
                        return (false, new SolveSettlementResult(
                            "blocked", null, null, null, null, null, false,
                            $"Document modified before solve started (expected epoch {expectedPreSolveEpoch.Value}, current epoch is {curEpoch}).",
                            BlockedStatus: 409,
                            BlockedCode: "epoch_mismatch",
                            BlockedNextAction: "Refresh gh2_snapshot and retry."),
                            null, curEpoch, 0L);
                    }

                    if (validateTargetsOnUiThread != null)
                    {
                        var polErr = validateTargetsOnUiThread(doc);
                        if (polErr != null)
                        {
                            return (false, new SolveSettlementResult(
                                "policy_blocked", null, null, null, null, null, false,
                                polErr.Value.Message,
                                BlockedStatus: polErr.Value.Status,
                                BlockedCode: polErr.Value.Code,
                                BlockedNextAction: polErr.Value.NextAction),
                                null, curEpoch, 0L);
                        }
                    }

                    EnsureReferencesReconciledOnUiThread(doc);
                    solutionsEnabled = SolutionServer.EnableSolutions;
                    Volatile.Write(ref solveSeq, EnterRookSolveScope(doc));
                    doc.Solution.SolutionAboutToStart += onAboutToStart;
                    doc.Solution.SolutionStarted += onStarted;
                    doc.Solution.SolutionCompleted += onCompleted;
                    doc.Solution.SolutionCancelled += onCancelled;
                    doc.Solution.SolutionStopped += onStopped;
                    doc.Solution.SolutionFaulted += onFaulted;
                    preStartGen = GetCurrentSolveGeneration(doc.Identity);

                    callingStart = true;
                    Task<Solution> startedTask;
                    try
                    {
                        startedTask = doc.Solution.Start(opRecord.Cts, SolutionMode.Headless);
                    }
                    catch (Exception startEx)
                    {
                        var detached = DetachHandlersDirect();
                        Volatile.Write(ref startCatchDetached, detached ? 1 : 0);
                        if (!detached)
                        {
                            throw new InvalidOperationException(
                                $"{startEx.Message} (UI solve-handler detachment failed; retry queued.)",
                                startEx);
                        }
                        throw;
                    }
                    finally
                    {
                        callingStart = false;
                    }

                    return (true, null, startedTask, curEpoch, solveSeq);
                },
                onLateComplete: (lateStart, lateStartEx) =>
                {
                    if (lateStartEx != null)
                    {
                        var detached = Volatile.Read(ref startCatchDetached) == 1 &&
                                       (!detachTcs.Task.IsCompleted || detachTcs.Task.Result);
                        var baseEx = (!detached && lateStartEx is InvalidOperationException && lateStartEx.InnerException != null)
                            ? lateStartEx.InnerException
                            : lateStartEx;
                        var settlement = BuildStartExceptionSettlement(baseEx, detached, matchedId?.ToString());
                        var enteredSeq = Volatile.Read(ref solveSeq);
                        if (ShouldUpdateSolveStateOnStartException(enteredSeq))
                        {
                            UpdateLastSolveState(doc.Identity, settlement.SolveState, enteredSeq);
                        }
                        onLateCompletion?.Invoke(settlement);
                        return;
                    }

                    if (!lateStart.Started)
                    {
                        onLateCompletion?.Invoke(lateStart.Blocked ?? new SolveSettlementResult(
                            "failed", null, null, null, null, null, TimedOut: false, "Solve blocked on late UI dispatch."));
                        return;
                    }

                    AttachLateSolveContinuation(lateStart.Task!, lateStart.Epoch, lateStart.Seq);
                },
                timeoutMs: uiStartTimeout);

            if (!startOutcome.Started)
            {
                return startOutcome.Blocked!;
            }

            var solveTask = startOutcome.Task!;
            preEpoch = startOutcome.Epoch;
            solveSeq = startOutcome.Seq;

            bool timedOut;
            var solveWaitBudgetMs = deadline != null ? deadline.RemainingMs : Math.Max(1, timeoutMs);
            if (deadline != null && solveWaitBudgetMs <= 0 && !solveTask.IsCompleted)
            {
                timedOut = true;
            }
            else
            {
                try
                {
                    if (solveTask.IsCompleted)
                    {
                        timedOut = false;
                        solveTask.GetAwaiter().GetResult();
                    }
                    else
                    {
                        var timeoutTask = Task.Delay(Math.Max(1, solveWaitBudgetMs));
                        var winner = Task.WhenAny(solveTask, timeoutTask).GetAwaiter().GetResult();
                        timedOut = winner != solveTask;
                        if (!timedOut)
                        {
                            solveTask.GetAwaiter().GetResult();
                        }
                    }
                }
            catch (TaskCanceledException)
            {
                var detached = DetachHandlersOnUiThread();
                var canceledState = !detached
                    ? "indeterminate"
                    : (!solutionsEnabled ? "disabled" : (laterStartedId.HasValue ? "superseded" : "cancelled"));
                var detachErr = detached ? null : "UI solve-handler detachment failed or timed out.";
                var (disabledConcurrent, postEpochDisabled) = TryReadPostEpoch(preEpoch);
                var postGenDisabled = UpdateLastSolveState(doc.Identity, canceledState, solveSeq, out var cancelSuperseded);
                if (cancelSuperseded)
                {
                    canceledState = "superseded";
                    detachErr = string.IsNullOrWhiteSpace(detachErr)
                        ? "Solve was superseded by a newer settled solution."
                        : $"{detachErr} (Solve was superseded by a newer settled solution.)";
                }
                return new SolveSettlementResult(
                    SolveState: canceledState,
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: laterStartedId?.ToString(),
                    ConcurrentEditDuringSolve: disabledConcurrent,
                    PostEpoch: postEpochDisabled,
                    TimedOut: false,
                    ErrorMessage: detachErr,
                    PostSolveGeneration: postGenDisabled);
            }
            catch (Exception ex)
            {
                var detached = DetachHandlersOnUiThread();
                var faultState = detached ? "task_faulted" : "indeterminate";
                var faultMessage = detached ? ex.Message : $"{ex.Message} (UI solve-handler detachment failed or timed out.)";
                var (faultConcurrent, postEpochFault) = TryReadPostEpoch(preEpoch);
                var postGenFault = UpdateLastSolveState(doc.Identity, faultState, solveSeq, out var faultSuperseded);
                if (faultSuperseded)
                {
                    faultState = "superseded";
                    faultMessage = $"{faultMessage} (Solve was superseded by a newer settled solution.)";
                }
                return new SolveSettlementResult(
                    SolveState: faultState,
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: faultConcurrent,
                    PostEpoch: postEpochFault,
                    TimedOut: false,
                    ErrorMessage: faultMessage,
                    PostSolveGeneration: postGenFault);
                }
            }

            if (timedOut)
            {
                AttachLateSolveContinuation(solveTask, preEpoch, solveSeq);

                return new SolveSettlementResult(
                    SolveState: "timed_out_cancelling",
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: laterStartedId?.ToString(),
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: true,
                    ErrorMessage: deadline != null
                        ? $"Request deadline ({deadline.TotalTimeoutMs} ms) timed out after {deadline.ElapsedMs} ms."
                        : $"Solve timed out after {timeoutMs} ms.");
            }

            var (solveState, resultSolId, resultPhase, classifiedErr) = ClassifyOutcome(solveTask);
            var postDetached = DetachHandlersOnUiThread();
            if (!postDetached)
            {
                solveState = "indeterminate";
                classifiedErr = string.IsNullOrWhiteSpace(classifiedErr)
                    ? "UI solve-handler detachment failed or timed out."
                    : $"{classifiedErr} (UI solve-handler detachment failed or timed out.)";
            }
            var (postConcurrent, postEpoch) = TryReadPostEpoch(preEpoch);
            var expectedCurrentGen = startedFired ? preStartGen + 1 : preStartGen;
            var postGenSettled = UpdateLastSolveState(
                doc.Identity,
                solveState,
                solveSeq,
                out var wasSuperseded,
                expectedCurrentSolveGen: expectedCurrentGen);
            if (wasSuperseded || laterStartedId.HasValue)
            {
                solveState = "superseded";
                postGenSettled = null;
                classifiedErr = string.IsNullOrWhiteSpace(classifiedErr)
                    ? "Solve was superseded by a newer started/settled solution."
                    : $"{classifiedErr} (Solve was superseded by a newer started/settled solution.)";
            }

            return new SolveSettlementResult(
                SolveState: solveState,
                SolutionId: resultSolId ?? matchedId?.ToString(),
                Phase: resultPhase,
                SupersededBySolutionId: laterStartedId?.ToString(),
                ConcurrentEditDuringSolve: postConcurrent,
                PostEpoch: postEpoch,
                TimedOut: false,
                ErrorMessage: classifiedErr,
                PostSolveGeneration: postGenSettled);
        }
    }
}
