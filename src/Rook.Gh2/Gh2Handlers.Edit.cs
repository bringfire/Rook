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
        private sealed record SimListenState(
            Listen.Dependency Index,
            AbsRelPaths? A,
            AbsRelPaths? B,
            AbsRelPaths? C,
            AbsRelPaths? D);

        private sealed record SimShoutState(
            bool StreamData,
            string StreamPath,
            bool StreamBackup);

        private static string NormSimTargetKey(string raw)
            => Guid.TryParse(raw, out var g) ? g.ToString("D") : raw;

        private Gh2Result HandleEdit(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_edit requires explicit 'doc_identity'.", "Get docIdentity from gh2_document or gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            if (!req.TryGetProperty("ops", out var opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                return Gh2Responses.Error(400, "invalid_ops", "'ops' must be a JSON array.", "Pass an array of edit operations.");
            }

            var opElements = opsEl.EnumerateArray().Select(e => e.Clone()).ToList();
            if (opElements.Count > 256)
            {
                return Gh2Responses.Error(400, "batch_too_large", $"Batch has {opElements.Count} ops; maximum is 256.", "Split edits across smaller batches.");
            }

            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            if (!Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "invalid_doc_identity", $"Invalid doc_identity '{docIdStr}'.", "Provide a valid document GUID.");
            }

            if (!_ops.TryReserve("edit", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            var deadline = Gh2Deadline.Start(timeoutMs);
            Document? targetDoc = null;
            bool editCommitted = false;
            int editCommittedFlag = 0;

            try
            {
                var mutationOutcome = _runtime.RunOnUiThreadTracked(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return new EditMutationUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                false, false, 0L, new Dictionary<string, string>(), -1, true);
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new EditMutationUiResult(404, errCode!, errMsg!, "Call gh2_status to inspect open docs.",
                            false, false, 0L, new Dictionary<string, string>(), -1, true);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new EditMutationUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, but document is at epoch {curEpoch}.",
                            "Refresh gh2_snapshot to obtain the latest epoch.", false, false, curEpoch, new Dictionary<string, string>(), -1, true);
                    }

                    // Phase 1: Zero-mutation pre-validation of all ops with cumulative batch state tracking
                    var tempIds = new HashSet<string>(StringComparer.Ordinal);
                    var overlay = new BatchWireOverlay();
                    var simListens = new Dictionary<string, SimListenState>(StringComparer.Ordinal);
                    var simShouts = new Dictionary<string, SimShoutState>(StringComparer.Ordinal);
                    var simSliders = new Dictionary<Guid, SliderDomainState>();
                    for (var i = 0; i < opElements.Count; i++)
                    {
                        var opItem = opElements[i];
                        var kind = (GetString(opItem, "op") ?? "").Trim().ToLowerInvariant();
                        switch (kind)
                        {
                            case "add_object":
                            {
                                var ioStr = GetString(opItem, "io_id");
                                if (!Guid.TryParse(ioStr, out var ioGuid) || !ObjectProxies.IsKnownId(ioGuid))
                                {
                                    return new EditMutationUiResult(400, "unknown_component_id", $"op[{i}] add_object: unknown io_id '{ioStr}'.",
                                        "Query gh2_library for valid component io_id values.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var tempId = GetString(opItem, "temp_id");
                                if (!string.IsNullOrWhiteSpace(tempId))
                                {
                                    if (!tempIds.Add(tempId))
                                    {
                                        return new EditMutationUiResult(400, "duplicate_temp_id", $"op[{i}] duplicate temp_id '{tempId}'.",
                                            "Use distinct temp_id strings per added object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    overlay.RegisterTemp(tempId, ioGuid, ObjectProxies.FindById(ioGuid)?.Type);
                                }
                                break;
                            }
                            case "remove_object":
                            {
                                var target = GetString(opItem, "object_id");
                                var existingRm = ResolveObjRef(doc, target, tempIds);
                                var isTempRm = !string.IsNullOrWhiteSpace(target) && tempIds.Contains(target);
                                if ((existingRm == null && !isTempRm) || overlay.IsRemoved(target))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] remove_object: object_id '{target}' not found.",
                                        "Check object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                if (!string.IsNullOrWhiteSpace(target))
                                {
                                    var norm = NormSimTargetKey(target);
                                    simListens.Remove(norm);
                                    simShouts.Remove(norm);
                                    var owned = existingRm != null
                                        ? CollectParameterIds(existingRm).Select(BatchWireOverlay.ExistingParamKey)
                                        : Array.Empty<string>();
                                    overlay.RecordRemoveObject(existingRm != null ? BatchWireOverlay.ExistingObjectKey(existingRm.InstanceId) : target, owned);
                                }
                                break;
                            }
                            case "connect":
                            case "disconnect":
                            {
                                var srcObjId = GetString(opItem, "source_object_id");
                                var dstObjId = GetString(opItem, "target_object_id");
                                if (string.IsNullOrWhiteSpace(srcObjId) || string.IsNullOrWhiteSpace(dstObjId))
                                {
                                    return new EditMutationUiResult(400, "missing_wire_endpoints", $"op[{i}] {kind} requires source_object_id and target_object_id.",
                                        "Provide source/target object IDs or temp_ids.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                if (TryResolveOverlayParamKey(doc, overlay, tempIds, srcObjId, opItem, "source_param", false, out _, out var srcParamKey) &&
                                    TryResolveOverlayParamKey(doc, overlay, tempIds, dstObjId, opItem, "target_param", true, out var dstObjKey, out var dstParamKey))
                                {
                                    if (kind == "connect")
                                    {
                                        overlay.RecordConnect(srcParamKey, dstObjKey, dstParamKey);
                                    }
                                    else
                                    {
                                        overlay.RecordDisconnect(srcParamKey, dstParamKey);
                                    }
                                }
                                break;
                            }
                            case "set_slider":
                            {
                                if (!Gh2SliderPlanner.TryValidateOpShape(opItem, out var shapeCode, out var shapeMsg))
                                {
                                    return new EditMutationUiResult(400, shapeCode, $"op[{i}] {shapeMsg}",
                                        "Pass numeric value/min/max within decimal range and optional integer decimals (0..6).", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var target = GetString(opItem, "object_id");
                                if (!string.IsNullOrWhiteSpace(target) && tempIds.Contains(target))
                                {
                                    // Deferred to Phase 2 after temp_id creation; type and range errors roll back cleanly (HTTP 422).
                                    break;
                                }
                                var obj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                if (obj is not NumberSliderObject slider)
                                {
                                    return new EditMutationUiResult(400, "invalid_slider_target", $"op[{i}] set_slider target is not a NumberSliderObject.",
                                        "Verify object_id points to a NumberSliderObject in gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var lim = slider.InternalSlider.Limits;
                                if (!simSliders.TryGetValue(slider.InstanceId, out var curSliderState))
                                {
                                    curSliderState = new SliderDomainState(
                                        lim.Lower,
                                        lim.HasLowerLimit,
                                        lim.Upper,
                                        lim.HasUpperLimit,
                                        lim.Decimals,
                                        slider.InternalSlider.Values.Average);
                                }
                                if (!Gh2SliderPlanner.TryPlanSliderUpdate(opItem, curSliderState, out var sPlan, out var sErrCode, out var sErrMsg) || sPlan == null)
                                {
                                    return new EditMutationUiResult(400, sErrCode, $"op[{i}] {sErrMsg}",
                                        "Ensure min < max, decimals in 0..6, and explicit value inside [min, max].", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                simSliders[slider.InstanceId] = new SliderDomainState(
                                    sPlan.EffectiveLower,
                                    sPlan.ChangeLimits || curSliderState.HasLower,
                                    sPlan.EffectiveUpper,
                                    sPlan.ChangeLimits || curSliderState.HasUpper,
                                    sPlan.EffectiveDecimals,
                                    sPlan.EffectiveValue);
                                break;
                            }
                            case "rename":
                            case "move":
                            case "set_enabled":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target) || (!tempIds.Contains(target) && doc.Objects.Find(ParseGuidOrEmpty(target)) == null))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] {kind}: object_id '{target}' not found.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "configure_listen":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_listen requires object_id.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                Listen? existingListen = null;
                                if (!tempIds.Contains(target))
                                {
                                    var existingObj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                    if (existingObj == null)
                                    {
                                        return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_listen: object_id '{target}' not found.",
                                            "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    if (existingObj is not Listen lObj)
                                    {
                                        return new EditMutationUiResult(400, "invalid_listen_target", $"op[{i}] configure_listen target '{target}' is not a Listen parameter.",
                                            "Target a Grasshopper2.Parameters.Special.Listen object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    existingListen = lObj;
                                }
                                if (!TryParseListenDependency(opItem, out var listenSlot, out var hasSlot))
                                {
                                    return new EditMutationUiResult(400, "invalid_listen_slot", $"op[{i}] configure_listen has unrecognized slot value.",
                                        "Pass slot as 'A', 'B', 'C', 'D', 'local' (or 0, 1, 2, 3, -1).", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var depPath = GetString(opItem, "path");
                                if (!string.IsNullOrWhiteSpace(depPath) && (!hasSlot || listenSlot == Listen.Dependency.Local))
                                {
                                    return new EditMutationUiResult(400, "invalid_listen_slot",
                                        $"op[{i}] configure_listen requires a file slot ('A'..'D' or 0..3) when 'path' is provided.",
                                        "Specify slot='A', 'B', 'C', or 'D' alongside path.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }

                                var normKey = NormSimTargetKey(target);
                                if (!simListens.TryGetValue(normKey, out var baseListen))
                                {
                                    baseListen = existingListen != null
                                        ? new SimListenState(existingListen.DependencyIndex, existingListen.DependencyA, existingListen.DependencyB, existingListen.DependencyC, existingListen.DependencyD)
                                        : new SimListenState(Listen.Dependency.Local, null, null, null, null);
                                }

                                var listenPolicyErr = ValidateEffectiveListenPolicy(doc, baseListen, opItem, listenSlot, hasSlot, depPath, i, curEpoch, out var nextSimListen);
                                if (listenPolicyErr != null)
                                {
                                    return listenPolicyErr;
                                }
                                simListens[normKey] = nextSimListen;
                                break;
                            }
                            case "configure_shout":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_shout requires object_id.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                Shout? existingShout = null;
                                if (!tempIds.Contains(target))
                                {
                                    var existingObj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                    if (existingObj == null)
                                    {
                                        return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_shout: object_id '{target}' not found.",
                                            "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    if (existingObj is not Shout sObj)
                                    {
                                        return new EditMutationUiResult(400, "invalid_shout_target", $"op[{i}] configure_shout target '{target}' is not a Shout parameter.",
                                            "Target a Grasshopper2.Parameters.Special.Shout object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    existingShout = sObj;
                                }
                                var normKey = NormSimTargetKey(target);
                                if (!simShouts.TryGetValue(normKey, out var baseShout))
                                {
                                    baseShout = existingShout != null
                                        ? new SimShoutState(existingShout.StreamData, existingShout.StreamPath ?? "", existingShout.StreamBackup)
                                        : new SimShoutState(false, "", false);
                                }
                                var hasStreamPathProp = opItem.TryGetProperty("stream_path", out var spElProp) && spElProp.ValueKind == JsonValueKind.String;
                                var effectiveStreamData = GetBool(opItem, "stream_data") ?? baseShout.StreamData;
                                var effectiveStreamPath = hasStreamPathProp ? (spElProp.GetString() ?? "") : baseShout.StreamPath;
                                var effectiveStreamBackup = GetBool(opItem, "stream_backup") ?? baseShout.StreamBackup;
                                if (!string.IsNullOrWhiteSpace(effectiveStreamPath) && (hasStreamPathProp || effectiveStreamData))
                                {
                                    if (_policy.IsProtectedInternalWritePath(effectiveStreamPath, out var reason))
                                    {
                                        return new EditMutationUiResult(403, "protected_internal_path",
                                            reason ?? $"op[{i}] configure_shout stream_path targets a protected internal path.",
                                            "Choose a stream_path outside Rook's internal GH2 data store.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    var pathCheck = _policy.CheckPathAgainstPolicy(effectiveStreamPath, forWrite: true);
                                    if (!pathCheck.Allowed)
                                    {
                                        return new EditMutationUiResult(403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                                            pathCheck.Message ?? $"op[{i}] configure_shout stream_path denied by policy.",
                                            "Choose a stream_path within configured trusted roots.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                }
                                simShouts[normKey] = new SimShoutState(effectiveStreamData, effectiveStreamPath, effectiveStreamBackup);
                                break;
                            }
                            default:
                                if (IsSlice2EditOp(kind))
                                {
                                    var slice2Err = ValidateSlice2EditOp(doc, opItem, kind, i, curEpoch, tempIds, overlay);
                                    if (slice2Err != null)
                                    {
                                        return slice2Err;
                                    }
                                    break;
                                }
                                return new EditMutationUiResult(400, "unknown_edit_op", $"op[{i}] unsupported edit op '{kind}'.",
                                    "Supported ops: add_object, remove_object, connect, disconnect, set_slider, rename, move, set_enabled, configure_listen, configure_shout, set_panel, set_toggle, set_colour, set_value_picker, set_persistent_data, set_modifiers, set_preview, create_group, update_group, remove_group.",
                                    false, false, curEpoch, new Dictionary<string, string>(), i, true);
                        }
                    }

                    // Phase 2: Execute with per-op compensating inverse capture and graph-equality verification
                    var undoPreDepth = doc.Undo.CentralUndoSequence.Count();
                    var preFingerprint = CaptureGraphFingerprint(doc);
                    var preBatchOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                    var createdByTemp = new Dictionary<string, IDocumentObject>(StringComparer.Ordinal);
                    var createdIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    var rollbacks = new List<SysAction>();
                    var al = new ActionList();
                    var preservedBindingDeltas = new List<PreservedNullBindingUndoDelta>();

                    var scopeExited = false;
                    var scopeMutated = false;
                    var undoRecordCommitted = false;
                    var scopeLease = _runtime.EnterRookMutationScope(doc);
                    int failedIdx = -1;
                    string? failReason = null;

                    try
                    {
                        try
                        {
                        for (var i = 0; i < opElements.Count; i++)
                        {
                            failedIdx = i;
                            var opItem = opElements[i];
                            var kind = (GetString(opItem, "op") ?? "").Trim().ToLowerInvariant();

                            switch (kind)
                            {
                                case "add_object":
                                {
                                    var ioGuid = Guid.Parse(GetString(opItem, "io_id")!);
                                    var x = (float)(GetDouble(opItem, "x") ?? 0.0);
                                    var y = (float)(GetDouble(opItem, "y") ?? 0.0);
                                    var created = ObjectProxies.TryEmit<IDocumentObject>(ioGuid);
                                    if (created == null)
                                    {
                                        throw new InvalidOperationException($"ObjectProxies.TryEmit returned null for {ioGuid:D}.");
                                    }

                                    rollbacks.Add(() => doc.Objects.Remove(created));
                                    doc.Methods.DropObject(created, new EtoPointF(x, y), al);
                                    var userName = GetString(opItem, "user_name");
                                    if (!string.IsNullOrWhiteSpace(userName))
                                    {
                                        created.UserName = userName;
                                    }

                                    var tempId = GetString(opItem, "temp_id");
                                    if (!string.IsNullOrWhiteSpace(tempId))
                                    {
                                        createdByTemp[tempId] = created;
                                        createdIds[tempId] = created.InstanceId.ToString("D");
                                    }
                                    break;
                                }

                                case "remove_object":
                                {
                                    var idStr = GetString(opItem, "object_id")!;
                                    var obj = ResolveObject(doc, idStr, createdByTemp)
                                        ?? throw new KeyNotFoundException($"Object '{idStr}' not found.");
                                    var priorLoc = obj.Attributes.Pivot;
                                    var priorCanvasIdx = GetCanvasObjectIndex(doc, obj);
                                    var incidentWires = CaptureIncidentWires(
                                        doc,
                                        obj,
                                        out var priorOutputsByParam,
                                        out var priorInputsByParam);
                                    var removedParams = new Dictionary<Guid, AbstractParameter>();
                                    CollectObjectParameters(obj, removedParams);
                                    var removedPreserved = new List<(Guid ParamId, Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> Entries)>();
                                    foreach (var pid in removedParams.Keys)
                                    {
                                        var priorPreserved = Gh2PreservedNullBindingStore.GetEntriesSnapshot(doc.Identity, pid);
                                        if (priorPreserved.Count > 0)
                                        {
                                            removedPreserved.Add((pid, priorPreserved));
                                            Gh2PreservedNullBindingStore.ClearParam(doc.Identity, pid);
                                            preservedBindingDeltas.Add(new PreservedNullBindingUndoDelta(
                                                pid,
                                                priorPreserved,
                                                new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>()));
                                        }
                                    }

                                    rollbacks.Add(() =>
                                    {
                                        if (doc.Objects.Find(obj.InstanceId) == null)
                                        {
                                            InsertObjectAtCanvasIndex(doc, obj, priorCanvasIdx);
                                            obj.Attributes.Pivot = priorLoc;
                                        }
                                        RestoreCapturedWires(incidentWires, priorOutputsByParam, priorInputsByParam);
                                        foreach (var (pid, entries) in removedPreserved)
                                        {
                                            Gh2PreservedNullBindingStore.Set(doc.Identity, pid, entries);
                                        }
                                    });
                                    doc.Methods.DeleteObjects(new[] { obj }, Array.Empty<WireEnds>(), al);
                                    break;
                                }

                                case "connect":
                                {
                                    var srcParam = ResolveParam(doc, createdByTemp, GetString(opItem, "source_object_id")!, opItem, "source_param", false);
                                    var dstParam = ResolveParam(doc, createdByTemp, GetString(opItem, "target_object_id")!, opItem, "target_param", true);
                                    var alreadyConnected = srcParam.Outputs.IndexOf(dstParam.InstanceId) >= 0;
                                    if (!alreadyConnected)
                                    {
                                        rollbacks.Add(() => Connections.Disconnect(srcParam, dstParam, new ActionList()));
                                        var connected = Connections.Connect(srcParam, dstParam, al);
                                        if (!connected)
                                        {
                                            throw new InvalidOperationException($"Connections.Connect refused wire {srcParam.InstanceId:D} -> {dstParam.InstanceId:D}.");
                                        }
                                    }
                                    break;
                                }

                                case "disconnect":
                                {
                                    var srcParam = ResolveParam(doc, createdByTemp, GetString(opItem, "source_object_id")!, opItem, "source_param", false);
                                    var dstParam = ResolveParam(doc, createdByTemp, GetString(opItem, "target_object_id")!, opItem, "target_param", true);
                                    var priorSrcOutputs = srcParam.Outputs.Forwards.ToList();
                                    var priorDstInputs = dstParam.Inputs.Forwards.ToList();
                                    var wasConnected = priorSrcOutputs.IndexOf(dstParam.InstanceId) >= 0;
                                    if (wasConnected)
                                    {
                                        rollbacks.Add(() =>
                                        {
                                            if (srcParam.Outputs.IndexOf(dstParam.InstanceId) < 0)
                                            {
                                                var sIdx = ComputeOrderedInsertIndex(srcParam.Outputs.Forwards, priorSrcOutputs, dstParam.InstanceId);
                                                var tIdx = ComputeOrderedInsertIndex(dstParam.Inputs.Forwards, priorDstInputs, srcParam.InstanceId);
                                                Connections.Connect(srcParam, dstParam, sIdx, tIdx, new ActionList());
                                            }
                                        });
                                        var disconnected = Connections.Disconnect(srcParam, dstParam, al);
                                        if (!disconnected)
                                        {
                                            throw new InvalidOperationException($"Connections.Disconnect failed for wire {srcParam.InstanceId:D} -> {dstParam.InstanceId:D}.");
                                        }
                                    }
                                    break;
                                }

                                case "set_slider":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as NumberSliderObject
                                        ?? throw new InvalidOperationException("Target is not a NumberSliderObject.");
                                    var priorLimits = obj.InternalSlider.Limits;
                                    var priorValues = obj.InternalSlider.Values.Values.ToArray();
                                    var curState = new SliderDomainState(
                                        priorLimits.Lower,
                                        priorLimits.HasLowerLimit,
                                        priorLimits.Upper,
                                        priorLimits.HasUpperLimit,
                                        priorLimits.Decimals,
                                        obj.InternalSlider.Values.Average);
                                    if (!Gh2SliderPlanner.TryPlanSliderUpdate(opItem, curState, out var sPlan, out var sErrCode, out var sErrMsg) || sPlan == null)
                                    {
                                        throw new ArgumentException($"{sErrCode}: {sErrMsg}");
                                    }
                                    // Restore Limits BEFORE Values on rollback so restored values are never clamped against failed new bounds.
                                    rollbacks.Add(() =>
                                    {
                                        obj.InternalSlider.SetLimits(priorLimits);
                                        obj.InternalSlider.Values.Assign(priorValues);
                                    });
                                    // Apply Limits BEFORE Values for undo/redo and live clamping consistency.
                                    var newLimits = UiNumber.Standard(
                                        sPlan.EffectiveLower,
                                        sPlan.EffectiveUpper,
                                        sPlan.EffectiveValue,
                                        sPlan.EffectiveDecimals);
                                    var targetValue = newLimits.ProcessValue(sPlan.EffectiveValue);
                                    if (sPlan.ChangeLimits)
                                    {
                                        al.Add(CreateSliderLimitsUndoAction(obj));
                                        obj.InternalSlider.SetLimits(newLimits);
                                    }
                                    if (sPlan.ChangeValue || targetValue != curState.Value)
                                    {
                                        al.Add(CreateSliderNumberUndoAction(obj));
                                        obj.InternalSlider.Values.Assign(targetValue);
                                    }
                                    break;
                                }

                                case "rename":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("Rename target not found.");
                                    var priorName = obj.UserName;
                                    var newName = GetString(opItem, "user_name") ?? "";
                                    rollbacks.Add(() => obj.UserName = priorName);
                                    var ra = new RenameAction(obj);
                                    al.Add(ra);
                                    obj.UserName = newName;
                                    break;
                                }

                                case "move":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("Move target not found.");
                                    var priorPivot = obj.Attributes.Pivot;
                                    var nx = (float)(GetDouble(opItem, "x") ?? priorPivot.X);
                                    var ny = (float)(GetDouble(opItem, "y") ?? priorPivot.Y);
                                    rollbacks.Add(() => obj.Attributes.Pivot = priorPivot);
                                    var pa = new PivotAction(obj);
                                    al.Add(pa);
                                    obj.Attributes.Pivot = new EtoPointF(nx, ny);
                                    break;
                                }

                                case "set_enabled":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("set_enabled target not found.");
                                    var priorActivity = obj.Activity;
                                    var enabled = GetBool(opItem, "enabled") ?? true;
                                    rollbacks.Add(() => obj.Activity = priorActivity);
                                    if (enabled)
                                    {
                                        doc.Methods.EnableObjects(new[] { obj }, al);
                                    }
                                    else
                                    {
                                        doc.Methods.DisableObjects(new[] { obj }, al);
                                    }
                                    break;
                                }

                                case "configure_listen":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as Listen
                                        ?? throw new InvalidOperationException("Target is not a Listen parameter.");
                                    var priorName = obj.UserName;
                                    var priorIdx = obj.DependencyIndex;
                                    var priorA = obj.DependencyA;
                                    var priorB = obj.DependencyB;
                                    var priorC = obj.DependencyC;
                                    var priorD = obj.DependencyD;

                                    TryParseListenDependency(opItem, out var dep, out var hasSlot);
                                    var depPath = GetString(opItem, "path");
                                    var mutatesSlotPaths = !string.IsNullOrWhiteSpace(depPath);
                                    IDocumentObject? priorClone = null;
                                    if (mutatesSlotPaths)
                                    {
                                        var priorNode = GrasshopperIO.DataBase.Node.Create("obj", obj);
                                        var priorBytes = GrasshopperIO.IO.WriteNodeToByteArray(priorNode, "ListenPrior");
                                        var priorReader = GrasshopperIO.IO.ReadNodeFromByteArray(priorBytes, "ListenPrior");
                                        priorClone = priorReader.Storable<IDocumentObject>("obj")
                                            ?? throw new InvalidOperationException("Failed to snapshot Listen object for persistent undo.");
                                    }

                                    rollbacks.Add(() =>
                                    {
                                        obj.UserName = priorName;
                                        obj.DependencyIndex = priorIdx;
                                        obj.DependencyA = priorA;
                                        obj.DependencyB = priorB;
                                        obj.DependencyC = priorC;
                                        obj.DependencyD = priorD;
                                        obj.Expire();
                                    });

                                    var nameChanged = opItem.TryGetProperty("user_name", out _);
                                    if (nameChanged)
                                    {
                                        if (!mutatesSlotPaths)
                                        {
                                            al.Add(new RenameAction(obj));
                                        }
                                        obj.UserName = GetString(opItem, "user_name") ?? "";
                                    }

                                    if (mutatesSlotPaths)
                                    {
                                        var fullTarget = IoPath.GetFullPath(depPath!);
                                        var omitRel = GetBool(opItem, "omit_relative") ?? false;
                                        var origin = omitRel
                                            ? ""
                                            : (GetString(opItem, "origin_path") ?? (doc.File.HasPath ? doc.File.Path : ""));
                                        var paths = AbsRelPaths.FromAbsolute(fullTarget, origin);
                                        switch (dep)
                                        {
                                            case Listen.Dependency.FileA: obj.DependencyA = paths; break;
                                            case Listen.Dependency.FileB: obj.DependencyB = paths; break;
                                            case Listen.Dependency.FileC: obj.DependencyC = paths; break;
                                            case Listen.Dependency.FileD: obj.DependencyD = paths; break;
                                        }
                                        if (GetBool(opItem, "activate") ?? true)
                                        {
                                            obj.DependencyIndex = dep;
                                        }
                                        obj.Expire();
                                        al.Add(new ReplaceObjectAction(priorClone!, obj));
                                    }
                                    else
                                    {
                                        if (hasSlot)
                                        {
                                            al.Add(new PropertyAction(obj, nameof(Listen.DependencyIndex), Effects.ExpireSolution, false));
                                            obj.DependencyIndex = dep;
                                        }
                                        obj.Expire();
                                    }
                                    break;
                                }

                                case "configure_shout":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as Shout
                                        ?? throw new InvalidOperationException("Target is not a Shout parameter.");
                                    var priorName = obj.UserName;
                                    var priorStreamData = obj.StreamData;
                                    var priorStreamPath = obj.StreamPath;
                                    var priorStreamBackup = obj.StreamBackup;
                                    rollbacks.Add(() =>
                                    {
                                        obj.UserName = priorName;
                                        obj.StreamData = priorStreamData;
                                        obj.StreamPath = priorStreamPath;
                                        obj.StreamBackup = priorStreamBackup;
                                        obj.Expire();
                                    });

                                    if (opItem.TryGetProperty("user_name", out _))
                                    {
                                        var ra = new RenameAction(obj);
                                        al.Add(ra);
                                        obj.UserName = GetString(opItem, "user_name") ?? "";
                                    }

                                    var streamData = GetBool(opItem, "stream_data");
                                    if (streamData.HasValue)
                                    {
                                        al.Add(new PropertyAction(obj, nameof(Shout.StreamData), Effects.ExpireSolution | Effects.InvalidateSolution, false));
                                        obj.StreamData = streamData.Value;
                                    }

                                    if (opItem.TryGetProperty("stream_path", out var spEl) && spEl.ValueKind == JsonValueKind.String)
                                    {
                                        al.Add(new PropertyAction(obj, nameof(Shout.StreamPath), Effects.ExpireSolution | Effects.InvalidateSolution, false));
                                        obj.StreamPath = spEl.GetString() ?? "";
                                    }

                                    var streamBackup = GetBool(opItem, "stream_backup");
                                    if (streamBackup.HasValue)
                                    {
                                        al.Add(new PropertyAction(obj, nameof(Shout.StreamBackup), Effects.ExpireSolution | Effects.InvalidateSolution, false));
                                        obj.StreamBackup = streamBackup.Value;
                                    }

                                    obj.Expire();
                                    break;
                                }

                                default:
                                    ExecuteSlice2EditOp(doc, opItem, kind, createdByTemp, createdIds, rollbacks, al, preservedBindingDeltas);
                                    break;
                            }
                        }

                        if (opElements.Count > 0)
                        {
                            doc.Undo.Do(new VerbNoun("Rook", "EditBatch"), al);
                            undoRecordCommitted = true;
                            Interlocked.Exchange(ref editCommittedFlag, 1);
                        }
                        failedIdx = -1;
                        scopeMutated = opElements.Count > 0;
                    }
                    catch (Exception ex) when (!undoRecordCommitted)
                    {
                        failReason = ex.Message;
                        var rollbackOk = true;
                        for (var r = rollbacks.Count - 1; r >= 0; r--)
                        {
                            try
                            {
                                rollbacks[r]();
                            }
                            catch
                            {
                                rollbackOk = false;
                            }
                        }

                        var postFailFingerprint = CaptureGraphFingerprint(doc);
                        var rollbackVerified = rollbackOk && string.Equals(preFingerprint, postFailFingerprint, StringComparison.Ordinal);
                        scopeMutated = !rollbackVerified;
                        scopeExited = true;
                        var epochAfterFail = _runtime.ExitRookMutationScope(doc, scopeLease, mutated: scopeMutated);
                        return new EditMutationUiResult(
                            422,
                            rollbackVerified ? "edit_batch_aborted_rolled_back" : "edit_rollback_incomplete",
                            $"op[{failedIdx}] failed: {failReason}",
                            rollbackVerified ? "Fix the failing op parameters and retry." : "Inspect gh2_snapshot before continuing.",
                            scopeMutated,
                            false,
                            epochAfterFail,
                            createdIds,
                            failedIdx,
                            rollbackVerified);
                    }

                    // Post-commit bookkeeping runs outside the rollback catch so committed edits can never trigger graph rollbacks.
                    var lastNode = doc.Undo.FirstUndo;
                    var lastRecord = lastNode?.Record;
                    if (opElements.Count > 0 && lastNode != null && lastRecord != null)
                    {
                        var postBatchOrder = doc.Objects.Forwards.Select(o => o.InstanceId).ToList();
                        _runtime.RecordBatchCanvasOrders(doc, lastNode, preBatchOrder, postBatchOrder);
                        if (preservedBindingDeltas.Count > 0)
                        {
                            _runtime.RecordPreservedNullBindingDeltas(doc, lastNode, preservedBindingDeltas);
                        }
                    }
                    if (opElements.Count > 0)
                    {
                        SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                        RebuildBoundRhinoGuidIndexOnUiThread(doc);
                    }
                    var undoMerged = opElements.Count > 0 && _runtime.WasRecordMerged(doc, lastRecord);
                    scopeExited = true;
                    var newEpoch = _runtime.ExitRookMutationScope(doc, scopeLease, mutated: scopeMutated);
                    return new EditMutationUiResult(200, "", "", "", scopeMutated, undoMerged, newEpoch, createdIds, -1, true);
                    }
                    finally
                    {
                        if (!scopeExited)
                        {
                            scopeExited = true;
                            _runtime.ExitRookMutationScope(doc, scopeLease, mutated: undoRecordCommitted);
                        }
                    }
                },
                onLateComplete: (lateOutcome, lateEx) =>
                {
                    var committed = Volatile.Read(ref editCommittedFlag) == 1 || (lateOutcome != null && lateOutcome.Changed);
                    if (lateEx != null || lateOutcome == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", committed, message: lateEx?.Message ?? "Late UI edit dispatch failed.");
                    }
                    else if (lateOutcome.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", committed || lateOutcome.Changed, message: lateOutcome.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", committed, "late_ui_settled_unsolved",
                            "Late UI edit finished after HTTP timeout; inspect gh2_snapshot before solving.");
                    }
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

                if (mutationOutcome.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", mutationOutcome.Changed, message: mutationOutcome.ErrMsg);
                    return Gh2Responses.Error(
                        mutationOutcome.Status,
                        mutationOutcome.ErrCode,
                        mutationOutcome.ErrMsg,
                        mutationOutcome.Next,
                        changed: mutationOutcome.Changed,
                        operationId: opRecord.OperationId,
                        details: new
                        {
                            failedOpIndex = mutationOutcome.FailedIdx,
                            rollbackVerified = mutationOutcome.RollbackVerified,
                            epoch = mutationOutcome.Epoch,
                        });
                }

                editCommitted = Volatile.Read(ref editCommittedFlag) == 1 || mutationOutcome.Changed;

                if (!solve || targetDoc == null)
                {
                    _ops.Complete(opRecord!.OperationId, "completed", mutationOutcome.Changed, "not_requested");
                    return BuildBudgetedCommittedReceipt(
                        maxCapacityBytes,
                        fullData: new
                        {
                            docIdentity = parsedDocId.ToString("D"),
                            epoch = mutationOutcome.Epoch,
                            operationId = opRecord.OperationId,
                            changed = mutationOutcome.Changed,
                            createdObjectIds = mutationOutcome.CreatedIds,
                            undoMergedWithPrior = mutationOutcome.UndoMerged,
                            solveState = "not_requested",
                        },
                        compactDataFactory: () => new
                        {
                            docIdentity = parsedDocId.ToString("D"),
                            epoch = mutationOutcome.Epoch,
                            operationId = opRecord.OperationId,
                            changed = mutationOutcome.Changed,
                            createdObjectIdsOmitted = true,
                            createdCount = mutationOutcome.CreatedIds.Count,
                            undoMergedWithPrior = mutationOutcome.UndoMerged,
                            solveState = "not_requested",
                        });
                }

                var settlement = _runtime.ExecuteSolveAndWait(
                    targetDoc,
                    opRecord!,
                    editCommitted,
                    timeoutMs,
                    late => _ops.Complete(opRecord!.OperationId, "completed", editCommitted, late.SolveState, late.ErrorMessage),
                    expectedPreSolveEpoch: mutationOutcome.Epoch,
                    expectedRhinoSerial: expectedRhinoSerial,
                    validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                    deadline: deadline);
                if (settlement.BlockedStatus != 0)
                {
                    return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, editCommitted);
                }

                if (settlement.TimedOut)
                {
                    if (string.Equals(settlement.SolveState, "unsolved_deadline_exhausted", StringComparison.Ordinal))
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", editCommitted, "unsolved_deadline_exhausted", settlement.ErrorMessage);
                    }
                    else
                    {
                        _ops.MarkTimedOutCancelling(opRecord!.OperationId, editCommitted, settlement.ErrorMessage!);
                    }
                    return Gh2Responses.Error(
                        504,
                        "solve_timed_out",
                        settlement.ErrorMessage!,
                        "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                        changed: editCommitted,
                        operationId: opRecord.OperationId,
                        details: new { editCommitted, timedOut = true, solveState = settlement.SolveState, epoch = settlement.PostEpoch });
                }

                _ops.Complete(opRecord!.OperationId, "completed", editCommitted, settlement.SolveState, settlement.ErrorMessage);
                return BuildBudgetedCommittedReceipt(
                    maxCapacityBytes,
                    fullData: new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        epoch = settlement.PostEpoch,
                        postEpochObserved = settlement.PostEpoch.HasValue,
                        operationId = opRecord.OperationId,
                        changed = mutationOutcome.Changed,
                        createdObjectIds = mutationOutcome.CreatedIds,
                        undoMergedWithPrior = mutationOutcome.UndoMerged,
                        solveState = settlement.SolveState,
                        solutionId = settlement.SolutionId,
                        phase = settlement.Phase,
                        supersededBySolutionId = settlement.SupersededBySolutionId,
                        concurrentEditDuringSolve = settlement.ConcurrentEditDuringSolve,
                        errorMessage = settlement.ErrorMessage,
                    },
                    compactDataFactory: () => new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        epoch = settlement.PostEpoch,
                        postEpochObserved = settlement.PostEpoch.HasValue,
                        operationId = opRecord.OperationId,
                        changed = mutationOutcome.Changed,
                        createdObjectIdsOmitted = true,
                        createdCount = mutationOutcome.CreatedIds.Count,
                        undoMergedWithPrior = mutationOutcome.UndoMerged,
                        solveState = settlement.SolveState,
                        solutionId = settlement.SolutionId,
                        phase = settlement.Phase,
                        supersededBySolutionId = settlement.SupersededBySolutionId,
                        concurrentEditDuringSolve = settlement.ConcurrentEditDuringSolve,
                    });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, editCommitted || Volatile.Read(ref editCommittedFlag) == 1, uiEx);
            }
            catch (Exception ex)
            {
                var committed = editCommitted || Volatile.Read(ref editCommittedFlag) == 1;
                _ops.Complete(opRecord!.OperationId, "failed", committed, message: ex.Message);
                return Gh2Responses.Error(500, "edit_failed", ex.Message, "Call gh2_status and gh2_snapshot to inspect state.", changed: committed, operationId: opRecord.OperationId);
            }
        }

        private static bool TryResolveOverlayParamKey(
            Document doc,
            BatchWireOverlay overlay,
            HashSet<string> tempIds,
            string objIdOrTemp,
            JsonElement opItem,
            string selectorKey,
            bool isInput,
            out string objectKey,
            out string paramKey)
        {
            objectKey = "";
            paramKey = "";
            if (string.IsNullOrWhiteSpace(objIdOrTemp) || overlay.IsRemoved(objIdOrTemp))
            {
                return false;
            }

            if (tempIds.Contains(objIdOrTemp))
            {
                objectKey = objIdOrTemp;
                paramKey = BatchWireOverlay.TempParamKey(objIdOrTemp, NormalizeSelectorKey(opItem, selectorKey));
                return true;
            }

            try
            {
                var obj = doc.Objects.Find(ParseGuidOrEmpty(objIdOrTemp));
                if (obj == null) return false;
                var param = ResolveParam(doc, new Dictionary<string, IDocumentObject>(), objIdOrTemp, opItem, selectorKey, isInput);
                objectKey = BatchWireOverlay.ExistingObjectKey(obj.InstanceId);
                paramKey = BatchWireOverlay.ExistingParamKey(param.InstanceId);
                if (isInput)
                {
                    overlay.SeedExistingIncomingWires(
                        objectKey,
                        paramKey,
                        param.Inputs.Forwards.Select(g => BatchWireOverlay.ExistingParamKey(g)));
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private EditMutationUiResult? ValidateEffectiveListenPolicy(
            Document doc,
            SimListenState currentState,
            JsonElement opItem,
            Listen.Dependency dep,
            bool hasSlot,
            string? depPath,
            int opIdx,
            long curEpoch,
            out SimListenState updatedState)
        {
            var nextIdx = currentState.Index;
            var nextA = currentState.A;
            var nextB = currentState.B;
            var nextC = currentState.C;
            var nextD = currentState.D;

            if (!string.IsNullOrWhiteSpace(depPath))
            {
                var fullTarget = IoPath.GetFullPath(depPath);
                var omitRel = GetBool(opItem, "omit_relative") ?? false;
                var origin = omitRel
                    ? ""
                    : (GetString(opItem, "origin_path") ?? (doc.File.HasPath ? doc.File.Path : ""));
                var paths = AbsRelPaths.FromAbsolute(fullTarget, origin);
                switch (dep)
                {
                    case Listen.Dependency.FileA: nextA = paths; break;
                    case Listen.Dependency.FileB: nextB = paths; break;
                    case Listen.Dependency.FileC: nextC = paths; break;
                    case Listen.Dependency.FileD: nextD = paths; break;
                }
                if (GetBool(opItem, "activate") ?? true)
                {
                    nextIdx = dep;
                }
            }
            else if (hasSlot)
            {
                nextIdx = dep;
            }

            updatedState = new SimListenState(nextIdx, nextA, nextB, nextC, nextD);
            var err = ValidateListenStateAgainstPolicy(
                doc,
                updatedState,
                explicitFallbackTarget: !string.IsNullOrWhiteSpace(depPath) ? IoPath.GetFullPath(depPath) : null,
                opIdx);
            if (err != null)
            {
                return new EditMutationUiResult(err.Value.Status, err.Value.Code, err.Value.Message, err.Value.NextAction,
                    false, false, curEpoch, new Dictionary<string, string>(), opIdx, true);
            }

            return null;
        }

        private (int Status, string Code, string Message, string NextAction)? ValidateListenStateAgainstPolicy(
            Document doc,
            SimListenState state,
            string? explicitFallbackTarget,
            int opIdx)
        {
            AbsRelPaths? activePaths = state.Index switch
            {
                Listen.Dependency.FileA => state.A,
                Listen.Dependency.FileB => state.B,
                Listen.Dependency.FileC => state.C,
                Listen.Dependency.FileD => state.D,
                _ => null,
            };

            if (activePaths == null)
            {
                return null;
            }

            var consumerDir = doc.File.HasPath && !string.IsNullOrWhiteSpace(doc.File.Path)
                ? IoPath.GetDirectoryName(doc.File.Path)
                : null;
            var realCtx = !string.IsNullOrWhiteSpace(consumerDir)
                ? PredictionContext.File(consumerDir)
                : PredictionContext.NoPath;
            var slot = new ListenSlot(ToStoredPath(activePaths.HasAbsolute ? activePaths.Absolute : null), ToStoredPath(activePaths.HasRelative ? activePaths.Relative : null));
            var pred = ProviderPrediction.Predict(slot, realCtx, IoFile.Exists);
            var effectiveTarget = pred.Candidate;
            if (string.IsNullOrWhiteSpace(effectiveTarget) && !string.IsNullOrWhiteSpace(explicitFallbackTarget))
            {
                effectiveTarget = explicitFallbackTarget;
            }

            if (string.IsNullOrWhiteSpace(effectiveTarget))
            {
                return null;
            }

            var prefix = opIdx >= 0 ? $"op[{opIdx}] configure_listen" : "Solve Listen target";
            var pathCheck = _policy.CheckPathAgainstPolicy(effectiveTarget, forWrite: false);
            if (!pathCheck.Allowed)
            {
                return (403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                    pathCheck.Message ?? $"{prefix} effective provider '{effectiveTarget}' denied by policy.",
                    "Choose a provider within configured trusted roots.");
            }

            var targetExt = IoPath.GetExtension(effectiveTarget);
            if (string.Equals(targetExt, ".gh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(targetExt, ".ghx", StringComparison.OrdinalIgnoreCase))
            {
                return (400, "unsupported_format_use_gh1",
                    $"{prefix} effective provider '{effectiveTarget}' uses legacy GH1 format (.gh/.ghx).",
                    "Convert the dependency to .ghz before configuring Listen in GH2.");
            }

            if (IoFile.Exists(effectiveTarget) &&
                string.Equals(targetExt, ".ghz", StringComparison.OrdinalIgnoreCase))
            {
                var archiveCheck = _policy.InspectArchiveForOpen(
                    effectiveTarget,
                    _runtime.GetLoadedPluginsSnapshot(),
                    _runtime.ResolveCatalogueMetadata,
                    _runtime.IsKnownCatalogId,
                    typeof(Document).Assembly.GetName().Version?.ToString());
                if (!archiveCheck.Allowed)
                {
                    var isBoundaryErr = archiveCheck.ErrorCode is "path_outside_trusted_roots" or "trusted_roots_malformed" or "trusted_roots_empty";
                    return (isBoundaryErr ? 403 : 400,
                        archiveCheck.ErrorCode ?? "open_refused",
                        archiveCheck.Message ?? $"{prefix} provider failed archive policy check.",
                        archiveCheck.NextAction ?? "Verify provider archive and trusted roots.");
                }
            }

            return null;
        }

    }
}
