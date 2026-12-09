using System;
using System.Threading;
using Rook.Startup;
using Xunit;

namespace Rook.Tests.Plugin
{
    public class RhinoInsideStartupPumpTests
    {
        [Fact]
        public void Start_WhenNotRhinoInside_DoesNotRunTimerOrDispatch()
        {
            var dispatches = 0;
            using var pump = new RhinoInsideStartupPump(_ => dispatches++, intervalMs: 25);

            pump.Start(isRhinoInside: false, () => true, () => { });
            Thread.Sleep(100);

            Assert.False(pump.IsRunning);
            Assert.Equal(0, dispatches);
        }

        [Fact]
        public void Start_WhenRhinoInside_DispatchesWithSingleFlightAndStopsWhenComplete()
        {
            var ticks = 0;
            var uiInvocations = 0;
            using var done = new ManualResetEventSlim(false);
            using var pump = new RhinoInsideStartupPump(
                uiDispatcher: action =>
                {
                    Interlocked.Increment(ref uiInvocations);
                    action();
                },
                intervalMs: 25);

            pump.Start(
                isRhinoInside: true,
                shouldContinue: () => Volatile.Read(ref ticks) < 2,
                onUiTick: () =>
                {
                    if (Interlocked.Increment(ref ticks) >= 2)
                    {
                        done.Set();
                    }
                });

            Assert.True(done.Wait(TimeSpan.FromSeconds(3)), "Expected two UI ticks in Rhino.Inside mode.");
            Thread.Sleep(80);
            pump.Stop();

            Assert.False(pump.IsRunning);
            Assert.Equal(2, Volatile.Read(ref ticks));
            Assert.InRange(Volatile.Read(ref uiInvocations), 2, 4);
        }

        [Fact]
        public void StopThenStart_IgnoresStaleHeldGeneration1UiCallbackAndRunsGeneration2()
        {
            var gen1UiEntered = new ManualResetEventSlim(false);
            var releaseGen1Ui = new ManualResetEventSlim(false);
            var gen2Executed = new ManualResetEventSlim(false);
            var gen1Ticks = 0;
            var gen2Ticks = 0;
            var callCount = 0;

            using var pump = new RhinoInsideStartupPump(
                uiDispatcher: action =>
                {
                    var call = Interlocked.Increment(ref callCount);
                    if (call == 1)
                    {
                        gen1UiEntered.Set();
                        releaseGen1Ui.Wait(TimeSpan.FromSeconds(5));
                    }

                    action();
                },
                intervalMs: 20);

            pump.Start(
                isRhinoInside: true,
                shouldContinue: () => true,
                onUiTick: () => Interlocked.Increment(ref gen1Ticks));

            Assert.True(gen1UiEntered.Wait(TimeSpan.FromSeconds(2)));
            pump.Stop();

            pump.Start(
                isRhinoInside: true,
                shouldContinue: () => Volatile.Read(ref gen2Ticks) == 0,
                onUiTick: () =>
                {
                    Interlocked.Increment(ref gen2Ticks);
                    gen2Executed.Set();
                });

            Assert.True(gen2Executed.Wait(TimeSpan.FromSeconds(2)));
            releaseGen1Ui.Set();
            Thread.Sleep(60);
            pump.Stop();

            Assert.Equal(0, Volatile.Read(ref gen1Ticks));
            Assert.Equal(1, Volatile.Read(ref gen2Ticks));
        }
    }
}
