using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Bake;
using Grasshopper2.Components;
using Grasshopper2.Data;
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Types.Assistant;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.Gh2.GraphRoots;
using GhColour = Grasshopper2.Types.Colour.Colour;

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
            int UnchangedCount,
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
            if (layer != null)
            {
                layer = string.Join("::", layer.Split("::", StringSplitOptions.None).Select(seg => seg.Trim()));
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
                        const string staleMsg = "One or more targeted Grasshopper 2 outputs are expired or unsolved, so baking was skipped.";
                        CompleteOnce("failed", false, "stale", staleMsg);
                        return Gh2Responses.Error(409, "bake_outputs_stale_or_faulted", staleMsg,
                            "Solve the Grasshopper 2 document first, or retry baking with automatic solve enabled.", operationId: opRecord!.OperationId);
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
                                0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var reResolved = _runtime.ResolveDocumentOnUiThread(docIdStr, out var reErrCode, out var reErrMsg);
                        if (reResolved == null || !ReferenceEquals(reResolved, preSolveDoc))
                        {
                            return new BakeCommitUiResult(409, "document_closed_or_reopened_during_solve",
                                reErrMsg ?? "GH2 document closed or reopened during pre-bake solve.",
                                "Call gh2_snapshot and retry.", capturedEpoch, expectedSolveGen, 0u,
                                0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var rec = _runtime.EnsureTrackedOnUiThread(reResolved);
                        if (rec.Epoch != capturedEpoch || rec.SolveGeneration != expectedSolveGen)
                        {
                            return new BakeCommitUiResult(409, "epoch_or_solve_changed_during_bake",
                                $"Document epoch/solve changed before bake commit (epoch {rec.Epoch}, solveGen {rec.SolveGeneration}; expected {capturedEpoch}, {expectedSolveGen}).",
                                "Refresh gh2_snapshot / gh2_inspect_output and retry.", rec.Epoch, rec.SolveGeneration, 0u,
                                0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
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
                                    0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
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
                                    0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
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
                                0, 0, 0, 0, 0, new List<object>(), new List<string>(), false, true);
                        }

                        var preLayerCount = 0;
                        var bakedObjects = new List<object>();
                        var bakedArtifacts = new List<BakedArtifactEntry>();
                        var preservedArtifactIds = new List<string>();
                        var preservedRhinoGuids = new List<string>();
                        var warnings = new List<string>();
                        var stampWarnings = new List<string>();
                        var targetParamIds = validation.Targets
                            .Select(t => t.SourceParamId.ToString("D"))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        var totalBaked = 0;
                        var totalReplaced = 0;
                        var totalUnchanged = 0;
                        var totalRemoved = 0;
                        var totalSkipped = 0;
                        var pendingLedgerUpdates = new List<(Guid ParamId, List<Guid> OwnedIds)>();
                        var addedGuidsForRollbackCheck = new List<Guid>();
                        var deletedPriorGuids = new List<Guid>();
                        var replacedPriorsForRollbackCheck = new List<ReplacedPriorRollbackSnapshot>();
                        var mutatedRhino = false;
                        Exception? bakeEx = null;

                        try
                        {
                            preLayerCount = rdoc.Layers.Count;
                            var preGh2UndoDepth = reResolved.Undo.CentralUndoSequence.Count();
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

                            var targetLayerCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                            foreach (var (srcObjId, srcParamId, tree) in resolvedTrees)
                            {
                                var processGuid = bakeKey != null
                                    ? Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(srcParamId, bakeKey)
                                    : Guid.NewGuid();
                                var legacyProcessGuid = bakeKey != null
                                    ? Gh2EditValueParsers.DeriveLegacyDocScopedBakeProcessGuid(reResolved.Identity, srcParamId, bakeKey)
                                    : Guid.Empty;
                                var processName = bakeKey ?? "RookBake";

                                var priorByGuid = new Dictionary<Guid, RhinoObject>();
                                var ledgerOwnedGuids = new HashSet<Guid>();
                                if (updateMode == "replace" && bakeKey != null)
                                {
                                    foreach (var lg in _bakeLedger.GetOwnedGuids(capturedSerial, reResolved.Identity, srcParamId, bakeKey))
                                    {
                                        ledgerOwnedGuids.Add(lg);
                                        var existing = rdoc.Objects.FindId(lg);
                                        if (existing != null && !existing.IsDeleted)
                                            priorByGuid[lg] = existing;
                                    }

                                    foreach (var searchState in new[] { BakeDataState.Valid, BakeDataState.Expired })
                                    {
                                        foreach (var (_, ro) in BakeContext.FindBakedObjects(rdoc, searchState))
                                        {
                                            if (ro == null || ro.IsDeleted) continue;
                                            var hkState = BakeKey.HarvestFromObject(ro, out var hk);
                                            var hkMatchesName = (hkState is BakeDataState.Valid or BakeDataState.Expired) &&
                                                string.Equals(hk.ProcessName, processName, StringComparison.Ordinal);
                                            if (!hkMatchesName) continue;

                                            if (hk.ProcessGuid == processGuid ||
                                                (legacyProcessGuid != Guid.Empty && hk.ProcessGuid == legacyProcessGuid) ||
                                                IsLegacyStampMatchForSlotProcess(ro, srcParamId, bakeKey))
                                            {
                                                priorByGuid[ro.Id] = ro;
                                            }
                                        }
                                    }
                                }

                                var priorCandidates = new List<PriorSlotCandidate>(priorByGuid.Count);
                                foreach (var (pGuid, priorCandidateRo) in priorByGuid)
                                {
                                    var hkState = BakeKey.HarvestFromObject(priorCandidateRo, out var hk);
                                    var hkMatchesName = (hkState is BakeDataState.Valid or BakeDataState.Expired) &&
                                        string.Equals(hk.ProcessName, processName, StringComparison.Ordinal);
                                    var hkMatchesTarget = hkMatchesName &&
                                        (hk.ProcessGuid == processGuid ||
                                         (legacyProcessGuid != Guid.Empty && hk.ProcessGuid == legacyProcessGuid));
                                    var partIdx = hkMatchesName ? BakeSlotKey.NormalizePartIndex(hk.PartIndex) : 0;

                                    BakeSlotKey? resolvedSlot = null;
                                    string? resolutionSrc = null;

                                    var rawStamp = priorCandidateRo.Attributes.GetUserString(ProvenanceStamp.UserStringKey);
                                    if (!string.IsNullOrWhiteSpace(rawStamp) &&
                                        ProvenanceStamp.TryParseStamp(rawStamp, out var parsedPriorStamp) &&
                                        parsedPriorStamp != null &&
                                        Guid.TryParse(parsedPriorStamp.Doc, out var parsedStampDoc) &&
                                        parsedStampDoc != Guid.Empty &&
                                        string.Equals(parsedPriorStamp.Port, srcParamId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                                        string.Equals(parsedPriorStamp.Bk, bakeKey, StringComparison.Ordinal) &&
                                        !string.IsNullOrEmpty(parsedPriorStamp.Path) &&
                                        parsedPriorStamp.Idx.HasValue &&
                                        parsedPriorStamp.Idx.Value >= 0)
                                    {
                                        resolvedSlot = new BakeSlotKey(parsedPriorStamp.Path!, parsedPriorStamp.Idx.Value, partIdx);
                                        resolutionSrc = "provenance_stamp";
                                    }
                                    else if (hkMatchesTarget &&
                                        tree != null &&
                                        hk.TwigIndex >= 0 &&
                                        hk.TwigIndex < tree.PathCount &&
                                        hk.ItemIndex >= 0)
                                    {
                                        resolvedSlot = new BakeSlotKey(tree.Paths[hk.TwigIndex].ToString(), hk.ItemIndex, partIdx);
                                        resolutionSrc = "bake_key";
                                    }

                                    Guid? priorBakeObjectGuid = null;
                                    if (priorCandidateRo.Attributes.UserDictionary.TryGetValue(BakeKey.BakeObjectGuid, out var rawBog))
                                    {
                                        if (rawBog is Guid bogGuid)
                                            priorBakeObjectGuid = bogGuid;
                                        else if (rawBog is string bogStr && Guid.TryParse(bogStr, out var parsedBog))
                                            priorBakeObjectGuid = parsedBog;
                                    }

                                    priorCandidates.Add(new PriorSlotCandidate(
                                        pGuid,
                                        resolvedSlot,
                                        resolutionSrc,
                                        BakeObjectGuid: priorBakeObjectGuid,
                                        IsLedgerOwned: ledgerOwnedGuids.Contains(pGuid)));
                                }

                                var slotIndex = Gh2BakePlanner.BuildPriorSlotIndex(priorCandidates);
                                warnings.AddRange(slotIndex.Warnings);

                                var finalOwnedGuids = new List<Guid>();
                                var claimedPriorGuids = new HashSet<Guid>();

                                if (tree != null && tree.LeafCount > 0)
                                {
                                    var ctx = new BakeContext(processName, processGuid, rdoc, (ObjectAttributes)null!, userPat, metaPat);

                                    for (var ti = 0; ti < tree.PathCount; ti++)
                                    {
                                        var twigPathStr = tree.Paths[ti].ToString();
                                        var twig = tree.Twigs[ti];

                                        for (var ii = 0; ii < twig.LeafCount; ii++)
                                        {
                                            if (twig.NullAt(ii))
                                            {
                                                totalSkipped++;
                                                continue;
                                            }

                                            var pear = twig[ii];
                                            if (pear == null)
                                            {
                                                totalSkipped++;
                                                continue;
                                            }

                                            var assistant = TypeAssistantServer.FindByType(pear.Type);
                                            if (assistant == null || !assistant.ZupportsBake)
                                            {
                                                totalSkipped++;
                                                continue;
                                            }

                                            var rawGeoms = assistant.ToGeometry(pear)?.Where(g => g != null).ToArray();
                                            if (rawGeoms == null || rawGeoms.Length == 0)
                                            {
                                                totalSkipped++;
                                                continue;
                                            }

                                            var leafMeta = twig.MetaAt(ii);
                                            var desiredMetaStrings = ExtractDesiredMetaStrings(leafMeta, honorMetadata, warnings);
                                            var explicitLayerPath = ResolveExplicitLayerPath(userPat, metaPat, leafMeta, honorMetadata, warnings);
                                            var curLayerIdx = rdoc.Layers.CurrentLayerIndex;
                                            var curLayerPath = (curLayerIdx >= 0 && curLayerIdx < rdoc.Layers.Count)
                                                ? rdoc.Layers[curLayerIdx].FullPath
                                                : "Default";
                                            var desiredLayerFullPath = explicitLayerPath ?? curLayerPath;
                                            var desiredAttrs = ctx.SpecificAttributes(pear) ?? rdoc.CreateDefaultAttributes();

                                            for (var p = 0; p < rawGeoms.Length; p++)
                                            {
                                                var rawGeom = rawGeoms[p];
                                                var candidateGeom = NormalizeCandidateGeometry(rawGeom, pear.Item);
                                                var desiredGeomKey = ComputeGeometryComparisonKey(candidateGeom);

                                                var slot = new BakeSlotKey(twigPathStr, ii, p);
                                                var forceAddNew = slotIndex.CollidedSlots.Contains(slot);
                                                RhinoObject? priorRo = null;
                                                if (!forceAddNew &&
                                                    slotIndex.SlotToGuid.TryGetValue(slot, out var matchedPriorGuid) &&
                                                    priorByGuid.TryGetValue(matchedPriorGuid, out var foundPriorRo))
                                                {
                                                    priorRo = foundPriorRo;
                                                }

                                                PriorSlotState? priorState = null;
                                                ProvenanceStampPointer? validPriorStamp = null;
                                                string[] priorManagedKeys = Array.Empty<string>();
                                                string? priorLayerFullPath = null;
                                                string? priorRawStamp = null;
                                                string? priorGeomKey = null;
                                                string? desiredCandidateGeomSha = null;

                                                if (priorRo != null)
                                                {
                                                    priorLayerFullPath = ResolvePriorLayerFullPath(rdoc, priorRo);
                                                    priorGeomKey = ComputeGeometryComparisonKey(priorRo.Geometry);
                                                    var exactGeom = priorRo.Geometry != null &&
                                                        priorRo.Geometry.GetType() == candidateGeom.GetType() &&
                                                        GeometryBase.GeometryEquals(priorRo.Geometry, candidateGeom);

                                                    var directGeomMatch = exactGeom &&
                                                        !string.IsNullOrEmpty(desiredGeomKey) &&
                                                        string.Equals(priorGeomKey, desiredGeomKey, StringComparison.OrdinalIgnoreCase);

                                                    var (storedCandidateSha, storedCommittedKey) = ReadBakeGeomWitness(priorRo.Attributes);
                                                    if (!directGeomMatch && storedCandidateSha != null)
                                                        desiredCandidateGeomSha = ComputeGeometrySha256(candidateGeom);

                                                    priorManagedKeys = ReadManagedMetaKeys(priorRo.Attributes);
                                                    var priorManagedVals = new Dictionary<string, string?>(StringComparer.Ordinal);
                                                    foreach (var pmk in priorManagedKeys)
                                                        priorManagedVals[pmk] = priorRo.Attributes.GetUserString(pmk);

                                                    var hkPriorState = BakeKey.HarvestFromObject(priorRo, out var hkPrior);
                                                    var bkValid = hkPriorState == BakeDataState.Valid;
                                                    var bkMatches = bkValid &&
                                                        hkPrior.ProcessGuid == processGuid &&
                                                        string.Equals(hkPrior.ProcessName, processName, StringComparison.Ordinal) &&
                                                        hkPrior.TwigIndex == ti &&
                                                        hkPrior.ItemIndex == ii &&
                                                        BakeSlotKey.NormalizePartIndex(hkPrior.PartIndex) == p;

                                                    priorRawStamp = priorRo.Attributes.GetUserString(ProvenanceStamp.UserStringKey);
                                                    var stampValid = IsStampValidForSlot(
                                                        priorRawStamp,
                                                        srcParamId,
                                                        bakeKey,
                                                        twigPathStr,
                                                        ii,
                                                        out validPriorStamp);

                                                    priorState = BuildPriorSlotState(
                                                        priorRo,
                                                        priorGeomKey,
                                                        exactGeom,
                                                        priorLayerFullPath,
                                                        bkValid,
                                                        bkMatches,
                                                        stampValid,
                                                        priorManagedKeys,
                                                        priorManagedVals,
                                                        storedCandidateSha,
                                                        storedCommittedKey);
                                                }

                                                var desiredState = BuildDesiredSlotState(
                                                    desiredGeomKey,
                                                    desiredLayerFullPath,
                                                    desiredAttrs,
                                                    stampProvenance,
                                                    desiredMetaStrings,
                                                    desiredCandidateGeomSha);

                                                var action = Gh2BakePlanner.DecideSlotAction(priorState, desiredState, forceAddNew);

                                                if (action == BakeSlotAction.SkipUnchanged && priorRo != null)
                                                {
                                                    claimedPriorGuids.Add(priorRo.Id);
                                                    finalOwnedGuids.Add(priorRo.Id);
                                                    totalUnchanged++;

                                                    string? preservedAid = null;
                                                    if (validPriorStamp != null &&
                                                        Guid.TryParse(validPriorStamp.Aid, out var parsedPriorAid) &&
                                                        parsedPriorAid != Guid.Empty)
                                                    {
                                                        preservedAid = parsedPriorAid.ToString("D");
                                                        preservedArtifactIds.Add(preservedAid);
                                                    }
                                                    else
                                                    {
                                                        preservedRhinoGuids.Add(priorRo.Id.ToString("D"));
                                                    }

                                                    bakedObjects.Add(new
                                                    {
                                                        action = "unchanged",
                                                        preserved = true,
                                                        replacedInPlace = false,
                                                        artifactId = preservedAid,
                                                        rhinoObjectGuid = priorRo.Id.ToString("D"),
                                                        sourceObjectId = srcObjId.ToString("D"),
                                                        sourceParamId = srcParamId.ToString("D"),
                                                        twigPath = twigPathStr,
                                                        itemIndex = ii,
                                                        partIndex = p,
                                                        layer = priorLayerFullPath,
                                                        name = string.IsNullOrEmpty(priorRo.Attributes.Name) ? null : priorRo.Attributes.Name,
                                                        geometryType = priorRo.ObjectType.ToString(),
                                                        outputGeometrySha256 = ComputeGeometrySha256(priorRo.Geometry),
                                                    });
                                                    continue;
                                                }

                                                if (action == BakeSlotAction.ReplaceInPlace && priorRo != null)
                                                {
                                                    claimedPriorGuids.Add(priorRo.Id);
                                                    EnsureTargetLayerLockedSafeForReplace(
                                                        rdoc,
                                                        priorRo,
                                                        explicitLayerPath,
                                                        targetLayerCache,
                                                        ref bakeCommittedFlag,
                                                        ref mutatedRhino,
                                                        out var targetLayerIndex);

                                                    var snapshotDict = ReadManagedSnapshotMap(priorRo.Attributes, priorManagedKeys);
                                                    replacedPriorsForRollbackCheck.Add(new ReplacedPriorRollbackSnapshot(
                                                        priorRo.Id,
                                                        priorGeomKey,
                                                        priorRo.Attributes.LayerIndex,
                                                        string.IsNullOrEmpty(priorRo.Attributes.Name) ? null : priorRo.Attributes.Name,
                                                        Gh2BakePlanner.ComputeManagedStringsSha256(snapshotDict),
                                                        priorRawStamp));

                                                    Interlocked.Exchange(ref bakeCommittedFlag, 1);
                                                    mutatedRhino = true;

                                                    var geomChanged = priorState == null ||
                                                        !Gh2BakePlanner.IsGeometryEqual(priorState, desiredState);

                                                    RhinoObject? targetRo = priorRo;
                                                    var replaceOk = true;
                                                    if (geomChanged)
                                                    {
                                                        replaceOk = rdoc.Objects.Replace(priorRo.Id, candidateGeom, ignoreModes: true);
                                                        targetRo = replaceOk ? rdoc.Objects.FindId(priorRo.Id) : null;
                                                        if (!replaceOk || targetRo == null || targetRo.IsDeleted)
                                                        {
                                                            replaceOk = false;
                                                        }
                                                    }

                                                    if (!replaceOk)
                                                    {
                                                        warnings.Add($"In-place geometry Replace failed for '{priorRo.Id:D}' at slot {slot}; falling back to delete+recreate.");
                                                        var carryOver = SnapshotFallbackCarryOverMetadata(priorRo, priorManagedKeys, desiredMetaStrings);
                                                        DeleteForFallbackRecreate(rdoc, priorRo.Id, deletedPriorGuids);
                                                        AddNewSlotGeometry(
                                                            rdoc, reResolved.Identity, docVerInfo.VersionId, executionGuid,
                                                            srcObjId, srcParamId, bakeKey, processName, processGuid,
                                                            ti, ii, p, twigPathStr, explicitLayerPath, targetLayerCache,
                                                            candidateGeom, desiredAttrs, desiredMetaStrings, stampProvenance,
                                                            isFallbackReplace: true, replacedPriorGuid: priorRo.Id,
                                                            addedGuidsForRollbackCheck, finalOwnedGuids,
                                                            bakedArtifacts, bakedObjects, stampWarnings,
                                                            ref bakeCommittedFlag, ref mutatedRhino, ref totalBaked, ref totalReplaced,
                                                            fallbackCarryOverUserStrings: carryOver);
                                                        continue;
                                                    }

                                                    var newArtifactId = ProvenanceStamp.ComputeArtifactId(executionGuid, targetRo!.Id);
                                                    var metaDiff = Gh2BakePlanner.ComputeManagedMetaDiff(
                                                        priorManagedKeys,
                                                        desiredMetaStrings,
                                                        k => targetRo.Attributes.GetUserString(k));

                                                    desiredCandidateGeomSha ??= ComputeGeometrySha256(candidateGeom);
                                                    var targetCommittedGeomKey = ComputeGeometryComparisonKey(targetRo.Geometry);

                                                    var modAttrs = BuildMergedDesiredAttributes(
                                                        targetRo,
                                                        desiredAttrs,
                                                        targetLayerIndex,
                                                        metaDiff,
                                                        processName,
                                                        processGuid,
                                                        ti,
                                                        ii,
                                                        p,
                                                        targetRo.Geometry?.DataCRC(0).ToString() ?? "0",
                                                        desiredCandidateGeomSha,
                                                        targetCommittedGeomKey);

                                                    string? stampError = null;
                                                    var stampedUserString = false;
                                                    int? stampUtf8Bytes = null;
                                                    if (stampProvenance)
                                                    {
                                                        stampedUserString = TryStampAttributeProvenance(
                                                            modAttrs, reResolved.Identity, docVerInfo.VersionId,
                                                            executionGuid, newArtifactId, srcObjId, srcParamId,
                                                            twigPathStr, ii, bakeKey, targetRo.Id, stampWarnings,
                                                            out stampError, out stampUtf8Bytes);
                                                    }

                                                    var modOk = rdoc.Objects.ModifyAttributes(targetRo, modAttrs, quiet: true);
                                                    var verifiedRo = modOk ? rdoc.Objects.FindId(targetRo.Id) : null;
                                                    var postHkValid = verifiedRo != null &&
                                                        !verifiedRo.IsDeleted &&
                                                        BakeKey.HarvestFromObject(verifiedRo, out var hkPost) == BakeDataState.Valid &&
                                                        hkPost.ProcessGuid == processGuid;

                                                    if (!modOk || !postHkValid)
                                                    {
                                                        warnings.Add($"Post-replace BakeKey/attribute verification failed for '{priorRo.Id:D}' at slot {slot}; falling back to delete+recreate.");
                                                        var carryOver = SnapshotFallbackCarryOverMetadata(priorRo, priorManagedKeys, desiredMetaStrings);
                                                        DeleteForFallbackRecreate(rdoc, priorRo.Id, deletedPriorGuids);
                                                        AddNewSlotGeometry(
                                                            rdoc, reResolved.Identity, docVerInfo.VersionId, executionGuid,
                                                            srcObjId, srcParamId, bakeKey, processName, processGuid,
                                                            ti, ii, p, twigPathStr, explicitLayerPath, targetLayerCache,
                                                            candidateGeom, desiredAttrs, desiredMetaStrings, stampProvenance,
                                                            isFallbackReplace: true, replacedPriorGuid: priorRo.Id,
                                                            addedGuidsForRollbackCheck, finalOwnedGuids,
                                                            bakedArtifacts, bakedObjects, stampWarnings,
                                                            ref bakeCommittedFlag, ref mutatedRhino, ref totalBaked, ref totalReplaced,
                                                            fallbackCarryOverUserStrings: carryOver);
                                                        continue;
                                                    }

                                                    RecordCommittedArtifact(
                                                        rdoc, verifiedRo!, newArtifactId, srcObjId, srcParamId, bakeKey,
                                                        twigPathStr, ii, p, stampedUserString, stampError, stampUtf8Bytes,
                                                        actionName: "replaced", replacedInPlace: true, replacedPriorGuid: null,
                                                        bakedArtifacts, bakedObjects);
                                                    finalOwnedGuids.Add(verifiedRo!.Id);
                                                    totalReplaced++;
                                                    totalBaked++;
                                                    continue;
                                                }

                                                AddNewSlotGeometry(
                                                    rdoc, reResolved.Identity, docVerInfo.VersionId, executionGuid,
                                                    srcObjId, srcParamId, bakeKey, processName, processGuid,
                                                    ti, ii, p, twigPathStr, explicitLayerPath, targetLayerCache,
                                                    candidateGeom, desiredAttrs, desiredMetaStrings, stampProvenance,
                                                    isFallbackReplace: false, replacedPriorGuid: null,
                                                    addedGuidsForRollbackCheck, finalOwnedGuids,
                                                    bakedArtifacts, bakedObjects, stampWarnings,
                                                    ref bakeCommittedFlag, ref mutatedRhino, ref totalBaked, ref totalReplaced);
                                            }
                                        }
                                    }
                                }

                                if (updateMode == "replace" && bakeKey != null)
                                {
                                    foreach (var orphanGuid in priorByGuid.Keys)
                                    {
                                        if (claimedPriorGuids.Contains(orphanGuid) ||
                                            slotIndex.DetachedCloneGuids.Contains(orphanGuid))
                                            continue;
                                        if (!priorByGuid.TryGetValue(orphanGuid, out var orphanRo) || orphanRo.IsDeleted)
                                            continue;

                                        var lockRefusal = Gh2BakePlanner.EvaluateLockRefusal(
                                            orphanGuid,
                                            orphanRo.IsLocked,
                                            orphanRo.IsReference,
                                            orphanRo.Attributes.LayerIndex >= 0 && orphanRo.Attributes.LayerIndex < rdoc.Layers.Count,
                                            orphanRo.Attributes.LayerIndex >= 0 && orphanRo.Attributes.LayerIndex < rdoc.Layers.Count &&
                                                rdoc.Layers[orphanRo.Attributes.LayerIndex].IsLocked,
                                            targetLayerLocked: false,
                                            targetLayerPath: null);
                                        if (lockRefusal != null)
                                            throw new InvalidOperationException(lockRefusal);

                                        Interlocked.Exchange(ref bakeCommittedFlag, 1);
                                        if (!rdoc.Objects.Delete(orphanGuid, quiet: true))
                                        {
                                            throw new InvalidOperationException(
                                                $"RhinoDoc refused deleting previously baked object '{orphanGuid:D}' (object or layer may be locked).");
                                        }
                                        mutatedRhino = true;
                                        deletedPriorGuids.Add(orphanGuid);
                                        totalRemoved++;
                                    }

                                    pendingLedgerUpdates.Add((srcParamId, finalOwnedGuids));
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
                                    var wasRecordingBeforeUndo = rdoc.UndoRecordingIsActive;
                                    rolledBack = rdoc.Undo();
                                    if (rolledBack && !wasRecordingBeforeUndo && rdoc.UndoRecordingIsActive)
                                    {
                                        var leakedUndoSn = rdoc.CurrentUndoRecordSerialNumber;
                                        if (leakedUndoSn > 0)
                                        {
                                            rdoc.EndUndoRecord(leakedUndoSn);
                                        }
                                    }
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
                                    if (rolledBack)
                                    {
                                        foreach (var snap in replacedPriorsForRollbackCheck)
                                        {
                                            if (!VerifyReplacedPriorRollback(rdoc, snap))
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
                                rolledBack = Gh2BakePlanner.IsNoUndoRecordRollbackSafe(
                                    addedGuidsForRollbackCheck.Count,
                                    deletedPriorGuids.Count,
                                    replacedPriorsForRollbackCheck.Count,
                                    preLayerCount,
                                    rdoc.Layers.Count);
                            }

                            if (rolledBack)
                            {
                                Interlocked.Exchange(ref bakeCommittedFlag, 0);
                                return new BakeCommitUiResult(422, "bake_aborted_rolled_back",
                                    $"Bake failed mid-batch and was rolled back cleanly: {bakeEx.Message}",
                                    "Fix target geometry/layer arguments and retry.",
                                    rec.Epoch, rec.SolveGeneration, undoSerial,
                                    0, 0, 0, 0, 0, new List<object>(), warnings, false, true);
                            }

                            Interlocked.Exchange(ref bakeCommittedFlag, 1);
                            return new BakeCommitUiResult(500, "bake_partial_failure",
                                $"Bake failed mid-batch and Rhino undo rollback was incomplete: {bakeEx.Message}",
                                $"Use Rhino undo serial {undoSerial} or inspect RhinoDoc objects.",
                                rec.Epoch, rec.SolveGeneration, undoSerial,
                                totalBaked, totalReplaced, totalUnchanged, totalRemoved, totalSkipped, bakedObjects, warnings, true, false);
                        }

                        if (updateMode == "replace" && bakeKey != null)
                        {
                            foreach (var (pid, ownedIds) in pendingLedgerUpdates)
                            {
                                _bakeLedger.UpdateOwnedGuids(capturedSerial, reResolved.Identity, pid, bakeKey, ownedIds);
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
                            UnchangedCount = totalUnchanged,
                            RemovedCount = totalRemoved,
                            SkippedCount = totalSkipped,
                            InputsDigestSha256 = fullInputsInfo.InputsDigestSha256,
                            CreatedUtc = DateTimeOffset.UtcNow.ToString("O"),
                            TargetParamIds = targetParamIds,
                            Warnings = warnings,
                            StampWarnings = stampWarnings,
                            Inputs = fullInputsInfo.Inputs,
                            RhinoRefs = fullInputsInfo.RhinoRefs,
                            DeletedRhinoGuids = deletedPriorGuids.Select(x => x.ToString("D")).ToList(),
                            BakedArtifacts = bakedArtifacts,
                            PreservedArtifactIds = preservedArtifactIds,
                            PreservedRhinoGuids = preservedRhinoGuids,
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
                            totalBaked, totalReplaced, totalUnchanged, totalRemoved, totalSkipped,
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
                                    unchangedCount = lateRes.UnchangedCount,
                                    removedCount = lateRes.RemovedCount,
                                    skippedCount = lateRes.SkippedCount,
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
                            unchangedCount = commitRes.UnchangedCount,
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
                        unchangedCount = commitRes.UnchangedCount,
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
                    unchangedCount = fullReceipt.UnchangedCount,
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
                unchangedCount = fullReceipt?.UnchangedCount ?? summary?.UnchangedCount ?? 0,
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
                    unchangedCount = res.UnchangedCount,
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

        private static GeometryBase NormalizeCandidateGeometry(GeometryBase rawGeom, object? pearItem)
        {
            GeometryBase candidate = rawGeom;
            if (rawGeom is Surface surface &&
                rawGeom is not Extrusion &&
                rawGeom is not ClippingPlaneSurface)
            {
                var brep = surface.ToBrep();
                if (brep != null)
                    candidate = brep;
            }

            if (ReferenceEquals(candidate, pearItem))
            {
                candidate = candidate.Duplicate();
            }

            return candidate;
        }

        // DataCRC(0) ignores doc-committed OpenNURBS cache/tail bytes that make ToJSON() differ between live doc objects and fresh GH2 candidates.
        private static string? ComputeGeometryComparisonKey(GeometryBase? geom)
            => geom == null ? null : $"{geom.GetType().FullName}:{geom.DataCRC(0).ToString(CultureInfo.InvariantCulture)}";

        private static Dictionary<string, string> ExtractDesiredMetaStrings(
            MetaData? leafMeta,
            bool honorMetadata,
            List<string> warnings)
        {
            if (!honorMetadata || leafMeta == null || leafMeta.Count == 0)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            leafMeta.GetNamesAndValues(out MetaName[] names, out MetaValue[] values);
            var rawEntries = new List<(string Key, bool IsTransient, string? FormattedValue)>(names.Length);
            for (var i = 0; i < names.Length; i++)
            {
                var key = names[i].ToString();
                var formatted = FormatMetaValueForUserString(values[i], key, warnings);
                rawEntries.Add((key, names[i].IsTransient, formatted));
            }

            Gh2BakePlanner.ApplyMetaBudgets(rawEntries, out var accepted, out var budgetWarnings);
            warnings.AddRange(budgetWarnings);
            return accepted;
        }

        private static string? FormatMetaValueForUserString(MetaValue mv, string key, List<string> warnings)
        {
            if (mv.Type == MetaType.None) return null;
            // OpenNURBS SetUserString(key, "") deletes the user string, so omit empty strings consistently.
            if (mv.Get(out string sVal)) return string.IsNullOrEmpty(sVal) ? null : sVal;
            if (mv.Get(out bool bVal)) return bVal ? "true" : "false";
            if (mv.Get(out int iVal)) return iVal.ToString(CultureInfo.InvariantCulture);
            if (mv.Get(out double dVal))
            {
                var formatted = Gh2BakePlanner.FormatDouble(dVal);
                if (formatted == null)
                    warnings.Add($"Skipped non-finite numeric GH2 MetaData key '{key}'.");
                return formatted;
            }
            if (mv.Get(out Guid gVal)) return gVal.ToString("D");
            if (mv.Get(out Point3d pVal))
            {
                var formatted = Gh2BakePlanner.FormatXyzArray(pVal.X, pVal.Y, pVal.Z);
                if (formatted == null)
                    warnings.Add($"Skipped non-finite Point3d GH2 MetaData key '{key}'.");
                return formatted;
            }
            if (mv.Get(out Vector3d vVal))
            {
                var formatted = Gh2BakePlanner.FormatXyzArray(vVal.X, vVal.Y, vVal.Z);
                if (formatted == null)
                    warnings.Add($"Skipped non-finite Vector3d GH2 MetaData key '{key}'.");
                return formatted;
            }
            if (mv.Get(out GhColour ghCol))
            {
                var (r, g, b, a, _) = FromGhColour(ghCol);
                return Gh2BakePlanner.FormatRgbaArray(r, g, b, a);
            }
            if (mv.Get(out Eto.Drawing.Color etoCol))
            {
                return Gh2BakePlanner.FormatRgbaArray(
                    (byte)Math.Clamp((int)Math.Round(etoCol.R * 255.0), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(etoCol.G * 255.0), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(etoCol.B * 255.0), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(etoCol.A * 255.0), 0, 255));
            }

            var text = MetaValue.FormatValue(mv.IntendedData ?? mv.InternalData);
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private static string? ResolveExplicitLayerPath(
            UserPattern userPat,
            MetaPattern metaPat,
            MetaData? leafMeta,
            bool honorMetadata,
            List<string> warnings)
        {
            if (!string.IsNullOrWhiteSpace(userPat.Layer))
                return userPat.Layer;

            if (honorMetadata &&
                metaPat.UseLayer &&
                leafMeta != null &&
                leafMeta.Get(StandardNames.Rhino.Layer, out string? metaLayerRaw) &&
                !string.IsNullOrWhiteSpace(metaLayerRaw))
            {
                var trimmed = string.Join("::", metaLayerRaw.Split("::", StringSplitOptions.None).Select(seg => seg.Trim()));
                if (Gh2EditValueParsers.ValidateRhinoLayerPath(metaLayerRaw, out var errMsg) &&
                    Gh2EditValueParsers.ValidateRhinoLayerPath(trimmed, out errMsg))
                    return trimmed;

                warnings.Add($"Ignored invalid Rhino.Layer MetaData value '{trimmed}': {errMsg}");
            }

            return null;
        }

        private static string ResolvePriorLayerFullPath(RhinoDoc rdoc, RhinoObject ro)
        {
            var idx = ro.Attributes.LayerIndex;
            if (idx >= 0 && idx < rdoc.Layers.Count)
                return rdoc.Layers[idx].FullPath;
            return "";
        }

        private static string[] ReadManagedMetaKeys(ObjectAttributes attrs)
        {
            if (attrs.UserDictionary.TryGetValue(Gh2BakePlanner.ManagedMetaKeysDictionaryKey, out var raw))
            {
                if (raw is IEnumerable<string> strSeq)
                    return strSeq.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
                if (raw is string single && !string.IsNullOrWhiteSpace(single))
                    return [single];
            }
            return Array.Empty<string>();
        }

        private static Dictionary<string, string?> ReadManagedSnapshotMap(
            ObjectAttributes attrs,
            IReadOnlyCollection<string> managedKeys)
        {
            var map = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var key in managedKeys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    map[key] = attrs.GetUserString(key);
            }
            return map;
        }

        private static (string? CandidateGeomSha, string? CommittedGeomKey) ReadBakeGeomWitness(ObjectAttributes attrs)
        {
            if (attrs.UserDictionary.TryGetValue(Gh2BakePlanner.BakeGeomWitnessDictionaryKey, out var raw) &&
                raw is IEnumerable<string> strSeq)
            {
                using var it = strSeq.GetEnumerator();
                var candidateSha = it.MoveNext() && !string.IsNullOrEmpty(it.Current) ? it.Current : null;
                var committedKey = it.MoveNext() && !string.IsNullOrEmpty(it.Current) ? it.Current : null;
                return (candidateSha, committedKey);
            }
            return (null, null);
        }

        private static bool IsLegacyStampMatchForSlotProcess(RhinoObject ro, Guid srcParamId, string? bakeKey)
        {
            if (string.IsNullOrWhiteSpace(bakeKey))
                return false;

            var rawStamp = ro.Attributes?.GetUserString(ProvenanceStamp.UserStringKey);
            if (string.IsNullOrWhiteSpace(rawStamp) ||
                !ProvenanceStamp.TryParseStamp(rawStamp, out var parsed) ||
                parsed == null)
            {
                return false;
            }

            return Guid.TryParse(parsed.Doc, out var docGuid) &&
                docGuid != Guid.Empty &&
                string.Equals(parsed.Port, srcParamId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parsed.Bk, bakeKey, StringComparison.Ordinal);
        }

        private static bool IsStampValidForSlot(
            string? rawStamp,
            Guid paramId,
            string? bakeKey,
            string twigPathStr,
            int itemIndex,
            out ProvenanceStampPointer? parsed)
        {
            parsed = null;
            if (string.IsNullOrWhiteSpace(rawStamp) ||
                !ProvenanceStamp.TryParseStamp(rawStamp, out parsed) ||
                parsed == null)
            {
                return false;
            }

            return Guid.TryParse(parsed.Doc, out var stampDocGuid) &&
                stampDocGuid != Guid.Empty &&
                string.Equals(parsed.Port, paramId.ToString("D"), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(parsed.Bk, bakeKey, StringComparison.Ordinal) &&
                string.Equals(parsed.Path, twigPathStr, StringComparison.Ordinal) &&
                parsed.Idx == itemIndex &&
                Guid.TryParse(parsed.Aid, out var aidGuid) &&
                aidGuid != Guid.Empty;
        }

        private static DesiredSlotState BuildDesiredSlotState(
            string? geomSha,
            string desiredLayerFullPath,
            ObjectAttributes desiredAttrs,
            bool requireValidStamp,
            IReadOnlyDictionary<string, string> desiredMetaStrings,
            string? candidateGeomSha = null)
            => new(
                geomSha,
                desiredLayerFullPath,
                string.IsNullOrEmpty(desiredAttrs.Name) ? null : desiredAttrs.Name,
                (int)desiredAttrs.ColorSource,
                desiredAttrs.ObjectColor.ToArgb(),
                (int)desiredAttrs.LinetypeSource,
                desiredAttrs.LinetypeIndex,
                desiredAttrs.LinetypePatternScale,
                (int)desiredAttrs.PlotColorSource,
                desiredAttrs.PlotColor.ToArgb(),
                (int)desiredAttrs.PlotWeightSource,
                desiredAttrs.PlotWeight,
                desiredAttrs.WireDensity,
                (int)desiredAttrs.Mode,
                requireValidStamp,
                desiredMetaStrings,
                candidateGeomSha);

        private static PriorSlotState BuildPriorSlotState(
            RhinoObject ro,
            string? priorGeomSha,
            bool exactGeomMatches,
            string priorLayerFullPath,
            bool bakeKeyValid,
            bool bakeKeyMatchesTarget,
            bool stampValid,
            IReadOnlyList<string> priorManagedKeys,
            IReadOnlyDictionary<string, string?> priorManagedValues,
            string? storedCandidateGeomSha = null,
            string? storedCommittedGeomKey = null)
        {
            var attrs = ro.Attributes;
            return new PriorSlotState(
                ro.Id,
                priorGeomSha,
                exactGeomMatches,
                priorLayerFullPath,
                string.IsNullOrEmpty(attrs.Name) ? null : attrs.Name,
                (int)attrs.ColorSource,
                attrs.ObjectColor.ToArgb(),
                (int)attrs.LinetypeSource,
                attrs.LinetypeIndex,
                attrs.LinetypePatternScale,
                (int)attrs.PlotColorSource,
                attrs.PlotColor.ToArgb(),
                (int)attrs.PlotWeightSource,
                attrs.PlotWeight,
                attrs.WireDensity,
                (int)attrs.Mode,
                bakeKeyValid,
                bakeKeyMatchesTarget,
                stampValid,
                priorManagedKeys,
                priorManagedValues,
                storedCandidateGeomSha,
                storedCommittedGeomKey);
        }

        private static void EnsureLayerHierarchy(
            RhinoDoc rdoc,
            string? explicitLayerPath,
            Dictionary<string, int> layerCache,
            ref int bakeCommittedFlag,
            ref bool mutatedRhino,
            out int targetLayerIndex)
        {
            if (string.IsNullOrWhiteSpace(explicitLayerPath))
            {
                targetLayerIndex = rdoc.Layers.CurrentLayerIndex;
                if (targetLayerIndex < 0 || targetLayerIndex >= rdoc.Layers.Count)
                    throw new InvalidOperationException("RhinoDoc current layer index is invalid.");
                if (rdoc.Layers[targetLayerIndex].IsLocked)
                {
                    throw new InvalidOperationException(
                        $"RhinoDoc refused baking onto locked current layer '{rdoc.Layers[targetLayerIndex].FullPath}'.");
                }
                return;
            }

            if (layerCache.TryGetValue(explicitLayerPath, out var cachedIdx) &&
                cachedIdx >= 0 &&
                cachedIdx < rdoc.Layers.Count &&
                !rdoc.Layers[cachedIdx].IsDeleted)
            {
                if (rdoc.Layers[cachedIdx].IsLocked)
                {
                    throw new InvalidOperationException(
                        $"RhinoDoc refused baking onto locked layer '{rdoc.Layers[cachedIdx].FullPath}'.");
                }
                targetLayerIndex = cachedIdx;
                return;
            }

            var segments = explicitLayerPath.Split("::", StringSplitOptions.None);
            var parentId = Guid.Empty;
            var currentIdx = -1;

            foreach (var segment in segments)
            {
                currentIdx = FindActiveChildLayerIndex(rdoc, parentId, segment);
                if (currentIdx < 0)
                {
                    Interlocked.Exchange(ref bakeCommittedFlag, 1);
                    mutatedRhino = true;
                    var newLayer = new Layer { Name = segment };
                    if (parentId != Guid.Empty)
                        newLayer.ParentLayerId = parentId;
                    currentIdx = rdoc.Layers.Add(newLayer);
                    if (currentIdx < 0 || currentIdx >= rdoc.Layers.Count)
                        throw new InvalidOperationException($"RhinoDoc refused creating layer '{explicitLayerPath}'.");
                }
                parentId = rdoc.Layers[currentIdx].Id;
            }

            if (rdoc.Layers[currentIdx].IsLocked)
            {
                throw new InvalidOperationException(
                    $"RhinoDoc refused baking onto locked target layer '{rdoc.Layers[currentIdx].FullPath}'.");
            }

            layerCache[explicitLayerPath] = currentIdx;
            targetLayerIndex = currentIdx;
        }

        private static int FindActiveChildLayerIndex(RhinoDoc rdoc, Guid parentId, string name)
        {
            for (var i = 0; i < rdoc.Layers.Count; i++)
            {
                var lyr = rdoc.Layers[i];
                if (!lyr.IsDeleted &&
                    lyr.ParentLayerId == parentId &&
                    string.Equals(lyr.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static void EnsureTargetLayerLockedSafeForReplace(
            RhinoDoc rdoc,
            RhinoObject priorRo,
            string? explicitLayerPath,
            Dictionary<string, int> layerCache,
            ref int bakeCommittedFlag,
            ref bool mutatedRhino,
            out int targetLayerIndex)
        {
            var srcLayerIdx = priorRo.Attributes.LayerIndex;
            var srcLayerValid = srcLayerIdx >= 0 && srcLayerIdx < rdoc.Layers.Count;
            var srcLayerLocked = srcLayerValid && rdoc.Layers[srcLayerIdx].IsLocked;

            var preLockedTarget = false;
            string? preLockedTargetPath = explicitLayerPath;
            if (!string.IsNullOrWhiteSpace(explicitLayerPath))
            {
                var existingTargetIdx = FindExistingActiveLayerIndex(rdoc, explicitLayerPath);
                if (existingTargetIdx >= 0 && rdoc.Layers[existingTargetIdx].IsLocked)
                    preLockedTarget = true;
            }
            else
            {
                var curIdx = rdoc.Layers.CurrentLayerIndex;
                if (curIdx >= 0 && curIdx < rdoc.Layers.Count && rdoc.Layers[curIdx].IsLocked)
                {
                    preLockedTarget = true;
                    preLockedTargetPath = rdoc.Layers[curIdx].FullPath;
                }
            }

            var lockRefusal = Gh2BakePlanner.EvaluateLockRefusal(
                priorRo.Id,
                priorRo.IsLocked,
                priorRo.IsReference,
                srcLayerValid,
                srcLayerLocked,
                preLockedTarget,
                preLockedTargetPath);
            if (lockRefusal != null)
                throw new InvalidOperationException(lockRefusal);

            EnsureLayerHierarchy(rdoc, explicitLayerPath, layerCache, ref bakeCommittedFlag, ref mutatedRhino, out targetLayerIndex);
        }

        private static int FindExistingActiveLayerIndex(RhinoDoc rdoc, string fullPath)
        {
            var segments = fullPath.Split("::", StringSplitOptions.None);
            var parentId = Guid.Empty;
            var currentIdx = -1;
            foreach (var seg in segments)
            {
                currentIdx = FindActiveChildLayerIndex(rdoc, parentId, seg);
                if (currentIdx < 0) return -1;
                parentId = rdoc.Layers[currentIdx].Id;
            }
            return currentIdx;
        }

        private static void CopyGh2ControlledAttributes(ObjectAttributes targetAttrs, ObjectAttributes desiredAttrs, int targetLayerIndex)
        {
            targetAttrs.LayerIndex = targetLayerIndex;
            targetAttrs.Name = desiredAttrs.Name;
            targetAttrs.ColorSource = desiredAttrs.ColorSource;
            targetAttrs.ObjectColor = desiredAttrs.ObjectColor;
            targetAttrs.LinetypeSource = desiredAttrs.LinetypeSource;
            targetAttrs.LinetypeIndex = desiredAttrs.LinetypeIndex;
            targetAttrs.LinetypePatternScale = desiredAttrs.LinetypePatternScale;
            targetAttrs.PlotColorSource = desiredAttrs.PlotColorSource;
            targetAttrs.PlotColor = desiredAttrs.PlotColor;
            targetAttrs.PlotWeightSource = desiredAttrs.PlotWeightSource;
            targetAttrs.PlotWeight = desiredAttrs.PlotWeight;
            targetAttrs.WireDensity = desiredAttrs.WireDensity;
            targetAttrs.Mode = desiredAttrs.Mode;
        }

        // Cached exact-overload delegates bypass Roslyn's overload resolution against System.Drawing.Font (unreferenced in Rook.Gh2.csproj).
        private static readonly Func<Rhino.Collections.ArchivableDictionary, string, IEnumerable<string>, bool> SetArchivableStringArray =
            CreateArchivableSetDelegate<IEnumerable<string>>();
        private static readonly Func<Rhino.Collections.ArchivableDictionary, string, Guid, bool> SetArchivableGuid =
            CreateArchivableSetDelegate<Guid>();
        private static readonly Func<Rhino.Collections.ArchivableDictionary, string, string, bool> SetArchivableString =
            CreateArchivableSetDelegate<string>();

        private static Func<Rhino.Collections.ArchivableDictionary, string, TValue, bool> CreateArchivableSetDelegate<TValue>()
        {
            var method = typeof(Rhino.Collections.ArchivableDictionary).GetMethod(
                nameof(Rhino.Collections.ArchivableDictionary.Set),
                new[] { typeof(string), typeof(TValue) })
                ?? throw new MissingMethodException(nameof(Rhino.Collections.ArchivableDictionary), $"Set(string, {typeof(TValue).Name})");
            return method.CreateDelegate<Func<Rhino.Collections.ArchivableDictionary, string, TValue, bool>>();
        }

        private static void ApplyManagedMetaAndBakeKey(
            ObjectAttributes attrs,
            ManagedMetaDiffResult metaDiff,
            string processName,
            Guid processGuid,
            int ti,
            int ii,
            int partIndex,
            Guid objectGuid,
            string geomCrcHash,
            string? candidateGeomSha,
            string? committedGeomKey)
        {
            foreach (var keyToDel in metaDiff.KeysToDelete)
            {
                if (!Gh2BakePlanner.IsReservedInfraKey(keyToDel))
                    attrs.DeleteUserString(keyToDel);
            }

            foreach (var (keyToSet, valToSet) in metaDiff.KeysToSet)
            {
                if (!Gh2BakePlanner.IsReservedInfraKey(keyToSet))
                    attrs.SetUserString(keyToSet, valToSet);
            }

            if (metaDiff.NextManagedKeys.Length > 0)
                SetArchivableStringArray(attrs.UserDictionary, Gh2BakePlanner.ManagedMetaKeysDictionaryKey, metaDiff.NextManagedKeys);
            else
                attrs.UserDictionary.Remove(Gh2BakePlanner.ManagedMetaKeysDictionaryKey);

            if (!string.IsNullOrEmpty(candidateGeomSha) && !string.IsNullOrEmpty(committedGeomKey))
                SetArchivableStringArray(attrs.UserDictionary, Gh2BakePlanner.BakeGeomWitnessDictionaryKey, new[] { candidateGeomSha, committedGeomKey });
            else
                attrs.UserDictionary.Remove(Gh2BakePlanner.BakeGeomWitnessDictionaryKey);

            var bk = new BakeKey(processName, processGuid, ti, ii, partIndex);
            bk.AssignToDictionary(attrs.UserDictionary);
            SetArchivableGuid(attrs.UserDictionary, BakeKey.BakeObjectGuid, objectGuid);
            SetArchivableString(attrs.UserDictionary, BakeKey.BakeObjectHash, geomCrcHash);
        }

        private static ObjectAttributes BuildMergedDesiredAttributes(
            RhinoObject targetRo,
            ObjectAttributes desiredAttrs,
            int targetLayerIndex,
            ManagedMetaDiffResult metaDiff,
            string processName,
            Guid processGuid,
            int ti,
            int ii,
            int partIndex,
            string geomCrcHash,
            string? candidateGeomSha,
            string? committedGeomKey)
        {
            // Clone targetRo.Attributes to preserve manual user UserStrings and third-party UserDictionary entries.
            var attrs = targetRo.Attributes.Duplicate();
            CopyGh2ControlledAttributes(attrs, desiredAttrs, targetLayerIndex);
            ApplyManagedMetaAndBakeKey(attrs, metaDiff, processName, processGuid, ti, ii, partIndex, targetRo.Id, geomCrcHash, candidateGeomSha, committedGeomKey);
            return attrs;
        }

        private static bool TryStampAttributeProvenance(
            ObjectAttributes attrs,
            Guid docId,
            Guid versionId,
            Guid executionGuid,
            Guid artifactId,
            Guid srcObjId,
            Guid srcParamId,
            string? twigPathStr,
            int itemIndex,
            string? bakeKey,
            Guid rhinoObjGuid,
            List<string> stampWarnings,
            out string? stampError,
            out int? stampUtf8Bytes)
        {
            stampError = null;
            stampUtf8Bytes = null;
            try
            {
                var stampJson = ProvenanceStamp.BuildBoundedStampJson(
                    docId, versionId, executionGuid, artifactId,
                    srcObjId, srcParamId, twigPathStr, itemIndex, bakeKey);
                stampUtf8Bytes = System.Text.Encoding.UTF8.GetByteCount(stampJson);
                if (!attrs.SetUserString(ProvenanceStamp.UserStringKey, stampJson))
                {
                    stampError = "Attributes.SetUserString returned false.";
                    stampWarnings.Add($"Failed stamping provenance on '{rhinoObjGuid:D}': {stampError}");
                    return false;
                }
                return true;
            }
            catch (Exception stampEx)
            {
                stampError = stampEx.Message;
                stampWarnings.Add($"Exception stamping provenance on '{rhinoObjGuid:D}': {stampEx.Message}");
                return false;
            }
        }

        private static IReadOnlyDictionary<string, string> SnapshotFallbackCarryOverMetadata(
            RhinoObject priorRo,
            IReadOnlyList<string> priorManagedKeys,
            IReadOnlyDictionary<string, string> desiredMetaStrings)
        {
            var us = priorRo.Attributes.GetUserStrings();
            var pairs = new List<(string Key, string? Value)>(us?.Count ?? 0);
            if (us != null)
            {
                foreach (var k in us.AllKeys)
                {
                    if (!string.IsNullOrEmpty(k))
                        pairs.Add((k, us[k]));
                }
            }
            return Gh2BakePlanner.BuildFallbackCarryOverMetadata(
                priorRo.Id,
                pairs,
                priorManagedKeys,
                desiredMetaStrings);
        }

        private static void DeleteForFallbackRecreate(
            RhinoDoc rdoc,
            Guid priorGuid,
            List<Guid> deletedPriorGuids)
        {
            if (!rdoc.Objects.Delete(priorGuid, quiet: true))
            {
                throw new InvalidOperationException(
                    $"RhinoDoc refused deleting object '{priorGuid:D}' during fallback recreate.");
            }
            deletedPriorGuids.Add(priorGuid);
        }

        private static void AddNewSlotGeometry(
            RhinoDoc rdoc,
            Guid gh2DocIdentity,
            Guid gh2VersionId,
            Guid executionGuid,
            Guid srcObjId,
            Guid srcParamId,
            string? bakeKey,
            string processName,
            Guid processGuid,
            int ti,
            int ii,
            int partIndex,
            string twigPathStr,
            string? explicitLayerPath,
            Dictionary<string, int> layerCache,
            GeometryBase candidateGeom,
            ObjectAttributes desiredAttrs,
            IReadOnlyDictionary<string, string> desiredMetaStrings,
            bool stampProvenance,
            bool isFallbackReplace,
            Guid? replacedPriorGuid,
            List<Guid> addedGuidsForRollbackCheck,
            List<Guid> finalOwnedGuids,
            List<BakedArtifactEntry> bakedArtifacts,
            List<object> bakedObjects,
            List<string> stampWarnings,
            ref int bakeCommittedFlag,
            ref bool mutatedRhino,
            ref int totalBaked,
            ref int totalReplaced,
            IReadOnlyDictionary<string, string>? fallbackCarryOverUserStrings = null)
        {
            EnsureLayerHierarchy(rdoc, explicitLayerPath, layerCache, ref bakeCommittedFlag, ref mutatedRhino, out var targetLayerIndex);

            var initialAttrs = desiredAttrs.Duplicate();
            initialAttrs.LayerIndex = targetLayerIndex;

            Interlocked.Exchange(ref bakeCommittedFlag, 1);
            mutatedRhino = true;

            var newGuid = rdoc.Objects.Add(candidateGeom, initialAttrs);
            if (newGuid == Guid.Empty)
            {
                throw new InvalidOperationException(
                    $"RhinoDoc.Objects.Add returned Guid.Empty for slot {twigPathStr}[{ii}:{partIndex}].");
            }

            addedGuidsForRollbackCheck.Add(newGuid);
            finalOwnedGuids.Add(newGuid);
            totalBaked++;
            if (isFallbackReplace)
                totalReplaced++;

            var addedRo = rdoc.Objects.FindId(newGuid)
                ?? throw new InvalidOperationException($"Baked RhinoObject '{newGuid:D}' could not be re-fetched after Add.");

            var postAttrs = addedRo.Attributes.Duplicate();
            var metaDiff = Gh2BakePlanner.ComputeManagedMetaDiff(
                Array.Empty<string>(),
                desiredMetaStrings,
                _ => null);
            var postCrc = addedRo.Geometry?.DataCRC(0).ToString() ?? "0";
            var candidateGeomSha = ComputeGeometrySha256(candidateGeom);
            var addedCommittedGeomKey = ComputeGeometryComparisonKey(addedRo.Geometry);
            ApplyManagedMetaAndBakeKey(postAttrs, metaDiff, processName, processGuid, ti, ii, partIndex, newGuid, postCrc, candidateGeomSha, addedCommittedGeomKey);

            if (fallbackCarryOverUserStrings != null)
            {
                foreach (var (carryKey, carryValue) in fallbackCarryOverUserStrings)
                    postAttrs.SetUserString(carryKey, carryValue);
            }

            var artifactId = ProvenanceStamp.ComputeArtifactId(executionGuid, newGuid);
            var stampedUserString = false;
            string? stampError = null;
            int? stampUtf8Bytes = null;
            if (stampProvenance)
            {
                stampedUserString = TryStampAttributeProvenance(
                    postAttrs, gh2DocIdentity, gh2VersionId, executionGuid, artifactId,
                    srcObjId, srcParamId, twigPathStr, ii, bakeKey, newGuid, stampWarnings,
                    out stampError, out stampUtf8Bytes);
            }

            if (!rdoc.Objects.ModifyAttributes(addedRo, postAttrs, quiet: true))
            {
                var errMsg = "RhinoDoc.Objects.ModifyAttributes failed finalizing BakeKey/provenance after Add.";
                if (stampProvenance && stampError == null)
                {
                    stampError = errMsg;
                    stampWarnings.Add($"Failed finalizing attributes on '{newGuid:D}': {errMsg}");
                }
                throw new InvalidOperationException(errMsg);
            }

            var finalizedRo = rdoc.Objects.FindId(newGuid) ?? addedRo;
            RecordCommittedArtifact(
                rdoc, finalizedRo, artifactId, srcObjId, srcParamId, bakeKey,
                twigPathStr, ii, partIndex, stampedUserString, stampError, stampUtf8Bytes,
                actionName: isFallbackReplace ? "replaced" : "added",
                replacedInPlace: false,
                replacedPriorGuid: replacedPriorGuid,
                bakedArtifacts,
                bakedObjects);
        }

        private static void RecordCommittedArtifact(
            RhinoDoc rdoc,
            RhinoObject ro,
            Guid artifactId,
            Guid srcObjId,
            Guid srcParamId,
            string? bakeKey,
            string twigPathStr,
            int itemIndex,
            int partIndex,
            bool stampedUserString,
            string? stampError,
            int? stampUtf8Bytes,
            string actionName,
            bool replacedInPlace,
            Guid? replacedPriorGuid,
            List<BakedArtifactEntry> bakedArtifacts,
            List<object> bakedObjects)
        {
            var actualLayer = ResolvePriorLayerFullPath(rdoc, ro);
            if (string.IsNullOrEmpty(actualLayer))
                actualLayer = null;
            var actualName = string.IsNullOrEmpty(ro.Attributes.Name) ? null : ro.Attributes.Name;
            var geomType = ro.ObjectType.ToString();
            var outputGeomSha256 = ComputeGeometrySha256(ro.Geometry);

            bakedArtifacts.Add(new BakedArtifactEntry
            {
                ArtifactId = artifactId.ToString("D"),
                RhinoObjectGuid = ro.Id.ToString("D"),
                SourceObjectId = srcObjId.ToString("D"),
                SourceParamId = srcParamId.ToString("D"),
                BakeKey = bakeKey,
                TreePath = twigPathStr,
                LeafIndex = itemIndex,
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
                action = actionName,
                preserved = false,
                replacedInPlace,
                replacedPriorGuid = replacedPriorGuid?.ToString("D"),
                artifactId = artifactId.ToString("D"),
                rhinoObjectGuid = ro.Id.ToString("D"),
                sourceObjectId = srcObjId.ToString("D"),
                sourceParamId = srcParamId.ToString("D"),
                twigPath = twigPathStr,
                itemIndex,
                partIndex,
                layer = actualLayer,
                name = actualName,
                geometryType = geomType,
                outputGeometrySha256 = outputGeomSha256,
                stampedUserString,
                stampError,
            });
        }

        private static bool VerifyReplacedPriorRollback(RhinoDoc rdoc, ReplacedPriorRollbackSnapshot snap)
        {
            var restored = rdoc.Objects.FindId(snap.RhinoObjectGuid);
            if (restored == null || restored.IsDeleted)
                return false;

            if (restored.Attributes.LayerIndex != snap.PriorLayerIndex)
                return false;

            var restoredName = string.IsNullOrEmpty(restored.Attributes.Name) ? null : restored.Attributes.Name;
            if (!string.Equals(restoredName, snap.PriorName, StringComparison.Ordinal))
                return false;

            var restoredStamp = restored.Attributes.GetUserString(ProvenanceStamp.UserStringKey);
            if (!string.Equals(restoredStamp, snap.PriorRawStamp, StringComparison.Ordinal))
                return false;

            var restoredManagedKeys = ReadManagedMetaKeys(restored.Attributes);
            var restoredManagedMap = ReadManagedSnapshotMap(restored.Attributes, restoredManagedKeys);
            var restoredManagedSha = Gh2BakePlanner.ComputeManagedStringsSha256(restoredManagedMap);
            if (!string.Equals(restoredManagedSha, snap.PriorManagedStringsSha, StringComparison.Ordinal))
                return false;

            var restoredGeomKey = ComputeGeometryComparisonKey(restored.Geometry);
            return string.Equals(restoredGeomKey, snap.PriorGeomSha, StringComparison.Ordinal);
        }
    }
}
