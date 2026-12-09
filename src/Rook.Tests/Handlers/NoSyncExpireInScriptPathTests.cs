using System.IO;
using System.Linq;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class NoSyncExpireInScriptPathTests
    {
        // Guards the safety invariant: SetScript must never force a synchronous solve
        // (Invoke(obj, new object[] { true }) on ExpireSolution), which re-enters the
        // GH solver and hard-crashes a locked canvas. See spec §4.
        [Fact]
        public void SetScript_DoesNotCallExpireSolutionTrue()
        {
            var body = GrasshopperHandlerSource.ExtractMethodSource("public ApiResponse SetScript(");

            // Normalize ALL whitespace on both sides so the match actually works.
            var normalized = System.Text.RegularExpressions.Regex.Replace(body, @"\s+", "");
            // The banned synchronous recompute reflects as Invoke(obj, new object[] { true }).
            Assert.DoesNotContain("newobject[]{true}", normalized);
        }

        [Fact]
        public void GrasshopperMutationPaths_DoNotCallNewSolution()
        {
            foreach (var file in GrasshopperMutationFiles())
            {
                var source = File.ReadAllText(file);
                Assert.DoesNotContain(".NewSolution(", source);
            }
        }

        [Fact]
        public void GrasshopperMutationPaths_DoNotUseSynchronousExpireSolution()
        {
            foreach (var file in GrasshopperMutationFiles())
            {
                var source = File.ReadAllText(file);
                Assert.DoesNotContain("ExpireSolution(true", source);
            }
        }

        [Fact]
        public void RirSchedulingPath_DoesNotOwnGlobalOrInstanceSolverWrites()
        {
            var root = RepoRoot();
            var integration = File.ReadAllText(Path.Combine(root, "src", "Rook", "Handlers", "GrasshopperHandler.SolvePolicy.cs"));
            var suspension = File.ReadAllText(Path.Combine(root, "src", "Rook", "Handlers", "GhMutationSolveSuspension.cs"));

            Assert.DoesNotMatch(@"(?<![A-Za-z0-9_])EnableSolutions\s*=", integration);
            Assert.DoesNotContain("SetValue(null", integration);
            Assert.DoesNotContain("GetProperty(\"Enabled\"", integration);
            Assert.DoesNotContain("SetValue(document", integration);
            Assert.True(
                suspension.IndexOf("runningAsRhinoInside", System.StringComparison.Ordinal) <
                suspension.IndexOf("enabledProperty.SetValue(document, false)", System.StringComparison.Ordinal));
        }

        [Fact]
        public void GrasshopperHandler_HasNoOrphanDocumentScheduler()
        {
            var source = GrasshopperHandlerSource.ReadAllHandlerSources();

            Assert.DoesNotContain("private void ScheduleDocumentSolution", source);
        }

        private static string[] GrasshopperMutationFiles()
        {
            var root = RepoRoot();
            return GrasshopperHandlerSource.GetHandlerFiles()
                .Append(Path.Combine(root, "src", "Rook", "Handlers", "GhMutationSolveSuspension.cs"))
                .ToArray();
        }

        private static string RepoRoot()
        {
            var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Rook", "Handlers", "GrasshopperHandler.cs")))
            {
                dir = dir.Parent;
            }

            Assert.NotNull(dir);
            return dir!.FullName;
        }
    }
}
