using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Grasshopper2.Components.Standard;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Undo;
using Rook.Gh2.Support;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private sealed record ClusterOpUiResult(
            int Status,
            string ErrCode,
            string ErrMsg,
            string Next,
            string ClusterId,
            string Name,
            int MemberCount,
            IReadOnlyList<object> InputParams,
            IReadOnlyList<object> OutputParams,
            IReadOnlyList<string> RestoredObjectIds,
            int PrunedDanglingWireCount,
            long Epoch,
            bool Changed);

        private Gh2Result HandleCluster(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_cluster requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var action = (GetString(req, "action") ?? "").Trim().ToLowerInvariant();
            if (action is not ("create" or "explode"))
            {
                return Gh2Responses.Error(400, "invalid_cluster_action",
                    $"gh2_cluster 'action' must be 'create' or 'explode'; got '{action}'.",
                    "Specify action='create' or action='explode'.");
            }

            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));
            var receiptMaxBytes = GetInt(req, "max_bytes") is int reqMax
                ? Gh2Responses.NormalizeMaxBytes(reqMax, maxCapacityBytes)
                : maxCapacityBytes;
            var deadline = Gh2Deadline.Start(timeoutMs);

            var targetGuids = new List<Guid>();
            string? requestedName = null;
            Guid explodeClusterGuid = Guid.Empty;

            if (action == "create")
            {
                if (!req.TryGetProperty("object_ids", out var oidsEl) || oidsEl.ValueKind != JsonValueKind.Array || oidsEl.GetArrayLength() == 0)
                {
                    return Gh2Responses.Error(400, "invalid_object_ids",
                        "gh2_cluster(action='create') requires a non-empty 'object_ids' array of object GUIDs.",
                        "Supply top-level object GUIDs from gh2_snapshot.");
                }

                var seen = new HashSet<Guid>();
                foreach (var el in oidsEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String || !Guid.TryParse(el.GetString(), out var gid) || gid == Guid.Empty)
                    {
                        return Gh2Responses.Error(400, "invalid_object_ids",
                            $"Every entry in 'object_ids' must be a valid non-empty GUID; got '{el}'.",
                            "Verify object IDs from gh2_snapshot.");
                    }
                    if (seen.Add(gid))
                    {
                        targetGuids.Add(gid);
                    }
                }

                if (req.TryGetProperty("name", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null)
                {
                    if (nameEl.ValueKind != JsonValueKind.String)
                    {
                        return Gh2Responses.Error(400, "invalid_cluster_name", "'name' must be a string.", "Pass a string cluster name.");
                    }
                    requestedName = nameEl.GetString();
                }
            }
            else
            {
                var cidStr = GetString(req, "cluster_id");
                if (string.IsNullOrWhiteSpace(cidStr) || !Guid.TryParse(cidStr, out explodeClusterGuid) || explodeClusterGuid == Guid.Empty)
                {
                    return Gh2Responses.Error(400, "invalid_cluster_id",
                        "gh2_cluster(action='explode') requires a valid GUID 'cluster_id'.",
                        "Pass a Cluster instanceId from gh2_snapshot.");
                }
            }

            if (!_ops.TryReserve($"cluster:{action}", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            Document? targetDoc = null;
            var committed = false;

            try
            {
                var uiRes = _runtime.RunOnUiThreadTracked(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return new ClusterOpUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, 0L, false);
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new ClusterOpUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, 0L, false);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new ClusterOpUiResult(409, "epoch_mismatch",
                            $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot and retry.",
                            "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, curEpoch, false);
                    }

                    if (action == "create")
                    {
                        var targetObjs = new List<IDocumentObject>(targetGuids.Count);
                        foreach (var gid in targetGuids)
                        {
                            var obj = doc.Objects.Find(gid);
                            if (obj == null)
                            {
                                return new ClusterOpUiResult(404, "object_not_found",
                                    $"Object '{gid:D}' was not found in document '{doc.Identity:D}'.",
                                    "Refresh gh2_snapshot.",
                                    "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, curEpoch, false);
                            }
                            targetObjs.Add(obj);
                        }

                        if (!doc.Methods.CanCreateCluster(targetObjs, out var whyNot))
                        {
                            return new ClusterOpUiResult(400, "unclusterable_object",
                                string.IsNullOrWhiteSpace(whyNot) ? "Selected objects cannot be clustered." : whyNot,
                                "Adjust object_ids to valid clusterable document objects.",
                                "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, curEpoch, false);
                        }

                        var undoCommitted = false;
                        var mutated = false;
                        var scopeExited = false;
                        var lease = _runtime.EnterRookMutationScope(doc);
                        try
                        {
                            var al = new ActionList();
                            var createdObj = doc.Methods.ClusterObjects(targetObjs.ToArray(), al);
                            if (createdObj is not Cluster cluster)
                            {
                                throw new InvalidOperationException("DocumentMethods.ClusterObjects did not return a Cluster object.");
                            }
                            mutated = true;

                            if (!string.IsNullOrWhiteSpace(requestedName))
                            {
                                cluster.UserName = requestedName;
                            }
                            cluster.Expire();
                            doc.Undo.Do(new VerbNoun("Create", "Cluster"), al);
                            undoCommitted = true;

                            var inPins = cluster.Parameters.Inputs
                                .Select((p, idx) => (object)new { index = idx, paramId = p.InstanceId.ToString("D"), name = p.UserName ?? p.Nomen.Name })
                                .ToList();
                            var outPins = cluster.Parameters.Outputs
                                .Select((p, idx) => (object)new { index = idx, paramId = p.InstanceId.ToString("D"), name = p.UserName ?? p.Nomen.Name })
                                .ToList();
                            var memberCount = cluster.InnerDocument?.Objects.Count ?? 0;

                            SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                            RebuildBoundRhinoGuidIndexOnUiThread(doc);
                            scopeExited = true;
                            var nextEpoch = _runtime.ExitRookMutationScope(doc, lease, mutated: true);
                            return new ClusterOpUiResult(
                                200, "", "", "",
                                cluster.InstanceId.ToString("D"),
                                cluster.UserName ?? cluster.Nomen.Name ?? "",
                                memberCount,
                                inPins,
                                outPins,
                                Array.Empty<string>(),
                                0,
                                nextEpoch,
                                true);
                        }
                        catch (Exception ex)
                        {
                            scopeExited = true;
                            var failEpoch = _runtime.ExitRookMutationScope(doc, lease, mutated: undoCommitted || mutated);
                            return new ClusterOpUiResult(500, "cluster_create_failed", ex.Message,
                                "Inspect gh2_snapshot and retry.",
                                "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, failEpoch, undoCommitted || mutated);
                        }
                        finally
                        {
                            if (!scopeExited)
                            {
                                scopeExited = true;
                                _runtime.ExitRookMutationScope(doc, lease, mutated: undoCommitted || mutated);
                            }
                        }
                    }
                    else
                    {
                        var obj = doc.Objects.Find(explodeClusterGuid);
                        if (obj == null)
                        {
                            return new ClusterOpUiResult(404, "object_not_found",
                                $"Cluster '{explodeClusterGuid:D}' was not found in document '{doc.Identity:D}'.",
                                "Refresh gh2_snapshot.",
                                "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, curEpoch, false);
                        }

                        if (obj is not Cluster cluster)
                        {
                            return new ClusterOpUiResult(400, "object_not_cluster",
                                $"Object '{explodeClusterGuid:D}' ({obj.GetType().Name}) is not a Cluster.",
                                "Pass a Cluster object GUID from gh2_snapshot.",
                                "", "", 0, Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, curEpoch, false);
                        }

                        var clusterName = cluster.UserName ?? cluster.Nomen.Name ?? "";
                        var beforeObjIds = new HashSet<Guid>(doc.Objects.Forwards.Select(o => o.InstanceId));
                        var clusterPinById = new Dictionary<Guid, IParameter>();
                        foreach (var p in cluster.Parameters.Inputs) clusterPinById[p.InstanceId] = p;
                        foreach (var p in cluster.Parameters.Outputs) clusterPinById[p.InstanceId] = p;
                        var beforeUndoFirst = doc.Undo.FirstUndo;

                        var exploded = false;
                        var scopeExited = false;
                        var lease = _runtime.EnterRookMutationScope(doc);
                        try
                        {
                            exploded = cluster.Explode();
                            if (!exploded)
                            {
                                scopeExited = true;
                                var stayEpoch = _runtime.ExitRookMutationScope(doc, lease, mutated: false);
                                return new ClusterOpUiResult(400, "cluster_explode_refused",
                                    $"Cluster '{explodeClusterGuid:D}' could not be exploded (for example, looping clusters cannot be exploded).",
                                    "Ensure the cluster is not a looping cluster before exploding.",
                                    explodeClusterGuid.ToString("D"), clusterName, 0,
                                    Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, stayEpoch, false);
                            }

                            // Phase 2.1 delta_2a6: Cluster.Explode() leaves dangling wires referencing removed cluster pins.
                            var danglingWires = doc.Objects.AllWires
                                .Where(w => clusterPinById.ContainsKey(w.Source) || clusterPinById.ContainsKey(w.Target))
                                .ToList();

                            var prunedWireCount = 0;
                            if (danglingWires.Count > 0)
                            {
                                var disconnectAl = new ActionList();
                                foreach (var w in danglingWires)
                                {
                                    var srcParam = clusterPinById.TryGetValue(w.Source, out var cs) ? cs : FindParameterById(doc, w.Source);
                                    var dstParam = clusterPinById.TryGetValue(w.Target, out var ct) ? ct : FindParameterById(doc, w.Target);
                                    if (srcParam != null && dstParam != null && Connections.Disconnect(srcParam, dstParam, disconnectAl))
                                    {
                                        prunedWireCount++;
                                    }
                                }

                                // Splice the disconnect actions BEFORE Explode's actions inside the same Undo record so:
                                // - Undo runs Explode-undo first (restores cluster), then reconnects cluster boundary wires.
                                // - Redo runs disconnect first (while cluster still exists), then re-explodes cleanly.
                                if (disconnectAl.Count > 0 &&
                                    doc.Undo.FirstUndo != beforeUndoFirst &&
                                    doc.Undo.FirstUndo?.Record is { } explodeRecord &&
                                    RecordActionsField?.GetValue(explodeRecord) is Grasshopper2.Undo.Action[] existingActions)
                                {
                                    var prefix = disconnectAl.ToArray();
                                    var combined = new Grasshopper2.Undo.Action[prefix.Length + existingActions.Length];
                                    Array.Copy(prefix, 0, combined, 0, prefix.Length);
                                    Array.Copy(existingActions, 0, combined, prefix.Length, existingActions.Length);
                                    RecordActionsField.SetValue(explodeRecord, combined);
                                }
                            }

                            var restoredIds = doc.Objects.Forwards
                                .Where(o => !beforeObjIds.Contains(o.InstanceId))
                                .Select(o => o.InstanceId.ToString("D"))
                                .ToList();

                            SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                            RebuildBoundRhinoGuidIndexOnUiThread(doc);
                            scopeExited = true;
                            var nextEpoch = _runtime.ExitRookMutationScope(doc, lease, mutated: true);
                            return new ClusterOpUiResult(
                                200, "", "", "",
                                explodeClusterGuid.ToString("D"),
                                clusterName,
                                restoredIds.Count,
                                Array.Empty<object>(),
                                Array.Empty<object>(),
                                restoredIds,
                                prunedWireCount,
                                nextEpoch,
                                true);
                        }
                        catch (Exception ex)
                        {
                            scopeExited = true;
                            var failEpoch = _runtime.ExitRookMutationScope(doc, lease, mutated: exploded);
                            return new ClusterOpUiResult(500, "cluster_explode_failed", ex.Message,
                                "Inspect gh2_snapshot and retry.",
                                explodeClusterGuid.ToString("D"), clusterName, 0,
                                Array.Empty<object>(), Array.Empty<object>(), Array.Empty<string>(), 0, failEpoch, exploded);
                        }
                        finally
                        {
                            if (!scopeExited)
                            {
                                scopeExited = true;
                                _runtime.ExitRookMutationScope(doc, lease, mutated: exploded);
                            }
                        }
                    }
                },
                onLateComplete: (lateRes, lateEx) =>
                {
                    if (lateEx != null || lateRes == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", false, message: lateEx?.Message ?? "Late gh2_cluster UI dispatch failed.");
                    }
                    else if (lateRes.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", lateRes.Changed, message: lateRes.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", true, "late_ui_settled_unsolved",
                            $"Late gh2_cluster({action}) finished ({lateRes.ClusterId}); inspect gh2_snapshot.",
                            extra: new { clusterId = lateRes.ClusterId });
                    }
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

                if (uiRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", uiRes.Changed, message: uiRes.ErrMsg);
                    return Gh2Responses.Error(uiRes.Status, uiRes.ErrCode, uiRes.ErrMsg, uiRes.Next,
                        changed: uiRes.Changed, operationId: opRecord.OperationId);
                }

                committed = true;
                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage),
                        expectedPreSolveEpoch: uiRes.Epoch,
                        expectedRhinoSerial: expectedRhinoSerial,
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                        deadline: deadline);
                    if (settlement.BlockedStatus != 0)
                    {
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: true, createdObjectId: uiRes.ClusterId);
                    }

                    if (settlement.TimedOut)
                    {
                        if (settlement.SolveState == "unsolved_deadline_exhausted")
                        {
                            _ops.Complete(opRecord!.OperationId, "completed", true, "unsolved_deadline_exhausted", settlement.ErrorMessage);
                        }
                        else
                        {
                            _ops.MarkTimedOutCancelling(opRecord!.OperationId, true, settlement.ErrorMessage!);
                        }
                        return Gh2Responses.Error(
                            504,
                            "solve_timed_out",
                            settlement.ErrorMessage!,
                            "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                            changed: true,
                            operationId: opRecord.OperationId,
                            details: new { editCommitted = true, timedOut = true, solveState = settlement.SolveState, clusterId = uiRes.ClusterId, epoch = settlement.PostEpoch });
                    }
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                var effectiveEpoch = solve ? settlement?.PostEpoch : uiRes.Epoch;
                var postObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true;

                if (action == "create")
                {
                    var cappedIn = CapReceiptList(uiRes.InputParams, 64, out var inOmitted);
                    var cappedOut = CapReceiptList(uiRes.OutputParams, 64, out var outOmitted);
                    return BuildBudgetedCommittedReceipt(
                        receiptMaxBytes,
                        fullData: new
                        {
                            docIdentity = parsedDocId.ToString("D"),
                            epoch = effectiveEpoch,
                            postEpochObserved = postObserved,
                            operationId = opRecord.OperationId,
                            changed = true,
                            action = "create",
                            clusterId = uiRes.ClusterId,
                            name = uiRes.Name,
                            memberCount = uiRes.MemberCount,
                            inputParams = cappedIn,
                            inputParamsTruncated = inOmitted > 0,
                            outputParams = cappedOut,
                            outputParamsTruncated = outOmitted > 0,
                            solveState = settlement?.SolveState ?? "not_requested",
                            solutionId = settlement?.SolutionId,
                            concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                        },
                        compactDataFactory: () => new
                        {
                            docIdentity = parsedDocId.ToString("D"),
                            epoch = effectiveEpoch,
                            postEpochObserved = postObserved,
                            operationId = opRecord.OperationId,
                            changed = true,
                            action = "create",
                            clusterId = uiRes.ClusterId,
                            memberCount = uiRes.MemberCount,
                            inputParamsCount = uiRes.InputParams.Count,
                            outputParamsCount = uiRes.OutputParams.Count,
                            inputParamsTruncated = uiRes.InputParams.Count > 0,
                            outputParamsTruncated = uiRes.OutputParams.Count > 0,
                            solveState = settlement?.SolveState ?? "not_requested",
                            solutionId = settlement?.SolutionId,
                            concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                        });
                }

                var cappedRestored = CapReceiptList(uiRes.RestoredObjectIds, 128, out var omittedRestored);
                return BuildBudgetedCommittedReceipt(
                    receiptMaxBytes,
                    fullData: new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        epoch = effectiveEpoch,
                        postEpochObserved = postObserved,
                        operationId = opRecord.OperationId,
                        changed = true,
                        action = "explode",
                        explodedClusterId = uiRes.ClusterId,
                        restoredCount = uiRes.RestoredObjectIds.Count,
                        restoredObjectIds = cappedRestored,
                        truncatedRestoredObjectIds = omittedRestored > 0,
                        prunedDanglingWireCount = uiRes.PrunedDanglingWireCount,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    },
                    compactDataFactory: () => new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        epoch = effectiveEpoch,
                        postEpochObserved = postObserved,
                        operationId = opRecord.OperationId,
                        changed = true,
                        action = "explode",
                        explodedClusterId = uiRes.ClusterId,
                        restoredCount = uiRes.RestoredObjectIds.Count,
                        truncatedRestoredObjectIds = uiRes.RestoredObjectIds.Count > 0,
                        prunedDanglingWireCount = uiRes.PrunedDanglingWireCount,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, committed, uiEx);
            }
            catch (TimeoutException tEx)
            {
                _ops.Complete(opRecord!.OperationId, "failed", committed, message: tEx.Message);
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", tEx.Message, "Poll gh2_status and retry.",
                    changed: committed, operationId: opRecord.OperationId);
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", committed, message: ex.Message);
                return Gh2Responses.Error(500, "cluster_op_failed", ex.Message, "Inspect gh2_snapshot and retry.",
                    changed: committed, operationId: opRecord.OperationId);
            }
        }
    }
}
