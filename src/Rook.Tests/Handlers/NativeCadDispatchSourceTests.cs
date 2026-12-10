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
        [InlineData("Post", "/cad/dwg-health", "HandleCadDwgHealth", "dwg_health")]
        [InlineData("Post", "/cad/operation-receipt", "HandleCadOperationReceipt", "operation_receipt")]
        [InlineData("Post", "/cad/recover-dwg", "HandleCadRecoverDwg", "recover_dwg")]
        [InlineData("Post", "/cad/manage-xref", "HandleCadManageXref", "manage_xref")]
        [InlineData("Post", "/cad/write-dwg", "HandleCadWriteDwg", "write_dwg")]
        [InlineData("Post", "/cad/edit-dwg", "HandleCadEditDwg", "edit_dwg")]
        [InlineData("Post", "/cad/import-to-rhino", "HandleCadImportToRhino", "import_to_rhino")]
        [InlineData("Post", "/cad/diff", "HandleCadDiff", "diff")]
        public void RookServer_RegistersCadRoutesWithCanonicalOps(
            string method,
            string route,
            string handlerName,
            string op)
        {
            var serverSource = ReadSourceFile("src", "RookNative", "RookServer.cpp");
            var proxySource = ReadSourceFile("src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp");
            var handler = ExtractFunction(proxySource, handlerName);

            Assert.Contains($"m_server->{method}(\"{route}\", Rook::Handlers::{handlerName});", serverSource);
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

            var capCs = ReadSourceFile("src", "Rook", "Capabilities", "CapabilityDomainStatus.cs");

            var nativeCadStart = serverSource.IndexOf("Domain(\"cad.rhino_inside_autocad\"", StringComparison.Ordinal);
            Assert.True(nativeCadStart >= 0);
            var nativeCadEnd = serverSource.IndexOf("Domain(\"chat.ui\"", nativeCadStart, StringComparison.Ordinal);
            Assert.True(nativeCadEnd > nativeCadStart);
            var nativeCadBlock = serverSource.Substring(nativeCadStart, nativeCadEnd - nativeCadStart);

            var managedCadStart = capCs.IndexOf("private static CapabilityDomainStatus CadDomain", StringComparison.Ordinal);
            Assert.True(managedCadStart >= 0);
            var managedCadEnd = capCs.IndexOf("private static CapabilityDomainStatus Domain(", managedCadStart, StringComparison.Ordinal);
            Assert.True(managedCadEnd > managedCadStart);
            var managedCadBlock = capCs.Substring(managedCadStart, managedCadEnd - managedCadStart);

            var expectedRoutes = new[]
            {
                "GET /cad/status",
                "GET /cad/active-document",
                "POST /cad/xrefs",
                "POST /cad/query-entities",
                "POST /cad/entity-info",
                "POST /cad/capture",
                "POST /cad/select-entities",
                "POST /cad/clear-selection",
                "POST /cad/zoom",
                "POST /cad/dwg-health",
                "POST /cad/operation-receipt",
                "POST /cad/recover-dwg",
                "POST /cad/manage-xref",
                "POST /cad/write-dwg",
                "POST /cad/edit-dwg",
                "POST /cad/import-to-rhino",
                "POST /cad/diff",
            };

            Assert.Equal(17, Rook.Handlers.CadHandler.ExpectedCadOps.Count);

            static string[] ExtractQuotedStrings(string block)
            {
                return System.Text.RegularExpressions.Regex.Matches(block, "\"([^\"]+)\"")
                    .Cast<System.Text.RegularExpressions.Match>()
                    .Select(m => m.Groups[1].Value)
                    .ToArray();
            }

            // Parse native routes and operations arrays independently of diagnostics array
            var nativeArraysMatch = System.Text.RegularExpressions.Regex.Match(
                nativeCadBlock,
                @"cadStateSource,\s*StringArray\(\{(?<routes>[^}]*)\}\),\s*StringArray\(\{(?<ops>[^}]*)\}\),\s*StringArray\(\{",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(nativeArraysMatch.Success, "Native cad domain routes/operations arrays not found.");
            var nativeRoutes = ExtractQuotedStrings(nativeArraysMatch.Groups["routes"].Value);
            var nativeOps = ExtractQuotedStrings(nativeArraysMatch.Groups["ops"].Value);
            Assert.Equal(expectedRoutes, nativeRoutes);
            Assert.Equal(Rook.Handlers.CadHandler.ExpectedCadOps.ToArray(), nativeOps);

            // Parse managed routes and operations arrays independently of diagnostics parameter
            var managedRoutesMatch = System.Text.RegularExpressions.Regex.Match(
                managedCadBlock,
                @"routes:\s*new\[\]\s*\{(?<routes>[^}]*)\},\s*operations:\s*new\[\]\s*\{(?<ops>[^}]*)\},\s*diagnostics:",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(managedRoutesMatch.Success, "Managed CadDomain routes/operations arrays not found.");
            var managedRoutes = ExtractQuotedStrings(managedRoutesMatch.Groups["routes"].Value);
            var managedOps = ExtractQuotedStrings(managedRoutesMatch.Groups["ops"].Value);
            Assert.Equal(expectedRoutes, managedRoutes);
            Assert.Equal(Rook.Handlers.CadHandler.ExpectedCadOps.ToArray(), managedOps);

            var proxySource = ReadSourceFile("src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp");
            var sendErr = ExtractFunction(proxySource, "SendCadDispatchError");
            Assert.Contains("data[\"retryable\"]", sendErr);
            Assert.Contains("data[\"outcome\"]", sendErr);

            var parseBody = ExtractFunction(proxySource, "ParseCadPostBody");
            Assert.Contains("nlohmann::json::parse_error", parseBody);
            Assert.Contains("ex.byte", parseBody);
            Assert.Contains("kMaxDetailBytes", parseBody);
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
