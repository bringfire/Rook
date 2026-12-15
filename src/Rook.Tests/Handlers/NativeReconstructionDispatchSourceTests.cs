using System.IO;
using Xunit;

namespace Rook.Tests.Handlers;

public sealed class NativeReconstructionDispatchSourceTests
{
    [Fact]
    public void RookServer_RegistersReconstructionRoutes()
    {
        var text = File.ReadAllText(Path.Combine(RepoRoot, "src", "RookNative", "RookServer.cpp"));

        Assert.Contains(@"""/reconstruction/2d-to-3d/models""", text);
        Assert.Contains(@"""/reconstruction/2d-to-3d/jobs""", text);
        Assert.Contains(@"""/reconstruction/2d-to-3d/import""", text);
    }

    [Fact]
    public void NativeBridge_HasDedicatedReconstructionDispatch()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "GrasshopperProxyHandler.h"));

        Assert.Contains("HasReconstructionDispatchRegistration", text);
        Assert.Contains("InvokeReconstructionDispatchWithBody", text);
    }

    [Fact]
    public void BridgeAbiVersion_IsBumpedOnBothSides()
    {
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "Rook",
            "InternalBridge",
            "NativeGhBridgeRegistrar.cs"));
        var native = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "GrasshopperProxyHandler.cpp"));

        Assert.Contains("BridgeAbiVersion = 19", managed);
        Assert.Contains("kGhBridgeAbiVersion = 19", native);
        Assert.Contains("CanvasDirectorDispatch", managed);
        Assert.Contains("canvas_director_dispatch", native);
        Assert.Contains("ReconstructionDispatch", managed);
        Assert.Contains("reconstruction_dispatch", native);
    }

    [Fact]
    public void NativeBridge_RoutesCleanupPreparedImportThroughOffUiDispatch()
    {
        // The native import handler emits a cleanup_prepared_import op on post-prepare failure. The
        // managed bridge must accept it as an off-UI op; otherwise it is rejected 400 and prepared OBJ
        // bundles leak. Assert the case is grouped with the other off-UI dispatch ops.
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "Rook",
            "InternalBridge",
            "NativeGhBridgeRegistrar.cs"));

        var recordCase = managed.IndexOf(
            "case ReconstructionOpHandler.OpRecordImport:",
            System.StringComparison.Ordinal);
        Assert.True(recordCase >= 0, "Reconstruction off-UI dispatch group not found.");

        var cleanupCase = managed.IndexOf(
            "case ReconstructionOpHandler.OpCleanupPreparedImport:",
            System.StringComparison.Ordinal);
        // The off-UI callback that follows the reconstruction case labels (ExecuteOffUiApiResponseCallback
        // also appears in earlier dispatch switches, so search from the record case forward).
        var offUiCall = managed.IndexOf(
            "return ExecuteOffUiApiResponseCallback",
            recordCase,
            System.StringComparison.Ordinal);

        Assert.True(offUiCall > recordCase, "Off-UI callback should follow the off-UI case labels.");
        Assert.InRange(cleanupCase, recordCase, offUiCall);
    }

    [Fact]
    public void NativeImportRoute_IsHybridAndStampsReconstructionMetadata()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));

        Assert.Contains("HandleReconstructionImport", text);
        Assert.Contains("ObjectDiffTracker", text);
        Assert.Contains("prepare_import", text);
        Assert.Contains("record_import", text);
        Assert.Contains("rook.reconstruction.package_id", text);
        Assert.Contains("rook.reconstruction.job_id", text);
        Assert.Contains("rook.reconstruction.import_id", text);
        Assert.Contains("rook.reconstruction.asset_role", text);
        Assert.Contains("\"association_failed\"", text);
        Assert.Contains("\"import_history_failed\"", text);
    }

    [Fact]
    public void ReconstructionDispatchFailures_UseStructuredFailureEnvelope()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "GrasshopperProxyHandler.cpp"));
        var forward = ExtractFunction(text, "void ForwardReconstructionDispatch");

        Assert.Contains("SendReconstructionDispatchError", text);
        Assert.Contains("\"code\"", text);
        Assert.Contains("\"message\"", text);
        Assert.Contains("\"retryable\"", text);
        Assert.DoesNotContain("CRookServer::SendError(", forward);
    }

    [Fact]
    public void ReconstructionImportPrepareFailures_UseStructuredFailureEnvelope()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var prepare = ExtractFunction(text, "static bool TryPrepareReconstructionImport");

        Assert.Contains("SendReconstructionImportFailure", prepare);
        Assert.Contains("\"code\"", text);
        Assert.Contains("\"message\"", text);
        Assert.Contains("\"retryable\"", text);
        Assert.DoesNotContain("CRookServer::SendError(", prepare);
    }

    [Fact]
    public void ReconstructionImport_DelegatesObjBundleStagingToManagedPrepare()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var handler = ExtractFunction(text, "void HandleReconstructionImport");

        Assert.Contains("body[\"import_id\"] = importId;", handler);
        Assert.DoesNotContain("StageReconstructionImportBundle", text);
        Assert.DoesNotContain("copy_file", handler);
    }

    [Fact]
    public void ReconstructionImport_RecordsStagedAndSourcePaths()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var handler = ExtractFunction(text, "void HandleReconstructionImport");

        Assert.Contains("recordBody[\"path\"] = importResult.data[\"path\"];", handler);
        Assert.Contains("recordBody[\"source_path\"]", handler);
    }

    [Fact]
    public void ReconstructionImport_AppliesPreparedMaterialRepairToImportedObjects()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var handler = ExtractFunction(text, "void HandleReconstructionImport");

        Assert.Contains("static bool ApplyReconstructionMaterialRepair", text);
        Assert.Contains("const nlohmann::json materialRepair = plan.value(", handler);
        Assert.Contains("\"material_repair\"", handler);
        Assert.Contains("ApplyReconstructionMaterialRepair(", handler);
        Assert.Contains("newIds", handler);
        Assert.Contains("materialRepair", handler);

        // Generalized maps[] binding (base_color + normal)
        Assert.Contains("materialRepair[\"maps\"]", text);
        Assert.Contains("ON_Texture::TYPE::pbr_base_color_texture", text);
        Assert.Contains("ON_Texture::TYPE::pbr_bump_texture", text);
        // The file-local channel table encodes the exact per-channel tuples
        // {channel, ON_Texture::TYPE, treatAsLinear, legacyMirror}. Compare whitespace-stripped
        // so source formatting is irrelevant.
        var compact = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", "");
        Assert.Contains("{\"base_color\",ON_Texture::TYPE::pbr_base_color_texture,false,true}", compact);
        Assert.Contains("{\"normal\",ON_Texture::TYPE::pbr_bump_texture,true,false}", compact);
        Assert.Contains("{\"roughness\",ON_Texture::TYPE::pbr_roughness_texture,true,false}", compact);
        Assert.Contains("{\"metallic\",ON_Texture::TYPE::pbr_metallic_texture,true,false}", compact);
        Assert.Contains("ON_Texture::TYPE::pbr_roughness_texture", text);
        Assert.Contains("ON_Texture::TYPE::pbr_metallic_texture", text);
        Assert.Contains("m_bTreatAsLinear = binding->treatAsLinear", text);
        Assert.Contains("ON_FileReference::CreateFromFullPath", text);
        Assert.Contains("mat.ToPhysicallyBased();", text);

        // Strict contract: unknown channel + non-object entry are reported, not skipped
        Assert.Contains("Unknown material repair channel", text);
        Assert.Contains("Material repair map entry was not an object", text);

        // Assignment + result flags
        Assert.Contains("attrs.SetMaterialSource(ON::material_from_object);", text);
        Assert.Contains("attrs.m_material_index = matIdx;", text);
        Assert.Contains("wr.data[\"material_repair_applied\"]", handler);

        // Non-fatal guarantee: import success is gated on association, not material repair
        Assert.Contains("wr.success = associated;", handler);

        // Legacy bitmap mirror is added AFTER SynchronizeLegacyMaterial() so synchronize cannot
        // clobber it — preserves non-PBR display, no regression.
        var repairFn = ExtractFunction(text, "static bool ApplyReconstructionMaterialRepair");
        var syncIdx = repairFn.IndexOf("SynchronizeLegacyMaterial", System.StringComparison.Ordinal);
        var legacyBitmapIdx = repairFn.IndexOf(
            "ON_Texture::TYPE::bitmap_texture", System.StringComparison.Ordinal);
        Assert.True(syncIdx >= 0 && legacyBitmapIdx >= 0, "Both synchronize and legacy bitmap must be present.");
        Assert.True(
            syncIdx < legacyBitmapIdx,
            "SynchronizeLegacyMaterial() must run before the legacy bitmap_texture mirror is added.");
    }

    [Fact]
    public void ReconstructionImport_CleansPreparedBundleBeforePreRecordFailureReturns()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var handler = ExtractFunction(text, "void HandleReconstructionImport");

        Assert.Contains("CleanupPreparedReconstructionImport(plan);", handler);
        Assert.Contains("if (!importResult.data.contains(\"imported_ids\"))", handler);
        Assert.True(
            handler.IndexOf("CleanupPreparedReconstructionImport(plan);", System.StringComparison.Ordinal)
            < handler.IndexOf("if (!importResult.data.contains(\"imported_ids\"))", System.StringComparison.Ordinal),
            "Cleanup helper should be available before the pre-record failure branch.");
        var failureBranch = handler.Substring(handler.IndexOf("if (!importResult.data.contains(\"imported_ids\"))", System.StringComparison.Ordinal));
        Assert.Contains("CleanupPreparedReconstructionImport(plan);", failureBranch);
        Assert.True(
            failureBranch.IndexOf("CleanupPreparedReconstructionImport(plan);", System.StringComparison.Ordinal)
            < failureBranch.IndexOf("return;", System.StringComparison.Ordinal),
            "Pre-record import failure should cleanup before returning.");
    }

    [Fact]
    public void ReconstructionImport_CleansPreparedBundleBeforePostPrepareValidationReturns()
    {
        var text = File.ReadAllText(Path.Combine(
            RepoRoot,
            "src",
            "RookNative",
            "Handlers",
            "ImportExportHandler.cpp"));
        var handler = ExtractFunction(text, "void HandleReconstructionImport");

        AssertCleanupBeforeReturn(
            handler,
            "if (path.empty() || assetRole.empty())",
            "Malformed prepared import plan should cleanup before returning.");
        AssertCleanupBeforeReturn(
            handler,
            "if (!pathErr.empty() || !fs::exists(path))",
            "Invalid prepared import path should cleanup before returning.");
    }

    private static void AssertCleanupBeforeReturn(
        string handler,
        string branchStart,
        string message)
    {
        var branchIndex = handler.IndexOf(branchStart, System.StringComparison.Ordinal);
        Assert.True(branchIndex >= 0, $"Missing branch '{branchStart}'.");
        var branch = handler.Substring(branchIndex);
        var cleanupIndex = branch.IndexOf("CleanupPreparedReconstructionImport(plan);", System.StringComparison.Ordinal);
        var returnIndex = branch.IndexOf("return;", System.StringComparison.Ordinal);
        Assert.True(cleanupIndex >= 0, message);
        Assert.True(cleanupIndex < returnIndex, message);
    }

    [Fact]
    public void NativeBridge_RoutesImportPackageThroughAsyncDispatch()
    {
        // The deadlock invariant must hold on the native dispatch surface too:
        // OpImportPackage belongs in the ASYNC group (with submit/status/cancel),
        // not the off-UI group.
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs"));
        var fn = ExtractFunction(managed, "int HandleReconstructionDispatch(");

        var submitIdx = fn.IndexOf("case ReconstructionOpHandler.OpSubmit:", System.StringComparison.Ordinal);
        var asyncCallIdx = fn.IndexOf(
            "(reqJson, ct) => RookSubsystemRoot.Instance.Reconstruction.DispatchAsync",
            System.StringComparison.Ordinal);
        var importIdx = fn.IndexOf("case ReconstructionOpHandler.OpImportPackage:", System.StringComparison.Ordinal);

        Assert.True(importIdx >= 0, "OpImportPackage case not found in HandleReconstructionDispatch.");
        Assert.True(importIdx > submitIdx && importIdx < asyncCallIdx,
            "OpImportPackage must sit in the async dispatch branch (after OpSubmit, before the async DispatchAsync lambda).");
    }

    [Fact]
    public void NativeBridge_RoutesRemoveBackgroundThroughAsyncDispatch()
    {
        // The deadlock invariant must hold for remove_background too: OpRemoveBackground belongs in the
        // ASYNC group, before the off-UI callback (which would otherwise run it on the wrong path).
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs"));
        var fn = ExtractFunction(managed, "int HandleReconstructionDispatch(");

        var asyncBranch = fn.Substring(
            0, fn.IndexOf("ExecuteOffUiApiResponseCallback", System.StringComparison.Ordinal));
        Assert.Contains("OpRemoveBackground", asyncBranch);
    }

    [Fact]
    public void NativeRoute_BackgroundRemovals_DispatchesRemoveBackground()
    {
        var cpp = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp"));
        Assert.Contains("DispatchReconstructionOp(req, res, \"remove_background\")", cpp);

        var server = File.ReadAllText(Path.Combine(RepoRoot, "src", "RookNative", "RookServer.cpp"));
        Assert.Contains("/reconstruction/2d-to-3d/background-removals", server);
    }

    [Fact]
    public void NativeRoute_ViewSets_DispatchesAssembleViewSet()
    {
        var cpp = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp"));
        Assert.Contains("DispatchReconstructionOp(req, res, \"assemble_view_set\")", cpp);

        var server = File.ReadAllText(Path.Combine(RepoRoot, "src", "RookNative", "RookServer.cpp"));
        Assert.Contains("/reconstruction/2d-to-3d/view-sets", server);
    }

    [Fact]
    public void NativeBridge_RoutesAssembleViewSetThroughOffUiDispatch_NotAsync()
    {
        // Verify that OpAssembleViewSet sits in the off-UI case group (grouped with
        // OpModels/OpListJobs/OpResult, before ExecuteOffUiApiResponseCallback) and is
        // absent from the async case group (before ExecuteAsyncApiResponseCallback).
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs"));
        var fn = ExtractFunction(managed, "int HandleReconstructionDispatch(");

        // The async boundary: async case labels sit before this call.
        var asyncCallIdx = fn.IndexOf("ExecuteAsyncApiResponseCallback", System.StringComparison.Ordinal);
        Assert.True(asyncCallIdx >= 0, "Async callback not found in HandleReconstructionDispatch.");

        // The off-UI boundary: off-UI case labels sit before this call.
        var offUiCallIdx = fn.IndexOf("ExecuteOffUiApiResponseCallback", System.StringComparison.Ordinal);
        Assert.True(offUiCallIdx >= 0, "Off-UI callback boundary not found.");

        // Async arm = text between start and the async callback (inclusive of case labels before it).
        var asyncArm = fn.Substring(0, asyncCallIdx);
        // Off-UI arm = text between async call and off-UI callback (the off-UI case labels live here).
        var offUiArm = fn.Substring(asyncCallIdx, offUiCallIdx - asyncCallIdx);

        // Off-UI only: must NOT appear in the async case labels, MUST appear in the off-UI case labels.
        Assert.DoesNotContain("OpAssembleViewSet", asyncArm);
        Assert.Contains("OpAssembleViewSet", offUiArm);
    }

    [Fact]
    public void NativeBridge_AndRoutes_IncludePostprocessAndProviderBalance()
    {
        var managed = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs"));
        var fn = ExtractFunction(managed, "int HandleReconstructionDispatch(");
        var asyncArm = fn.Substring(
            0, fn.IndexOf("ExecuteAsyncApiResponseCallback", System.StringComparison.Ordinal));
        Assert.Contains("OpPostprocess", asyncArm);
        Assert.Contains("OpProviderBalance", asyncArm);

        var cpp = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "RookNative", "Handlers", "GrasshopperProxyHandler.cpp"));
        Assert.Contains("DispatchReconstructionOp(req, res, \"postprocess_job\")", cpp);
        Assert.Contains("ForwardReconstructionDispatch(res, \"provider_balance\", body)", cpp);

        var server = File.ReadAllText(Path.Combine(RepoRoot, "src", "RookNative", "RookServer.cpp"));
        Assert.Contains("\"/reconstruction/2d-to-3d/postprocess\"", server);
        Assert.Contains("\"/reconstruction/2d-to-3d/balance\"", server);
        Assert.Contains("\"POST /reconstruction/2d-to-3d/postprocess\"", server);
        Assert.Contains("\"GET /reconstruction/2d-to-3d/balance\"", server);
        Assert.Contains("\"postprocess_job\"", server);
        Assert.Contains("\"provider_balance\"", server);
    }

    [Fact]
    public void NativeImport_ImplementsSlice4SmartImportRollbackAndPathFixes()
    {
        var cpp = File.ReadAllText(Path.Combine(
            RepoRoot, "src", "RookNative", "Handlers", "ImportExportHandler.cpp"));
        var handler = ExtractFunction(cpp, "void HandleReconstructionImport");

        // Backslash normalization for Rhino 8 _-Import
        Assert.Contains("NormalizeWindowsPathSeparators", cpp);
        Assert.Contains("NormalizeWindowsPathSeparators(path)", cpp);

        // Pre-import layer validation, caller import_id, and repair path
        Assert.Contains("callerProvidedImportId", handler);
        Assert.Contains("repair_imported_ids", handler);
        Assert.Contains("TryResolveLayerRef", handler);
        Assert.DoesNotContain("\"not found\"", handler);
        Assert.Contains("ValidateNewLayerName", handler);

        // Full snapshot + atomic rollback (objects + instance definitions + current layer + orphan materials)
        Assert.Contains("CaptureActiveObjectUuids", cpp);
        Assert.Contains("beforeCurrentLayerId", handler);
        Assert.Contains("CaptureInstanceDefinitionUuids", cpp);
        Assert.Contains("DeleteInstanceDefinition", cpp);
        Assert.Contains("RollbackImportedObjects", handler);
        var rollbackFn = ExtractFunction(cpp, "static bool RollbackImportedObjects");
        Assert.Contains("restoreCurrentLayerId", rollbackFn);
        Assert.Contains("!pDoc->m_layer_table.SetCurrentLayerIndex(", rollbackFn);
        Assert.Contains("candidate.IsVisible() && !candidate.IsLocked()", rollbackFn);
        Assert.DoesNotContain("anySurvivingIdx", rollbackFn);
        Assert.Contains("\"import_failed_rolled_back\"", handler);
        Assert.Contains("DeleteOrphanedImportMaterials", cpp);

        // Quad -> SubD conversion (preserving UVs) + limit-surface CPlane placement
        Assert.Contains("kMaxSubDFacesPerMesh = 50000", handler);
        Assert.Contains("QuadCount()", handler);
        Assert.Contains("ON_SubDFromMeshParameters", handler);
        Assert.Contains("CopyCoordinates", handler);
        Assert.Contains("ON_SubD::CreateFromMesh", handler);
        Assert.Contains("if (!subd)", handler);
        Assert.Contains("ReplaceObject(CRhinoObjRef(obj), *subd)", handler);
        Assert.Contains("GetSurfaceMesh(ON_SubDDisplayParameters::CreateFromDisplayDensity(2)", cpp);
        Assert.Contains("w2p.ChangeBasis(ON_Plane::World_xy, targetPlane)", handler);
        Assert.Contains("effectiveUpAxisFix", handler);
        Assert.Contains("default_up_axis_fix", handler);
        Assert.Contains("import_mode_applied", handler);
        Assert.Contains("applied_transform", handler);
        Assert.Contains("wr.data = nlohmann::json::object();", handler);
        Assert.Contains("Imported material survived rollback verification.", cpp);
        Assert.Contains("distinctMatIndices.size() > 1", cpp);
        Assert.Contains("if (importResult.data.value(\"rolled_back\", true))", handler);
        Assert.Contains("hasExplicitAssetRole", handler);

        // Bridge + WebView + MCP timeouts cover 120s preparation + 165s paid POST
        var registrarPath = Path.Combine(RepoRoot, "src", "Rook", "InternalBridge", "NativeGhBridgeRegistrar.cs");
        var registrar = File.ReadAllText(registrarPath);
        Assert.Contains("timeoutSeconds: reconContext != null ? 300 : 180", registrar);

        var webSurfacePath = Path.Combine(RepoRoot, "src", "Rook", "UI", "Vision", "VisionWebSurface.cs");
        var webSurface = File.ReadAllText(webSurfacePath);
        Assert.Contains("TimeSpan.FromSeconds(300)", webSurface);
        Assert.Contains("ReconstructionOpHandler.OpPostprocess", webSurface);

        var appJsPath = Path.Combine(RepoRoot, "src", "Rook", "UI", "Vision", "Resources", "app.js");
        var appJs = File.ReadAllText(appJsPath);
        Assert.Contains("reconstruct-queue-resume", appJs);
        Assert.Contains("poll_recoverable", appJs);

        var mcpRoutesPath = Path.Combine(RepoRoot, "mcp_server", "src", "rook", "mcp_bridge_routes.py");
        var mcpRoutes = File.ReadAllText(mcpRoutesPath);
        Assert.Contains("'rhino_2d_to_3d_submit': McpBridgeRoute('/reconstruction/2d-to-3d/jobs', forward_port=True, timeout=310.0)", mcpRoutes);

        // Preserve prepare warnings; only clean up prepared bundle on future.get() throw if RunScript never started
        Assert.Contains("plan.contains(\"warnings\")", handler);
        var storeIdx = handler.IndexOf("importScriptStarted->store(true);", System.StringComparison.Ordinal);
        var runScriptIdx = handler.IndexOf("RhinoApp().RunScript(", System.StringComparison.Ordinal);
        Assert.True(storeIdx >= 0 && runScriptIdx > storeIdx, "importScriptStarted must be set immediately before RunScript");
        var catchBlock = handler.Substring(handler.IndexOf("importResult = future.get();", System.StringComparison.Ordinal));
        var throwEnd = catchBlock.IndexOf("if (!importResult.data.is_object())", System.StringComparison.Ordinal);
        var throwSection = catchBlock.Substring(0, throwEnd);
        Assert.Contains("if (!importScriptStarted->load())", throwSection);
        Assert.Contains("CleanupPreparedReconstructionImport(plan);", throwSection);

        // Non-retryable post-import association/history failures
        var historySection = handler.Substring(handler.IndexOf("\"import_history_failed\"", System.StringComparison.Ordinal));
        Assert.Contains("false", historySection);
    }

    private static string ExtractFunction(string source, string signature)
    {
        var start = source.IndexOf(signature, System.StringComparison.Ordinal);
        Assert.True(start >= 0, $"Missing signature '{signature}'.");
        var brace = source.IndexOf('{', start);
        Assert.True(brace >= 0, $"Missing function body for '{signature}'.");

        var depth = 0;
        for (var i = brace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0)
                    return source.Substring(start, i - start + 1);
            }
        }

        throw new System.InvalidOperationException($"Could not extract '{signature}'.");
    }

    private static string RepoRoot
        => Path.GetFullPath(Path.Combine(System.AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
}
