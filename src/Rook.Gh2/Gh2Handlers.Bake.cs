using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Bake;
using Grasshopper2.Components;
using Grasshopper2.Data;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Rhino;
using Rhino.DocObjects;
using Rook.Gh2.GraphRoots;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private sealed record BakeTargetSpec(
            Guid SourceObjectId,
            Guid SourceParamId,
            bool NeedsSolve);

        private sealed record BakeValidationUiResult(
            int Status,
            string ErrCode,
            string ErrMsg,
            string NextAction,
            uint CapturedRhinoDocSerial,
            long CapturedEpoch,
            long CapturedSolveGen,
            Document? PreSolveDoc,
            List<BakeTargetSpec> Targets,
            bool AnyNeedsSolve);

        private sealed record BakeCommitUiResult(
            int Status,
            string ErrCode,
            string ErrMsg,
            string NextAction,
            long Epoch,
            long SolveGeneration,
            uint RhinoUndoSerial,
            int BakedCount,
            int ReplacedCount,
            int RemovedCount,
            int SkippedCount,
            List<object> BakedObjects,
            List<string> Warnings,
            bool Changed,
            bool RollbackVerified,
            ExecutionReceipt? Receipt = null,
            string? PendingReceiptPath = null);

        private Gh2Result HandleBake(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_bake requires a valid GUID 'doc_identity'.",
                    "Get docIdentity from gh2_document or gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            if (!req.TryGetProperty("object_ids", out var objIdsEl) || objIdsEl.ValueKind != JsonValueKind.Array)
            {
                return Gh2Responses.Error(400, "invalid_object_ids", "gh2_bake requires non-empty GUID array 'object_ids'.",
                    "Pass one or more object instanceId GUIDs from gh2_snapshot.");
            }

            var requestedObjIds = new List<Guid>();
            foreach (var el in objIdsEl.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.String || !Guid.TryParse(el.GetString(), out var g) || g == Guid.Empty)
                {
                    return Gh2Responses.Error(400, "invalid_object_ids", "Every entry in 'object_ids' must be a valid non-empty GUID.",
                        "Check object instanceId values via gh2_snapshot.");
                }
                if (!requestedObjIds.Contains(g))
                {
                    requestedObjIds.Add(g);
                }
            }
            if (requestedObjIds.Count == 0)
            {
                return Gh2Responses.Error(400, "invalid_object_ids", "'object_ids' must contain at least one object GUID.",
                    "Pass one or more object instanceId GUIDs from gh2_snapshot.");
            }

            var paramSelectors = new Dictionary<Guid, JsonElement>();
            if (req.TryGetProperty("param_selectors", out var psEl) && psEl.ValueKind != JsonValueKind.Null)
            {
                if (psEl.ValueKind != JsonValueKind.Object)
                {
                    return Gh2Responses.Error(400, "invalid_param_selectors", "'param_selectors' must be an object mapping object_guid to param name/index/GUID.",
                        "Omit param_selectors or pass { \"<object_guid>\": <selector> }.");
                }
                foreach (var prop in psEl.EnumerateObject())
                {
                    if (!Guid.TryParse(prop.Name, out var objGuid))
                    {
                        return Gh2Responses.Error(400, "invalid_param_selectors", $"Invalid object GUID key '{prop.Name}' in param_selectors.",
                            "Use exact object instanceId GUIDs as keys.");
                    }
                    paramSelectors[objGuid] = prop.Value.Clone();
                }
            }

            var rawBakeKey = GetString(req, "bake_key");
            var bakeKey = string.IsNullOrWhiteSpace(rawBakeKey) ? null : rawBakeKey.Trim();
            var rawUpdateMode = GetString(req, "update_mode");
            string updateMode;
            if (string.IsNullOrWhiteSpace(rawUpdateMode))
            {
                updateMode = bakeKey != null ? "replace" : "append";
            }
            else
            {
                updateMode = rawUpdateMode.Trim().ToLowerInvariant();
                if (updateMode is not ("replace" or "append"))
                {
                    return Gh2Responses.Error(400, "invalid_update_mode", $"Unsupported update_mode '{rawUpdateMode}'.",
                        "Use 'replace' or 'append'.");
                }
                if (updateMode == "replace" && bakeKey == null)
                {
                    return Gh2Responses.Error(400, "bake_key_required_for_replace", "update_mode='replace' requires a non-empty 'bake_key'.",
                        "Supply 'bake_key' or use update_mode='append'.");
                }
            }

            var layer = req.TryGetProperty("layer", out var lyrEl) && lyrEl.ValueKind == JsonValueKind.String
                ? lyrEl.GetString()
                : null;
            if (!Gh2EditValueParsers.ValidateRhinoLayerPath(layer, out var layerErr))
            {
                return Gh2Responses.Error(400, "invalid_layer_name", layerErr, "Pass a valid Rhino layer path such as 'Facade::Panels'.");
            }

            var objName = req.TryGetProperty("name", out var nmEl) && nmEl.ValueKind == JsonValueKind.String
                ? nmEl.GetString()
                : null;
            var rawExecId = GetString(req, "execution_id");
            Guid executionGuid;
            if (req.TryGetProperty("execution_id", out var execEl) && execEl.ValueKind != JsonValueKind.Null)
            {
                if (execEl.ValueKind != JsonValueKind.String ||
                    !Guid.TryParse(rawExecId, out executionGuid) ||
                    executionGuid == Guid.Empty)
                {
                    return Gh2Responses.Error(400, "invalid_execution_id",
                        "'execution_id' must be a valid non-empty GUID when provided.",
                        "Omit execution_id or pass a UUIDv4 GUID.");
                }
            }
            else
            {
                executionGuid = Guid.NewGuid();
            }
            var executionIdStr = executionGuid.ToString("D");
            var stampProvenance = GetBool(req, "stamp_provenance") ?? true;

            var honorMetadata = GetBool(req, "honor_metadata") ?? true;
            var solveIfExpired = GetBool(req, "solve_if_expired") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));
            var maxBytes = Math.Min(
                GraphRootsConstants.DefaultMaxPageBytes,
                Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes));

            if (_receiptStore.TryLookupCompleted(executionIdStr, out var priorReceipt, out var priorSummary))
            {
                return BuildReplayBakeResponse(
                    maxBytes,
                    executionIdStr,
                    priorReceipt,
                    priorSummary,
                    _receiptStore.GetPendingReceiptPathIfExists(executionIdStr));
            }

            if (!_ops.TryReserveWithExecutionId("bake", parsedDocId, executionIdStr, out var opRecord, out var existingInFlight))
            {
                if (existingInFlight != null)
                {
                    return Gh2Responses.Ok(new
                    {
                        inFlight = true,
                        changed = false,
                        executionId = executionIdStr,
                        operationId = existingInFlight.OperationId,
                        state = existingInFlight.State,
                        message = "An operation with this execution_id is currently in flight. Poll gh2_status(operation_id=...).",
                    }, statusCode: 202);
                }

                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.",
                    "Poll gh2_status and retry shortly.");
            }

            var hostGen = _runtime.GetHostGenerationId();
            var deadline = Gh2Deadline.Start(timeoutMs);
            var opCompleted = false;
            var bakeCommittedFlag = 0;
            var intentClaimed = false;
            void CompleteOnce(string state, bool committed, string? solveState = null, string? message = null, object? extra = null, bool? receiptComplete = null)
            {
                if (!opCompleted)
                {
                    opCompleted = true;
                    _ops.Complete(opRecord!.OperationId, state, committed, solveState, message, extra, executionId: executionIdStr, receiptComplete: receiptComplete);
                }
            }

            void ReleaseIntentIfUncommitted()
            {
                if (intentClaimed && Volatile.Read(ref bakeCommittedFlag) == 0)
                {
                    intentClaimed = false;
                    _receiptStore.ReleaseExecutionIntent(executionIdStr);
                }
            }

            try
            {
                // Atomically claim durable execution intent across processes (or replay completed) BEFORE UI dispatch.
                ExecutionClaimStatus claimStatus;
                try
                {
                    claimStatus = _receiptStore.TryClaimExecution(
                        executionIdStr,
                        opRecord!.OperationId,
                        out priorReceipt,
                        out priorSummary);
                }
                catch (Exception claimEx)
                {
                    CompleteOnce("failed", false, message: claimEx.Message);
                    return Gh2Responses.Error(500, "receipt_store_unavailable",
                        $"Failed acquiring durable execution claim: {claimEx.Message}",
                        "Check ROOK_GH2_DATA_DIR permissions/lock and retry.", changed: false, operationId: opRecord!.OperationId);
                }

                if (claimStatus == ExecutionClaimStatus.AlreadyCompleted)
                {
                    CompleteOnce("replayed", false, "replayed", "Execution ID already completed before UI dispatch.", receiptComplete: priorReceipt != null);
                    return BuildReplayBakeResponse(
                        maxBytes,
                        executionIdStr,
                        priorReceipt,
                        priorSummary,
                        _receiptStore.GetPendingReceiptPathIfExists(executionIdStr));
                }

                if (claimStatus == ExecutionClaimStatus.AlreadyClaimed)
                {
                    const string indetMsg = "Another Rhino process or interrupted bake already holds an unresolved execution intent for this execution_id.";
                    CompleteOnce("failed", false, "indeterminate", indetMsg);
                    return Gh2Responses.Error(409, "execution_id_in_flight_or_indeterminate",
                        indetMsg,
                        "Recover or inspect provenance before retrying with a new execution_id.",
                        changed: false, operationId: opRecord!.OperationId);
                }

                intentClaimed = true;

                // Phase 1: Pre-solve UI validation (capture RhinoDoc serial + GH2 Document reference + epoch/solveGen)
                BakeValidationUiResult validation;
                try
                {
                    validation = _runtime.RunOnUiThreadTracked(() =>
                    {
                        var rdoc = RhinoDoc.ActiveDoc;
                        if (rdoc == null)
                        {
                            return new BakeValidationUiResult(409, "no_active_rhino_doc", "No active Rhino document is open for baking.",
                                "Open a Rhino document before calling gh2_bake.", 0u, 0L, 0L, null, new List<BakeTargetSpec>(), false);
                        }

                        var capturedSerial = rdoc.RuntimeSerialNumber;
                        if (expectedRhinoSerial.HasValue && capturedSerial != expectedRhinoSerial.Value)
                        {
                            return new BakeValidationUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {capturedSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                capturedSerial, 0L, 0L, null, new List<BakeTargetSpec>(), false);
                        }

                        var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                        if (doc == null)
                        {
                            return new BakeValidationUiResult(404, errCode!, errMsg!, "Call gh2_status to inspect open documents.",
                                capturedSerial, 0L, 0L, null, new List<BakeTargetSpec>(), false);
                        }

                        var validationRec = _runtime.EnsureTrackedOnUiThread(doc);
                        _runtime.EnsureReferencesReconciledOnUiThread(doc);
                        if (validationRec.Epoch != expectedEpoch)
                        {
                            return new BakeValidationUiResult(409, "epoch_mismatch",
                                $"Stale expected_epoch={expectedEpoch}; document '{doc.Identity:D}' is at epoch={validationRec.Epoch}.",
                                "Call gh2_snapshot to read the current epoch before retrying.",
                                capturedSerial, validationRec.Epoch, validationRec.SolveGeneration, doc, new List<BakeTargetSpec>(), false);
                        }

                        var targets = new List<BakeTargetSpec>();
                        var seenParams = new HashSet<Guid>();
                        var anyNeedsSolve = false;

                        foreach (var objId in requestedObjIds)
                        {
                            var obj = doc.Objects.Find(objId);
                            if (obj == null)
                            {
                                return new BakeValidationUiResult(404, "object_not_found",
                                    $"Object '{objId:D}' was not found in document '{doc.Identity:D}'.",
                                    "Call gh2_snapshot to verify object IDs.",
                                    capturedSerial, validationRec.Epoch, validationRec.SolveGeneration, doc, targets, false);
                            }

                            var hasSel = paramSelectors.TryGetValue(objId, out var selEl);
                            if (!TryResolveBakeTargetParam(obj, hasSel ? selEl : default, hasSel, out var param, out var pCode, out var pMsg))
                            {
                                return new BakeValidationUiResult(400, pCode, pMsg,
                                    "Select a valid output parameter using param_selectors.",
                                    capturedSerial, validationRec.Epoch, validationRec.SolveGeneration, doc, targets, false);
                            }

                            if (!seenParams.Add(param!.InstanceId))
                            {
                                continue;
                            }

                            var ownerComp = param.ParentObject as Component;
                            var st = param.State;
                            var needsSolve = st == null || st.Phase is Phase.Expired or Phase.Irrelevant or Phase.Computing;
                            if (!needsSolve && ownerComp != null && ownerComp.Phase is Phase.Expired or Phase.Irrelevant or Phase.Computing)
                            {
                                needsSolve = true;
                            }
                            if (needsSolve) anyNeedsSolve = true;

                            targets.Add(new BakeTargetSpec(obj.InstanceId, param.InstanceId, needsSolve));
                        }

                        if (bakeKey != null && targets.Count > 1)
                        {
                            return new BakeValidationUiResult(400, "duplicate_bake_key_across_outputs",
                                $"bake_key '{bakeKey}' cannot be shared across {targets.Count} distinct output parameters in one request.",
                                "Pass distinct bake_key values per parameter or bake one parameter at a time.",
                                capturedSerial, validationRec.Epoch, validationRec.SolveGeneration, doc, targets, false);
                        }

                        return new BakeValidationUiResult(200, "", "", "", capturedSerial, validationRec.Epoch, validationRec.SolveGeneration, doc, targets, anyNeedsSolve);
                    },
                    onLateComplete: (_, _) =>
                    {
                        _receiptStore.ReleaseExecutionIntent(executionIdStr);
                        _ops.Complete(opRecord!.OperationId, "failed", false, message: "Late pre-bake UI validation finished after HTTP timeout.");
                    },
                    timeoutMs: Math.Max(1, deadline.RemainingMs));
                }
                catch (UiDispatchInProgressException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ReleaseIntentIfUncommitted();
                    CompleteOnce("failed", false, message: ex.Message);
                    return Gh2Responses.Error(500, "bake_validation_failed", ex.Message, "Call gh2_status and gh2_snapshot.", operationId: opRecord!.OperationId);
                }

                if (validation.Status != 200)
                {
                    ReleaseIntentIfUncommitted();
                    CompleteOnce("failed", false, message: validation.ErrMsg);
                    return Gh2Responses.Error(validation.Status, validation.ErrCode, validation.ErrMsg, validation.NextAction, operationId: opRecord!.OperationId);
                }

                var preSolveDoc = validation.PreSolveDoc!;
                var capturedSerial = validation.CapturedRhinoDocSerial;
                var capturedEpoch = validation.CapturedEpoch;
                var expectedSolveGen = validation.CapturedSolveGen;
                string? solveId = null;
                var solveState = "settled";

                // Phase 2 (optional): Solve expired outputs BEFORE touching RhinoDoc
                if (validation.AnyNeedsSolve)
                {
                    if (!solveIfExpired)
                    {
                        ReleaseIntentIfUncommitted();
                        const string staleMsg = "Targeted output parameter(s) are expired/unsolved and solve_if_expired=false.";
                        CompleteOnce("failed", false, "stale", staleMsg);
                        return Gh2Responses.Error(409, "bake_outputs_stale_or_faulted", staleMsg,
                            "Set solve_if_expired=true or solve the document first.", operationId: opRecord!.OperationId);
                    }

                    var settlement = _runtime.ExecuteSolveAndWait(
                        preSolveDoc,
                        opRecord!,
                        editCommitted: false,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", false, late.SolveState, late.ErrorMessage),
                        expectedPreSolveEpoch: capturedEpoch,
                        expectedRhinoSerial: capturedSerial,
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                        deadline: deadline);

                    if (settlement.BlockedStatus != 0)
                    {
                        ReleaseIntentIfUncommitted();
                        opCompleted = true;
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: false);
                    }

                    if (settlement.TimedOut)
                    {
                        if (string.Equals(settlement.SolveState, "unsolved_deadline_exhausted", StringComparison.Ordinal))
                        {
                            ReleaseIntentIfUncommitted();
                            CompleteOnce("failed", false, settlement.SolveState, settlement.ErrorMessage!);
                        }
                        else
                        {
                            ReleaseIntentIfUncommitted();
                            opCompleted = true;
                            _ops.MarkTimedOutCancelling(opRecord!.OperationId, editCommitted: false, settlement.ErrorMessage!);
                        }
                        return Gh2Responses.Error(
                            504,
                            "solve_timed_out",
                            settlement.ErrorMessage!,
                            "Poll gh2_status(operation_id=...) and retry gh2_bake once settled.",
                            changed: false,
                            operationId: opRecord!.OperationId,
                            details: new { timedOut = true, solveState = settlement.SolveState, epoch = settlement.PostEpoch });
                    }

                    solveId = settlement.SolutionId;
                    solveState = settlement.SolveState;
                    if (solveState is not ("settled" or "no_op") || !settlement.PostSolveGeneration.HasValue)
                    {
                        ReleaseIntentIfUncommitted();
                        var faultMsg = $"Pre-bake solve did not settle cleanly (solveState='{solveState}'): {settlement.ErrorMessage}";
                        CompleteOnce("failed", false, solveState, faultMsg);
                        return Gh2Responses.Error(409, "bake_outputs_stale_or_faulted", faultMsg,
                            "Inspect gh2_errors and fix upstream issues before baking.", operationId: opRecord!.OperationId);
                    }
                    expectedSolveGen = settlement.PostSolveGeneration.Value;
                }

                // Phase 3: Post-solve dual-document revalidation + RhinoDoc undo-bracketed bake
                BakeCommitUiResult commitRes;
                try
                {
                    commitRes = _runtime.RunOnUiThreadTracked(() =>
                    {
                        var rdoc = RhinoDoc.ActiveDoc;
                        if (rdoc == null || rdoc.RuntimeSerialNumber != capturedSerial)
                        {
                            return new BakeCommitUiResult(409, "rhino_doc_changed_during_solve",
                                "Active Rhino document changed or closed before bake commit.",
                                "Refresh rhino_sessions / gh2_status and retry.", capturedEpoch, expectedSolveGen, 0u,
                                0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var reResolved = _runtime.ResolveDocumentOnUiThread(docIdStr, out var reErrCode, out var reErrMsg);
                        if (reResolved == null || !ReferenceEquals(reResolved, preSolveDoc))
                        {
                            return new BakeCommitUiResult(409, "document_closed_or_reopened_during_solve",
                                reErrMsg ?? "GH2 document closed or reopened during pre-bake solve.",
                                "Call gh2_snapshot and retry.", capturedEpoch, expectedSolveGen, 0u,
                                0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var rec = _runtime.EnsureTrackedOnUiThread(reResolved);
                        if (rec.Epoch != capturedEpoch || rec.SolveGeneration != expectedSolveGen)
                        {
                            return new BakeCommitUiResult(409, "epoch_or_solve_changed_during_bake",
                                $"Document epoch/solve changed before bake commit (epoch {rec.Epoch}, solveGen {rec.SolveGeneration}; expected {capturedEpoch}, {expectedSolveGen}).",
                                "Refresh gh2_snapshot / gh2_inspect_output and retry.", rec.Epoch, rec.SolveGeneration, 0u,
                                0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        // Re-resolve every target parameter and confirm settled non-faulted output trees BEFORE touching RhinoDoc
                        var resolvedTrees = new List<(Guid SourceObjectId, Guid SourceParamId, ITree? Tree)>(validation.Targets.Count);
                        foreach (var spec in validation.Targets)
                        {
                            var obj = reResolved.Objects.Find(spec.SourceObjectId);
                            var param = FindParameterById(reResolved, spec.SourceParamId);
                            if (obj == null || param == null)
                            {
                                return new BakeCommitUiResult(409, "epoch_or_solve_changed_during_bake",
                                    $"Target object/parameter '{spec.SourceParamId:D}' is no longer present.",
                                    "Refresh gh2_snapshot and retry.", rec.Epoch, rec.SolveGeneration, 0u,
                                    0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                            }

                            var ownerComp = param.ParentObject as Component;
                            var st = param.State;
                            var compFaulted = ownerComp != null && (ownerComp.Phase == Phase.Faulted || ownerComp.State?.Phase == Phase.Faulted);
                            var paramInvalid = st == null || st.Phase != Phase.Completed || compFaulted || st.FaultException != null;
                            if (paramInvalid)
                            {
                                return new BakeCommitUiResult(409, "bake_outputs_stale_or_faulted",
                                    $"Output parameter '{param.UserName}' is stale or faulted (phase={st?.Phase.ToString() ?? "null"}, compFaulted={compFaulted}).",
                                    "Inspect gh2_errors / gh2_inspect_output and fix upstream faults before baking.", rec.Epoch, rec.SolveGeneration, 0u,
                                    0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                            }

                            resolvedTrees.Add((spec.SourceObjectId, spec.SourceParamId, st!.Data?.Tree()));
                        }

                        var docVerInfo = ComputeDocumentVersionInfoOnUiThread(reResolved, rec);
                        var fullInputsInfo = ComputeFullInputsDigestAndRefsOnUiThread(reResolved, rdoc);

                        var undoSerial = rdoc.BeginUndoRecord("Rook GH2 Bake");
                        if (undoSerial == 0)
                        {
                            return new BakeCommitUiResult(409, "rhino_undo_record_unavailable",
                                "RhinoDoc.BeginUndoRecord returned 0 (undo recording disabled or nested undo active).",
                                "Enable Rhino undo recording or retry outside another active Rhino undo bracket.",
                                rec.Epoch, rec.SolveGeneration, 0u,
                                0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var preLayerCount = 0;
                        var bakedObjects = new List<object>();
                        var bakedArtifacts = new List<BakedArtifactEntry>();
                        var warnings = new List<string>();
                        var stampWarnings = new List<string>();
                        var totalBaked = 0;
                        var totalReplaced = 0;
                        var totalRemoved = 0;
                        var totalSkipped = 0;
                        var pendingLedgerUpdates = new List<(Guid ParamId, List<Guid> NewIds)>();
                        var addedGuidsForRollbackCheck = new List<Guid>();
                        var deletedPriorGuids = new List<Guid>();
                        var mutatedRhino = false;
                        Exception? bakeEx = null;

                        try
                        {
                            preLayerCount = rdoc.Layers.Count;
                            var preGh2UndoDepth = reResolved.Undo.CentralUndoSequence.Count();
                            var fallback = rdoc.CreateDefaultAttributes();
                            var userPat = new UserPattern();
                            var metaPat = new MetaPattern(honorMetadata, honorMetadata);
                            if (layer != null)
                            {
                                userPat.Layer = layer;
                                metaPat.UseLayer = false;
                            }
                            if (objName != null)
                            {
                                userPat.Name = objName;
                                metaPat.UseName = false;
                            }

                            foreach (var (srcObjId, srcParamId, tree) in resolvedTrees)
                            {
                                var processGuid = bakeKey != null
                                    ? Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(reResolved.Identity, srcParamId, bakeKey)
                                    : Guid.NewGuid();
                                var processName = bakeKey ?? "RookBake";

                                var priorAliveSet = new HashSet<Guid>();
                                if (updateMode == "replace" && bakeKey != null)
                                {
                                    foreach (var lg in _bakeLedger.GetOwnedGuids(capturedSerial, reResolved.Identity, srcParamId, bakeKey))
                                    {
                                        var existing = rdoc.Objects.FindId(lg);
                                        if (existing != null && !existing.IsDeleted) priorAliveSet.Add(lg);
                                    }

                                    foreach (var (_, ro) in BakeContext.FindBakedObjects(rdoc, BakeDataState.Valid))
                                    {
                                        if (ro == null || ro.IsDeleted) continue;
                                        if (BakeKey.HarvestFromObject(ro, out var hk) == BakeDataState.Valid &&
                                            hk.ProcessGuid == processGuid &&
                                            string.Equals(hk.ProcessName, processName, StringComparison.Ordinal))
                                        {
                                            priorAliveSet.Add(ro.Id);
                                        }
                                    }
                                }

                                var priorDeletedCount = 0;
                                if (updateMode == "replace" && bakeKey != null && priorAliveSet.Count > 0)
                                {
                                    // Rhino 9 BakeUpdateMode.Update skips unmatched/new items; replace atomically within this undo record.
                                    foreach (var pidToDel in priorAliveSet)
                                    {
                                        Interlocked.Exchange(ref bakeCommittedFlag, 1);
                                        if (!rdoc.Objects.Delete(pidToDel, quiet: true))
                                        {
                                            throw new InvalidOperationException(
                                                $"RhinoDoc refused deleting previously baked object '{pidToDel:D}' (object or layer may be locked).");
                                        }
                                        mutatedRhino = true;
                                        deletedPriorGuids.Add(pidToDel);
                                        priorDeletedCount++;
                                    }
                                }

                                var newGuids = new List<Guid>();
                                if (tree != null && tree.LeafCount > 0)
                                {
                                    Interlocked.Exchange(ref bakeCommittedFlag, 1);
                                    mutatedRhino = true;
                                    BakeContext.EnsureLayers(tree, rdoc, fallback, userPat, metaPat);
                                    // Pass null attributes so BakeContext applies userPat overrides (layer, name).
                                    var ctx = new BakeContext(processName, processGuid, rdoc, (ObjectAttributes)null!, userPat, metaPat);
                                    var rawIds = ctx.BakeTree(tree, BakeUpdateMode.Add) ?? Array.Empty<string>();

                                    foreach (var rawId in rawIds)
                                    {
                                        if (!Guid.TryParse(rawId, out var g) || g == Guid.Empty) continue;
                                        mutatedRhino = true;
                                        newGuids.Add(g);
                                        addedGuidsForRollbackCheck.Add(g);
                                        totalBaked++;

                                        var ro = rdoc.Objects.FindId(g);
                                        string? twigPathStr = null;
                                        int? itemIndexVal = null;
                                        string? actualLayer = null;
                                        string? actualName = null;
                                        string? geomType = null;
                                        string? outputGeomSha256 = null;
                                        var artifactId = ProvenanceStamp.ComputeArtifactId(executionGuid, g);
                                        var stampedUserString = false;
                                        string? stampError = null;
                                        int? stampUtf8Bytes = null;

                                        if (ro != null)
                                        {
                                            if (ro.Attributes.LayerIndex >= 0 && ro.Attributes.LayerIndex < rdoc.Layers.Count)
                                            {
                                                actualLayer = rdoc.Layers[ro.Attributes.LayerIndex].FullPath;
                                            }
                                            actualName = string.IsNullOrEmpty(ro.Attributes.Name) ? null : ro.Attributes.Name;
                                            geomType = ro.ObjectType.ToString();
                                            outputGeomSha256 = ComputeGeometrySha256(ro.Geometry);
                                            if (BakeKey.HarvestFromObject(ro, out var bakedKey) == BakeDataState.Valid)
                                            {
                                                if (bakedKey.TwigIndex >= 0 && bakedKey.TwigIndex < tree.PathCount)
                                                {
                                                    twigPathStr = tree.Paths[bakedKey.TwigIndex].ToString();
                                                }
                                                itemIndexVal = bakedKey.ItemIndex;
                                            }

                                            if (stampProvenance)
                                            {
                                                try
                                                {
                                                    var stampJson = ProvenanceStamp.BuildBoundedStampJson(
                                                        reResolved.Identity,
                                                        docVerInfo.VersionId,
                                                        executionGuid,
                                                        artifactId,
                                                        srcObjId,
                                                        srcParamId,
                                                        twigPathStr,
                                                        itemIndexVal,
                                                        bakeKey);
                                                    stampUtf8Bytes = System.Text.Encoding.UTF8.GetByteCount(stampJson);
                                                    var attrs = ro.Attributes.Duplicate();
                                                    var setOk = attrs.SetUserString(ProvenanceStamp.UserStringKey, stampJson);
                                                    var commitOk = setOk && rdoc.Objects.ModifyAttributes(ro, attrs, true);
                                                    if (commitOk)
                                                    {
                                                        stampedUserString = true;
                                                    }
                                                    else
                                                    {
                                                        stampError = !setOk
                                                            ? "Attributes.SetUserString returned false."
                                                            : "RhinoDoc.Objects.ModifyAttributes returned false.";
                                                        stampWarnings.Add($"Failed stamping provenance on '{g:D}': {stampError}");
                                                    }
                                                }
                                                catch (Exception stampEx)
                                                {
                                                    stampError = stampEx.Message;
                                                    stampWarnings.Add($"Exception stamping provenance on '{g:D}': {stampEx.Message}");
                                                }
                                            }
                                        }
                                        else if (stampProvenance)
                                        {
                                            stampError = "Baked RhinoObject could not be located in ActiveDoc for provenance stamping.";
                                            stampWarnings.Add($"Failed stamping provenance on '{g:D}': {stampError}");
                                        }

                                        bakedArtifacts.Add(new BakedArtifactEntry
                                        {
                                            ArtifactId = artifactId.ToString("D"),
                                            RhinoObjectGuid = g.ToString("D"),
                                            SourceObjectId = srcObjId.ToString("D"),
                                            SourceParamId = srcParamId.ToString("D"),
                                            BakeKey = bakeKey,
                                            TreePath = twigPathStr,
                                            LeafIndex = itemIndexVal,
                                            Layer = actualLayer,
                                            Name = actualName,
                                            GeometryType = geomType,
                                            OutputGeometrySha256 = outputGeomSha256,
                                            StampedUserString = stampedUserString,
                                            StampError = stampError,
                                            StampUtf8Bytes = stampUtf8Bytes,
                                        });

                                        bakedObjects.Add(new
                                        {
                                            artifactId = artifactId.ToString("D"),
                                            rhinoObjectGuid = g.ToString("D"),
                                            sourceObjectId = srcObjId.ToString("D"),
                                            sourceParamId = srcParamId.ToString("D"),
                                            twigPath = twigPathStr,
                                            itemIndex = itemIndexVal,
                                            layer = actualLayer,
                                            name = actualName,
                                            geometryType = geomType,
                                            outputGeometrySha256 = outputGeomSha256,
                                            stampedUserString,
                                            stampError,
                                        });
                                    }

                                    var nonNullItems = Math.Max(0, tree.ItemCount - newGuids.Count);
                                    totalSkipped += nonNullItems + tree.NullCount;
                                }

                                if (updateMode == "replace" && bakeKey != null)
                                {
                                    totalReplaced += Math.Min(priorDeletedCount, newGuids.Count);
                                    totalRemoved += Math.Max(0, priorDeletedCount - newGuids.Count);
                                    pendingLedgerUpdates.Add((srcParamId, newGuids));
                                }
                            }

                            if (reResolved.Undo.CentralUndoSequence.Count() != preGh2UndoDepth)
                            {
                                warnings.Add($"Unexpected GH2 undo depth shift during bake ({preGh2UndoDepth} -> {reResolved.Undo.CentralUndoSequence.Count()}).");
                            }
                        }
                        catch (Exception ex)
                        {
                            bakeEx = ex;
                        }
                        finally
                        {
                            rdoc.EndUndoRecord(undoSerial);
                        }

                        if (bakeEx != null)
                        {
                            var rolledBack = false;
                            var topUndoSerial = rdoc.GetUndoRecords().FirstOrDefault()?.SerialNumber ?? 0u;
                            if (mutatedRhino && topUndoSerial == undoSerial)
                            {
                                try
                                {
                                    rolledBack = rdoc.Undo();
                                    if (rolledBack)
                                    {
                                        foreach (var ag in addedGuidsForRollbackCheck)
                                        {
                                            var left = rdoc.Objects.FindId(ag);
                                            if (left != null && !left.IsDeleted)
                                            {
                                                rolledBack = false;
                                                break;
                                            }
                                        }
                                    }
                                    if (rolledBack)
                                    {
                                        foreach (var dg in deletedPriorGuids)
                                        {
                                            var restored = rdoc.Objects.FindId(dg);
                                            if (restored == null || restored.IsDeleted)
                                            {
                                                rolledBack = false;
                                                break;
                                            }
                                        }
                                    }
                                    if (rolledBack && rdoc.Layers.Count != preLayerCount)
                                    {
                                        rolledBack = false;
                                    }
                                    if (rolledBack && (rdoc.GetUndoRecords().FirstOrDefault()?.SerialNumber ?? 0u) == undoSerial)
                                    {
                                        rolledBack = false;
                                    }
                                }
                                catch
                                {
                                    rolledBack = false;
                                }
                            }
                            else if (topUndoSerial != undoSerial)
                            {
                                rolledBack = addedGuidsForRollbackCheck.Count == 0 &&
                                    deletedPriorGuids.Count == 0 &&
                                    rdoc.Layers.Count == preLayerCount;
                            }

                            if (rolledBack)
                            {
                                Interlocked.Exchange(ref bakeCommittedFlag, 0);
                                return new BakeCommitUiResult(422, "bake_aborted_rolled_back",
                                    $"Bake failed mid-batch and was rolled back cleanly: {bakeEx.Message}",
                                    "Fix target geometry/layer arguments and retry.",
                                    rec.Epoch, rec.SolveGeneration, undoSerial,
                                    0, 0, 0, 0, new List<object>(), warnings, false, true);
                            }

                            Interlocked.Exchange(ref bakeCommittedFlag, 1);
                            return new BakeCommitUiResult(500, "bake_partial_failure",
                                $"Bake failed mid-batch and Rhino undo rollback was incomplete: {bakeEx.Message}",
                                $"Use Rhino undo serial {undoSerial} or inspect RhinoDoc objects.",
                                rec.Epoch, rec.SolveGeneration, undoSerial,
                                totalBaked, totalReplaced, totalRemoved, totalSkipped, bakedObjects, warnings, true, false);
                        }

                        if (updateMode == "replace" && bakeKey != null)
                        {
                            foreach (var (pid, newIds) in pendingLedgerUpdates)
                            {
                                _bakeLedger.UpdateOwnedGuids(capturedSerial, reResolved.Identity, pid, bakeKey, newIds);
                            }
                        }

                        // Record committed Rhino mutation BEFORE persisting receipt so persistence faults never misreport changed=false.
                        Interlocked.Exchange(ref bakeCommittedFlag, mutatedRhino ? 1 : 0);

                        var receipt = new ExecutionReceipt
                        {
                            ExecutionId = executionIdStr,
                            OperationId = opRecord!.OperationId,
                            HostGenerationId = hostGen,
                            Gh2DocIdentity = reResolved.Identity.ToString("D"),
                            VersionId = docVerInfo.VersionId.ToString("D"),
                            VersionBasis = docVerInfo.VersionBasis,
                            ExtractionSource = "live_rhino9",
                            SourceFilePath = docVerInfo.SourceFilePath,
                            SourceFileSha256 = docVerInfo.SourceFileSha256,
                            Epoch = rec.Epoch,
                            SolveGeneration = rec.SolveGeneration,
                            SolveId = solveId,
                            SolveState = solveState,
                            RhinoDocSerial = capturedSerial,
                            RhinoUndoSerial = undoSerial,
                            BakeKey = bakeKey,
                            UpdateMode = updateMode,
                            Layer = layer,
                            Name = objName,
                            StampProvenance = stampProvenance,
                            Changed = mutatedRhino,
                            BakedCount = totalBaked,
                            ReplacedCount = totalReplaced,
                            RemovedCount = totalRemoved,
                            SkippedCount = totalSkipped,
                            InputsDigestSha256 = fullInputsInfo.InputsDigestSha256,
                            CreatedUtc = DateTimeOffset.UtcNow.ToString("O"),
                            Warnings = warnings,
                            StampWarnings = stampWarnings,
                            Inputs = fullInputsInfo.Inputs,
                            RhinoRefs = fullInputsInfo.RhinoRefs,
                            DeletedRhinoGuids = deletedPriorGuids.Select(x => x.ToString("D")).ToList(),
                            BakedArtifacts = bakedArtifacts,
                        };
                        string? pendingPath = null;
                        try
                        {
                            pendingPath = _receiptStore.RecordCompleted(receipt);
                        }
                        catch (Exception storeEx)
                        {
                            _receiptStore.CacheReceiptInMemoryOnly(receipt);
                            warnings.Add($"Failed persisting bake receipt to disk ({storeEx.Message}); cached in memory for replay / fetch_execution_receipt.");
                        }

                        return new BakeCommitUiResult(200, "", "", "",
                            rec.Epoch, rec.SolveGeneration, undoSerial,
                            totalBaked, totalReplaced, totalRemoved, totalSkipped,
                            bakedObjects, warnings, mutatedRhino, true, receipt, pendingPath);
                    },
                    onLateComplete: (lateRes, lateEx) =>
                    {
                        var committed = Volatile.Read(ref bakeCommittedFlag) == 1 || (lateRes != null && lateRes.Changed);
                        if (lateEx != null || lateRes == null)
                        {
                            _ops.Complete(opRecord!.OperationId, "failed", committed, solveState, lateEx?.Message ?? "Late UI bake dispatch failed.", executionId: executionIdStr, receiptComplete: false);
                        }
                        else if (lateRes.Status != 200)
                        {
                            if (!committed && lateRes.RollbackVerified)
                                _receiptStore.ReleaseExecutionIntent(executionIdStr);
                            _ops.Complete(opRecord!.OperationId, "failed", committed, solveState, lateRes.ErrMsg, executionId: executionIdStr, receiptComplete: false);
                        }
                        else
                        {
                            _ops.Complete(opRecord!.OperationId, "completed", committed, "late_ui_settled",
                                "Late RhinoDoc bake finished after HTTP timeout.",
                                extra: new
                                {
                                    executionId = executionIdStr,
                                    pendingReceiptPath = lateRes.PendingReceiptPath,
                                    rhinoDocSerial = capturedSerial,
                                    rhinoUndoSerial = lateRes.RhinoUndoSerial,
                                    bakedCount = lateRes.BakedCount,
                                    replacedCount = lateRes.ReplacedCount,
                                    removedCount = lateRes.RemovedCount,
                                    epoch = lateRes.Epoch,
                                },
                                executionId: executionIdStr,
                                receiptComplete: false);
                        }
                    },
                    timeoutMs: Math.Max(1, deadline.RemainingMs));
                }
                catch (UiDispatchInProgressException uiEx)
                {
                    opCompleted = true;
                    return HandleUiDispatchTimeout(opRecord!.OperationId, Volatile.Read(ref bakeCommittedFlag) == 1, uiEx);
                }
                catch (Exception ex)
                {
                    var committed = Volatile.Read(ref bakeCommittedFlag) == 1;
                    ReleaseIntentIfUncommitted();
                    CompleteOnce("failed", committed, solveState, ex.Message);
                    return Gh2Responses.Error(500, "bake_failed", ex.Message, "Call gh2_status and inspect RhinoDoc before retrying.",
                        changed: committed, operationId: opRecord!.OperationId);
                }

                if (commitRes.Status != 200)
                {
                    if (!commitRes.Changed && commitRes.RollbackVerified)
                        ReleaseIntentIfUncommitted();
                    CompleteOnce("failed", commitRes.Changed, solveState, commitRes.ErrMsg);
                    return Gh2Responses.Error(
                        commitRes.Status,
                        commitRes.ErrCode,
                        commitRes.ErrMsg,
                        commitRes.NextAction,
                        changed: commitRes.Changed,
                        operationId: opRecord!.OperationId,
                        details: new
                        {
                            rollbackVerified = commitRes.RollbackVerified,
                            rhinoUndoSerial = commitRes.RhinoUndoSerial,
                            bakedCount = commitRes.BakedCount,
                            replacedCount = commitRes.ReplacedCount,
                            removedCount = commitRes.RemovedCount,
                            epoch = commitRes.Epoch,
                            solveGeneration = commitRes.SolveGeneration,
                        });
                }

                var budgeted = BuildBudgetedBakeResponse(
                    maxBytes,
                    executionIdStr,
                    opRecord!.OperationId,
                    capturedSerial,
                    parsedDocId,
                    solveId,
                    solveState,
                    bakeKey,
                    updateMode,
                    layer,
                    objName,
                    commitRes,
                    out var inlineReceiptComplete);

                CompleteOnce(
                    "completed",
                    commitRes.Changed,
                    solveState,
                    extra: new
                    {
                        executionId = executionIdStr,
                        pendingReceiptPath = commitRes.PendingReceiptPath,
                        rhinoDocSerial = capturedSerial,
                        rhinoUndoSerial = commitRes.RhinoUndoSerial,
                        bakedCount = commitRes.BakedCount,
                        replacedCount = commitRes.ReplacedCount,
                        removedCount = commitRes.RemovedCount,
                        skippedCount = commitRes.SkippedCount,
                        epoch = commitRes.Epoch,
                        solveGeneration = commitRes.SolveGeneration,
                    },
                    receiptComplete: inlineReceiptComplete);

                return budgeted;
            }
            catch (UiDispatchInProgressException uiEx)
            {
                opCompleted = true;
                return HandleUiDispatchTimeout(opRecord!.OperationId, Volatile.Read(ref bakeCommittedFlag) == 1, uiEx);
            }
            catch (Exception ex)
            {
                var committed = Volatile.Read(ref bakeCommittedFlag) == 1;
                ReleaseIntentIfUncommitted();
                CompleteOnce("failed", committed, message: ex.Message);
                return Gh2Responses.Error(500, "bake_failed", ex.Message, "Call gh2_status and retry.", changed: committed, operationId: opRecord!.OperationId);
            }
        }

        private static bool TryResolveBakeTargetParam(
            IDocumentObject obj,
            JsonElement selectorEl,
            bool hasSelector,
            out IParameter? param,
            out string errorCode,
            out string errorMsg)
        {
            param = null;
            errorCode = "";
            errorMsg = "";

            if (obj is IParameter directParam)
            {
                if (hasSelector && selectorEl.ValueKind != JsonValueKind.Null)
                {
                    var s = selectorEl.ValueKind == JsonValueKind.Number
                        ? selectorEl.GetInt32().ToString(CultureInfo.InvariantCulture)
                        : (selectorEl.GetString() ?? "");
                    if (!string.Equals(s, "0", StringComparison.Ordinal) &&
                        !string.Equals(s, directParam.InstanceId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(s, directParam.UserName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(s, directParam.Nomen.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        errorCode = "parameter_not_found";
                        errorMsg = $"Parameter selector '{s}' does not match standalone parameter '{directParam.UserName}'.";
                        return false;
                    }
                }
                param = directParam;
                return true;
            }

            if (obj is not Component comp)
            {
                errorCode = "object_not_bakeable";
                errorMsg = $"Object '{obj.GetType().Name}' has no bakeable output parameters.";
                return false;
            }

            var outputs = comp.Parameters.Outputs.ToList();
            if (outputs.Count == 0)
            {
                errorCode = "object_not_bakeable";
                errorMsg = $"Component '{comp.UserName}' has zero output parameters.";
                return false;
            }

            if (!hasSelector || selectorEl.ValueKind == JsonValueKind.Null)
            {
                var nonConsole = outputs
                    .Where(p => !p.GetType().Name.Contains("Console", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (nonConsole.Count == 1)
                {
                    param = nonConsole[0];
                    return true;
                }
                if (outputs.Count == 1)
                {
                    param = outputs[0];
                    return true;
                }
                errorCode = "ambiguous_parameter_selector";
                errorMsg = $"Component '{comp.UserName}' has {outputs.Count} outputs; specify param_selectors[\"{comp.InstanceId:D}\"].";
                return false;
            }

            if (selectorEl.ValueKind == JsonValueKind.Number && selectorEl.TryGetInt32(out var idx))
            {
                if (idx < 0 || idx >= outputs.Count)
                {
                    errorCode = "parameter_index_out_of_range";
                    errorMsg = $"Output index {idx} out of range [0..{outputs.Count - 1}] on '{comp.UserName}'.";
                    return false;
                }
                param = outputs[idx];
                return true;
            }

            var selStr = selectorEl.GetString() ?? "";
            if (Guid.TryParse(selStr, out var pid))
            {
                param = outputs.FirstOrDefault(p => p.InstanceId == pid);
                if (param == null)
                {
                    errorCode = "parameter_not_found";
                    errorMsg = $"Output GUID '{pid:D}' not found on '{comp.UserName}'.";
                    return false;
                }
                return true;
            }

            if (int.TryParse(selStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx) &&
                parsedIdx >= 0 && parsedIdx < outputs.Count)
            {
                param = outputs[parsedIdx];
                return true;
            }

            var matches = outputs
                .Where(p => string.Equals(p.UserName, selStr, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Nomen.Name, selStr, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
            {
                errorCode = "parameter_not_found";
                errorMsg = $"Output '{selStr}' not found on '{comp.UserName}'.";
                return false;
            }
            if (matches.Count > 1)
            {
                errorCode = "ambiguous_parameter_selector";
                errorMsg = $"Multiple outputs on '{comp.UserName}' match '{selStr}'. Pass numeric index or paramId.";
                return false;
            }
            param = matches[0];
            return true;
        }

        private static Gh2Result BuildReplayBakeResponse(
            int maxBytes,
            string executionId,
            ExecutionReceipt? fullReceipt,
            CommittedExecutionSummary? summary,
            string? pendingReceiptPath)
        {
            if (fullReceipt != null)
            {
                var full = Gh2Responses.Ok(new
                {
                    replayed = true,
                    changed = false,
                    executionId,
                    operationId = fullReceipt.OperationId,
                    rhinoDocSerial = fullReceipt.RhinoDocSerial,
                    gh2DocIdentity = fullReceipt.Gh2DocIdentity,
                    epoch = fullReceipt.Epoch,
                    solveGeneration = fullReceipt.SolveGeneration,
                    solveId = fullReceipt.SolveId,
                    solveState = fullReceipt.SolveState,
                    bakeKey = fullReceipt.BakeKey,
                    updateMode = fullReceipt.UpdateMode,
                    layer = fullReceipt.Layer,
                    name = fullReceipt.Name,
                    rhinoUndoSerial = fullReceipt.RhinoUndoSerial,
                    bakedCount = fullReceipt.BakedCount,
                    replacedCount = fullReceipt.ReplacedCount,
                    removedCount = fullReceipt.RemovedCount,
                    skippedCount = fullReceipt.SkippedCount,
                    receiptComplete = true,
                    pendingReceiptPath,
                    executionReceipt = fullReceipt,
                });
                if (Gh2Json.Utf8ByteCount(full.ResponseJson) <= maxBytes)
                {
                    return full;
                }
            }

            return Gh2Responses.Ok(new
            {
                replayed = true,
                changed = false,
                executionId,
                operationId = fullReceipt?.OperationId ?? summary?.OperationId,
                rhinoDocSerial = fullReceipt?.RhinoDocSerial ?? summary?.RhinoDocSerial ?? 0u,
                gh2DocIdentity = fullReceipt?.Gh2DocIdentity ?? summary?.Gh2DocIdentity,
                epoch = fullReceipt?.Epoch ?? summary?.Epoch ?? 0L,
                solveGeneration = fullReceipt?.SolveGeneration ?? summary?.SolveGeneration ?? 0L,
                bakeKey = fullReceipt?.BakeKey ?? summary?.BakeKey,
                updateMode = fullReceipt?.UpdateMode ?? summary?.UpdateMode,
                rhinoUndoSerial = fullReceipt?.RhinoUndoSerial ?? summary?.RhinoUndoSerial ?? 0u,
                bakedCount = fullReceipt?.BakedCount ?? summary?.BakedCount ?? 0,
                replacedCount = fullReceipt?.ReplacedCount ?? summary?.ReplacedCount ?? 0,
                removedCount = fullReceipt?.RemovedCount ?? summary?.RemovedCount ?? 0,
                skippedCount = fullReceipt?.SkippedCount ?? summary?.SkippedCount ?? 0,
                receiptComplete = false,
                summaryOnly = fullReceipt == null,
                pendingReceiptPath,
            });
        }

        private static Gh2Result BuildBudgetedBakeResponse(
            int maxBytes,
            string executionId,
            string operationId,
            uint rhinoDocSerial,
            Guid gh2DocId,
            string? solveId,
            string solveState,
            string? bakeKey,
            string updateMode,
            string? layer,
            string? objName,
            BakeCommitUiResult res,
            out bool receiptComplete)
        {
            Gh2Result SerializeBake(
                IReadOnlyList<object> bakedSlice,
                bool truncBaked,
                IReadOnlyList<string> warnSlice,
                bool truncWarn,
                bool includeCallerScalars,
                ExecutionReceipt? inlineReceipt,
                bool isComplete) => Gh2Responses.Ok(new
                {
                    changed = res.Changed,
                    executionId,
                    operationId,
                    rhinoDocSerial,
                    gh2DocIdentity = gh2DocId.ToString("D"),
                    epoch = res.Epoch,
                    solveGeneration = res.SolveGeneration,
                    solveId,
                    solveState,
                    bakeKey = includeCallerScalars ? bakeKey : null,
                    updateMode,
                    layer = includeCallerScalars ? layer : null,
                    name = includeCallerScalars ? objName : null,
                    scalarsOmitted = includeCallerScalars ? (bool?)null : true,
                    rhinoUndoSerial = res.RhinoUndoSerial,
                    bakedCount = res.BakedCount,
                    replacedCount = res.ReplacedCount,
                    removedCount = res.RemovedCount,
                    skippedCount = res.SkippedCount,
                    bakedObjects = bakedSlice,
                    truncatedBakedObjects = truncBaked,
                    warnings = warnSlice,
                    truncatedWarnings = truncWarn,
                    receiptComplete = isComplete,
                    pendingReceiptPath = res.PendingReceiptPath,
                    executionReceipt = inlineReceipt,
                });

            var full = SerializeBake(
                res.BakedObjects,
                false,
                res.Warnings,
                false,
                includeCallerScalars: true,
                inlineReceipt: res.Receipt,
                isComplete: res.Receipt != null);
            if (Gh2Json.Utf8ByteCount(full.ResponseJson) <= maxBytes)
            {
                receiptComplete = res.Receipt != null;
                return full;
            }

            receiptComplete = false;

            // Shrink bakedObjects while keeping receiptComplete=false so caller fetches complete receipt via pending file / paged endpoint
            var low = 0;
            var high = res.BakedObjects.Count;
            Gh2Result? best = null;
            while (low <= high)
            {
                var mid = low + (high - low) / 2;
                var cand = SerializeBake(
                    mid == res.BakedObjects.Count ? res.BakedObjects : res.BakedObjects.Take(mid).ToList(),
                    mid < res.BakedObjects.Count,
                    res.Warnings,
                    false,
                    includeCallerScalars: true,
                    inlineReceipt: null,
                    isComplete: false);
                if (Gh2Json.Utf8ByteCount(cand.ResponseJson) <= maxBytes)
                {
                    best = cand;
                    low = mid + 1;
                }
                else
                {
                    high = mid - 1;
                }
            }
            if (best != null)
            {
                return best;
            }

            // Next trim warnings too
            var warnTrimmed = SerializeBake(
                Array.Empty<object>(),
                res.BakedObjects.Count > 0,
                Array.Empty<string>(),
                res.Warnings.Count > 0,
                includeCallerScalars: true,
                inlineReceipt: null,
                isComplete: false);
            if (Gh2Json.Utf8ByteCount(warnTrimmed.ResponseJson) <= maxBytes)
            {
                return warnTrimmed;
            }

            // Final compact fallback omitting oversized caller scalar strings (bakeKey, layer, name)
            return SerializeBake(
                Array.Empty<object>(),
                res.BakedObjects.Count > 0,
                Array.Empty<string>(),
                res.Warnings.Count > 0,
                includeCallerScalars: false,
                inlineReceipt: null,
                isComplete: false);
        }
    }
}
