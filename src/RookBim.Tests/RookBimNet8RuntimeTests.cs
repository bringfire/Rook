#if NET8_0_OR_GREATER
using Rook.Bim;
using System;
using System.IO;
using System.Runtime.Loader;
using Xunit;

namespace RookBim.Tests
{
    public sealed class RookBimNet8RuntimeTests
    {
        [Fact]
        public void Activate_WithoutRevitHost_InstallsNotRhinoInsideWithoutLoadingRevitAssemblies()
        {
            var outputDir = Path.GetDirectoryName(typeof(RookBimNet8RuntimeTests).Assembly.Location)!;
            Assert.False(File.Exists(Path.Combine(outputDir, "RevitAPI.dll")));
            Assert.False(File.Exists(Path.Combine(outputDir, "RevitAPIUI.dll")));

            RookBimRuntimeRegistry.ResetForTests();
            try
            {
                RookBimModule.Activate();

                Assert.Equal("RookBim.dll", RookBimRuntimeRegistry.Source);
                var unavailable = Assert.IsType<RookBimUnavailableRuntime>(RookBimRuntimeRegistry.Current);
                var status = unavailable.Status(BimDiagnosticContext.Disabled);
                Assert.False(status.Available);
                Assert.Equal("not_rhino_inside", status.ErrorCode);
                Assert.Equal("RookBim.dll", status.Module);
            }
            finally
            {
                RookBimRuntimeRegistry.ResetForTests();
            }
        }

        [Fact]
        public void LoadModuleAssembly_NormalizesRelativePathAndLoadsIntoCustomAlc()
        {
            var sourceDll = typeof(RookBimModule).Assembly.Location;
            Assert.True(File.Exists(sourceDll), $"Expected RookBim.dll at {sourceDll}");

            var tempRoot = Path.Combine(
                Path.GetTempPath(),
                "rookbim-alc-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            var copiedDll = Path.Combine(tempRoot, "RookBim.dll");
            File.Copy(sourceDll, copiedDll, overwrite: true);

            var relativePath = Path.GetRelativePath(Environment.CurrentDirectory, copiedDll);
            Assert.False(Path.IsPathRooted(relativePath));

            var customAlc = new TestPluginLoadContext(tempRoot);
            try
            {
                var loaded = RookBimModuleLoader.LoadModuleAssembly(relativePath, customAlc);

                Assert.Same(customAlc, AssemblyLoadContext.GetLoadContext(loaded));
                Assert.Equal(Path.GetFullPath(copiedDll), Path.GetFullPath(loaded.Location));
                Assert.Equal("RookBim", loaded.GetName().Name);
            }
            finally
            {
                customAlc.Unload();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                }
                catch
                {
                    // Collectible ALC handles on Windows can release slightly after WaitForPendingFinalizers.
                }
            }
        }

        private sealed class TestPluginLoadContext : AssemblyLoadContext
        {
            private readonly AssemblyDependencyResolver resolver;

            public TestPluginLoadContext(string basePath)
                : base(isCollectible: true)
            {
                resolver = new AssemblyDependencyResolver(basePath);
            }

            protected override System.Reflection.Assembly? Load(System.Reflection.AssemblyName assemblyName)
            {
                var path = resolver.ResolveAssemblyToPath(assemblyName);
                return path != null ? LoadFromAssemblyPath(path) : null;
            }
        }
    }
}
#endif
