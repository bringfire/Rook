using System;
using System.Collections.Generic;
using System.Threading;
using Rook.Cad;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadStatusServiceTests
    {
        [Fact]
        public void ComputeDocumentKey_IsZeroIoAndCaseSlashNormalizedForUnreachableUncPaths()
        {
            var uncForward = "//offline-fileserver-does-not-exist/projects/Drawing1.dwg";
            var uncBack = @"\\OFFLINE-FILESERVER-DOES-NOT-EXIST\PROJECTS\drawing1.dwg\";

            var keyA = AutoCadStatusService.ComputeDocumentKey(uncForward, isNamedDrawing: true, fallbackIdentityHash: 11);
            var keyB = AutoCadStatusService.ComputeDocumentKey(uncBack, isNamedDrawing: true, fallbackIdentityHash: 99);
            var keyUnsaved = AutoCadStatusService.ComputeDocumentKey(uncForward, isNamedDrawing: false, fallbackIdentityHash: 11);

            Assert.Equal(keyA, keyB);
            Assert.NotEqual(keyA, keyUnsaved);
        }

        [Fact]
        public void GetStatus_OnTimeout_PreservesCachedObservedUtcMarksCommandUnavailableAndSkipsTitleProbes()
        {
            var allowCapture = true;
            var cachedUtc = "2026-12-08T01:02:03.0000000+00:00";
            var modalProbeFlags = new List<bool>();
            using var gate = new ManualResetEventSlim(false);

            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action =>
                {
                    if (!allowCapture)
                    {
                        gate.Wait(TimeSpan.FromSeconds(5));
                    }

                    action();
                },
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 2);

            var doc = new CadOpenDocumentSummary
            {
                DocumentKey = "deadbeef12345678",
                Path = @"C:\drawings\site.dwg",
                Name = "site.dwg",
                Active = true,
                Modified = false,
                NeverSaved = false,
                ReadOnly = false,
            };

            var service = new AutoCadStatusService(
                dispatcher,
                snapshotCapture: () => new AutoCadStatusService.LiveSnapshot(
                    1,
                    cachedUtc,
                    "25.0.0.0",
                    new IntPtr(0x2000),
                    new[] { doc },
                    doc,
                    new CadCommandState
                    {
                        Available = true,
                        CmdActive = 0,
                        CmdNames = string.Empty,
                    }),
                modalSnapshot: (_, allowTitleProbe) =>
                {
                    modalProbeFlags.Add(allowTitleProbe);
                    return new CadModalState
                    {
                        ModalDetected = !allowTitleProbe,
                        Partial = !allowTitleProbe,
                    };
                });

            var live = service.GetStatus();
            Assert.Equal(cachedUtc, live.ObservedUtc);
            Assert.True(live.CommandState.Available);
            Assert.Equal(0, live.CommandState.CmdActive);

            // Switch dispatcher to timed-out path (3s UI timeout).
            allowCapture = false;
            var degraded = service.GetStatus();
            gate.Set();

            Assert.True(degraded.Degraded);
            Assert.Equal(cachedUtc, degraded.ObservedUtc);
            Assert.False(degraded.CommandState.Available);
            Assert.Null(degraded.CommandState.CmdActive);
            Assert.Null(degraded.CommandState.CmdNames);
            Assert.Equal(new[] { true, false }, modalProbeFlags);
            Assert.True(degraded.ModalState.Partial);
        }

        [Fact]
        public void GetStatus_OnInitialTimeoutBeforeLiveObservation_EmitsNullObservedUtc()
        {
            using var gate = new ManualResetEventSlim(false);
            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action =>
                {
                    gate.Wait(TimeSpan.FromSeconds(5));
                    action();
                },
                isApplicationContext: () => true,
                applicationContextInvoker: action => action(),
                maxConcurrency: 2);

            var service = new AutoCadStatusService(
                dispatcher,
                snapshotCapture: () => throw new InvalidOperationException("Should not execute live capture while blocked."),
                modalSnapshot: (_, allowTitleProbe) => new CadModalState
                {
                    ModalDetected = false,
                    Partial = !allowTitleProbe,
                });

            var degraded = service.GetStatus();
            gate.Set();

            Assert.True(degraded.Degraded);
            Assert.Null(degraded.ObservedUtc);
            Assert.False(degraded.CommandState.Available);
            Assert.Null(degraded.CommandState.CmdActive);
            Assert.True(degraded.ModalState.Partial);
        }

        [Fact]
        public void UpdateCache_IgnoresOutOfOrderOlderCaptureSequence()
        {
            var dispatcher = new AutoCadApiDispatcher(
                uiInvoker: action => action(),
                isApplicationContext: () => true,
                applicationContextInvoker: action => action());
            var service = new AutoCadStatusService(dispatcher);

            var newerDoc = new CadOpenDocumentSummary { DocumentKey = "newer", Name = "newer.dwg", Active = true };
            var olderDoc = new CadOpenDocumentSummary { DocumentKey = "older", Name = "older.dwg", Active = true };
            var newerUtc = "2026-12-08T02:00:00.0000000+00:00";
            var olderUtc = "2026-12-08T01:00:00.0000000+00:00";

            service.UpdateCache(new AutoCadStatusService.LiveSnapshot(
                2,
                newerUtc,
                "25.0.0.0",
                IntPtr.Zero,
                new[] { newerDoc },
                newerDoc,
                new CadCommandState { Available = true, CmdActive = 0, CmdNames = string.Empty }));

            service.UpdateCache(new AutoCadStatusService.LiveSnapshot(
                1,
                olderUtc,
                "25.0.0.0",
                IntPtr.Zero,
                new[] { olderDoc },
                olderDoc,
                new CadCommandState { Available = true, CmdActive = 0, CmdNames = string.Empty }));

            Assert.Equal(newerUtc, service.CachedObservedUtc);
        }
    }
}
