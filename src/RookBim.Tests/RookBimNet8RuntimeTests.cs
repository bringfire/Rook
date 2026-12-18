#if NET8_0_OR_GREATER
using Rhino.Runtime.Code.Languages;
using Rook.Bim;
using RookBim.Revit;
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

        [Fact]
        public void InvokeWaitLoadComplete_InvokesOneArgOverloadOnRhino9ShapedRegistry()
        {
            var registry = new Rhino9ShapedLanguageRegistry();

            RevitPythonScriptRunner.InvokeWaitLoadComplete(registry, LanguageSpec.Python3);

            Assert.Equal(LanguageSpec.Python3, registry.WaitSpec);
        }

        [Fact]
        public void InvokeWaitLoadComplete_CreatesDispatchProxyForTwoArgRhino8ShapedRegistry()
        {
            var registry = new Rhino8ShapedLanguageRegistry();

            RevitPythonScriptRunner.InvokeWaitLoadComplete(registry, LanguageSpec.Python3);

            Assert.Equal(LanguageSpec.Python3, registry.WaitSpec);
            Assert.NotNull(registry.Reporter);
        }

        private sealed class Rhino9ShapedLanguageRegistry
        {
            public LanguageSpec? WaitSpec { get; private set; }

            public LanguageSpec[] WaitLoadComplete(LanguageSpec spec)
            {
                WaitSpec = spec;
                return new[] { spec };
            }
        }

        private sealed class Rhino8ShapedLanguageRegistry
        {
            public interface IReporter
            {
                void LoadProgressChanged(object report);
            }

            public LanguageSpec? WaitSpec { get; private set; }
            public IReporter? Reporter { get; private set; }

            public void WaitLoadComplete(LanguageSpec spec, IReporter reporter)
            {
                WaitSpec = spec;
                Reporter = reporter;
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
