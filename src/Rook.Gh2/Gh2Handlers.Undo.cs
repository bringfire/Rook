using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Components;
using Grasshopper2.Components.Standard;
using Grasshopper2.Data;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.UI;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino;
using Rook.Gh2.Support;
using EtoPointF = Eto.Drawing.PointF;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;
using SysAction = System.Action;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private Gh2Result HandleUndo(JsonElement req, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_undo requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var direction = (GetString(req, "direction") ?? "undo").Trim().ToLowerInvariant();
            if (direction != "undo" && direction != "redo")
            {
                return Gh2Responses.Error(400, "invalid_undo_direction", $"direction must be 'undo' or 'redo', got '{direction}'.", "Pass direction='undo' or direction='redo'.");
            }

            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            if (!_ops.TryReserve("undo", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            var deadline = Gh2Deadline.Start(timeoutMs);
            Document? targetDoc = null;
            int undoCommittedFlag = 0;
            try
            {
                var undoRes = _runtime.RunOnUiThreadTracked(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return new UndoUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                null, new List<string>(), 0, 0, 0L, false);
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new UndoUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            null, new List<string>(), 0, 0, 0L, false);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new UndoUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot before retrying undo.", null, new List<string>(), 0, 0, curEpoch, false);
                    }

                    var targetNode = direction == "undo" ? doc.Undo.FirstUndo : doc.Undo.FirstRedo;
                    if (targetNode == null)
                    {
                        return new UndoUiResult(409, $"nothing_to_{direction}", $"Undo/Redo stack has no entry to {direction}.",
                            "No action was taken.", null, new List<string>(), 0, 0, curEpoch, false);
                    }

                    var recName = Gh2RuntimeService.FormatUndoRecordName(targetNode.Record) ?? "Unknown";
                    var assocIds = targetNode.Record?.AssociatedIds.Select(g => g.ToString("D")).ToList() ?? new List<string>();
                    var mergedDetected = _runtime.WasRecordMerged(doc, targetNode.Record);
                    var preDepth = doc.Undo.CentralUndoSequence.Count();

                    var replacedIds = new HashSet<Guid>();
                    if (targetNode.Record != null &&
                        RecordActionsField?.GetValue(targetNode.Record) is Grasshopper2.Undo.Action[] actions)
                    {
                        foreach (var act in actions)
                        {
                            if (act is ReplaceObjectAction rAct)
                            {
                                replacedIds.Add(rAct.InstanceId);
                            }
                        }
                    }

                    var fallbackPreOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                    var hasStoredOrder = _runtime.TryGetRecordCanvasOrders(doc, targetNode, out var storedOrders);

                    var scopeExited = false;
                    var applied = false;
                    var undoLease = _runtime.EnterRookMutationScope(doc);
                    try
                    {
                        if (direction == "undo")
                        {
                            doc.Undo.Undo();
                        }
                        else
                        {
                            doc.Undo.Redo();
                        }
                        applied = true;
                        Interlocked.Exchange(ref undoCommittedFlag, 1);

                        var orderVerified = true;
                        var unknownMixedOrder = false;
                        if (replacedIds.Count > 0)
                        {
                            var currentOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                            if (!hasStoredOrder)
                            {
                                var fallbackSet = new HashSet<Guid>(fallbackPreOrder);
                                if (currentOrder.Any(id => !fallbackSet.Contains(id)))
                                {
                                    unknownMixedOrder = true;
                                }
                            }

                            if (!unknownMixedOrder)
                            {
                                var refOrder = hasStoredOrder
                                    ? (direction == "undo" ? storedOrders.PreOrder : storedOrders.PostOrder)
                                    : fallbackPreOrder;
                                var targetIndices = Gh2CanvasOrderPlanner.ComputeTargetsFromReferenceOrder(
                                    currentOrder,
                                    refOrder,
                                    replacedIds,
                                    fullOrderWhenReferencePresent: hasStoredOrder);
                                orderVerified = RepairReplacedObjectsCanvasOrder(doc, targetIndices);
                            }

                            foreach (var rId in replacedIds)
                            {
                                ExpireReplacedObjectAndDependents(doc, doc.Objects.Find(rId));
                            }
                        }
                        var postDepth = doc.Undo.CentralUndoSequence.Count();
                        if (targetNode.Record != null)
                        {
                            _runtime.ApplyPreservedNullBindingDeltas(doc, new[] { targetNode.Record }, isUndo: direction == "undo");
                        }
                        ReconcileAfterUndoRedoOnUiThread(doc, RhinoDoc.ActiveDoc);
                        scopeExited = true;
                        var newEpoch = _runtime.ExitRookMutationScope(doc, undoLease, mutated: true);
                        if (unknownMixedOrder)
                        {
                            return new UndoUiResult(
                                500,
                                "undo_canvas_order_unknown",
                                "Mixed-batch undo restored objects alongside ReplaceObjectAction without a recorded pre-batch canvas order.",
                                "Inspect gh2_snapshot to verify canvas order.",
                                recName, assocIds, preDepth, postDepth, newEpoch, mergedDetected);
                        }
                        if (!orderVerified)
                        {
                            return new UndoUiResult(
                                500,
                                "undo_canvas_order_mismatch",
                                "Canvas order verification failed after ReplaceObjectAction repair.",
                                "Inspect gh2_snapshot before continuing.",
                                recName, assocIds, preDepth, postDepth, newEpoch, mergedDetected);
                        }
                        return new UndoUiResult(200, "", "", "", recName, assocIds, preDepth, postDepth, newEpoch, mergedDetected);
                    }
                    finally
                    {
                        if (!scopeExited)
                        {
                            scopeExited = true;
                            _runtime.ExitRookMutationScope(doc, undoLease, mutated: applied);
                        }
                    }
                },
                onLateComplete: (lateRes, lateEx) =>
                {
                    var committed = Volatile.Read(ref undoCommittedFlag) == 1 || (lateRes != null && lateRes.Status == 200);
                    if (lateEx != null || lateRes == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", committed, message: lateEx?.Message ?? "Late UI undo dispatch failed.");
                    }
                    else if (lateRes.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", committed, message: lateRes.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", true, "late_ui_settled_unsolved",
                            "Late UI undo/redo finished after HTTP timeout; inspect gh2_snapshot before solving.");
                    }
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

                var undoCommitted = Volatile.Read(ref undoCommittedFlag) == 1 || undoRes.Status == 200;
                if (undoRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "completed", undoCommitted, message: undoRes.ErrMsg);
                    return Gh2Responses.Error(undoRes.Status, undoRes.ErrCode, undoRes.ErrMsg, undoRes.Next, changed: undoCommitted, operationId: opRecord.OperationId);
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
                        expectedPreSolveEpoch: undoRes.Epoch,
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
                return Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    direction,
                    changed = true,
                    epoch = solve ? settlement?.PostEpoch : undoRes.Epoch,
                    postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                    operationId = opRecord.OperationId,
                    recordName = undoRes.RecordName,
                    associatedIds = undoRes.AssociatedIds,
                    preDepth = undoRes.PreDepth,
                    postDepth = undoRes.PostDepth,
                    mergedRecordDetected = undoRes.MergedDetected,
                    solveState = settlement?.SolveState ?? "not_requested",
                    solutionId = settlement?.SolutionId,
                    concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, Volatile.Read(ref undoCommittedFlag) == 1, uiEx);
            }
            catch (Exception ex)
            {
                var committed = Volatile.Read(ref undoCommittedFlag) == 1;
                var baseEx = ex.GetBaseException();
                _ops.Complete(opRecord!.OperationId, "failed", committed, message: baseEx.Message);
                return Gh2Responses.Error(500, "undo_failed", baseEx.Message, "Inspect gh2_status and gh2_snapshot.",
                    changed: committed, operationId: opRecord.OperationId);
            }
        }

        private static int GetCanvasObjectIndex(Document doc, IDocumentObject obj)
        {
            if (ObjectListObjectsField?.GetValue(doc.Objects) is IReadOnlyList<IDocumentObject> list)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    if (ReferenceEquals(list[i], obj) || list[i].InstanceId == obj.InstanceId)
                    {
                        return i;
                    }
                }
            }

            var idx = 0;
            foreach (var item in doc.Objects.Forwards)
            {
                if (ReferenceEquals(item, obj) || item.InstanceId == obj.InstanceId)
                {
                    return idx;
                }
                idx++;
            }
            return -1;
        }

        private static void InsertObjectAtCanvasIndex(Document doc, IDocumentObject obj, int index)
        {
            if (ObjectListInsertMethod != null && index >= 0)
            {
                if (ObjectListInsertMethod.Invoke(doc.Objects, new object?[] { obj, index, null }) is bool inserted && inserted)
                {
                    return;
                }
            }
            doc.Objects.Add(obj);
        }

        private static int ComputeOrderedInsertIndex(IEnumerable<Guid> currentPartnerIds, List<Guid> priorOrderedPartnerIds, Guid insertingPartnerId)
        {
            var targetPos = priorOrderedPartnerIds.IndexOf(insertingPartnerId);
            if (targetPos < 0)
            {
                return currentPartnerIds.Count();
            }

            var idx = 0;
            foreach (var existingId in currentPartnerIds)
            {
                var pos = priorOrderedPartnerIds.IndexOf(existingId);
                if (pos >= 0 && pos < targetPos)
                {
                    idx++;
                }
            }
            return idx;
        }

        private static List<(IParameter Source, IParameter Target)> CaptureIncidentWires(
            Document doc,
            IDocumentObject obj,
            out Dictionary<Guid, List<Guid>> priorOutputsByParam,
            out Dictionary<Guid, List<Guid>> priorInputsByParam)
            => CaptureIncidentWiresForSet(doc, new[] { obj }, out priorOutputsByParam, out priorInputsByParam);

        private static List<(IParameter Source, IParameter Target)> CaptureIncidentWiresForSet(
            Document doc,
            IEnumerable<IDocumentObject> objects,
            out Dictionary<Guid, List<Guid>> priorOutputsByParam,
            out Dictionary<Guid, List<Guid>> priorInputsByParam)
        {
            var ownedParams = new HashSet<Guid>();
            foreach (var obj in objects)
            {
                foreach (var pid in CollectParameterIds(obj))
                {
                    ownedParams.Add(pid);
                }
            }

            priorOutputsByParam = new Dictionary<Guid, List<Guid>>();
            priorInputsByParam = new Dictionary<Guid, List<Guid>>();
            var wires = new List<(IParameter Source, IParameter Target)>();

            foreach (var w in doc.Objects.AllWires)
            {
                if (!ownedParams.Contains(w.Source) && !ownedParams.Contains(w.Target))
                {
                    continue;
                }

                var src = FindParameterById(doc, w.Source);
                var dst = FindParameterById(doc, w.Target);
                if (src == null || dst == null)
                {
                    continue;
                }

                if (!priorOutputsByParam.ContainsKey(src.InstanceId))
                {
                    priorOutputsByParam[src.InstanceId] = src.Outputs.Forwards.ToList();
                }
                if (!priorInputsByParam.ContainsKey(dst.InstanceId))
                {
                    priorInputsByParam[dst.InstanceId] = dst.Inputs.Forwards.ToList();
                }
                wires.Add((src, dst));
            }
            return wires;
        }

        private static void RepairExternalReplaceUndo(
            Document doc,
            IReadOnlyList<Grasshopper2.Undo.Record> traversedRecords,
            IReadOnlyList<Guid>? targetRefOrder,
            bool isExactDestinationOrder,
            IReadOnlyDictionary<Guid, int> lastKnownIndices)
        {
            if (traversedRecords.Count == 0)
            {
                return;
            }

            var replacedIds = new HashSet<Guid>();
            foreach (var record in traversedRecords)
            {
                if (RecordActionsField?.GetValue(record) is not Grasshopper2.Undo.Action[] actions)
                {
                    continue;
                }

                foreach (var act in actions)
                {
                    if (act is ReplaceObjectAction rAct)
                    {
                        replacedIds.Add(rAct.InstanceId);
                    }
                }
            }

            if (replacedIds.Count == 0)
            {
                return;
            }

            foreach (var rId in replacedIds)
            {
                ExpireReplacedObjectAndDependents(doc, doc.Objects.Find(rId));
            }

            var currentOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
            Dictionary<Guid, int> targetIndices;
            if (targetRefOrder != null)
            {
                if (isExactDestinationOrder || new HashSet<Guid>(currentOrder).SetEquals(targetRefOrder))
                {
                    targetIndices = Gh2CanvasOrderPlanner.ComputeTargetsFromReferenceOrder(
                        currentOrder,
                        targetRefOrder,
                        replacedIds,
                        fullOrderWhenReferencePresent: true);
                }
                else
                {
                    targetIndices = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(
                        currentOrder,
                        targetRefOrder,
                        replacedIds);
                }
            }
            else
            {
                if (Gh2CanvasOrderPlanner.ShouldSkipUntrackedDepartureFallback(currentOrder, lastKnownIndices))
                {
                    return;
                }

                var fallbackOrder = lastKnownIndices
                    .OrderBy(kv => kv.Value)
                    .Select(kv => kv.Key)
                    .ToList();
                targetIndices = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(
                    currentOrder,
                    fallbackOrder,
                    replacedIds);
            }

            if (targetIndices.Count > 0)
            {
                RepairReplacedObjectsCanvasOrder(doc, targetIndices);
            }
        }

        private static void ExpireReplacedObjectAndDependents(Document doc, IDocumentObject? obj)
        {
            if (obj == null)
            {
                return;
            }

            obj.Expire();
            if (obj is Component comp)
            {
                foreach (var outP in comp.Parameters.Outputs)
                {
                    foreach (var targetId in outP.Outputs.Forwards)
                    {
                        var targetParam = FindParameterById(doc, targetId);
                        targetParam?.Expire();
                        targetParam?.ParentObject?.Expire();
                    }
                }
            }
            else if (obj is IParameter p)
            {
                foreach (var targetId in p.Outputs.Forwards)
                {
                    var targetParam = FindParameterById(doc, targetId);
                    targetParam?.Expire();
                    targetParam?.ParentObject?.Expire();
                }
            }
        }

        internal static bool RepairReplacedObjectsCanvasOrder(Document doc, IReadOnlyDictionary<Guid, int> replaceIndices)
        {
            if (replaceIndices.Count == 0)
            {
                return true;
            }

            var sortedTargets = Gh2CanvasOrderPlanner.SortTargets(replaceIndices);
            var resolved = new List<(IDocumentObject Obj, int TargetIndex)>();
            foreach (var (id, targetIdx) in sortedTargets)
            {
                var found = doc.Objects.Find(id);
                if (found != null)
                {
                    resolved.Add((found, targetIdx));
                }
            }

            if (resolved.Count == 0)
            {
                return true;
            }

            var maxIdx = Math.Max(0, doc.Objects.Count - 1);
            var alreadyOrdered = resolved.All(entry => GetCanvasObjectIndex(doc, entry.Obj) == Math.Clamp(entry.TargetIndex, 0, maxIdx));
            if (alreadyOrdered)
            {
                return true;
            }

            var movedObjects = resolved.Select(entry => entry.Obj).ToList();
            var incidentWires = CaptureIncidentWiresForSet(doc, movedObjects, out var priorOuts, out var priorIns);
            foreach (var obj in movedObjects)
            {
                doc.Objects.Remove(obj);
                if (obj is Grasshopper2.SpecialObjects.GroupObject && obj.Document != null)
                {
                    foreach (var fam in obj.EntireFamily)
                    {
                        fam.Document = null;
                    }
                    obj.Document = null;
                }
            }

            foreach (var (obj, targetIdx) in resolved)
            {
                var clamped = Math.Clamp(targetIdx, 0, doc.Objects.Count);
                InsertObjectAtCanvasIndex(doc, obj, clamped);
            }

            RestoreCapturedWires(incidentWires, priorOuts, priorIns);

            var finalMax = Math.Max(0, doc.Objects.Count - 1);
            return resolved.All(entry => GetCanvasObjectIndex(doc, entry.Obj) == Math.Clamp(entry.TargetIndex, 0, finalMax));
        }

        private static void RestoreCapturedWires(
            IReadOnlyList<(IParameter Source, IParameter Target)> wires,
            IReadOnlyDictionary<Guid, List<Guid>> priorOutputsByParam,
            IReadOnlyDictionary<Guid, List<Guid>> priorInputsByParam)
        {
            foreach (var (src, dst) in wires)
            {
                if (src.Outputs.IndexOf(dst.InstanceId) >= 0)
                {
                    continue;
                }

                var sIdx = priorOutputsByParam.TryGetValue(src.InstanceId, out var priorOuts)
                    ? ComputeOrderedInsertIndex(src.Outputs.Forwards, priorOuts, dst.InstanceId)
                    : src.Outputs.Count;
                var tIdx = priorInputsByParam.TryGetValue(dst.InstanceId, out var priorIns)
                    ? ComputeOrderedInsertIndex(dst.Inputs.Forwards, priorIns, src.InstanceId)
                    : dst.Inputs.Count;
                Connections.Connect(src, dst, sIdx, tIdx, new ActionList());
            }
        }

        private static string CaptureGraphFingerprint(Document doc)
        {
            var sb = new System.Text.StringBuilder();
            foreach (var obj in doc.Objects.Forwards)
            {
                sb.Append("O:").Append(obj.InstanceId.ToString("N"))
                  .Append('|').Append(obj.UserName)
                  .Append('|').Append(obj.Activity)
                  .Append("|D=").Append((int)obj.Display)
                  .Append('|').Append(obj.Attributes.Pivot.X.ToString("R", CultureInfo.InvariantCulture))
                  .Append(',').Append(obj.Attributes.Pivot.Y.ToString("R", CultureInfo.InvariantCulture));
                if (obj is NumberSliderObject sl)
                {
                    var lim = sl.InternalSlider.Limits;
                    sb.Append("|SL=[").Append(lim.HasLowerLimit ? lim.Lower.ToString(CultureInfo.InvariantCulture) : "")
                      .Append(',').Append(lim.HasUpperLimit ? lim.Upper.ToString(CultureInfo.InvariantCulture) : "")
                      .Append("]|DEC=").Append(lim.Decimals).Append(':');
                    foreach (var v in sl.InternalSlider.Values.Values)
                    {
                        sb.Append(v.ToString(CultureInfo.InvariantCulture)).Append(';');
                    }
                }
                else if (obj is ToggleObject tg)
                {
                    sb.Append("|TG=").Append(tg.ToggleState);
                }
                else if (obj is ColourSwatchObject cs)
                {
                    sb.Append("|CS=").Append(cs.Colour.ToString());
                }
                else if (obj is ValueListObject vl)
                {
                    sb.Append("|VL=");
                    for (var vk = 0; vk < vl.ItemCount; vk++)
                    {
                        sb.Append(vl.ItemSelected(vk) ? '1' : '0');
                    }
                }
                else if (obj is Listen li)
                {
                    sb.Append("|L=").Append((int)li.DependencyIndex)
                      .Append('|').Append(li.DependencyA?.ToString())
                      .Append('|').Append(li.DependencyB?.ToString())
                      .Append('|').Append(li.DependencyC?.ToString())
                      .Append('|').Append(li.DependencyD?.ToString());
                }
                else if (obj is Shout sh)
                {
                    sb.Append("|S=").Append(sh.StreamData).Append('|').Append(sh.StreamPath).Append('|').Append(sh.StreamBackup);
                }
                else if (obj is Grasshopper2.SpecialObjects.GroupObject grp)
                {
                    sb.Append("|GRP=").Append(grp.GroupColour.ToString()).Append('|');
                    foreach (var mid in grp.ContentIds.OrderBy(g => g))
                    {
                        sb.Append(mid.ToString("N")).Append(',');
                    }
                }
                sb.Append('\n');
            }

            static IEnumerable<IParameter> EnumerateAllParams(Document d)
            {
                foreach (var obj in d.Objects.Forwards)
                {
                    if (obj is IParameter p) yield return p;
                    else if (obj is Component c)
                    {
                        foreach (var inp in c.Parameters.Inputs) yield return inp;
                        foreach (var outp in c.Parameters.Outputs) yield return outp;
                    }
                }
            }

            foreach (var prm in EnumerateAllParams(doc).OrderBy(p => p.InstanceId))
            {
                sb.Append("P:").Append(prm.InstanceId.ToString("N")).Append("|IN=");
                for (var idx = 0; idx < prm.Inputs.Count; idx++)
                {
                    if (idx > 0) sb.Append(',');
                    sb.Append(prm.Inputs[idx].ToString("N"));
                }
                sb.Append("|OUT=");
                for (var idx = 0; idx < prm.Outputs.Count; idx++)
                {
                    if (idx > 0) sb.Append(',');
                    sb.Append(prm.Outputs[idx].ToString("N"));
                }
                if (prm is AbstractParameter ap)
                {
                    var m = ap.Modifiers;
                    sb.Append("|MOD=")
                      .Append(m.Graft ? 'G' : '-').Append(m.Flatten ? 'F' : '-')
                      .Append(m.Simplify ? 'S' : '-').Append(m.Reverse ? 'R' : '-')
                      .Append(m.RemoveNullItems ? 'N' : '-').Append(m.RemoveEmptyTwigs ? 'E' : '-')
                      .Append(m.RemoveInvalidItems ? 'I' : '-').Append(m.Sort ? 'O' : '-')
                      .Append("|EX=").Append(ap.ExpressionEnabled).Append(':').Append(ap.ExpressionText)
                      .Append("|AC=").Append((int)ap.Access);
                    var pTree = ap.PersistentDataWeak;
                    if (pTree != null)
                    {
                        sb.Append("|PD=").Append(pTree.PathCount).Append(':').Append(pTree.LeafCount);
                        var pPaths = pTree.Paths;
                        for (var pi = 0; pi < pTree.PathCount; pi++)
                        {
                            var tw = pTree.Twigs[pi];
                            sb.Append('{').Append(pPaths[pi].ToString()).Append('=');
                            var lim = Math.Min(tw.LeafCount, 16);
                            for (var ji = 0; ji < lim; ji++)
                            {
                                sb.Append(tw.ItemAt(ji)?.ToString() ?? "<null>").Append(',');
                            }
                            sb.Append('}');
                        }
                    }
                }
                sb.Append('\n');
            }
            return Gh2Json.ComputeSha256Hex(sb.ToString());
        }

    }
}
