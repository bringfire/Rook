using System;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadModalWatchdogTests
    {
        [Theory]
        [InlineData("Drawing Recovery Manager", "#32770", "drawing_recovery")]
        [InlineData("References - Unresolved Reference Files", "#32770", "xref_not_found")]
        [InlineData("Missing SHX Files", "#32770", "missing_shx")]
        [InlineData("Proxy Information", "#32770", "proxy_information")]
        [InlineData("Save Changes to Drawing1.dwg?", "#32770", "save_changes")]
        [InlineData("Options", "#32770", "unknown")]
        public void ClassifyDialog_IdentifiesCommonAutoCadModals(
            string title,
            string className,
            string expectedCategory)
        {
            Assert.Equal(expectedCategory, AutoCadModalWatchdog.ClassifyDialog(title, className));
        }

        [Fact]
        public void EvaluateOwnedWindows_WhenTitleProbeDisabled_NeverProbesTitlesAndMarksPartial()
        {
            var probeCalls = 0;
            var state = AutoCadModalWatchdog.EvaluateOwnedWindows(
                mainEnabled: false,
                candidates: new[]
                {
                    (new IntPtr(0x1234), "#32770", true),
                },
                titleReader: (_, _) =>
                {
                    probeCalls++;
                    return (true, "Drawing Recovery");
                },
                allowTitleProbe: false);

            Assert.Equal(0, probeCalls);
            Assert.True(state.ModalDetected);
            Assert.True(state.Partial);
            var dialog = Assert.Single(state.Dialogs);
            Assert.Equal("0x1234", dialog.HwndHex);
            Assert.Equal(string.Empty, dialog.Title);
            Assert.Equal("unknown", dialog.Category);
        }

        [Fact]
        public void EvaluateOwnedWindows_WhenTitleProbeFailsOrHung_MarksPartialWithoutThrowing()
        {
            var state = AutoCadModalWatchdog.EvaluateOwnedWindows(
                mainEnabled: false,
                candidates: new[]
                {
                    (new IntPtr(0x1001), "#32770", true),
                    (new IntPtr(0x1002), "#32770", true),
                },
                titleReader: (hwnd, _) => hwnd == new IntPtr(0x1001)
                    ? (true, "Proxy Information")
                    : (false, string.Empty),
                allowTitleProbe: true,
                maxTotalBudgetMs: 250);

            Assert.True(state.ModalDetected);
            Assert.True(state.Partial);
            Assert.Equal(2, state.Dialogs.Count);
            Assert.Equal("proxy_information", state.Dialogs[0].Category);
            Assert.Equal(string.Empty, state.Dialogs[1].Title);
            Assert.Equal("unknown", state.Dialogs[1].Category);
        }

        [Fact]
        public void EvaluateOwnedWindows_ModelessDialogWhileMainEnabled_ReportsEvidenceWithoutModalDetected()
        {
            var state = AutoCadModalWatchdog.EvaluateOwnedWindows(
                mainEnabled: true,
                candidates: new[]
                {
                    (new IntPtr(0x2001), "#32770", true),
                },
                titleReader: (_, _) => (true, "Find and Replace"),
                allowTitleProbe: true);

            Assert.False(state.ModalDetected);
            Assert.False(state.Partial);
            var dialog = Assert.Single(state.Dialogs);
            Assert.Equal("Find and Replace", dialog.Title);
        }
    }
}
