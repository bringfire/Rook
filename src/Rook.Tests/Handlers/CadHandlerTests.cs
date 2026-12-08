using System.Collections.Generic;
using System.Text.Json;
using Rook.Cad;
using Rook.Handlers;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class CadHandlerTests
    {
        private sealed class FakeCadRuntime : IRookCadRuntime
        {
            public CadXrefsRequest? LastXrefsRequest { get; private set; }
            public CadEntityInfoRequest? LastEntityInfoRequest { get; private set; }

            public CadStatusResponse Status(CadDiagnosticContext diagnostics) => new CadStatusResponse
            {
                Available = true,
                ModuleState = "ready",
                ModuleSource = "fake",
                HostProcess = "acad",
                ClrVersion = ".NET 8.0",
                RhinoInside = true,
                AutoCadVersion = "25.0",
                RhinoInsideAutoCadVersion = "1.3.13",
                OpenDocuments = new List<CadOpenDocumentSummary>
                {
                    new CadOpenDocumentSummary
                    {
                        DocumentKey = "abc123",
                        Path = @"C:\drawings\plan.dwg",
                        Name = "plan.dwg",
                        Active = true,
                        Modified = false,
                        NeverSaved = false,
                        ReadOnly = false,
                    }
                },
            };

            public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) =>
                CadApiResponse.Ok(new CadActiveDocumentResponse
                {
                    Document = new CadOpenDocumentSummary
                    {
                        DocumentKey = "abc123",
                        Path = @"C:\drawings\plan.dwg",
                        Name = "plan.dwg",
                        Active = true,
                        Modified = false,
                        NeverSaved = false,
                        ReadOnly = false,
                    },
                    OpenDocumentCount = 1,
                    WritePolicy = "read_only",
                });

            public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request)
            {
                LastXrefsRequest = request;
                return CadApiResponse.Ok(new CadXrefsResponse
                {
                    XrefCount = 1,
                    TotalXrefs = 1,
                    Truncated = false,
                    Xrefs = new List<CadXrefNodeInfo>
                    {
                        new CadXrefNodeInfo { Name = "X-ARCH", Status = "resolved", PathType = "relative" },
                    },
                    ObservedUtc = "2026-12-08T00:00:00Z",
                });
            }

            public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) =>
                CadApiResponse.Ok(new CadQueryEntitiesResponse
                {
                    TotalMatched = 1,
                    ReturnedCount = 1,
                    Offset = request.Offset,
                    Limit = request.Limit,
                    Truncated = false,
                    XrefsTraversed = request.IncludeXrefs ? new[] { "X-ARCH" } : System.Array.Empty<string>(),
                    Entities = new List<CadEntityRecord>
                    {
                        new CadEntityRecord
                        {
                            EntityType = "DBText",
                            Layer = "X-ARCH|A-ANNO-TEXT",
                            EffectiveLayer = "A-ANNO-TEXT",
                            Identity = new CadEntityIdentity
                            {
                                Handle = "1A4F",
                                InXref = true,
                                HostXrefName = "X-ARCH",
                                EntityKey = "xref:X-ARCH@10:1A4F",
                            },
                        },
                    },
                    ObservedUtc = "2026-12-08T00:00:00Z",
                });

            public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request)
            {
                LastEntityInfoRequest = request;
                return CadApiResponse.Ok(new CadEntityInfoResponse
                {
                    Entity = new CadEntityRecord
                    {
                        EntityType = "Polyline",
                        Identity = new CadEntityIdentity { Handle = request.Handle, EntityKey = "host:" + request.Handle },
                    },
                    ObservedUtc = "2026-12-08T00:00:00Z",
                });
            }

            public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) =>
                CadApiResponse.Ok(new CadCaptureResponse
                {
                    FilePath = @"C:\Temp\capture.png",
                    Width = request.Width,
                    Height = request.Height,
                    ActiveLayout = request.Layout ?? "Model",
                    TileMode = true,
                });

            public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) =>
                CadApiResponse.Ok(new CadSelectEntitiesResponse
                {
                    SelectedCount = request.Handles.Count,
                    ResolvedHandles = request.Handles,
                    Zoomed = request.Zoom,
                });

            public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) =>
                CadApiResponse.Ok(new CadClearSelectionResponse
                {
                    Cleared = true,
                });

            public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) =>
                CadApiResponse.Ok(new CadZoomResponse
                {
                    Mode = request.Mode,
                    ActiveLayout = "Model",
                });
        }

        [Fact]
        public void Dispatch_MissingOp_Returns400InvalidRequest()
        {
            var handler = new CadHandler(() => true);
            var response = handler.Dispatch("{}");

            Assert.False(response.Success);
            Assert.Equal(400, response.HttpStatus);
            var json = JsonSerializer.Serialize(response.Data);
            Assert.Contains("invalid_request", json);
        }

        [Fact]
        public void Dispatch_UnknownOp_Returns400InvalidRequest()
        {
            var handler = new CadHandler(() => true);
            var response = handler.Dispatch("{\"op\":\"drop_database\"}");

            Assert.False(response.Success);
            Assert.Equal(400, response.HttpStatus);
            var json = JsonSerializer.Serialize(response.Data);
            Assert.Contains("Unknown CAD op", json);
        }

        [Fact]
        public void Dispatch_StandaloneStatus_ReportsWrongHostAndReadOnlyPolicy()
        {
            var handler = new CadHandler(() => false, () => false);
            var response = handler.Dispatch("{\"op\":\"status\"}");

            Assert.True(response.Success);
            Assert.Equal(200, response.HttpStatus);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(response.Data));
            Assert.False(doc.RootElement.GetProperty("available").GetBoolean());
            Assert.Equal("wrong_host", doc.RootElement.GetProperty("moduleState").GetString());
            Assert.Equal("not_rhino_inside_autocad", doc.RootElement.GetProperty("reasonCode").GetString());
            Assert.Equal("read_only", doc.RootElement.GetProperty("writePolicy").GetString());
        }

        [Fact]
        public void Dispatch_StatusAndActiveDocument_WithFakeRuntime_ReturnsExpectedEnvelopes()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            var statusResp = handler.Dispatch("{\"op\":\"status\"}");
            Assert.True(statusResp.Success);
            Assert.Equal(200, statusResp.HttpStatus);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(statusResp.Data)))
            {
                Assert.True(doc.RootElement.GetProperty("available").GetBoolean());
                Assert.Equal("ready", doc.RootElement.GetProperty("moduleState").GetString());
                Assert.Equal("read_only", doc.RootElement.GetProperty("writePolicy").GetString());
                Assert.Equal("1.3.13", doc.RootElement.GetProperty("rhinoInsideAutoCadVersion").GetString());
            }

            var activeResp = handler.Dispatch("{\"op\":\"active_document\"}");
            Assert.True(activeResp.Success);
            Assert.Equal(200, activeResp.HttpStatus);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(activeResp.Data)))
            {
                Assert.Equal("abc123", doc.RootElement.GetProperty("document").GetProperty("documentKey").GetString());
                Assert.Equal(1, doc.RootElement.GetProperty("openDocumentCount").GetInt32());
            }
        }

        [Fact]
        public void MutationGate_BlocksMutatingOpsByDefault_AndAllowsWhenOptedIn()
        {
            var blockedHandler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            var blocked = blockedHandler.DispatchWithMutationGateForTests("write_dwg", isMutating: true);
            Assert.False(blocked.Success);
            Assert.Equal(403, blocked.HttpStatus);
            var blockedJson = JsonSerializer.Serialize(blocked.Data);
            Assert.Contains("host_read_only", blockedJson);

            var allowedHandler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            var allowed = allowedHandler.DispatchWithMutationGateForTests("write_dwg", isMutating: true);
            // Passes the HostReadOnly gate and reaches op routing (which rejects unknown op 400).
            Assert.Equal(400, allowed.HttpStatus);
        }

        [Fact]
        public void CadWritePolicy_EnvParsing_DefaultsToReadOnly()
        {
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => null));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "0"));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "false"));
            Assert.True(CadWritePolicy.IsHostWriteAllowed(_ => "1"));
            Assert.True(CadWritePolicy.IsHostWriteAllowed(_ => "true"));
            Assert.Equal("read_only", CadWritePolicy.EffectiveMode(false));
            Assert.Equal("read_write", CadWritePolicy.EffectiveMode(true));
        }

        [Fact]
        public void UnavailableRuntime_PreservesObservedRhinoInsideFlagAcrossFailures()
        {
            var missingInRia = new RookCadUnavailableRuntime(
                "rookcad_module_not_found",
                "Missing RookCad.dll");
            var riaStatus = missingInRia.Status(new CadDiagnosticContext
            {
                Operation = "status",
                ObservedRhinoInside = true,
            });
            Assert.True(riaStatus.RhinoInside);
            Assert.Equal("rookcad_module_not_found", riaStatus.ReasonCode);

            var standalone = new RookCadUnavailableRuntime(
                "not_rhino_inside_autocad",
                "Standalone Rhino");
            var standaloneStatus = standalone.Status(new CadDiagnosticContext
            {
                Operation = "status",
                ObservedRhinoInside = false,
            });
            Assert.False(standaloneStatus.RhinoInside);
            Assert.Equal("not_rhino_inside_autocad", standaloneStatus.ReasonCode);
        }

        [Fact]
        public void ModuleLoader_TryActivateCore_RefreshesCompanionStatusOnActivation()
        {
            RookCadRuntimeRegistry.ResetForTests();
            RookCadModuleLoader.ResetForTests();
            var refreshCount = 0;

            try
            {
                var ok = RookCadModuleLoader.TryActivateCore(
                    new CadDiagnosticContext { Operation = "status", ObservedRhinoInside = true },
                    supportedRuntimeCheck: () => true,
                    candidateResolver: () => new[] { "fake\\RookCad.dll" },
                    fileExists: _ => true,
                    assemblyLoader: _ => typeof(CadHandlerTests).Assembly,
                    reflectedActivation: _ => RookCadRuntimeRegistry.Install(
                        new FakeCadRuntime(),
                        source: "RookCad.dll",
                        moduleState: "ready"),
                    onStateChanged: () => refreshCount++);

                Assert.True(ok);
                Assert.Equal(1, refreshCount);
                Assert.Equal("RookCad.dll", RookCadRuntimeRegistry.Source);
                Assert.Equal("ready", RookCadRuntimeRegistry.ModuleState);
            }
            finally
            {
                RookCadRuntimeRegistry.ResetForTests();
                RookCadModuleLoader.ResetForTests();
            }
        }

        [Fact]
        public void ExpectedCadOps_AllHaveExplicitOpClassification()
        {
            foreach (var op in CadHandler.ExpectedCadOps)
            {
                Assert.True(
                    CadHandler.OpClassifications.TryGetValue(op, out _),
                    $"Missing OpClassifications entry for '{op}'.");
            }
        }

        [Fact]
        public void Dispatch_Slice2Ops_ValidateAndForwardToRuntime()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            // Read-only + UI-sync ops must all work even while HostWritePolicy is read_only.
            Assert.Equal(200, handler.Dispatch("{\"op\":\"xrefs\",\"includeGhosts\":true}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"query_entities\",\"types\":[\"text\"],\"limit\":50}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"0x1a4f\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"capture\",\"width\":800,\"height\":600}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"select_entities\",\"handles\":[\"1a4f\"],\"zoom\":true}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"clear_selection\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"zoom\",\"mode\":\"bounds\",\"min\":[0,0,0],\"max\":[10,10,0]}").HttpStatus);

            // Validation failures -> 400 invalid_request.
            Assert.Equal(400, handler.Dispatch("{\"op\":\"query_entities\",\"limit\":0}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"query_entities\",\"unknownField\":1}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"NOT_HEX\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"capture\",\"width\":32}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"select_entities\",\"handles\":[]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"zoom\",\"mode\":\"entities\",\"handles\":[]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"zoom\",\"mode\":\"bounds\",\"min\":[5,0,0],\"max\":[1,1,0]}").HttpStatus);
        }

        [Fact]
        public void Dispatch_Slice2Ops_AcceptAndStripValidDocumentSerialNumber_AndRejectInvalid()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            Assert.Equal(200, handler.Dispatch("{\"op\":\"xrefs\",\"documentSerialNumber\":1}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"query_entities\",\"documentSerialNumber\":2}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"1a4f\",\"documentSerialNumber\":1}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"capture\",\"documentSerialNumber\":null}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"select_entities\",\"handles\":[\"1a4f\"],\"documentSerialNumber\":1}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"clear_selection\",\"documentSerialNumber\":1}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"zoom\",\"mode\":\"extents\",\"documentSerialNumber\":1}").HttpStatus);

            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"documentSerialNumber\":0}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"documentSerialNumber\":-3}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"documentSerialNumber\":\"1\"}").HttpStatus);
        }

        [Fact]
        public void Dispatch_XrefsPaginationAndEntityInfoChainSpace_ValidateAndNormalize()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            var xrefsRes = handler.Dispatch("{\"op\":\"xrefs\",\"includeInsertions\":false,\"limit\":50,\"offset\":10,\"maxInsertionsPerXref\":75}");
            Assert.Equal(200, xrefsRes.HttpStatus);
            Assert.NotNull(fake.LastXrefsRequest);
            Assert.False(fake.LastXrefsRequest!.IncludeInsertions);
            Assert.Equal(50, fake.LastXrefsRequest.Limit);
            Assert.Equal(10, fake.LastXrefsRequest.Offset);
            Assert.Equal(75, fake.LastXrefsRequest.MaxInsertionsPerXref);

            var xrefsDefaultRes = handler.Dispatch("{\"op\":\"xrefs\"}");
            Assert.Equal(200, xrefsDefaultRes.HttpStatus);
            Assert.Equal(200, fake.LastXrefsRequest!.MaxInsertionsPerXref);

            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"limit\":0}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"offset\":-1}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"maxInsertionsPerXref\":0}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"xrefs\",\"maxInsertionsPerXref\":2001}").HttpStatus);

            var infoRes = handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"0x002f\",\"hostXrefHandle\":\"0x1a>002b\",\"space\":\"block:DoorTag\"}");
            Assert.Equal(200, infoRes.HttpStatus);
            Assert.NotNull(fake.LastEntityInfoRequest);
            Assert.Equal("2F", fake.LastEntityInfoRequest!.Handle);
            Assert.Equal("1A>2B", fake.LastEntityInfoRequest.HostXrefHandle);
            Assert.Equal("block:DoorTag", fake.LastEntityInfoRequest.Space);

            Assert.Equal(400, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"1A\",\"hostXrefHandle\":\"1A>\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"1A\",\"hostXrefHandle\":\">1A\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"1A\",\"hostXrefHandle\":\"1A>ZZZ\"}").HttpStatus);
        }

        [Fact]
        public void CapabilityDomainStatusBuilder_PropagatesWrongHost_WhenRegistryRecordsWrongHost()
        {
            RookCadRuntimeRegistry.ResetForTests();
            try
            {
                RookCadRuntimeRegistry.Install(
                    new RookCadUnavailableRuntime(
                        "not_rhino_inside_autocad",
                        "Wrong host",
                        moduleSource: "RookCad.dll",
                        moduleState: "wrong_host"),
                    source: "RookCad.dll",
                    moduleState: "wrong_host");

                var domains = Rook.Capabilities.CapabilityDomainStatusBuilder.BuildCompanionDomains(
                    rhinoInside: true,
                    startupComplete: true,
                    bridgeRegistered: true,
                    panelsRegistered: false);

                var cadDomain = Assert.Single(domains, d => d.DomainId == "cad.rhino_inside_autocad");
                Assert.False(cadDomain.Loaded);
                Assert.Equal("blocked_by_host", cadDomain.State);
                Assert.False(cadDomain.Ready);
                Assert.Equal("not_rhino_inside_autocad", cadDomain.ReasonCode);
            }
            finally
            {
                RookCadRuntimeRegistry.ResetForTests();
            }
        }
    }
}
