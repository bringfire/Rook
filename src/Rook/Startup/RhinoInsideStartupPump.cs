using System;
using System.Threading;
using Rhino;

namespace Rook.Startup
{
    /// <summary>
    /// Fallback UI-thread startup pulse used only in hosted Rhino.Inside sessions
    /// where the host application owns the Win32 message loop and RhinoApp.Idle
    /// may never fire while Rhino is embedded.
    /// </summary>
    internal sealed class RhinoInsideStartupPump : IDisposable
    {
        private sealed class PumpSession
        {
            public readonly Func<bool> ShouldContinue;
            public readonly Action OnUiTick;
            public Timer? Timer;
            public int TickInFlight;

            public PumpSession(Func<bool> shouldContinue, Action onUiTick)
            {
                ShouldContinue = shouldContinue;
                OnUiTick = onUiTick;
            }
        }

        private readonly Action<Action> uiDispatcher;
        private readonly int intervalMs;
        private PumpSession? activeSession;

        public RhinoInsideStartupPump(
            Action<Action>? uiDispatcher = null,
            int intervalMs = 500)
        {
            this.uiDispatcher = uiDispatcher ?? (action => RhinoApp.InvokeOnUiThread(action));
            this.intervalMs = intervalMs > 0 ? intervalMs : 500;
        }

        public bool IsRunning => Volatile.Read(ref activeSession) != null;

        public void Start(bool isRhinoInside, Func<bool> shouldContinue, Action onUiTick)
        {
            if (!isRhinoInside)
            {
                return;
            }

            if (shouldContinue == null)
            {
                throw new ArgumentNullException(nameof(shouldContinue));
            }

            if (onUiTick == null)
            {
                throw new ArgumentNullException(nameof(onUiTick));
            }

            if (Volatile.Read(ref activeSession) != null)
            {
                return;
            }

            var session = new PumpSession(shouldContinue, onUiTick);
            var created = new Timer(
                _ => OnTimerElapsed(session),
                null,
                Timeout.Infinite,
                Timeout.Infinite);
            session.Timer = created;

            if (Interlocked.CompareExchange(ref activeSession, session, null) != null)
            {
                created.Dispose();
                return;
            }

            try
            {
                created.Change(intervalMs, intervalMs);
            }
            catch (ObjectDisposedException)
            {
                // Stopped concurrently before initial arming.
            }
        }

        private void OnTimerElapsed(PumpSession session)
        {
            if (!ReferenceEquals(Volatile.Read(ref activeSession), session))
            {
                return;
            }

            bool run;
            try
            {
                run = session.ShouldContinue();
            }
            catch
            {
                run = false;
            }

            if (!run)
            {
                StopSession(session);
                return;
            }

            if (Interlocked.CompareExchange(ref session.TickInFlight, 1, 0) != 0)
            {
                return;
            }

            try
            {
                uiDispatcher(() =>
                {
                    try
                    {
                        if (ReferenceEquals(Volatile.Read(ref activeSession), session) && session.ShouldContinue())
                        {
                            session.OnUiTick();
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref session.TickInFlight, 0);
                    }
                });
            }
            catch
            {
                Interlocked.Exchange(ref session.TickInFlight, 0);
            }
        }

        private void StopSession(PumpSession session)
        {
            var existing = Interlocked.CompareExchange(ref activeSession, null, session);
            if (ReferenceEquals(existing, session))
            {
                existing.Timer?.Dispose();
            }
        }

        public void Stop()
        {
            var existing = Interlocked.Exchange(ref activeSession, null);
            existing?.Timer?.Dispose();
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
