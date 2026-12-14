using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Rook.UI.Web;
using Xunit;

namespace Rook.Tests.UI.Web
{
    /// <summary>
    /// Coverage for the substrate-wide presentation registry. Surfaces
    /// register on content creation and deterministically deregister in
    /// Dispose; <c>ScheduleRepairAll</c> is accepted-and-scheduled — it
    /// returns <c>scheduled:&lt;n&gt;</c> immediately and never blocks
    /// on the gapped toggle.
    /// </summary>
    public class WebSurfacePresentationRegistryTests
    {
        private sealed class FakeSurface : RookWebSurface
        {
            protected override string ResourceRoot => "Rook.Tests.Registry";
            protected override string EntryPage => "test.html";
            protected override string MinimalFallbackHtml => "<html></html>";
            protected override void Log(string message) { }

            public List<string> ScheduledRepairReasons { get; } = new();

            internal override void SchedulePresentationRepair(string reason)
                => ScheduledRepairReasons.Add(reason);
        }

        [Fact]
        public void DumpAll_ContainsAllRegisteredSurfaces()
        {
            var a = new FakeSurface();
            var b = new FakeSurface();
            try
            {
                WebSurfacePresentationRegistry.Register(a);
                WebSurfacePresentationRegistry.Register(b);

                var dump = WebSurfacePresentationRegistry.DumpAll();

                Assert.Contains(a.SurfaceId, dump);
                Assert.Contains(b.SurfaceId, dump);
                Assert.NotEqual(a.SurfaceId, b.SurfaceId);
            }
            finally
            {
                a.Dispose();
                b.Dispose();
            }
        }

        [Fact]
        public void Dispose_Deregisters_DumpContainsOnlySurvivor()
        {
            var dead = new FakeSurface();
            var survivor = new FakeSurface();
            try
            {
                WebSurfacePresentationRegistry.Register(dead);
                WebSurfacePresentationRegistry.Register(survivor);

                dead.Dispose();

                var dump = WebSurfacePresentationRegistry.DumpAll();
                Assert.DoesNotContain(dead.SurfaceId, dump);
                Assert.Contains(survivor.SurfaceId, dump);
            }
            finally
            {
                dead.Dispose();
                survivor.Dispose();
            }
        }

        [Fact]
        public void ControllerObservation_DistinguishesHiddenFromUnavailable()
        {
            var hidden = RookWebSurface.DescribeControllerState(new { IsVisible = false });
            Assert.Contains("visible=False;", hidden);
            Assert.Contains("placementHint=unknown", hidden);
            Assert.Contains("visible=True;", RookWebSurface.DescribeControllerState(new { IsVisible = true }));
            Assert.Contains("visible=unknown;", RookWebSurface.DescribeControllerState(null));
            Assert.Contains("visible=unknown;", RookWebSurface.DescribeControllerState(new UnavailableController()));
        }

        private sealed class UnavailableController
        {
            public bool IsVisible => throw new ObjectDisposedException("controller");
        }

        [Fact]
        public async Task VisionActivationIdle_RetainsReconcilerStateWhenRepairIsSkipped()
        {
            using var vision = new FakeSurface { RetainPresentationHistory = true };
            vision.SetPresentationDesiredVisible(true, "PanelShown");
            Assert.Equal(ReconcileDisposition.SkippedInactive, await vision.RunActivationIdleConfirmAsync());
            for (var i = 0; i < 100; i++)
                vision.RecordPresentationAnnotation("probe", "Healthy");

            using var dump = JsonDocument.Parse(JsonSerializer.Serialize(vision.SnapshotPresentationDiagnostics()));
            var idle = dump.RootElement.GetProperty("transitions").EnumerateArray()
                .Single(e => e.GetProperty("Reason").GetString() == "activation-idle");
            Assert.Equal("active=False;desiredVisible=True;generation=1", idle.GetProperty("ActionResult").GetString());

            using var other = new FakeSurface();
            other.SetPresentationDesiredVisible(true, "PanelShown");
            Assert.Equal(ReconcileDisposition.SkippedInactive, await other.RunActivationIdleConfirmAsync());
            Assert.DoesNotContain(other.GetHostPresentationDiagnosticEntries(), e => e.Reason == "activation-idle");
        }

        [Fact]
        public void VisionTransitions_SurviveProbeChurn_AndRemainBounded()
        {
            using var surface = new FakeSurface { RetainPresentationHistory = true };
            WebSurfacePresentationRegistry.Register(surface);
            for (var i = 0; i < 80; i++)
                surface.RecordPresentationAnnotation("app-active", (i % 2 == 0).ToString());
            surface.RecordPresentationAnnotation("forced-repair", "ActivationIdleConfirm");
            surface.RecordPresentationAnnotation("forced-repair-disposition", "Repaired");
            for (var i = 0; i < 100; i++)
                surface.RecordPresentationAnnotation("probe", "Healthy");

            using var dump = JsonDocument.Parse(WebSurfacePresentationRegistry.DumpAll());
            var live = dump.RootElement.EnumerateArray().Single(s =>
                s.GetProperty("surfaceId").GetString() == surface.SurfaceId);
            var entries = live.GetProperty("entries").EnumerateArray().ToArray();
            Assert.Equal(64, entries.Length);
            Assert.All(entries, e => Assert.Equal("probe", e.GetProperty("Reason").GetString()));
            var history = live.GetProperty("transitions").EnumerateArray().ToArray();
            Assert.Equal(64, history.Length);
            Assert.Equal(19, history[0].GetProperty("Sequence").GetInt32());
            Assert.Equal("app-active", history[0].GetProperty("Reason").GetString());
            Assert.Equal("ActivationIdleConfirm", history[62].GetProperty("ActionResult").GetString());
            Assert.Equal("Repaired", history[63].GetProperty("ActionResult").GetString());
        }

        [Fact]
        public void Dump_RetainsOnlyLastDisposedVisionSnapshot_RepairsOnlyLiveSurfaces()
        {
            var first = new FakeSurface { RetainPresentationHistory = true };
            var last = new FakeSurface { RetainPresentationHistory = true };
            using var live = new FakeSurface();
            WebSurfacePresentationRegistry.Register(first);
            WebSurfacePresentationRegistry.Register(last);
            WebSurfacePresentationRegistry.Register(live);
            first.Dispose();
            last.RecordPresentationAnnotation("panel-hidden", "test");
            last.Dispose();
            last.RecordPresentationAnnotation("late", "must not mutate snapshot");

            using var dump = JsonDocument.Parse(WebSurfacePresentationRegistry.DumpAll());
            var snapshot = dump.RootElement.EnumerateArray().Single(s => s.GetProperty("disposed").GetBoolean());
            Assert.Equal(last.SurfaceId, snapshot.GetProperty("surfaceId").GetString());
            Assert.Equal(new[] { "panel-hidden", "disposed" }, snapshot.GetProperty("transitions")
                .EnumerateArray().Select(e => e.GetProperty("Reason").GetString()));
            Assert.Equal("scheduled:1", WebSurfacePresentationRegistry.ScheduleRepairAll("test"));
            Assert.Empty(first.ScheduledRepairReasons);
            Assert.Empty(last.ScheduledRepairReasons);
            Assert.Single(live.ScheduledRepairReasons);
        }

        [Fact]
        public void Register_IsIdempotent_NoDuplicateEntries()
        {
            var s = new FakeSurface();
            try
            {
                WebSurfacePresentationRegistry.Register(s);
                WebSurfacePresentationRegistry.Register(s);

                Assert.Equal("scheduled:1",
                    WebSurfacePresentationRegistry.ScheduleRepairAll("test"));
            }
            finally
            {
                s.Dispose();
            }
        }

        [Fact]
        public void ScheduleRepairAll_ReturnsScheduledCount_AndSchedulesEachSurfaceOnce()
        {
            var a = new FakeSurface();
            var b = new FakeSurface();
            try
            {
                WebSurfacePresentationRegistry.Register(a);
                WebSurfacePresentationRegistry.Register(b);

                var result = WebSurfacePresentationRegistry.ScheduleRepairAll("test");

                Assert.Equal("scheduled:2", result);
                Assert.Equal(new[] { "test" }, a.ScheduledRepairReasons);
                Assert.Equal(new[] { "test" }, b.ScheduledRepairReasons);
            }
            finally
            {
                a.Dispose();
                b.Dispose();
            }
        }

        [Fact]
        public void ScheduleRepairAll_EmptyRegistry_ReturnsScheduledZero()
        {
            Assert.Equal("scheduled:0",
                WebSurfacePresentationRegistry.ScheduleRepairAll("test"));
        }
    }
}
