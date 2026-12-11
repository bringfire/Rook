using System;
using System.Collections.Generic;
using System.Linq;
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

            public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request) =>
                CadApiResponse.Ok(new CadDwgHealthResponse
                {
                    Healthy = request.IncludeAudit && request.FilePath != null ? "true" : "unknown",
                    Target = new CadDwgHealthTargetInfo
                    {
                        Mode = request.FilePath != null ? "file" : "editor",
                        FilePath = request.FilePath,
                    },
                    Audit = new CadDwgAuditInfo
                    {
                        Checked = request.IncludeAudit && request.FilePath != null,
                        Findings = new[] { "Sample line 1", "Sample line 2" },
                        FindingsTotalCount = 2,
                        FindingsReturnedCount = 2,
                        TotalErrorsFound = 0,
                        ReportAvailable = request.IncludeAudit && request.FilePath != null,
                        ReportStatus = request.IncludeAudit && request.FilePath != null ? "parsed" : "skipped",
                    },
                });

            public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request) =>
                CadApiResponse.Ok(new CadOperationReceiptListResponse
                {
                    HostSessionId = "fake-session",
                    Kept = 256,
                    RetainedTtlSeconds = 900,
                });

            public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) =>
                CadApiResponse.Ok(new CadRecoverDwgResponse
                {
                    HostSessionId = "fake-session",
                    OperationId = request.OperationId ?? "fake-op",
                    Mode = request.InPlace ? "in_place" : "copy",
                    SourcePath = request.FilePath,
                    OutputPath = request.OutputPath ?? request.FilePath,
                });

            public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request) =>
                CadApiResponse.Ok(new CadManageXrefResponse
                {
                    HostSessionId = "fake-session",
                    OperationId = request.OperationId ?? "fake-op",
                    Action = request.Action,
                    DocumentSaved = false,
                    AffectedCount = 1,
                    ReturnedCount = 1,
                });

            public CadWriteDwgRequest? LastWriteDwgRequest { get; private set; }
            public CadEditDwgRequest? LastEditDwgRequest { get; private set; }

            public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request)
            {
                LastWriteDwgRequest = request;
                return CadApiResponse.Ok(new CadWriteDwgResponse
                {
                    HostSessionId = "fake-session",
                    OperationId = request.OperationId ?? "fake-op",
                    CommitState = "committed",
                    Mode = string.IsNullOrEmpty(request.OutputPath) ? "multi_file_by_layer" : "single_file",
                    RhinoDocumentSerialNumber = request.DocumentSerialNumber ?? 1,
                    TargetVersion = request.TargetVersion,
                    TargetUnits = request.TargetUnits ?? "millimeters",
                    TotalExportedFiles = 1,
                    FilesReturnedCount = 1,
                });
            }

            public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request)
            {
                LastEditDwgRequest = request;
                return CadApiResponse.Ok(new CadEditDwgResponse
                {
                    HostSessionId = "fake-session",
                    OperationId = request.OperationId ?? "fake-op",
                    CommitState = "committed",
                    Mode = request.EffectiveInPlace ? "in_place" : "copy",
                    FilePath = request.FilePath,
                    OutputPath = request.OutputPath ?? request.FilePath,
                    AppliedCount = request.Operations.Count,
                    ReturnedCount = request.Operations.Count,
                });
            }

            public CadImportToRhinoRequest? LastImportRequest { get; private set; }
            public CadDiffRequest? LastDiffRequest { get; private set; }

            public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request)
            {
                LastImportRequest = request;
                return CadApiResponse.Ok(new CadImportToRhinoResponse
                {
                    HostSessionId = "fake-session",
                    OperationId = request.OperationId ?? "fake-op",
                    CommitState = "committed",
                    Mode = string.IsNullOrEmpty(request.OutputPath) ? "live_rhino" : "standalone_3dm",
                    SourceMode = string.IsNullOrEmpty(request.FilePath) ? "document" : "file",
                    FilePath = request.FilePath,
                    DocumentKey = request.DocumentKey,
                    RhinoDocumentSerialNumber = string.IsNullOrEmpty(request.OutputPath) ? 1u : null,
                    Model3dmPath = request.OutputPath,
                    SourceUnits = "millimeters",
                    TargetUnits = "millimeters",
                    UnitScale = 1.0,
                });
            }

            public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request)
            {
                LastDiffRequest = request;
                return CadApiResponse.Ok(new CadDiffResponse
                {
                    HostSessionId = "fake-session",
                    RhinoDocumentSerialNumber = request.DocumentSerialNumber ?? 1u,
                    SourceMode = "file",
                    MatchBy = request.Matching?.MatchBy ?? "provenance",
                    SourceUnits = "millimeters",
                    TargetUnits = "millimeters",
                    UnitScale = 1.0,
                });
            }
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
        public void CadWritePolicy_EnvParsing_RequiresLiteralOne()
        {
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => null));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "0"));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "false"));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "true"));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "yes"));
            Assert.False(CadWritePolicy.IsHostWriteAllowed(_ => "on"));
            Assert.True(CadWritePolicy.IsHostWriteAllowed(_ => "1"));
            Assert.True(CadWritePolicy.IsHostWriteAllowed(_ => " 1 "));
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

        [Theory]
        [InlineData("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\proj\\\\a.dwg\",\"inPlace\":true}", "POST /cad/recover-dwg", "recover_dwg")]
        [InlineData("{\"op\":\"manage_xref\",\"action\":\"reload\",\"all\":true}", "POST /cad/manage-xref", "manage_xref")]
        [InlineData("{\"op\":\"write_dwg\",\"outputPath\":\"C:\\\\proj\\\\out.dwg\"}", "POST /cad/write-dwg", "write_dwg")]
        [InlineData("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\proj\\\\a.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}", "POST /cad/edit-dwg", "edit_dwg")]
        public void Slice3MutatingOps_BlockedInReadOnlyMode_EmitDiagnosticAndProjectDataFields(
            string payload,
            string expectedRoute,
            string expectedOp)
        {
            var activated = false;
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { activated = true; });

            var resp = handler.Dispatch(payload);
            Assert.False(activated);
            Assert.False(resp.Success);
            Assert.Equal(403, resp.HttpStatus);
            Assert.NotNull(resp.Diagnostic);

            using var diag = JsonDocument.Parse(JsonSerializer.Serialize(resp.Diagnostic));
            Assert.Equal("host_read_only", diag.RootElement.GetProperty("reasonCode").GetString());
            Assert.Equal(expectedRoute, diag.RootElement.GetProperty("route").GetString());
            Assert.Equal(expectedOp, diag.RootElement.GetProperty("operation").GetString());

            using var data = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
            Assert.Equal("host_read_only", data.RootElement.GetProperty("errorCode").GetString());
            Assert.False(data.RootElement.GetProperty("retryable").GetBoolean());
            Assert.Equal("not_started", data.RootElement.GetProperty("outcome").GetString());
            Assert.Contains("ROOK_CAD_ALLOW_HOST_WRITES=1", data.RootElement.GetProperty("recommendedNextStep").GetString());
        }

        [Fact]
        public void Slice3Ops_RequestValidationMatrices_EnforceStrictRules()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            // Valid calls
            Assert.Equal(200, handler.Dispatch("{\"op\":\"dwg_health\",\"filePath\":\"C:\\\\p\\\\a.dwg\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\"op_1.a-2\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"outputPath\":\"C:\\\\p\\\\b.dwg\",\"targetVersion\":\"ac1018\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\",\"all\":true}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"attach\",\"filePath\":\"C:\\\\p\\\\x.dwg\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"repath\",\"name\":\"XREF1\",\"filePath\":\"C:\\\\p\\\\x2.dwg\"}").HttpStatus);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"detach\",\"xrefNames\":[\"XREF1\"]}").HttpStatus);

            // Rejections -> 400 invalid_request
            Assert.Equal(400, handler.Dispatch("{\"op\":\"dwg_health\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"documentKey\":\"abc\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"dwg_health\",\"filePath\":\"C:\\\\p\\\\a.dxf\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"dwg_health\",\"maxAuditLines\":0}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\"bad/id\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"outputPath\":\"C:\\\\p\\\\b.dwg\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"targetVersion\":\"ac9999\"}").HttpStatus);

            // manage_xref forbidden combinations / duplicates / null / zero scale
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\"}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\",\"all\":true,\"xrefNames\":[\"X1\"]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\",\"all\":true,\"filePath\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\",\"xrefNames\":[\"x1\",\"X1\"]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"detach\",\"all\":true}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"repath\",\"filePath\":\"C:\\\\p\\\\x.dwg\",\"xrefNames\":[\"a\",\"b\"]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"attach\",\"filePath\":\"C:\\\\p\\\\x.dwg\",\"scale\":[1,0,1]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"attach\",\"filePath\":\"C:\\\\p\\\\x.dwg\",\"name\":null}").HttpStatus);

            // Explicit null rejection on Slice 3 optional/document selectors and options (#12)
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"detach\",\"xrefNames\":[\"X1\"],\"documentKey\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"reload\",\"all\":true,\"operationId\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"outputPath\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"createBackup\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"dwg_health\",\"documentKey\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"dwg_health\",\"includeAudit\":null}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":null}").HttpStatus);
        }

        private sealed class OversizedReceiptRuntime : IRookCadRuntime
        {
            private readonly FakeCadRuntime inner = new FakeCadRuntime();
            public CadStatusResponse Status(CadDiagnosticContext diagnostics) => inner.Status(diagnostics);
            public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) => inner.ActiveDocument(diagnostics);
            public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request) => inner.Xrefs(diagnostics, request);
            public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) => inner.QueryEntities(diagnostics, request);
            public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request) => inner.EntityInfo(diagnostics, request);
            public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) => inner.Capture(diagnostics, request);
            public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) => inner.SelectEntities(diagnostics, request);
            public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) => inner.ClearSelection(diagnostics, request);
            public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) => inner.Zoom(diagnostics, request);
            public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request) => inner.DwgHealth(diagnostics, request);
            public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) =>
                CadApiResponse.Fail(
                    CadErrorCode.SameFileRequiresInPlace,
                    $"Destination '{request.OutputPath}' resolves to source '{request.FilePath}'.",
                    400);
            public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request) => inner.ManageXref(diagnostics, request);
            public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request) => inner.WriteDwg(diagnostics, request);
            public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request) => inner.EditDwg(diagnostics, request);
            public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request) => inner.ImportToRhino(diagnostics, request);
            public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request) => inner.Diff(diagnostics, request);

            public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request)
            {
                var hugeLine = new string('F', 4096);
                var lines = new List<string>(400);
                for (var i = 0; i < 400; i++)
                {
                    lines.Add(hugeLine);
                }

                return CadApiResponse.Ok(new CadOperationReceiptResponse
                {
                    HostSessionId = "s-receipt",
                    OperationId = request.OperationId ?? "op-big",
                    Op = "recover_dwg",
                    State = "committed",
                    Outcome = "committed",
                    HttpStatus = 200,
                    ResultData = new CadRecoverDwgResponse
                    {
                        HostSessionId = "s-receipt",
                        OperationId = request.OperationId ?? "op-big",
                        CommitState = "committed",
                        SourcePath = @"C:\p\a.dwg",
                        OutputPath = @"C:\p\b.dwg",
                        FixAudit = new CadDwgAuditInfo
                        {
                            Checked = true,
                            FixErrors = true,
                            ReportAvailable = true,
                            ReportStatus = "parsed",
                            TotalErrorsFound = 400,
                            FindingsTotalCount = 400,
                            FindingsReturnedCount = 400,
                            Findings = lines,
                        },
                    },
                });
            }
        }

        [Fact]
        public void EnvelopeSizeCap_TrimsOversizedReceiptResultData_AndBoundsValidationErrors()
        {
            var receiptHandler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new OversizedReceiptRuntime(),
                moduleActivator: _ => { });

            var receiptResp = receiptHandler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\"op-big\"}");
            Assert.True(receiptResp.Success);
            Assert.Equal(200, receiptResp.HttpStatus);

            var serializedReceipt = JsonSerializer.Serialize(new { success = receiptResp.Success, data = receiptResp.Data });
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(serializedReceipt) <= CadHandler.MaxBridgeEnvelopeBytes);
            using var receiptJson = JsonDocument.Parse(JsonSerializer.Serialize(receiptResp.Data));
            Assert.Equal("op-big", receiptJson.RootElement.GetProperty("operationId").GetString());
            Assert.Equal("committed", receiptJson.RootElement.GetProperty("state").GetString());
            Assert.True(receiptJson.RootElement.GetProperty("envelopeTruncated").GetBoolean());

            // Huge unexpected property name must be bounded inside error envelope (#19).
            var giantKey = new string('K', 20000);
            var errResp = receiptHandler.Dispatch($"{{\"op\":\"dwg_health\",\"{giantKey}\":1}}");
            Assert.False(errResp.Success);
            Assert.Equal(400, errResp.HttpStatus);
            using var errJson = JsonDocument.Parse(JsonSerializer.Serialize(errResp.Data));
            Assert.Equal("invalid_request", errJson.RootElement.GetProperty("errorCode").GetString());
            Assert.False(errJson.RootElement.GetProperty("retryable").GetBoolean());
            Assert.Equal("not_started", errJson.RootElement.GetProperty("outcome").GetString());
            Assert.True(errJson.RootElement.GetProperty("message").GetString()!.Length < 256);
        }

        private sealed class GiantHealthRuntime : IRookCadRuntime
        {
            private readonly FakeCadRuntime inner = new FakeCadRuntime();

            public CadStatusResponse Status(CadDiagnosticContext diagnostics) => inner.Status(diagnostics);
            public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) => inner.ActiveDocument(diagnostics);
            public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request) => inner.Xrefs(diagnostics, request);
            public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) => inner.QueryEntities(diagnostics, request);
            public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request) => inner.EntityInfo(diagnostics, request);
            public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) => inner.Capture(diagnostics, request);
            public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) => inner.SelectEntities(diagnostics, request);
            public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) => inner.ClearSelection(diagnostics, request);
            public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) => inner.Zoom(diagnostics, request);
            public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request) => inner.OperationReceipt(diagnostics, request);
            public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) => inner.RecoverDwg(diagnostics, request);
            public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request) => inner.ManageXref(diagnostics, request);
            public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request) => inner.WriteDwg(diagnostics, request);
            public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request) => inner.EditDwg(diagnostics, request);
            public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request) => inner.ImportToRhino(diagnostics, request);
            public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request) => inner.Diff(diagnostics, request);

            public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request)
            {
                var hugeLine = new string('X', 4096);
                var lines = new List<string>(400);
                for (var i = 0; i < 400; i++)
                {
                    lines.Add(hugeLine);
                }

                return CadApiResponse.Ok(new CadDwgHealthResponse
                {
                    Healthy = "false",
                    Audit = new CadDwgAuditInfo
                    {
                        Checked = true,
                        ReportAvailable = true,
                        ReportStatus = "parsed",
                        TotalErrorsFound = 400,
                        FindingsTotalCount = 400,
                        FindingsReturnedCount = 400,
                        Findings = lines,
                    },
                });
            }
        }

        [Fact]
        public void EnvelopeSizeCap_TruncatesOversizedPayloadsUnder768KiB()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new GiantHealthRuntime(),
                moduleActivator: _ => { });

            var resp = handler.Dispatch("{\"op\":\"dwg_health\",\"filePath\":\"C:\\\\p\\\\big.dwg\"}");
            Assert.True(resp.Success);
            Assert.Equal(200, resp.HttpStatus);

            var serialized = JsonSerializer.Serialize(new { success = resp.Success, data = resp.Data });
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(serialized) <= CadHandler.MaxBridgeEnvelopeBytes);

            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
            Assert.True(doc.RootElement.GetProperty("envelopeTruncated").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("audit").GetProperty("truncated").GetBoolean());
        }

        private sealed class LargeSlice2AndScalarReceiptRuntime : IRookCadRuntime
        {
            private readonly FakeCadRuntime inner = new FakeCadRuntime();

            public CadStatusResponse Status(CadDiagnosticContext diagnostics) => inner.Status(diagnostics);
            public CadApiResponse ActiveDocument(CadDiagnosticContext diagnostics) => inner.ActiveDocument(diagnostics);
            public CadApiResponse Xrefs(CadDiagnosticContext diagnostics, CadXrefsRequest request) => inner.Xrefs(diagnostics, request);
            public CadApiResponse QueryEntities(CadDiagnosticContext diagnostics, CadQueryEntitiesRequest request) => inner.QueryEntities(diagnostics, request);
            public CadApiResponse Capture(CadDiagnosticContext diagnostics, CadCaptureRequest request) => inner.Capture(diagnostics, request);
            public CadApiResponse SelectEntities(CadDiagnosticContext diagnostics, CadSelectEntitiesRequest request) => inner.SelectEntities(diagnostics, request);
            public CadApiResponse ClearSelection(CadDiagnosticContext diagnostics, CadClearSelectionRequest request) => inner.ClearSelection(diagnostics, request);
            public CadApiResponse Zoom(CadDiagnosticContext diagnostics, CadZoomRequest request) => inner.Zoom(diagnostics, request);
            public CadApiResponse DwgHealth(CadDiagnosticContext diagnostics, CadDwgHealthRequest request) => inner.DwgHealth(diagnostics, request);
            public CadApiResponse RecoverDwg(CadDiagnosticContext diagnostics, CadRecoverDwgRequest request) =>
                CadApiResponse.Fail(
                    CadErrorCode.SameFileRequiresInPlace,
                    $"Destination '{request.OutputPath}' resolves to source '{request.FilePath}'.",
                    400);

            public CadApiResponse EntityInfo(CadDiagnosticContext diagnostics, CadEntityInfoRequest request)
            {
                // ~820 KiB Slice 2 MText payload (> 768 KiB, < 1 MiB) must preserve Slice 2 contract.
                return CadApiResponse.Ok(new CadEntityInfoResponse
                {
                    Entity = new CadEntityRecord
                    {
                        EntityType = "MText",
                        Text = new string('M', 820 * 1024),
                        Identity = new CadEntityIdentity { Handle = request.Handle, EntityKey = "host:" + request.Handle },
                    },
                    ObservedUtc = "2026-12-08T00:00:00Z",
                });
            }

            public CadApiResponse ManageXref(CadDiagnosticContext diagnostics, CadManageXrefRequest request)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.PartialPublication,
                    new string('E', 900 * 1024),
                    500,
                    retryable: false,
                    outcome: "indeterminate",
                    operationId: request.OperationId ?? "op-huge-err",
                    hostSessionId: "sess-1",
                    autocadErrorStatus: "eLockViolation",
                    recommendedNextStep: "Inspect survivingPaths before retrying.",
                    survivingPaths: new { dest = "present" });
            }

            public CadApiResponse OperationReceipt(CadDiagnosticContext diagnostics, CadOperationReceiptRequest request)
            {
                if (string.Equals(request.OperationId, "op-huge-committed-receipt", StringComparison.Ordinal))
                {
                    var huge = new string('W', 4096);
                    var bigWarn = Enumerable.Range(0, 250).Select(_ => huge).ToList();
                    return CadApiResponse.Ok(new CadOperationReceiptResponse
                    {
                        HostSessionId = "sess-1",
                        OperationId = "op-huge-committed-receipt",
                        Op = "write_dwg",
                        State = "committed",
                        Outcome = "committed",
                        Retryable = false,
                        HttpStatus = 200,
                        Message = "Done",
                        ResultData = new CadWriteDwgResponse
                        {
                            HostSessionId = "sess-1",
                            OperationId = "op-huge-committed-receipt",
                            CommitState = "committed",
                            Mode = "multi_file_by_layer",
                            TargetVersion = new string('V', 900 * 1024),
                            TotalExportedFiles = 12,
                            TotalExportedEntities = 345,
                            Warnings = bigWarn,
                        },
                    });
                }

                return CadApiResponse.Ok(new CadOperationReceiptResponse
                {
                    HostSessionId = "sess-1",
                    OperationId = request.OperationId ?? "op-huge-receipt",
                    Op = "edit_dwg",
                    State = "failed",
                    Outcome = "not_committed",
                    Retryable = false,
                    HttpStatus = 422,
                    ErrorCode = "edit_operation_failed",
                    Message = new string('R', 900 * 1024),
                    Details = new { operationIndex = 2, op = "set_layer", handle = "2B", targetErrorCode = "layer_locked" },
                    RecommendedNextStep = "Fix failing operation and retry.",
                    SurvivingPaths = new { dest = "present" },
                });
            }

            public CadApiResponse WriteDwg(CadDiagnosticContext diagnostics, CadWriteDwgRequest request)
            {
                var huge = new string('E', 4096);
                var files = Enumerable.Range(0, 300).Select(i => new CadWriteDwgFileResult
                {
                    ParentLayer = $"L{i}",
                    OutputPath = $@"C:\p\L{i}_{new string('F', 3000)}.dwg",
                    ExportedEntityCount = 1,
                }).ToList();
                return CadApiResponse.Ok(new CadWriteDwgResponse
                {
                    HostSessionId = "sess-1",
                    OperationId = request.OperationId ?? "op-huge-write",
                    CommitState = "committed",
                    Mode = "multi_file_by_layer",
                    TotalExportedFiles = 300,
                    FilesReturnedCount = 300,
                    Files = files,
                    Warnings = new[] { huge },
                });
            }

            public CadApiResponse EditDwg(CadDiagnosticContext diagnostics, CadEditDwgRequest request) =>
                CadApiResponse.Fail(
                    CadErrorCode.EditOperationFailed,
                    new string('Q', 900 * 1024),
                    422,
                    details: new { operationIndex = 2, op = "move_vertex", handle = "3F", targetErrorCode = "hatch_association_broken" },
                    retryable: false,
                    outcome: "not_committed",
                    operationId: request.OperationId ?? "op-huge-edit",
                    hostSessionId: "sess-1");
            public CadApiResponse ImportToRhino(CadDiagnosticContext diagnostics, CadImportToRhinoRequest request) => inner.ImportToRhino(diagnostics, request);
            public CadApiResponse Diff(CadDiagnosticContext diagnostics, CadDiffRequest request) => inner.Diff(diagnostics, request);
        }

        [Fact]
        public void Slice2EntityInfo_820KiBPayload_IsNotBlockedBySlice3SizeCap()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => new LargeSlice2AndScalarReceiptRuntime(),
                moduleActivator: _ => { });

            var resp = handler.Dispatch("{\"op\":\"entity_info\",\"handle\":\"1A\"}");
            Assert.True(resp.Success);
            Assert.Equal(200, resp.HttpStatus);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
            Assert.Equal(820 * 1024, doc.RootElement.GetProperty("entity").GetProperty("text").GetString()!.Length);
        }

        [Fact]
        public void OversizedScalarFailureAndReceipt_PreserveOriginalErrorIdsOutcomeAndSurvivingPathsUnder768KiB()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new LargeSlice2AndScalarReceiptRuntime(),
                moduleActivator: _ => { });

            // 1. Direct failed response with 900 KiB scalar message keeps original error/ids/survivingPaths.
            var failResp = handler.Dispatch("{\"op\":\"manage_xref\",\"action\":\"detach\",\"xrefNames\":[\"X-ARCH\"],\"operationId\":\"op-huge-err\"}");
            Assert.False(failResp.Success);
            Assert.Equal(500, failResp.HttpStatus);
            var failBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { success = failResp.Success, data = failResp.Data, diagnostic = failResp.Diagnostic }));
            Assert.True(failBytes <= CadHandler.MaxBridgeEnvelopeBytes);
            using var failDoc = JsonDocument.Parse(JsonSerializer.Serialize(failResp.Data));
            Assert.Equal("partial_publication", failDoc.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal("indeterminate", failDoc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("op-huge-err", failDoc.RootElement.GetProperty("operationId").GetString());
            Assert.Equal("sess-1", failDoc.RootElement.GetProperty("hostSessionId").GetString());
            Assert.Equal("present", failDoc.RootElement.GetProperty("survivingPaths").GetProperty("dest").GetString());
            Assert.True(failDoc.RootElement.GetProperty("envelopeTruncated").GetBoolean());

            // 2. Receipt response with 900 KiB scalar message preserves Details and survivingPaths under 768 KiB.
            var receiptResp = handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\"op-huge-receipt\"}");
            Assert.True(receiptResp.Success);
            Assert.Equal(200, receiptResp.HttpStatus);
            var receiptBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { success = receiptResp.Success, data = receiptResp.Data }));
            Assert.True(receiptBytes <= CadHandler.MaxBridgeEnvelopeBytes);
            using var receiptDoc = JsonDocument.Parse(JsonSerializer.Serialize(receiptResp.Data));
            Assert.Equal("edit_operation_failed", receiptDoc.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal("not_committed", receiptDoc.RootElement.GetProperty("outcome").GetString());
            Assert.Equal("op-huge-receipt", receiptDoc.RootElement.GetProperty("operationId").GetString());
            Assert.Equal("present", receiptDoc.RootElement.GetProperty("survivingPaths").GetProperty("dest").GetString());
            Assert.Equal(2, receiptDoc.RootElement.GetProperty("details").GetProperty("operationIndex").GetInt32());
            Assert.True(receiptDoc.RootElement.GetProperty("envelopeTruncated").GetBoolean());
        }

        [Fact]
        public void Slice4aOps_EnforceDocumentBindingVerifyGateAndEditTruthTable()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            // 1. documentSerialNumber forwarded for write_dwg; valid serial stripped (panel-lock safe) & invalid serial rejected on edit_dwg
            var wDoc = handler.Dispatch("{\"op\":\"write_dwg\",\"outputPath\":\"C:\\\\p\\\\a.dwg\",\"documentSerialNumber\":42}");
            Assert.Equal(200, wDoc.HttpStatus);
            Assert.Equal((uint)42, fake.LastWriteDwgRequest!.DocumentSerialNumber);
            Assert.Equal(200, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"documentSerialNumber\":42,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"documentSerialNumber\":0,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);

            // 2. verifyAfterWrite=false strictly rejected on BOTH write_dwg and edit_dwg
            Assert.Equal(400, handler.Dispatch("{\"op\":\"write_dwg\",\"outputPath\":\"C:\\\\p\\\\a.dwg\",\"verifyAfterWrite\":false}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"verifyAfterWrite\":false,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);

            // 3. edit_dwg 6-row inPlace x outputPath truth table
            Assert.Equal(200, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.True(fake.LastEditDwgRequest!.EffectiveInPlace);
            Assert.True(fake.LastEditDwgRequest.ReloadReferencingXrefs);

            Assert.Equal(200, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.True(fake.LastEditDwgRequest.EffectiveInPlace);
            Assert.True(fake.LastEditDwgRequest.ReloadReferencingXrefs);

            Assert.Equal(400, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":true,\"outputPath\":\"C:\\\\p\\\\b.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.Equal(400, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":false,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);

            Assert.Equal(200, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"outputPath\":\"C:\\\\p\\\\b.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.False(fake.LastEditDwgRequest.EffectiveInPlace);
            Assert.False(fake.LastEditDwgRequest.ReloadReferencingXrefs);

            Assert.Equal(200, handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":false,\"outputPath\":\"C:\\\\p\\\\b.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}").HttpStatus);
            Assert.False(fake.LastEditDwgRequest.EffectiveInPlace);
            Assert.False(fake.LastEditDwgRequest.ReloadReferencingXrefs);
        }

        [Fact]
        public void Slice4aOversizedCommittedAndEditErrors_PreserveTotalsAndDetailsUnder768KiB()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new LargeSlice2AndScalarReceiptRuntime(),
                moduleActivator: _ => { });

            // 1. Oversized edit_dwg failure retains details across direct failure
            var editFail = handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"operations\":[{\"op\":\"erase\",\"handle\":\"3F\"}],\"operationId\":\"op-huge-edit\"}");
            Assert.False(editFail.Success);
            Assert.Equal(422, editFail.HttpStatus);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(editFail.Data)))
            {
                Assert.Equal("edit_operation_failed", doc.RootElement.GetProperty("errorCode").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("details").GetProperty("operationIndex").GetInt32());
                Assert.Equal("hatch_association_broken", doc.RootElement.GetProperty("details").GetProperty("targetErrorCode").GetString());
                Assert.True(doc.RootElement.GetProperty("envelopeTruncated").GetBoolean());
            }

            // 2. Oversized committed write_dwg response preserves committed 200 + true totals + envelopeTruncated
            var writeOk = handler.Dispatch("{\"op\":\"write_dwg\",\"outputDir\":\"C:\\\\p\",\"operationId\":\"op-huge-write\"}");
            Assert.True(writeOk.Success);
            Assert.Equal(200, writeOk.HttpStatus);
            var writeBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { success = writeOk.Success, data = writeOk.Data }));
            Assert.True(writeBytes <= CadHandler.MaxBridgeEnvelopeBytes);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(writeOk.Data)))
            {
                Assert.Equal("committed", doc.RootElement.GetProperty("commitState").GetString());
                Assert.Equal(300, doc.RootElement.GetProperty("totalExportedFiles").GetInt32());
            }

            // 3. Oversized committed operation_receipt preserves compact committed summary totals
            var committedReceipt = handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\"op-huge-committed-receipt\"}");
            Assert.True(committedReceipt.Success);
            var recBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new { success = committedReceipt.Success, data = committedReceipt.Data }));
            Assert.True(recBytes <= CadHandler.MaxBridgeEnvelopeBytes);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(committedReceipt.Data)))
            {
                var rd = doc.RootElement.GetProperty("resultData");
                Assert.Equal("committed", rd.GetProperty("commitState").GetString());
                Assert.Equal(12, rd.GetProperty("totalExportedFiles").GetInt32());
                Assert.True(rd.GetProperty("truncated").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("envelopeTruncated").GetBoolean());
            }
        }

        [Fact]
        public void OperationId_WhitespaceAndPaddedOverlength_AreRejectedVerbatim()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            foreach (var badOpId in new[] { " job-1", "job-1 ", " " + new string('a', 64) })
            {
                var body = JsonSerializer.Serialize(new
                {
                    op = "recover_dwg",
                    filePath = @"C:\drawings\in.dwg",
                    outputPath = @"C:\drawings\out.dwg",
                    operationId = badOpId,
                });
                var resp = handler.Dispatch(body);
                Assert.False(resp.Success);
                Assert.Equal(400, resp.HttpStatus);
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
                Assert.Equal("invalid_request", doc.RootElement.GetProperty("errorCode").GetString());
            }

            var receiptResp = handler.Dispatch("{\"op\":\"operation_receipt\",\"operationId\":\" job-1 \"}");
            Assert.False(receiptResp.Success);
            Assert.Equal(400, receiptResp.HttpStatus);
        }

        [Fact]
        public void ImmediateErrorAndDiagnostic_MatchSharedPolicyRecommendedNextStep()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new LargeSlice2AndScalarReceiptRuntime(),
                moduleActivator: _ => { });

            var resp = handler.Dispatch("{\"op\":\"recover_dwg\",\"filePath\":\"C:\\\\drawings\\\\a.dwg\",\"outputPath\":\"C:\\\\drawings\\\\a.dwg\"}");
            Assert.False(resp.Success);
            Assert.Equal(400, resp.HttpStatus);

            var expectedNext = CadErrorCode.SameFileRequiresInPlace.GetErrorPolicy().RecommendedNextStep;
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
            Assert.Equal("same_file_requires_in_place", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.Equal(expectedNext, doc.RootElement.GetProperty("recommendedNextStep").GetString());

            using var diagDoc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Diagnostic));
            Assert.Equal(expectedNext, diagDoc.RootElement.GetProperty("recommendedNextStep").GetString());
        }

        [Fact]
        public void EditDwg_ExplicitNullInPlace_IsRejectedWith400InvalidRequest()
        {
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => new FakeCadRuntime(),
                moduleActivator: _ => { });

            var resp = handler.Dispatch("{\"op\":\"edit_dwg\",\"filePath\":\"C:\\\\p\\\\a.dwg\",\"inPlace\":null,\"operations\":[{\"op\":\"erase\",\"handle\":\"1A\"}]}");
            Assert.False(resp.Success);
            Assert.Equal(400, resp.HttpStatus);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(resp.Data));
            Assert.Equal("invalid_request", doc.RootElement.GetProperty("errorCode").GetString());
        }

        [Fact]
        public void WriteDwg_LayerOverrides_PreservesNullIsPlottableWhenOmitted()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => true,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            var resp = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "write_dwg",
                outputPath = @"C:\out\partial.dwg",
                mappingProfile = new
                {
                    layerOverrides = new Dictionary<string, object>
                    {
                        ["A-WALL"] = new { transparencyPercent = 40 },
                        ["A-ANNO"] = new { colorAci = 3, isPlottable = false },
                    },
                },
            }));

            Assert.True(resp.Success);
            Assert.NotNull(fake.LastWriteDwgRequest?.MappingProfile?.LayerOverrides);
            var overrides = fake.LastWriteDwgRequest!.MappingProfile!.LayerOverrides!;
            Assert.Null(overrides["A-WALL"].IsPlottable);
            Assert.Equal(40, overrides["A-WALL"].TransparencyPercent);
            Assert.Equal(false, overrides["A-ANNO"].IsPlottable);
            Assert.Equal(3, overrides["A-ANNO"].ColorAci);

            var badNull = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "write_dwg",
                outputPath = @"C:\out\bad.dwg",
                mappingProfile = new
                {
                    layerOverrides = new Dictionary<string, object?>
                    {
                        ["A-WALL"] = new { isPlottable = (bool?)null },
                    },
                },
            }));
            Assert.False(badNull.Success);
            Assert.Equal(400, badNull.HttpStatus);
        }

        [Fact]
        public void ImportToRhinoAndDiff_BypassHostWriteGate_AndEnforceLexicalPathPolicyBeforeExtension()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            var impResp = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "import_to_rhino",
                filePath = @"C:\proj\A-PLAN.dwg",
                onExisting = "skip",
                layerPolicy = "prefix_root",
            }));
            Assert.True(impResp.Success);
            Assert.Equal("skip", fake.LastImportRequest!.OnExisting);

            var diffResp = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "diff",
                cad = new { filePath = @"C:\proj\A-PLAN.dwg" },
                ownershipManifest = new
                {
                    layers = new Dictionary<string, string> { ["Master*"] = "rhino_owned" },
                    defaultOwner = "shared",
                },
            }));
            Assert.True(diffResp.Success);

            // Lexical ADS must trigger invalid_path_policy BEFORE extension invalid_request
            var adsErr = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "import_to_rhino",
                filePath = @"C:\proj\bad.txt:stream",
            }));
            Assert.False(adsErr.Success);
            Assert.Equal(400, adsErr.HttpStatus);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(adsErr.Data)))
            {
                Assert.Equal("invalid_path_policy", doc.RootElement.GetProperty("errorCode").GetString());
            }

            // Extension error returns invalid_request
            var extErr = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "import_to_rhino",
                outputPath = @"C:\proj\bad.txt",
            }));
            Assert.False(extErr.Success);
            Assert.Equal(400, extErr.HttpStatus);
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(extErr.Data)))
            {
                Assert.Equal("invalid_request", doc.RootElement.GetProperty("errorCode").GetString());
            }
        }

        [Fact]
        public void ImportToRhino_AcceptsFullStandardTargetUnitAllowlist_AndRejectsUnsupported()
        {
            var fake = new FakeCadRuntime();
            var handler = new CadHandler(
                rhinoInsideProvider: () => true,
                hostWriteAllowedProvider: () => false,
                runtimeProvider: () => fake,
                moduleActivator: _ => { });

            foreach (var unit in new[] { "mm", "millimeters", "cm", "meters", "kilometers", "in", "feet", "yards", "miles" })
            {
                var okResp = handler.Dispatch(JsonSerializer.Serialize(new
                {
                    op = "import_to_rhino",
                    filePath = @"C:\proj\A-PLAN.dwg",
                    outputPath = @"C:\proj\out.3dm",
                    targetUnits = unit,
                }));
                Assert.True(okResp.Success);
                Assert.Equal(unit, fake.LastImportRequest!.TargetUnits);
            }

            var badResp = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "import_to_rhino",
                filePath = @"C:\proj\A-PLAN.dwg",
                outputPath = @"C:\proj\out.3dm",
                targetUnits = "parsecs",
            }));
            Assert.False(badResp.Success);
            Assert.Equal(400, badResp.HttpStatus);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(badResp.Data));
            Assert.Equal("invalid_request", doc.RootElement.GetProperty("errorCode").GetString());
        }
    }
}
