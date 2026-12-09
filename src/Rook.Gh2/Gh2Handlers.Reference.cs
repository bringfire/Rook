using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Components;
using Grasshopper2.Components.Standard;
using Grasshopper2.Data;
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Standard;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using Rhino;
using Rhino.Geometry;
using GhPath = Grasshopper2.Data.Path;
using SysAction = System.Action;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private sealed record ReferenceCommitUiResult(
            int Status,
            string ErrCode,
            string ErrMsg,
            string Next,
            long Epoch,
            string ParamId,
            uint RhinoDocSerial,
            int ReferencedCount,
            int DisconnectedWireCount,
            bool Changed,
            bool RollbackVerified);

        private Gh2Result HandleReference(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_reference requires explicit valid GUID 'doc_identity'.",
                    "Get docIdentity from gh2_document or gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var action = (GetString(req, "action") ?? "").Trim().ToLowerInvariant();
            if (action is not ("set" or "clear"))
            {
                return Gh2Responses.Error(400, "invalid_reference_action", $"Unsupported reference action '{action}'.",
                    "Pass action as 'set' or 'clear'.");
            }

            var objectIdStr = GetString(req, "object_id");
            if (string.IsNullOrWhiteSpace(objectIdStr) || !Guid.TryParse(objectIdStr, out var targetObjGuid) || targetObjGuid == Guid.Empty)
            {
                return Gh2Responses.Error(400, "invalid_object_id", "gh2_reference requires a valid GUID 'object_id'.",
                    "Get object instanceId from gh2_snapshot.");
            }

            var rhinoObjectIds = new List<Guid>();
            if (action == "set")
            {
                if (!req.TryGetProperty("rhino_object_ids", out var rIdsEl) || rIdsEl.ValueKind != JsonValueKind.Array)
                {
                    return Gh2Responses.Error(400, "invalid_rhino_object_ids", "action='set' requires non-empty GUID array 'rhino_object_ids'.",
                        "Pass one or more Rhino object GUIDs from the active RhinoDoc.");
                }
                foreach (var item in rIdsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var rg) || rg == Guid.Empty)
                    {
                        return Gh2Responses.Error(400, "invalid_rhino_object_ids", "Every entry in 'rhino_object_ids' must be a valid non-empty GUID string.",
                            "Query Rhino object IDs via rhino_scene / rhino_select.");
                    }
                    rhinoObjectIds.Add(rg);
                }
                if (rhinoObjectIds.Count == 0)
                {
                    return Gh2Responses.Error(400, "invalid_rhino_object_ids", "'rhino_object_ids' cannot be empty for action='set'.",
                        "Pass at least one Rhino object GUID, or use action='clear'.");
                }
            }

            var disconnectWires = GetBool(req, "disconnect_wires") ?? false;
            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            if (!_ops.TryReserve("reference", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.",
                    "Poll gh2_status and retry shortly.");
            }

            var deadline = Gh2Deadline.Start(timeoutMs);
            Document? targetDoc = null;
            int refCommittedFlag = 0;

            try
            {
                var commitRes = _runtime.RunOnUiThreadTracked(() =>
                {
                    var rdoc = RhinoDoc.ActiveDoc;
                    var actualSerial = rdoc?.RuntimeSerialNumber ?? 0u;
                    if (expectedRhinoSerial.HasValue && actualSerial != expectedRhinoSerial.Value)
                    {
                        return new ReferenceCommitUiResult(409, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                            0L, "", actualSerial, 0, 0, false, true);
                    }

                    if (action == "set" && rdoc == null)
                    {
                        return new ReferenceCommitUiResult(409, "no_active_rhino_doc",
                            "No active Rhino document is open to resolve Rhino object references.",
                            "Open a Rhino document before setting references.",
                            0L, "", 0u, 0, 0, false, true);
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new ReferenceCommitUiResult(404, errCode!, errMsg!, "Call gh2_status to inspect open documents.",
                            0L, "", actualSerial, 0, 0, false, true);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new ReferenceCommitUiResult(409, "epoch_mismatch",
                            $"Expected epoch {expectedEpoch}, but document is at epoch {curEpoch}.",
                            "Call gh2_snapshot to read the current epoch.",
                            curEpoch, "", actualSerial, 0, 0, false, true);
                    }

                    var obj = doc.Objects.Find(targetObjGuid);
                    if (obj == null)
                    {
                        return new ReferenceCommitUiResult(404, "object_not_found",
                            $"Object '{targetObjGuid:D}' was not found in document '{doc.Identity:D}'.",
                            "Call gh2_snapshot to verify object IDs.",
                            curEpoch, "", actualSerial, 0, 0, false, true);
                    }

                    if (!TryResolvePersistentTarget(obj, req, out var param, out var pCode, out var pMsg))
                    {
                        return new ReferenceCommitUiResult(400, pCode, pMsg,
                            "Target a standalone geometry parameter or component input via param_name_or_index.",
                            curEpoch, "", actualSerial, 0, 0, false, true);
                    }

                    var targetParam = param!;
                    if (!IsReferenceCapableParameter(targetParam, out var elemKind))
                    {
                        return new ReferenceCommitUiResult(400, "parameter_not_referenceable",
                            $"Parameter '{targetParam.UserName}' ({targetParam.GetType().Name}) cannot hold Rhino geometry references.",
                            "Target a Curve, Point, Mesh, Surface/Brep, Line, Circle, Arc, or Generic/Geometry parameter.",
                            curEpoch, targetParam.InstanceId.ToString("D"), actualSerial, 0, 0, false, true);
                    }

                    if (targetParam.Inputs.Count > 0 && !disconnectWires)
                    {
                        return new ReferenceCommitUiResult(409, "parameter_has_wires",
                            $"Parameter '{targetParam.UserName}' has {targetParam.Inputs.Count} active incoming wire(s).",
                            "Disconnect incoming wires first or pass disconnect_wires: true.",
                            curEpoch, targetParam.InstanceId.ToString("D"), actualSerial, 0, 0, false, true);
                    }

                    // Extract & convert Rhino geometries before touching GH2 Document
                    var extractedItems = new List<(Guid RhinoGuid, object GeomValue)>();
                    if (action == "set")
                    {
                        foreach (var rg in rhinoObjectIds)
                        {
                            var rObj = rdoc!.Objects.FindId(rg);
                            if (rObj == null || rObj.IsDeleted || rObj.Geometry == null)
                            {
                                return new ReferenceCommitUiResult(404, "rhino_object_not_found",
                                    $"Rhino object '{rg:D}' was not found (or is deleted) in active RhinoDoc.",
                                    "Verify Rhino object GUIDs via rhino_scene / rhino_select.",
                                    curEpoch, targetParam.InstanceId.ToString("D"), actualSerial, 0, 0, false, true);
                            }

                            if (!TryExtractGeometryForParam(rObj.Geometry, elemKind, targetParam, out var converted, out var convErr))
                            {
                                return new ReferenceCommitUiResult(400, "incompatible_reference_type",
                                    $"Rhino object '{rg:D}' ({rObj.ObjectType}): {convErr}",
                                    $"Select a Rhino object compatible with {targetParam.GetType().Name}.",
                                    curEpoch, targetParam.InstanceId.ToString("D"), actualSerial, 0, 0, false, true);
                            }
                            extractedItems.Add((rg, converted!));
                        }
                    }

                    // Phase 2: Atomic ActionList + compensating rollback + Undo commit
                    var preFingerprint = CaptureGraphFingerprint(doc);
                    var preBatchOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                    var rollbacks = new List<SysAction>();
                    var al = new ActionList();
                    var scopeExited = false;
                    var undoCommitted = false;
                    var scopeLease = _runtime.EnterRookMutationScope(doc);
                    var disconnectedCount = 0;

                    try
                    {
                        try
                        {
                            if (targetParam.Inputs.Count > 0 && disconnectWires)
                            {
                                var srcIds = targetParam.Inputs.Forwards.ToList();
                                foreach (var srcId in srcIds)
                                {
                                    var srcParam = FindParameterById(doc, srcId);
                                    if (srcParam == null) continue;
                                    var priorSrcOutputs = srcParam.Outputs.Forwards.ToList();
                                    var priorDstInputs = targetParam.Inputs.Forwards.ToList();
                                    rollbacks.Add(() =>
                                    {
                                        if (srcParam.Outputs.IndexOf(targetParam.InstanceId) < 0)
                                        {
                                            var sIdx = ComputeOrderedInsertIndex(srcParam.Outputs.Forwards, priorSrcOutputs, targetParam.InstanceId);
                                            var tIdx = ComputeOrderedInsertIndex(targetParam.Inputs.Forwards, priorDstInputs, srcParam.InstanceId);
                                            Connections.Connect(srcParam, targetParam, sIdx, tIdx, new ActionList());
                                        }
                                    });
                                    if (Connections.Disconnect(srcParam, targetParam, al))
                                    {
                                        disconnectedCount++;
                                    }
                                }
                            }

                            var priorData = targetParam.PersistentDataWeak;
                            var priorPreserved = Gh2PreservedNullBindingStore.GetEntriesSnapshot(doc.Identity, targetParam.InstanceId);
                            rollbacks.Add(() =>
                            {
                                targetParam.PersistentDataWeak = priorData;
                                Gh2PreservedNullBindingStore.Set(doc.Identity, targetParam.InstanceId, priorPreserved);
                                SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                                RebuildBoundRhinoGuidIndexOnUiThread(doc);
                                targetParam.Expire();
                            });

                            al.Add(new PersistentDataAction(targetParam, Guid.NewGuid()));
                            if (priorPreserved.Count > 0)
                            {
                                al.Add(new PreservedNullBindingUndoAction(
                                    doc.Identity,
                                    targetParam.InstanceId,
                                    priorPreserved,
                                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>()));
                            }
                            if (action == "clear")
                            {
                                targetParam.PersistentDataWeak = null;
                                Gh2PreservedNullBindingStore.ClearParam(doc.Identity, targetParam.InstanceId);
                                SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                                targetParam.Expire();
                            }
                            else
                            {
                                AssignReferencedGeometryTree(targetParam, elemKind, extractedItems);
                                Gh2PreservedNullBindingStore.ClearParam(doc.Identity, targetParam.InstanceId);
                                SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                                targetParam.Expire();
                            }

                            doc.Undo.Do(new VerbNoun("Rook", action == "set" ? "SetReference" : "ClearReference"), al);
                            undoCommitted = true;
                            Interlocked.Exchange(ref refCommittedFlag, 1);
                        }
                        catch (Exception ex) when (!undoCommitted)
                        {
                            var rollbackOk = true;
                            for (var r = rollbacks.Count - 1; r >= 0; r--)
                            {
                                try { rollbacks[r](); } catch { rollbackOk = false; }
                            }
                            var rollbackVerified = rollbackOk && string.Equals(preFingerprint, CaptureGraphFingerprint(doc), StringComparison.Ordinal);
                            scopeExited = true;
                            var failEpoch = _runtime.ExitRookMutationScope(doc, scopeLease, mutated: !rollbackVerified);
                            return new ReferenceCommitUiResult(
                                rollbackVerified ? 422 : 500,
                                rollbackVerified ? "reference_aborted_rolled_back" : "reference_rollback_incomplete",
                                ex.Message,
                                rollbackVerified ? "Fix target parameter or Rhino objects and retry." : "Inspect gh2_snapshot before continuing.",
                                failEpoch, targetParam.InstanceId.ToString("D"), actualSerial, 0, disconnectedCount, !rollbackVerified, rollbackVerified);
                        }

                        var lastNode = doc.Undo.FirstUndo;
                        var lastRecord = lastNode?.Record;
                        if (lastNode != null && lastRecord != null)
                        {
                            var postBatchOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                            _runtime.RecordBatchCanvasOrders(doc, lastNode, preBatchOrder, postBatchOrder);
                        }

                        scopeExited = true;
                        RebuildBoundRhinoGuidIndexOnUiThread(doc);
                        var newEpoch = _runtime.ExitRookMutationScope(doc, scopeLease, mutated: true);
                        return new ReferenceCommitUiResult(
                            200, "", "", "", newEpoch, targetParam.InstanceId.ToString("D"),
                            actualSerial, extractedItems.Count, disconnectedCount, true, true);
                    }
                    finally
                    {
                        if (!scopeExited)
                        {
                            scopeExited = true;
                            _runtime.ExitRookMutationScope(doc, scopeLease, mutated: undoCommitted);
                        }
                    }
                },
                onLateComplete: (lateRes, lateEx) =>
                {
                    var committed = Volatile.Read(ref refCommittedFlag) == 1 || (lateRes != null && lateRes.Changed);
                    if (lateEx != null || lateRes == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", committed, message: lateEx?.Message ?? "Late UI reference dispatch failed.");
                    }
                    else if (lateRes.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", committed, message: lateRes.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", committed, "late_ui_settled_unsolved",
                            "Late UI reference update finished after HTTP timeout; inspect gh2_snapshot before solving.");
                    }
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

                if (commitRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", commitRes.Changed, message: commitRes.ErrMsg);
                    return Gh2Responses.Error(
                        commitRes.Status,
                        commitRes.ErrCode,
                        commitRes.ErrMsg,
                        commitRes.Next,
                        changed: commitRes.Changed,
                        operationId: opRecord.OperationId,
                        details: new
                        {
                            rollbackVerified = commitRes.RollbackVerified,
                            epoch = commitRes.Epoch,
                            paramId = commitRes.ParamId,
                        });
                }

                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage),
                        expectedPreSolveEpoch: commitRes.Epoch,
                        expectedRhinoSerial: expectedRhinoSerial,
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                        deadline: deadline);

                    if (settlement.BlockedStatus != 0)
                    {
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: true);
                    }

                    if (settlement.TimedOut)
                    {
                        if (string.Equals(settlement.SolveState, "unsolved_deadline_exhausted", StringComparison.Ordinal))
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
                            details: new { editCommitted = true, timedOut = true, solveState = settlement.SolveState, epoch = settlement.PostEpoch });
                    }
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                var guidStrings = rhinoObjectIds.Select(g => g.ToString("D")).ToList();
                var finalEpoch = solve ? (settlement?.PostEpoch ?? commitRes.Epoch) : commitRes.Epoch;

                return BuildBudgetedCommittedReceipt(
                    maxCapacityBytes,
                    fullData: new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = targetObjGuid.ToString("D"),
                        paramId = commitRes.ParamId,
                        action,
                        rhinoDocSerial = commitRes.RhinoDocSerial,
                        referencedCount = commitRes.ReferencedCount,
                        rhinoObjectIds = guidStrings,
                        disconnectedWireCount = commitRes.DisconnectedWireCount,
                        epoch = finalEpoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                    },
                    compactDataFactory: () => new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = targetObjGuid.ToString("D"),
                        paramId = commitRes.ParamId,
                        action,
                        rhinoDocSerial = commitRes.RhinoDocSerial,
                        referencedCount = commitRes.ReferencedCount,
                        rhinoObjectIdsOmitted = true,
                        disconnectedWireCount = commitRes.DisconnectedWireCount,
                        epoch = finalEpoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                    });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, Volatile.Read(ref refCommittedFlag) == 1, uiEx);
            }
            catch (Exception ex)
            {
                var committed = Volatile.Read(ref refCommittedFlag) == 1;
                _ops.Complete(opRecord!.OperationId, "failed", committed, message: ex.Message);
                return Gh2Responses.Error(500, "reference_failed", ex.Message, "Call gh2_status and gh2_snapshot before retrying.",
                    changed: committed, operationId: opRecord.OperationId);
            }
        }

        private static bool IsReferenceCapableParameter(AbstractParameter param, out string elemKind)
        {
            var clrType = GetParameterElementClrType(param);
            if (param is CurveParameter || param is RegionParameter)
            {
                elemKind = "curve";
                return true;
            }
            if (param is SurfaceParameter)
            {
                elemKind = "surface";
                return true;
            }
            if (param is GenericParameter)
            {
                elemKind = "geometry";
                return true;
            }
            if (clrType == typeof(Point3d))
            {
                elemKind = "point3d";
                return true;
            }
            if (clrType == typeof(Mesh))
            {
                elemKind = "mesh";
                return true;
            }
            if (clrType == typeof(Curve))
            {
                elemKind = "curve";
                return true;
            }
            if (clrType == typeof(Brep))
            {
                elemKind = "brep";
                return true;
            }
            if (clrType == typeof(Surface))
            {
                elemKind = "surface";
                return true;
            }
            if (clrType == typeof(Line))
            {
                elemKind = "line";
                return true;
            }
            if (clrType == typeof(Circle))
            {
                elemKind = "circle";
                return true;
            }
            if (clrType == typeof(Arc))
            {
                elemKind = "arc";
                return true;
            }
            if (clrType != null && typeof(GeometryBase).IsAssignableFrom(clrType))
            {
                elemKind = "geometry";
                return true;
            }

            elemKind = "";
            return false;
        }

        private static bool TryExtractGeometryForParam(
            GeometryBase geom,
            string elemKind,
            AbstractParameter param,
            out object? converted,
            out string errorMsg)
        {
            converted = null;
            errorMsg = "";

            switch (elemKind)
            {
                case "point3d":
                    if (geom is Rhino.Geometry.Point pt)
                    {
                        converted = pt.Location;
                        return true;
                    }
                    errorMsg = $"Expected Rhino Point for '{param.UserName}', got '{geom.ObjectType}'.";
                    return false;

                case "curve":
                    if (geom is Curve crv)
                    {
                        converted = crv.Duplicate();
                        return true;
                    }
                    errorMsg = $"Expected Rhino Curve for '{param.UserName}', got '{geom.ObjectType}'.";
                    return false;

                case "mesh":
                    if (geom is Mesh msh)
                    {
                        converted = msh.DuplicateMesh();
                        return true;
                    }
                    errorMsg = $"Expected Rhino Mesh for '{param.UserName}', got '{geom.ObjectType}'.";
                    return false;

                case "surface":
                    if (geom is Brep br)
                    {
                        converted = br.DuplicateBrep();
                        return true;
                    }
                    if (geom is Extrusion ext)
                    {
                        converted = ext.ToBrep(splitKinkyFaces: true);
                        return converted != null;
                    }
                    if (geom is Surface srf)
                    {
                        converted = srf.Duplicate();
                        return true;
                    }
                    if (geom is Mesh mshSrf && param is SurfaceParameter sp && sp.AcceptMeshes)
                    {
                        converted = mshSrf.DuplicateMesh();
                        return true;
                    }
                    errorMsg = $"Expected Rhino Surface/Brep/Extrusion for '{param.UserName}', got '{geom.ObjectType}'.";
                    return false;

                case "brep":
                    if (geom is Brep b) { converted = b.DuplicateBrep(); return true; }
                    if (geom is Extrusion e) { converted = e.ToBrep(true); return converted != null; }
                    if (geom is Surface s) { converted = s.ToBrep(); return converted != null; }
                    errorMsg = $"Expected Rhino Brep/Extrusion/Surface for '{param.UserName}', got '{geom.ObjectType}'.";
                    return false;

                case "line":
                    if (geom is Curve lc && lc.IsLinear())
                    {
                        converted = new Line(lc.PointAtStart, lc.PointAtEnd);
                        return true;
                    }
                    errorMsg = $"Expected linear Rhino Curve for '{param.UserName}'.";
                    return false;

                case "circle":
                    if (geom is Curve cc && cc.TryGetCircle(out var circVal))
                    {
                        converted = circVal;
                        return true;
                    }
                    errorMsg = $"Expected circular Rhino Curve for '{param.UserName}'.";
                    return false;

                case "arc":
                    if (geom is Curve ac && ac.TryGetArc(out var arcVal))
                    {
                        converted = arcVal;
                        return true;
                    }
                    errorMsg = $"Expected arc Rhino Curve for '{param.UserName}'.";
                    return false;

                case "geometry":
                    converted = geom.Duplicate();
                    return converted != null;

                default:
                    errorMsg = $"Parameter '{param.UserName}' does not accept geometry '{geom.ObjectType}'.";
                    return false;
            }
        }

        private static void AssignReferencedGeometryTree(
            AbstractParameter param,
            string elemKind,
            List<(Guid RhinoGuid, object GeomValue)> items)
        {
            var elemClrType = GetParameterElementClrType(param);
            if (elemClrType != null && elemClrType != typeof(object))
            {
                var pearsMethod = typeof(Gh2Handlers)
                    .GetMethod(nameof(AssignTypedReferencedPearsGeneric), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .MakeGenericMethod(elemClrType);
                pearsMethod.Invoke(null, new object[] { param, items });
                return;
            }

            // Parameters stored as Tree<object> (CurveParameter, SurfaceParameter, GenericParameter, etc.):
            // Construct Pear<object>[] explicitly so .ghz serialization writes heterogeneous geometry + MetaData cleanly.
            var objPears = items
                .Select(it =>
                {
                    var md = MetaData.Empty.AddRhinoId(it.RhinoGuid);
                    return Garden.Pear<object>(it.GeomValue, md);
                })
                .ToArray();
            var tree = Garden.TreeFromPears(new GhPath(0), objPears);
            if (param is Grasshopper2.Parameters.Parameter baseParam)
            {
                baseParam.Set(tree);
            }
            else
            {
                param.PersistentDataWeak = tree;
            }
        }

        private static void AssignTypedReferencedPearsGeneric<T>(
            Parameter<T> param,
            List<(Guid RhinoGuid, object GeomValue)> items)
        {
            var typedPears = items
                .Select(it => Garden.Pear((T)it.GeomValue, MetaData.Empty.AddRhinoId(it.RhinoGuid)))
                .ToArray();
            param.Set(typedPears);
        }

        internal static GhPath ParsePathOrZero(string pathStr)
        {
            if (!string.IsNullOrWhiteSpace(pathStr))
            {
                var trimmed = pathStr.Trim().Trim('{', '}');
                if (!string.IsNullOrEmpty(trimmed))
                {
                    var parts = trimmed.Split(';');
                    var nums = new int[parts.Length];
                    var allOk = true;
                    for (var i = 0; i < parts.Length; i++)
                    {
                        if (!int.TryParse(parts[i], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out nums[i]))
                        {
                            allOk = false;
                            break;
                        }
                    }
                    if (allOk)
                    {
                        return new GhPath(nums);
                    }
                }
            }
            return new GhPath(0);
        }

        private static void CollectDocParameters(
            Document doc,
            Dictionary<Guid, AbstractParameter> paramMap,
            int depth = 0,
            HashSet<Guid>? visitedDocIds = null)
        {
            if (depth > Gh2EditValueParsers.MaxClusterTraversalDepth)
            {
                return;
            }
            visitedDocIds ??= new HashSet<Guid>();
            if (!visitedDocIds.Add(doc.Identity))
            {
                return;
            }

            foreach (var obj in doc.Objects.Forwards)
            {
                if (obj is AbstractParameter directAp)
                {
                    paramMap[directAp.InstanceId] = directAp;
                }
                else if (obj is Component comp)
                {
                    foreach (var inp in comp.Parameters.Inputs)
                    {
                        if (inp is AbstractParameter inAp)
                        {
                            paramMap[inAp.InstanceId] = inAp;
                        }
                    }

                    if (obj is Cluster clusterObj && clusterObj.InnerDocument != null)
                    {
                        CollectDocParameters(clusterObj.InnerDocument, paramMap, depth + 1, visitedDocIds);
                    }
                }
            }
        }

        internal static void SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(Document rootDoc)
        {
            var key = Gh2PreservedNullBindingStore.PreservedNullBindingsCustomValueKey;
            var json = Gh2PreservedNullBindingStore.SerializeDocumentBindings(rootDoc.Identity);
            if (json == null)
            {
                if (rootDoc.CustomValues.IsDefined(key))
                {
                    rootDoc.CustomValues.Delete(key);
                }
                return;
            }

            var existing = rootDoc.CustomValues.Get(key, "");
            if (!string.Equals(existing, json, StringComparison.Ordinal))
            {
                rootDoc.CustomValues.Set(key, json);
            }
        }

        internal static void RestorePreservedNullBindingsFromDocumentCustomValuesOnUiThread(Document rootDoc)
        {
            var key = Gh2PreservedNullBindingStore.PreservedNullBindingsCustomValueKey;
            if (!rootDoc.CustomValues.IsDefined(key))
            {
                return;
            }

            var json = rootDoc.CustomValues.Get(key, "");
            var persisted = Gh2PreservedNullBindingStore.DeserializeBindings(json);
            if (persisted.Count == 0)
            {
                return;
            }

            var paramMap = new Dictionary<Guid, AbstractParameter>();
            CollectDocParameters(rootDoc, paramMap);

            foreach (var grp in persisted.GroupBy(b => b.ParamId))
            {
                if (!paramMap.TryGetValue(grp.Key, out var param))
                {
                    continue;
                }

                var tree = param.PersistentDataWeak;
                var twigMap = new Dictionary<string, ITwig>(StringComparer.Ordinal);
                if (tree != null)
                {
                    for (var ti = 0; ti < tree.PathCount; ti++)
                    {
                        twigMap[tree.Paths[ti].ToString()] = tree.Twigs[ti];
                    }
                }

                var entries = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>();
                foreach (var item in grp)
                {
                    if (tree != null && tree.LeafCount > 0)
                    {
                        if (twigMap.TryGetValue(item.PathStr, out var twig) &&
                            item.LeafIndex >= 0 &&
                            item.LeafIndex < twig.LeafCount &&
                            (twig.ItemAt(item.LeafIndex) != null || twig.MetaAt(item.LeafIndex) != null))
                        {
                            continue;
                        }
                    }

                    entries[(item.PathStr, item.LeafIndex)] = (MetaData.Empty.AddRhinoId(item.RhinoId), item.RhinoId);
                }

                if (entries.Count > 0)
                {
                    Gh2PreservedNullBindingStore.Set(rootDoc.Identity, grp.Key, entries);
                }
            }
        }

        internal static void RebuildBoundRhinoGuidIndexOnUiThread(Document rootDoc)
        {
            var paramMap = new Dictionary<Guid, AbstractParameter>();
            CollectDocParameters(rootDoc, paramMap);

            var activeParamIds = new HashSet<Guid>(paramMap.Keys);
            var boundGuids = new HashSet<Guid>(Gh2PreservedNullBindingStore.GetBoundRhinoGuidsForDocument(rootDoc.Identity, activeParamIds));
            foreach (var param in paramMap.Values)
            {
                var tree = param.PersistentDataWeak;
                if (tree == null || tree.LeafCount == 0)
                {
                    continue;
                }

                for (var ti = 0; ti < tree.PathCount; ti++)
                {
                    var twig = tree.Twigs[ti];
                    for (var ii = 0; ii < twig.LeafCount; ii++)
                    {
                        var md = twig.MetaAt(ii);
                        if (md != null && md.Get(StandardNames.Rhino.Id, out Guid rId) && rId != Guid.Empty)
                        {
                            boundGuids.Add(rId);
                        }
                    }
                }
            }

            Gh2BoundRhinoGuidIndex.SetDocumentBindings(rootDoc.Identity, boundGuids);
        }

        internal static int ReconcileAllReferencedParametersOnUiThread(Document doc, RhinoDoc? rdoc)
        {
            RestorePreservedNullBindingsFromDocumentCustomValuesOnUiThread(doc);
            var refreshed = rdoc != null
                ? RefreshReferencedParametersInternal(doc, doc, rdoc, replacedRhinoGuid: null, replacementRhinoObj: null)
                : 0;
            SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
            RebuildBoundRhinoGuidIndexOnUiThread(doc);
            return refreshed;
        }

        internal static bool RefreshReferencedParametersForRhinoObjectOnUiThread(
            Document doc,
            RhinoDoc rdoc,
            Guid replacedRhinoGuid,
            Rhino.DocObjects.RhinoObject? replacementRhinoObj = null,
            bool forceDeleted = false,
            bool allowUndeletingObj = false)
        {
            if (replacedRhinoGuid == Guid.Empty)
            {
                return false;
            }
            return RefreshReferencedParametersInternal(
                doc,
                doc,
                rdoc,
                replacedRhinoGuid,
                replacementRhinoObj,
                forceDeleted: forceDeleted,
                allowUndeletingObj: allowUndeletingObj) > 0;
        }

        private static int RefreshReferencedParametersInternal(
            Document doc,
            Document rootDoc,
            RhinoDoc rdoc,
            Guid? replacedRhinoGuid,
            Rhino.DocObjects.RhinoObject? replacementRhinoObj,
            int depth = 0,
            HashSet<Guid>? visitedDocIds = null,
            bool forceDeleted = false,
            bool allowUndeletingObj = false)
        {
            if (depth > Gh2EditValueParsers.MaxClusterTraversalDepth)
            {
                return 0;
            }
            visitedDocIds ??= new HashSet<Guid>();
            if (!visitedDocIds.Add(doc.Identity))
            {
                return 0;
            }

            var refreshedCount = 0;
            foreach (var obj in doc.Objects.Forwards)
            {
                if (obj is AbstractParameter directAp)
                {
                    if (TryRefreshSingleReferencedParam(
                        directAp,
                        rootDoc,
                        rdoc,
                        replacedRhinoGuid,
                        replacementRhinoObj,
                        forceDeleted,
                        allowUndeletingObj))
                    {
                        refreshedCount++;
                    }
                }
                else if (obj is Component comp)
                {
                    foreach (var inp in comp.Parameters.Inputs)
                    {
                        if (inp is AbstractParameter inAp &&
                            TryRefreshSingleReferencedParam(
                                inAp,
                                rootDoc,
                                rdoc,
                                replacedRhinoGuid,
                                replacementRhinoObj,
                                forceDeleted,
                                allowUndeletingObj))
                        {
                            refreshedCount++;
                        }
                    }

                    if (obj is Cluster clusterObj && clusterObj.InnerDocument != null)
                    {
                        var innerRefreshed = RefreshReferencedParametersInternal(
                            clusterObj.InnerDocument,
                            rootDoc,
                            rdoc,
                            replacedRhinoGuid,
                            replacementRhinoObj,
                            depth + 1,
                            visitedDocIds,
                            forceDeleted,
                            allowUndeletingObj);
                        if (innerRefreshed > 0)
                        {
                            clusterObj.Expire();
                            refreshedCount += innerRefreshed;
                        }
                    }
                }
            }
            return refreshedCount;
        }

        private static bool TreeOrShadowContainsRhinoGuid(Guid rootDocId, Guid paramId, ITree? tree, Guid rhinoGuid)
        {
            if (tree != null && tree.LeafCount > 0 && TreeContainsRhinoGuid(tree, rhinoGuid))
            {
                return true;
            }
            var shadow = Gh2PreservedNullBindingStore.GetEntriesForParam(rootDocId, paramId);
            return shadow.Any(e => e.RhinoId == rhinoGuid);
        }

        private static bool TryRefreshSingleReferencedParam(
            AbstractParameter param,
            Document rootDoc,
            RhinoDoc rdoc,
            Guid? replacedRhinoGuid,
            Rhino.DocObjects.RhinoObject? replacementRhinoObj,
            bool forceDeleted = false,
            bool allowUndeletingObj = false)
        {
            var tree = param.PersistentDataWeak;
            if (tree == null || tree.LeafCount == 0)
            {
                var shadowEntries = Gh2PreservedNullBindingStore.GetEntriesForParam(rootDoc.Identity, param.InstanceId);
                if (shadowEntries.Count == 0)
                {
                    return false;
                }
                if (replacedRhinoGuid.HasValue && !shadowEntries.Any(e => e.RhinoId == replacedRhinoGuid.Value))
                {
                    return false;
                }
                if (!IsReferenceCapableParameter(param, out var shadowElemKind))
                {
                    return false;
                }

                var rebuiltBranches = new List<(GhPath Path, List<(object? Value, MetaData? Meta)> Leaves)>();
                var anyRestored = false;
                foreach (var pathGroup in shadowEntries.GroupBy(e => e.PathStr, StringComparer.Ordinal))
                {
                    var path = ParsePathOrZero(pathGroup.Key);
                    var leaves = new List<(object? Value, MetaData? Meta)>();
                    foreach (var entry in pathGroup.OrderBy(e => e.LeafIndex))
                    {
                        var md = entry.Meta as MetaData ?? MetaData.Empty.AddRhinoId(entry.RhinoId);
                        var isTarget = !replacedRhinoGuid.HasValue || entry.RhinoId == replacedRhinoGuid.Value;
                        if (!isTarget)
                        {
                            leaves.Add((null, md));
                            continue;
                        }

                        Rhino.DocObjects.RhinoObject? ro;
                        if (replacedRhinoGuid.HasValue && forceDeleted)
                        {
                            ro = null;
                        }
                        else if (replacedRhinoGuid.HasValue && replacementRhinoObj != null &&
                                 (allowUndeletingObj || !replacementRhinoObj.IsDeleted))
                        {
                            ro = replacementRhinoObj;
                        }
                        else
                        {
                            ro = rdoc.Objects.FindId(entry.RhinoId);
                        }

                        var roUsable = ro != null && (allowUndeletingObj || !ro.IsDeleted);
                        var roGeom = roUsable ? ro!.Geometry : null;
                        if (roGeom != null &&
                            TryExtractGeometryForParam(roGeom, shadowElemKind, param, out var freshGeom, out _) &&
                            freshGeom != null)
                        {
                            leaves.Add((freshGeom, md));
                            anyRestored = true;
                        }
                        else
                        {
                            leaves.Add((null, md));
                        }
                    }
                    rebuiltBranches.Add((path, leaves));
                }

                if (!anyRestored)
                {
                    return false;
                }

                var remainingShadow = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>();
                foreach (var (path, leaves) in rebuiltBranches)
                {
                    for (var li = 0; li < leaves.Count; li++)
                    {
                        if (leaves[li].Value == null &&
                            leaves[li].Meta is MetaData lm &&
                            lm.Get(StandardNames.Rhino.Id, out Guid rid) &&
                            rid != Guid.Empty)
                        {
                            remainingShadow[(path.ToString(), li)] = (lm, rid);
                        }
                    }
                }

                AssignRebuiltTreePreservingLeaves(param, rebuiltBranches);
                Gh2PreservedNullBindingStore.Set(rootDoc.Identity, param.InstanceId, remainingShadow);
                SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(rootDoc);
                param.Expire();
                return true;
            }

            // Fast zero-allocation pre-scan when dispatching a targeted Rhino event.
            if (replacedRhinoGuid.HasValue && !TreeOrShadowContainsRhinoGuid(rootDoc.Identity, param.InstanceId, tree, replacedRhinoGuid.Value))
            {
                return false;
            }

            if (!IsReferenceCapableParameter(param, out var elemKind))
            {
                if (replacedRhinoGuid.HasValue && TreeContainsRhinoGuid(tree, replacedRhinoGuid.Value))
                {
                    param.Expire();
                    return true;
                }
                return false;
            }

            var branches = new List<(GhPath Path, List<(object? Value, MetaData? Meta)> Leaves)>(tree.PathCount);
            var anyTargetSeen = false;
            var anyLeafUpdated = false;

            for (var ti = 0; ti < tree.PathCount; ti++)
            {
                var path = tree.Paths[ti];
                var twig = tree.Twigs[ti];
                var leaves = new List<(object? Value, MetaData? Meta)>(twig.LeafCount);

                for (var ii = 0; ii < twig.LeafCount; ii++)
                {
                    var existingVal = twig.ItemAt(ii);
                    var md = twig.MetaAt(ii);
                    if (md == null && existingVal == null &&
                        Gh2PreservedNullBindingStore.TryGet(rootDoc.Identity, param.InstanceId, path.ToString(), ii, out var cachedMeta))
                    {
                        md = cachedMeta as MetaData;
                    }
                    Guid rId = Guid.Empty;
                    var hasRhinoId = md != null && md.Get(StandardNames.Rhino.Id, out rId) && rId != Guid.Empty;
                    var isTarget = hasRhinoId && (!replacedRhinoGuid.HasValue || rId == replacedRhinoGuid.Value);

                    if (!isTarget)
                    {
                        leaves.Add((existingVal, md));
                        continue;
                    }

                    anyTargetSeen = true;
                    Rhino.DocObjects.RhinoObject? ro;
                    if (replacedRhinoGuid.HasValue && forceDeleted)
                    {
                        ro = null;
                    }
                    else if (replacedRhinoGuid.HasValue && replacementRhinoObj != null &&
                             (allowUndeletingObj || !replacementRhinoObj.IsDeleted))
                    {
                        ro = replacementRhinoObj;
                    }
                    else
                    {
                        ro = rdoc.Objects.FindId(rId);
                    }

                    var roUsable = ro != null && (allowUndeletingObj || !ro.IsDeleted);
                    var roGeom = roUsable ? ro!.Geometry : null;
                    if (roGeom != null &&
                        TryExtractGeometryForParam(roGeom, elemKind, param, out var freshGeom, out _) &&
                        freshGeom != null)
                    {
                        leaves.Add((freshGeom, md));
                        anyLeafUpdated = true;
                    }
                    else
                    {
                        // Missing or incompatible target becomes null while keeping its MetaData binding ID and all sibling leaves.
                        leaves.Add((null, md));
                        if (existingVal != null)
                        {
                            anyLeafUpdated = true;
                        }
                    }
                }

                branches.Add((path, leaves));
            }

            if (!anyTargetSeen || !anyLeafUpdated)
            {
                return false;
            }

            // Grasshopper2 drops MetaData on TwigAllNulls and omits null leaves from .ghz serialization.
            // Track every unresolved null leaf with a Rhino.Id in Gh2PreservedNullBindingStore and mirror it into Document.CustomValues.
            var preservedForNullLeaves = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>();
            foreach (var (path, leaves) in branches)
            {
                for (var li = 0; li < leaves.Count; li++)
                {
                    if (leaves[li].Value == null &&
                        leaves[li].Meta is MetaData leafMeta &&
                        leafMeta.Get(StandardNames.Rhino.Id, out Guid rid) &&
                        rid != Guid.Empty)
                    {
                        preservedForNullLeaves[(path.ToString(), li)] = (leafMeta, rid);
                    }
                }
            }

            AssignRebuiltTreePreservingLeaves(param, branches);
            Gh2PreservedNullBindingStore.Set(rootDoc.Identity, param.InstanceId, preservedForNullLeaves);
            SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(rootDoc);
            param.Expire();
            return true;
        }

        private static bool TreeContainsRhinoGuid(ITree tree, Guid rhinoGuid)
        {
            for (var ti = 0; ti < tree.PathCount; ti++)
            {
                var twig = tree.Twigs[ti];
                for (var ii = 0; ii < twig.LeafCount; ii++)
                {
                    var md = twig.MetaAt(ii);
                    if (md != null && md.Get(StandardNames.Rhino.Id, out Guid rId) && rId == rhinoGuid)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static void AssignRebuiltTreePreservingLeaves(
            AbstractParameter param,
            List<(GhPath Path, List<(object? Value, MetaData? Meta)> Leaves)> branches)
        {
            var elemClrType = GetParameterElementClrType(param);
            var targetElemType = elemClrType != null && elemClrType != typeof(object) ? elemClrType : typeof(object);
            var m = typeof(Gh2Handlers)
                .GetMethod(nameof(AssignRebuiltTreeGeneric), System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .MakeGenericMethod(targetElemType);
            m.Invoke(null, new object[] { param, branches });
        }

        private static void AssignRebuiltTreeGeneric<T>(
            AbstractParameter param,
            List<(GhPath Path, List<(object? Value, MetaData? Meta)> Leaves)> branches)
        {
            if (branches.Count == 0)
            {
                param.PersistentDataWeak = Garden.ITreeEmpty();
                return;
            }

            var paths = new Paths(branches.Select(b => b.Path));
            var twigs = new List<Twig<T>>(branches.Count);
            foreach (var br in branches)
            {
                var values = new T[br.Leaves.Count];
                var metas = new MetaData?[br.Leaves.Count];
                var nulls = new bool[br.Leaves.Count];
                var hasAnyNull = false;
                for (var i = 0; i < br.Leaves.Count; i++)
                {
                    var (raw, md) = br.Leaves[i];
                    metas[i] = md;
                    if (raw is T typed)
                    {
                        values[i] = typed;
                    }
                    else
                    {
                        values[i] = default!;
                        nulls[i] = true;
                        hasAnyNull = true;
                    }
                }
                twigs.Add(Garden.TwigFromList(values, metas, hasAnyNull ? nulls : null));
            }

            var tree = Garden.TreeFromTwigs(paths, twigs);
            if (param is Parameter<T> typedParam)
            {
                typedParam.Set(tree);
            }
            else if (param is Grasshopper2.Parameters.Parameter baseParam)
            {
                baseParam.Set(tree);
            }
            else
            {
                param.PersistentDataWeak = tree;
            }
        }

        private sealed class PreservedNullBindingUndoAction : Grasshopper2.Undo.Action
        {
            private readonly Guid _rootDocId;
            private readonly Guid _paramId;
            private readonly Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> _beforeEntries;
            private readonly Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> _afterEntries;

            public PreservedNullBindingUndoAction(
                Guid rootDocId,
                Guid paramId,
                Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> beforeEntries,
                Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> afterEntries)
                : base(Grasshopper2.Undo.Effects.None)
            {
                _rootDocId = rootDocId;
                _paramId = paramId;
                _beforeEntries = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(beforeEntries);
                _afterEntries = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(afterEntries);
            }

            protected override void PerformUndoInternal(Document doc)
            {
                var targetDocId = doc?.Identity ?? _rootDocId;
                Gh2PreservedNullBindingStore.Set(targetDocId, _paramId, _beforeEntries);
                if (doc != null)
                {
                    SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                }
            }

            protected override void PerformRedoInternal(Document doc)
            {
                var targetDocId = doc?.Identity ?? _rootDocId;
                Gh2PreservedNullBindingStore.Set(targetDocId, _paramId, _afterEntries);
                if (doc != null)
                {
                    SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                }
            }
        }
    }
}
