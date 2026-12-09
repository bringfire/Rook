using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace RookCad.Tests
{
    public class RookCadPackagingTests
    {
        private static readonly string[] ForbiddenHostDllNames =
        {
            "accoremgd.dll",
            "acdbmgd.dll",
            "acdbmgdbrep.dll",
            "acmgd.dll",
            "accui.dll",
            "acdx.dll",
            "acmr.dll",
            "acseamless.dll",
            "actcmgd.dll",
            "acwindows.dll",
            "aduimgd.dll",
            "aduipalettes.dll",
            "adwindows.dll",
        };

        [Fact]
        public void BuildOutputs_ContainZeroAutodeskRuntimeDlls_AndRookRhpHasZeroAutoCadRefs()
        {
            var repoRoot = FindRepoRoot();
            var config = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(typeof(RookCadPackagingTests).Assembly.Location))!)
                ?? "Release";

            var rookCadOutDir = Path.Combine(repoRoot, "src", "RookCad", "bin", config, "net8.0-windows");
            var rookNet8Dir = Path.Combine(repoRoot, "src", "Rook", "bin", config, "net8.0");
            var rookNet7Dir = Path.Combine(repoRoot, "src", "Rook", "bin", config, "net7.0");
            var rookNet48Dir = Path.Combine(repoRoot, "src", "Rook", "bin", config, "net48");

            Assert.True(Directory.Exists(rookCadOutDir), $"Missing RookCad output dir: {rookCadOutDir}");
            Assert.True(Directory.Exists(rookNet8Dir), $"Missing Rook net8.0 output dir: {rookNet8Dir}");
            Assert.True(File.Exists(Path.Combine(rookNet8Dir, "RookCad.dll")), $"Missing staged RookCad.dll in {rookNet8Dir}");

            foreach (var dir in new[] { rookCadOutDir, rookNet8Dir, rookNet7Dir, rookNet48Dir })
            {
                if (!Directory.Exists(dir))
                {
                    continue;
                }

                var dllNames = Directory.GetFiles(dir, "*.dll", SearchOption.AllDirectories)
                    .Select(Path.GetFileName)
                    .ToList();

                foreach (var forbidden in ForbiddenHostDllNames)
                {
                    Assert.DoesNotContain(
                        dllNames,
                        name => string.Equals(name, forbidden, StringComparison.OrdinalIgnoreCase));
                }

                if (dir == rookNet7Dir || dir == rookNet48Dir)
                {
                    Assert.DoesNotContain(
                        dllNames,
                        name => string.Equals(name, "RookCad.dll", StringComparison.OrdinalIgnoreCase));
                }
            }

            var rookRhpPath = Path.Combine(rookNet8Dir, "Rook.rhp");
            Assert.True(File.Exists(rookRhpPath), $"Missing Rook.rhp: {rookRhpPath}");
            var refs = ReadAssemblyReferences(rookRhpPath);
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("ac", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith("mgd", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(
                refs,
                name => name.StartsWith("Autodesk.", StringComparison.OrdinalIgnoreCase));
        }

        private static IReadOnlyList<string> ReadAssemblyReferences(string assemblyPath)
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            var reader = pe.GetMetadataReader();
            var names = new List<string>();
            foreach (var handle in reader.AssemblyReferences)
            {
                var reference = reader.GetAssemblyReference(handle);
                names.Add(reader.GetString(reference.Name));
            }
            return names;
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "AGENTS.md")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate repo root (AGENTS.md).");
        }
    }
}
