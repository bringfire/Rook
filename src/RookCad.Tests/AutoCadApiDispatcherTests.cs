using System;
using System.Threading;
using System.Threading.Tasks;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadApiDispatcherTests
    {
        [Fact]
        public async Task InvokeOnApplicationContextAsync_RetainsSlotAcrossCallerTimeout_UntilBlockedWorkCompletes()
        {
            using var workStarted = new ManualResetEventSlim(false);
            using var releaseWork = new ManualResetEventSlim(false);

            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action => action(),
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 1);

            var firstTask = dispatcher.InvokeOnApplicationContextAsync(
                () =>
                {
                    workStarted.Set();
                    releaseWork.Wait(TimeSpan.FromSeconds(5));
                    return 42;
                },
                TimeSpan.FromMilliseconds(50));

            Assert.True(workStarted.Wait(TimeSpan.FromSeconds(2)));
            await Assert.ThrowsAsync<TimeoutException>(async () => await firstTask);

            // Because the first callback is still running on the UI thread, the single
            // concurrency slot must remain held so a second caller cannot queue behind it.
            Assert.Equal(0, dispatcher.AvailableSlots);
            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await dispatcher.InvokeOnApplicationContextAsync(
                    () => 99,
                    TimeSpan.FromMilliseconds(40)));

            releaseWork.Set();

            // Wait briefly for Task.Run finally to release the slot after work finishes.
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (dispatcher.AvailableSlots == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(1, dispatcher.AvailableSlots);
            var ok = await dispatcher.InvokeOnApplicationContextAsync(
                () => 7,
                TimeSpan.FromSeconds(2));
            Assert.Equal(7, ok);
        }

        [Fact]
        public async Task InvokeOnApplicationContextAsync_TimedOutPendingCallback_IsSkippedWhenUiLaterPumps()
        {
            using var allowUi = new ManualResetEventSlim(false);
            var executed = 0;

            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action =>
                {
                    allowUi.Wait(TimeSpan.FromSeconds(5));
                    action();
                },
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 2);

            await Assert.ThrowsAsync<TimeoutException>(async () =>
                await dispatcher.InvokeOnApplicationContextAsync(
                    () =>
                    {
                        Interlocked.Increment(ref executed);
                        return 1;
                    },
                    TimeSpan.FromMilliseconds(50)));

            allowUi.Set();

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (dispatcher.AvailableSlots < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            Assert.Equal(2, dispatcher.AvailableSlots);
            Assert.Equal(0, Volatile.Read(ref executed));
        }

        [Fact]
        public async Task InvokeOnApplicationContextAsync_WhenIsApplicationContextThrowsInsideQueuedUiCallback_FaultsCallerAndReleasesSlot()
        {
            var queue = new System.Collections.Concurrent.BlockingCollection<Action>();
            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action => queue.Add(action),
                isApplicationContext: () => throw new InvalidOperationException("DocumentManager unavailable"),
                applicationContextInvoker: action => action(),
                maxConcurrency: 1);

            var callTask = dispatcher.InvokeOnApplicationContextAsync(
                () => 1,
                TimeSpan.FromSeconds(5));

            Assert.True(queue.TryTake(out var callback, TimeSpan.FromSeconds(2)));
            callback();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await callTask);
            Assert.Equal("DocumentManager unavailable", ex.Message);
            Assert.Equal(1, dispatcher.AvailableSlots);
        }

        [Fact]
        public async Task InvokeOnApplicationContextAsync_DistinguishesBeforeStartVsWhileExecutingTimeouts()
        {
            using var releasePending = new ManualResetEventSlim(false);
            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action =>
                {
                    releasePending.Wait(TimeSpan.FromSeconds(5));
                    action();
                },
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 1);

            var preStartEx = await Assert.ThrowsAsync<CadDispatchTimeoutException>(async () =>
                await dispatcher.InvokeOnApplicationContextWithPhaseAsync(() => 1, TimeSpan.FromMilliseconds(40)));
            Assert.Equal(CadDispatchTimeoutPhase.BeforeExecutionStarted, preStartEx.Phase);

            releasePending.Set();
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (dispatcher.AvailableSlots == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            using var started = new ManualResetEventSlim(false);
            using var releaseWork = new ManualResetEventSlim(false);
            var runningDispatcher = new AutoCadApiDispatcher(
                uiInvoker: action => action(),
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 1);

            var runningTask = runningDispatcher.InvokeOnApplicationContextWithPhaseAsync(
                () =>
                {
                    started.Set();
                    releaseWork.Wait(TimeSpan.FromSeconds(5));
                    return 2;
                },
                TimeSpan.FromMilliseconds(40));

            Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
            var inFlightEx = await Assert.ThrowsAsync<CadDispatchTimeoutException>(async () => await runningTask);
            Assert.Equal(CadDispatchTimeoutPhase.WhileExecuting, inFlightEx.Phase);
            releaseWork.Set();
        }
    }
}
