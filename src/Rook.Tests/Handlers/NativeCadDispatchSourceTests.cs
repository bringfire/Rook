using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class NativeCadDispatchSourceTests
    {
        [Theory]
        [InlineData("Get", "/cad/status", "HandleCadStatus", "status")]
        [InlineData("Get", "/cad/active-document", "HandleCadActiveDocument", "active_document")]
        [InlineData("Post", "/cad/xrefs", "HandleCadXrefs", "xrefs")]
        [InlineData("Post", "/cad/query-entities", "HandleCadQueryEntities", "query_entities")]
        [InlineData("Post", "/cad/entity-info", "HandleCadEntityInfo", "entity_info")]
        [InlineData("Post", "/cad/capture", "HandleCadCapture", "capture")]
        [InlineData("Post", "/cad/select-entities", "HandleCadSelectEntities", "select_entities")]
        [InlineData("Post", "/cad/clear-selection", "HandleCadClearSelection", "clear_selection")]
        [InlineData("Post", "/cad/zoom", "HandleCadZoom", "zoom")]
        public void RookServer_RegistersCadRoutesWithCanonicalOps(
            string method,
            string route,
            string handlerName,
            string op)
        {
            var serverSource = ReadSourceFile("src", "RookNative", "RookServer.cpp");
            var proxySource = ReadSourceFile("src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp");
            var handler = ExtractFunction(proxySource, handlerName);

            Assert.Contains($"m_server->{method}(\"{route}\"", serverSource);
            Assert.Contains($"Rook::Handlers::{handlerName}", serverSource);
            Assert.Contains($"ForwardCadDispatch(req, res, \"{method.ToUpperInvariant()} {route}\", \"{op}\"", handler);
        }

        [Fact]
        public void NativeAndManagedBridge_KeepAbi19AndStructLayoutInLockstep()
        {
            var nativeProxy = ReadSourceFile("src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp");
            var managedRegistrar = ReadSourceFile("src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs");

            Assert.Contains("kGhBridgeAbiVersion = 19", nativeProxy);
            Assert.Contains("BridgeAbiVersion = 19", managedRegistrar);
            Assert.Contains("static_assert(sizeof(GhBridgeRegistration) == 648", nativeProxy);

            var registrationType = typeof(Rook.InternalBridge.NativeGhBridgeRegistrar)
                .GetNestedType("NativeGhBridgeRegistration", System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(registrationType);
            Assert.Equal(648, Marshal.SizeOf(registrationType!));
        }

        [Fact]
        public void ForwardCadDispatch_OverwritesBodyOp_AndIncludesDispatcherSnapshotWhenUnavailable()
        {
            var proxySource = ReadSourceFile("src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp");
            var helper = ExtractFunction(proxySource, "ForwardCadDispatch");

            Assert.Contains("body[\"op\"] = op;", helper);
            Assert.Contains("InvokeCadDispatchWithBody", helper);
            Assert.Contains("BuildCadDispatchCallbackUnavailable", helper);
            Assert.Contains("BuildDispatcherBusySnapshotJson", helper);
            Assert.Contains("ParseCadPostBody", proxySource);
        }

        [Fact]
        public void ManagedCadSources_ContainZeroAutoCadReferences()
        {
            var repoRoot = FindRepoRoot();
            var cadFiles = Directory.GetFiles(Path.Combine(repoRoot, "src", "Rook", "Cad"), "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(cadFiles);
            foreach (var file in cadFiles)
            {
                var text = File.ReadAllText(file);
                Assert.DoesNotContain("Autodesk.AutoCAD", text, StringComparison.Ordinal);
            }

            var handlerText = ReadSourceFile("src", "Rook", "Handlers", "CadHandler.cs");
            Assert.DoesNotContain("Autodesk.AutoCAD", handlerText, StringComparison.Ordinal);
        }

        [Fact]
        public void MainThreadDispatcher_PreservesBusyPrefixAndCapturesCommandNames()
        {
            var header = ReadSourceFile("src", "RookNative", "Threading", "MainThreadDispatcher.h");
            var cpp = ReadSourceFile("src", "RookNative", "Threading", "MainThreadDispatcher.cpp");

            Assert.Contains("FormatDispatcherBusyMessage", header);
            Assert.Contains("RookNative dispatcher is busy: Rhino command is active", cpp);
            Assert.Contains("EnglishCommandName()", cpp);
            Assert.Contains("m_activeCommandNames", cpp);
            Assert.Contains("m_subclassedHwndValid", header);
            Assert.Contains("m_rhinoInside", header);
            Assert.Contains("m_subclassedHwndValid.load", cpp);
            Assert.Contains("m_rhinoInside.load", cpp);
            Assert.Contains("BeginCommandGuardWithName", cpp);
            Assert.Contains("EndCommandGuardWithName", cpp);
            Assert.Contains("WM_NCDESTROY", cpp);
        }

        [Fact]
        public void RookServerCapabilities_UsesCompanionModuleActivationInsteadOfCallbackRegistrationAlone()
        {
            var serverSource = ReadSourceFile("src", "RookNative", "RookServer.cpp");
            Assert.Contains("CompanionDomainBoolOr", serverSource);
            Assert.Contains("CompanionDomainStringOr", serverSource);
            Assert.Contains("const bool cadModuleLoaded = CompanionDomainBoolOr(companionStatus, \"cad.rhino_inside_autocad\", \"loaded\", false);", serverSource);
            Assert.Contains("Evidence(\"module\", \"activated\", cadModuleLoaded)", serverSource);
        }

        [Fact]
        public void NativeShutdownAndExecuteWrapper_IncludeOcctStopAndMcpSysPath()
        {
            var pluginCpp = ReadSourceFile("src", "RookNative", "RookNativePlugin.cpp");
            Assert.Contains("OcctExecutor::ShutdownIfStarted()", pluginCpp);
            Assert.Contains("OnUnloadPlugIn complete", pluginCpp);
            Assert.Contains("CompanionLoadThreadOwner", pluginCpp);
            Assert.Contains("RunCompanionLoadWorker", pluginCpp);
            Assert.Contains("WritePluginLifecycleDiagnostic(const wchar_t* message) noexcept", pluginCpp);
            Assert.Contains("GetModuleHandleExW", pluginCpp);
            Assert.Contains("FreeLibraryAndExitThread", pluginCpp);

            var companionThreadProc = ExtractFunction(pluginCpp, "CompanionLoadThreadProc");
            Assert.Contains("RunCompanionLoadWorker();", companionThreadProc);
            Assert.Contains("::FreeLibraryAndExitThread(hPinnedModule, 0);", companionThreadProc);

            var exitInstance = ExtractFunction(pluginCpp, "ExitInstance() override");
            Assert.DoesNotContain("WritePluginLifecycleDiagnostic", exitInstance);

            var occtCpp = ReadSourceFile("src", "RookNative", "SceneGraph", "OcctExecutor.cpp");
            Assert.Contains("ROOKNATIVE_EXPORTS", occtCpp);
            Assert.Contains("RtlDllShutdownInProgress", occtCpp);
            Assert.Contains("GetModuleHandleExW", occtCpp);
            Assert.Contains("FreeLibraryAndExitThread", occtCpp);

            var registrarCs = ReadSourceFile("src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs");
            Assert.Contains("GetModuleHandleExW", registrarCs);
            Assert.Contains("FreeLibrary", registrarCs);

            var commandCpp = ReadSourceFile("src", "RookNative", "Handlers", "CommandHandler.cpp");
            Assert.Contains("ROOK_MCP_SRC_DIR", commandCpp);
            Assert.Contains("'mcp_server', 'src'", commandCpp);
        }

        private static string ReadSourceFile(params string[] parts)
        {
            var path = Path.Combine(new[] { FindRepoRoot() }.Concat(parts).ToArray());
            return File.ReadAllText(path);
        }

        private static string ExtractFunction(string source, string name)
        {
            var idx = source.IndexOf(name, StringComparison.Ordinal);
            Assert.True(idx >= 0, $"Function '{name}' not found.");
            var braceStart = source.IndexOf('{', idx);
            Assert.True(braceStart >= 0, $"Opening brace for '{name}' not found.");
            var depth = 0;
            for (var i = braceStart; i < source.Length; i++)
            {
                if (source[i] == '{') depth++;
                else if (source[i] == '}')
                {
                    depth--;
                    if (depth == 0)
                    {
                        return source.Substring(idx, i - idx + 1);
                    }
                }
            }
            throw new InvalidOperationException($"Unclosed brace in '{name}'.");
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
            throw new DirectoryNotFoundException("Could not locate repo root.");
        }
    }
}
