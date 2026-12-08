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
        private Gh2Result HandleSnapshot(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            var includeWires = GetBool(req, "include_wires") ?? true;
            var includeLayout = GetBool(req, "include_layout") ?? false;
            var wireOffset = Math.Max(0, GetInt(req, "wire_offset") ?? 0);
            var wiresOnly = GetBool(req, "wires_only") ?? false;
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var snapData = _runtime.RunOnUiThread(() =>
            {
                if (expectedRhinoSerial.HasValue)
                {
                    var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                    if (actualSerial != expectedRhinoSerial.Value)
                    {
                        return new SnapshotUiResult(409, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                            "", 0L, false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>());
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new SnapshotUiResult(404, errCode!, errMsg!, "Open or create a GH2 document via gh2_document.",
                        "", 0L, false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>());
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var items = new List<object>();

                foreach (var obj in doc.Objects.Forwards)
                {
                    double? sliderMin = null, sliderMax = null, sliderVal = null;
                    if (obj is NumberSliderObject slider)
                    {
                        var lim = slider.InternalSlider.Limits;
                        sliderMin = lim.HasLowerLimit ? (double)lim.Lower : null;
                        sliderMax = lim.HasUpperLimit ? (double)lim.Upper : null;
                        sliderVal = (double)slider.InternalSlider.Values.Average;
                    }

                    IReadOnlyList<object>? inParams = null;
                    IReadOnlyList<object>? outParams = null;
                    if (obj is Component comp)
                    {
                        inParams = comp.Parameters.Inputs
                            .Select((p, idx) => (object)new
                            {
                                index = idx,
                                paramId = p.InstanceId.ToString("D"),
                                userName = p.UserName,
                                name = p.Nomen.Name,
                                access = p.Access.ToString(),
                                phase = p.Phase.ToString(),
                            })
                            .ToList();
                        outParams = comp.Parameters.Outputs
                            .Select((p, idx) => (object)new
                            {
                                index = idx,
                                paramId = p.InstanceId.ToString("D"),
                                userName = p.UserName,
                                name = p.Nomen.Name,
                                access = p.Access.ToString(),
                                phase = p.Phase.ToString(),
                            })
                            .ToList();
                    }

                    object? listenInfo = null;
                    if (obj is Listen listenObj)
                    {
                        listenInfo = new
                        {
                            userName = listenObj.UserName,
                            shoutId = listenObj.ShoutId == Guid.Empty ? null : listenObj.ShoutId.ToString("D"),
                            dependencyIndex = listenObj.DependencyIndex.ToString(),
                            currentDependency = SerializeAbsRelPaths(listenObj.CurrentDependency),
                            slots = new
                            {
                                A = SerializeAbsRelPaths(listenObj.DependencyA),
                                B = SerializeAbsRelPaths(listenObj.DependencyB),
                                C = SerializeAbsRelPaths(listenObj.DependencyC),
                                D = SerializeAbsRelPaths(listenObj.DependencyD),
                            },
                        };
                    }

                    object? shoutInfo = null;
                    if (obj is Shout shoutObj)
                    {
                        shoutInfo = new
                        {
                            userName = shoutObj.UserName,
                            streamData = shoutObj.StreamData,
                            streamPath = shoutObj.StreamPath,
                            streamBackup = shoutObj.StreamBackup,
                            clusterOutput = shoutObj.ClusterOutput,
                        };
                    }

                    var proxy = ObjectProxies.FindByType(obj.GetType());
                    items.Add(new
                    {
                        instanceId = obj.InstanceId.ToString("D"),
                        ioId = proxy?.Id.ToString("D"),
                        typeName = obj.GetType().FullName,
                        userName = obj.UserName,
                        nomenName = obj.Nomen.Name,
                        displayName = obj.DisplayName,
                        phase = obj.Phase.ToString(),
                        enabled = obj.Activity == ObjectActivity.Enabled,
                        pivot = includeLayout ? new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y } : null,
                        slider = sliderVal.HasValue ? new { value = sliderVal, min = sliderMin, max = sliderMax } : null,
                        listen = listenInfo,
                        shout = shoutInfo,
                        inputs = inParams,
                        outputs = outParams,
                    });
                }

                var wires = includeWires
                    ? doc.Objects.AllWires.Select(w => (object)new { sourceParamId = w.Source.ToString("D"), targetParamId = w.Target.ToString("D") }).ToList()
                    : new List<object>();

                return new SnapshotUiResult(
                    200, "", "", "",
                    doc.Identity.ToString("D"),
                    rec.Epoch,
                    doc.Modified,
                    doc.Modifications,
                    doc.Hash.ToString("D"),
                    doc.File.HasPath ? doc.File.Path : null,
                    rec.LastKnownCustodyMode,
                    doc.Undo.CentralUndoSequence.Count(),
                    Gh2RuntimeService.FormatUndoRecordName(doc.Undo.FirstUndo?.Record),
                    Gh2RuntimeService.FormatUndoRecordName(doc.Undo.FirstRedo?.Record),
                    items,
                    wires);
            });

            if (snapData.Status != 200)
            {
                return Gh2Responses.Error(snapData.Status, snapData.ErrCode, snapData.ErrMsg, snapData.NextAction);
            }

            var versionKey = $"{snapData.DocId}:{snapData.Epoch}";
            var filterHash = Gh2Json.ComputeSha256Hex($"wires={includeWires}|layout={includeLayout}|woff={wireOffset}|wo={wiresOnly}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "snapshot", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_snapshot without cursor.");
            }

            if (wireOffset > snapData.Wires.Count)
            {
                return Gh2Responses.Error(409, "stale_cursor", $"wire_offset {wireOffset} exceeds totalWires {snapData.Wires.Count}.", "Retry gh2_snapshot with wire_offset=0.");
            }

            var skipObjects = wiresOnly || wireOffset > 0;
            var sendWiresOnPage = includeWires && (skipObjects || token!.Offset == 0);
            var wireCandidates = sendWiresOnPage
                ? snapData.Wires.Skip(wireOffset).ToList()
                : new List<object>();

            List<object> fittedObjects;
            int remainingObjs;
            string? nextCur;
            Gh2Result? objResult = null;

            if (skipObjects)
            {
                fittedObjects = new List<object>();
                remainingObjs = 0;
                nextCur = null;
            }
            else
            {
                objResult = Gh2Responses.BuildPagedEnvelope(
                    maxBytes,
                    snapData.Items,
                    token!.Offset,
                    hostGen,
                    "snapshot",
                    versionKey,
                    filterHash,
                    (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                    {
                        ["docIdentity"] = snapData.DocId,
                        ["epoch"] = snapData.Epoch,
                        ["modified"] = snapData.Mod,
                        ["modifications"] = snapData.Mods,
                        ["hash"] = snapData.Hash,
                        ["filePath"] = snapData.FilePath,
                        ["custodyMode"] = snapData.CustodyMode,
                        ["undoDepth"] = snapData.UndoDepth,
                        ["firstUndoName"] = snapData.FirstUndo,
                        ["firstRedoName"] = snapData.FirstRedo,
                        ["totalObjects"] = snapData.Items.Count,
                        ["returnedCount"] = count,
                        ["unlistedCount"] = remaining,
                        ["unlistedByReason"] = remaining > 0 || (sendWiresOnPage && wireCandidates.Count > 0)
                            ? new { byte_budget = remaining, wires_byte_budget = sendWiresOnPage ? wireCandidates.Count : 0 }
                            : null,
                        ["nextCursor"] = nextCursor,
                        ["totalWires"] = snapData.Wires.Count,
                        ["returnedWiresCount"] = 0,
                        ["wiresUnlistedCount"] = sendWiresOnPage ? wireCandidates.Count : 0,
                        ["nextWireOffset"] = (int?)null,
                        ["wiresRequiresWiresOnly"] = sendWiresOnPage && wireCandidates.Count > 0 ? (bool?)true : null,
                        ["serializedUtf8Bytes"] = utf8Bytes,
                        ["objects"] = page,
                        ["wires"] = sendWiresOnPage ? Array.Empty<object>() : null,
                    });

                if (objResult.StatusCode != 200 || !sendWiresOnPage || wireCandidates.Count == 0)
                {
                    return objResult;
                }

                using var baseDoc = JsonDocument.Parse(objResult.ResponseJson);
                var dataEl = baseDoc.RootElement.GetProperty("data");
                fittedObjects = JsonSerializer.Deserialize<List<object>>(dataEl.GetProperty("objects").GetRawText()) ?? new List<object>();
                remainingObjs = dataEl.GetProperty("unlistedCount").GetInt32();
                nextCur = dataEl.TryGetProperty("nextCursor", out var ncEl) && ncEl.ValueKind == JsonValueKind.String ? ncEl.GetString() : null;
            }

            var fittedWires = new List<object>();
            string? bestJson = null;

            string SerializeSnapWithWires(IReadOnlyList<object> wList, int? nextWOff, int wUnlisted, bool reqWiresOnly)
            {
                Dictionary<string, object?> BuildDict(int byteCount) => new()
                {
                    ["docIdentity"] = snapData.DocId,
                    ["epoch"] = snapData.Epoch,
                    ["modified"] = snapData.Mod,
                    ["modifications"] = snapData.Mods,
                    ["hash"] = snapData.Hash,
                    ["filePath"] = snapData.FilePath,
                    ["custodyMode"] = snapData.CustodyMode,
                    ["undoDepth"] = snapData.UndoDepth,
                    ["firstUndoName"] = snapData.FirstUndo,
                    ["firstRedoName"] = snapData.FirstRedo,
                    ["totalObjects"] = snapData.Items.Count,
                    ["returnedCount"] = fittedObjects.Count,
                    ["unlistedCount"] = remainingObjs,
                    ["unlistedByReason"] = remainingObjs > 0 || wUnlisted > 0
                        ? new { byte_budget = remainingObjs, wires_byte_budget = wUnlisted }
                        : null,
                    ["nextCursor"] = nextCur,
                    ["totalWires"] = snapData.Wires.Count,
                    ["returnedWiresCount"] = wList.Count,
                    ["wiresUnlistedCount"] = wUnlisted,
                    ["nextWireOffset"] = nextWOff,
                    ["wiresRequiresWiresOnly"] = reqWiresOnly ? (bool?)true : null,
                    ["serializedUtf8Bytes"] = byteCount,
                    ["objects"] = fittedObjects,
                    ["wires"] = wList,
                };

                var p1 = Gh2Json.Serialize(new { success = true, data = BuildDict(0) });
                var l1 = Gh2Json.Utf8ByteCount(p1);
                var p2 = Gh2Json.Serialize(new { success = true, data = BuildDict(l1) });
                var l2 = Gh2Json.Utf8ByteCount(p2);
                return l2 == l1 ? p2 : Gh2Json.Serialize(new { success = true, data = BuildDict(l2) });
            }

            for (var wi = 0; wi < wireCandidates.Count; wi++)
            {
                fittedWires.Add(wireCandidates[wi]);
                var nextOffCandidate = wi + 1 < wireCandidates.Count ? wireOffset + wi + 1 : (int?)null;
                var unlistedCandidate = wireCandidates.Count - (wi + 1);
                var candJson = SerializeSnapWithWires(fittedWires, nextOffCandidate, unlistedCandidate, reqWiresOnly: false);
                if (Gh2Json.Utf8ByteCount(candJson) > maxBytes)
                {
                    fittedWires.RemoveAt(fittedWires.Count - 1);
                    break;
                }
                bestJson = candJson;
            }

            if (bestJson == null)
            {
                if (wireCandidates.Count > 0 && fittedObjects.Count == 0)
                {
                    return Gh2Responses.Error(
                        413,
                        "response_item_exceeds_byte_budget",
                        $"Wire item at offset {wireOffset} exceeds response budget max_bytes={maxBytes}.",
                        "Increase max_bytes up to 900000 and retry.");
                }

                // Never emit nextWireOffset == wireOffset (would cause an infinite paging loop).
                // Only return the updated zero-wire envelope if it strictly respects maxBytes; otherwise return objResult.
                var needWiresOnly = !skipObjects && wireCandidates.Count > 0;
                var zeroWireCand = SerializeSnapWithWires(Array.Empty<object>(), null, wireCandidates.Count, reqWiresOnly: needWiresOnly);
                if (Gh2Json.Utf8ByteCount(zeroWireCand) <= maxBytes)
                {
                    return new Gh2Result(200, zeroWireCand);
                }
                if (objResult != null)
                {
                    return objResult;
                }
                return Gh2Responses.Error(
                    413,
                    "response_item_exceeds_byte_budget",
                    $"Snapshot envelope exceeds response budget max_bytes={maxBytes}.",
                    "Increase max_bytes up to 900000 and retry.");
            }

            return new Gh2Result(200, bestJson);
        }

        private Gh2Result HandleInspectOutput(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var objectIdStr = GetString(req, "object_id");
            if (string.IsNullOrWhiteSpace(objectIdStr) || !Guid.TryParse(objectIdStr, out var objectGuid))
            {
                return Gh2Responses.Error(400, "invalid_object_id", "A valid GUID 'object_id' is required.", "Get object instanceId from gh2_snapshot.");
            }

            var docIdStr = GetString(req, "doc_identity");
            var selectorEl = req.TryGetProperty("param_name_or_index", out var pEl) ? pEl : default;
            var selectorStr = selectorEl.ValueKind == JsonValueKind.String
                ? selectorEl.GetString()
                : (selectorEl.ValueKind == JsonValueKind.Number ? selectorEl.GetInt32().ToString(CultureInfo.InvariantCulture) : null);
            var maxItemsPerTwig = Math.Clamp(GetInt(req, "max_items_per_twig") ?? 100, 1, 2000);
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var inspectData = _runtime.RunOnUiThread(() =>
            {
                if (expectedRhinoSerial.HasValue)
                {
                    var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                    if (actualSerial != expectedRhinoSerial.Value)
                    {
                        return new InspectOutputUiResult(409, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                            "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new InspectOutputUiResult(404, errCode!, errMsg!, "Open a GH2 document.",
                        "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var obj = doc.Objects.Find(objectGuid);
                if (obj == null)
                {
                    return new InspectOutputUiResult(404, "object_not_found", $"Object '{objectGuid:D}' was not found in document '{doc.Identity:D}'.",
                        "Call gh2_snapshot to list current object IDs.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                }

                Component? ownerComp = null;
                IParameter? targetParam = null;
                if (obj is IParameter directParam)
                {
                    targetParam = directParam;
                }
                else if (obj is Component comp)
                {
                    ownerComp = comp;
                    var outputs = comp.Parameters.Outputs.ToList();
                    if (outputs.Count == 0)
                    {
                        return new InspectOutputUiResult(400, "component_has_no_outputs", $"Component '{obj.UserName}' has zero output parameters.",
                            "Inspect another component or parameter.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                    }

                    if (string.IsNullOrWhiteSpace(selectorStr))
                    {
                        targetParam = outputs.Count == 2 && outputs[0].GetType().Name.Contains("Console", StringComparison.OrdinalIgnoreCase)
                            ? outputs[1]
                            : outputs[0];
                    }
                    else if (int.TryParse(selectorStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                    {
                        if (idx < 0 || idx >= outputs.Count)
                        {
                            return new InspectOutputUiResult(400, "parameter_index_out_of_range",
                                $"Output index {idx} out of range [0..{outputs.Count - 1}].",
                                "Use a valid param_name_or_index.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                        }
                        targetParam = outputs[idx];
                    }
                    else if (Guid.TryParse(selectorStr, out var pGuid))
                    {
                        targetParam = outputs.FirstOrDefault(p => p.InstanceId == pGuid);
                        if (targetParam == null)
                        {
                            return new InspectOutputUiResult(404, "parameter_not_found", $"Output parameter GUID '{pGuid:D}' not found on component.",
                                "Use gh2_snapshot to check output paramIds.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                        }
                    }
                    else
                    {
                        var matches = outputs
                            .Select((p, i) => (Param: p, Index: i))
                            .Where(x => string.Equals(x.Param.UserName, selectorStr, StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(x.Param.Nomen.Name, selectorStr, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (matches.Count == 0)
                        {
                            return new InspectOutputUiResult(404, "parameter_not_found", $"Output '{selectorStr}' not found.",
                                "Pass an exact output name, GUID, or 0-based index.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                        }
                        if (matches.Count > 1)
                        {
                            var matchList = matches.Select(m => new { index = m.Index, paramId = m.Param.InstanceId.ToString("D"), userName = m.Param.UserName }).ToList();
                            return new InspectOutputUiResult(400, "ambiguous_parameter_selector",
                                $"Multiple outputs match '{selectorStr}'. Pass an explicit numeric index or paramId.",
                                "Retry with param_name_or_index set to one of the returned indices.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), matchList);
                        }
                        targetParam = matches[0].Param;
                    }
                }
                else
                {
                    return new InspectOutputUiResult(400, "object_not_inspectable", $"Object '{obj.GetType().Name}' does not expose parameters.",
                        "Select a component or standalone parameter.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<object>(), null);
                }

                var st = targetParam.State;
                var phaseStr = st?.Phase.ToString() ?? targetParam.Phase.ToString();
                var data = st?.Data;
                var msgs = ExtractMessages(data, targetParam, ownerComp, out var ownerFaulted, out var ownerPhase);
                var stale = st == null || st.Phase != Phase.Completed || ownerFaulted;
                var tree = data?.Tree();

                string stateKind;
                var twigs = new List<object>();

                if (ownerFaulted)
                {
                    stateKind = (data == null || tree == null || tree.LeafCount == 0)
                        ? "faulted_missing_data"
                        : "faulted_retained_values";
                }
                else if (st == null || (data == null && st.Phase is Phase.Irrelevant or Phase.Expired or Phase.Computing))
                {
                    stateKind = "unavailable_unsolved";
                }
                else if (data == null)
                {
                    stateKind = "missing_data";
                }
                else if (tree == null)
                {
                    stateKind = data.Messages.Count > 0 ? "missing_data" : "unreadable";
                }
                else if (tree.PathCount == 0 || tree.LeafCount == 0)
                {
                    stateKind = "empty_tree";
                }
                else if (tree.ItemCount == 0 && tree.NullCount > 0)
                {
                    stateKind = "null_items";
                }
                else
                {
                    stateKind = "values";
                }

                if (tree != null)
                {
                    var paths = tree.Paths;
                    for (var ti = 0; ti < tree.PathCount; ti++)
                    {
                        var pathLabel = paths[ti].ToString();
                        var twig = tree.Twigs[ti];
                        var itemCount = twig.LeafCount;
                        var cap = Math.Min(itemCount, maxItemsPerTwig);
                        var serializedItems = new List<object?>();
                        for (var ii = 0; ii < cap; ii++)
                        {
                            serializedItems.Add(FormatDataItem(twig.ItemAt(ii)));
                        }

                        twigs.Add(new
                        {
                            path = pathLabel,
                            totalItems = itemCount,
                            nullCount = twig.NullCount,
                            omittedItems = itemCount - cap,
                            items = serializedItems,
                        });
                    }
                }

                return new InspectOutputUiResult(200, "", "", "", doc.Identity.ToString("D"), rec.Epoch, rec.SolveGeneration,
                    targetParam.InstanceId.ToString("D"), targetParam.UserName ?? targetParam.Nomen.Name,
                    phaseStr, stale, stateKind, ownerFaulted, ownerPhase, msgs, twigs, null);
            });

            if (inspectData.Status != 200)
            {
                return Gh2Responses.Error(
                    inspectData.Status,
                    inspectData.ErrCode,
                    inspectData.ErrMsg,
                    inspectData.Next,
                    details: inspectData.AmbiguousMatches);
            }

            var versionKey = $"{inspectData.DocId}:{inspectData.Epoch}:s{inspectData.SolveGen}:{inspectData.ParamId}";
            var filterHash = Gh2Json.ComputeSha256Hex($"obj={objectGuid:D}|p={inspectData.ParamId}|cap={maxItemsPerTwig}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "inspect_output", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_inspect_output without cursor.");
            }

            Gh2Result RunPagedInspect(IReadOnlyList<object> pageMsgs, int omittedMsgs) => Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                inspectData.Twigs,
                token!.Offset,
                hostGen,
                "inspect_output",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = inspectData.DocId,
                    ["epoch"] = inspectData.Epoch,
                    ["solveGeneration"] = inspectData.SolveGen,
                    ["objectId"] = objectGuid.ToString("D"),
                    ["paramId"] = inspectData.ParamId,
                    ["paramName"] = inspectData.ParamName,
                    ["phase"] = inspectData.Phase,
                    ["stale"] = inspectData.Stale,
                    ["stateKind"] = inspectData.StateKind,
                    ["componentFaulted"] = inspectData.ComponentFaulted,
                    ["componentPhase"] = inspectData.ComponentPhase,
                    ["messages"] = token.Offset == 0 ? pageMsgs : null,
                    ["messagesOmittedCount"] = token.Offset == 0 && omittedMsgs > 0 ? omittedMsgs : (int?)null,
                    ["totalTwigs"] = inspectData.Twigs.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                });

            var resInspect = RunPagedInspect(inspectData.Messages, 0);
            if (resInspect.StatusCode == 413 && token!.Offset == 0 && inspectData.Messages.Count > 0)
            {
                var cap = Math.Max(1, inspectData.Messages.Count / 2);
                while (cap >= 0)
                {
                    var subset = cap == 0 ? new List<object>() : inspectData.Messages.Take(cap).ToList();
                    var omitted = inspectData.Messages.Count - subset.Count;
                    var attempt = RunPagedInspect(subset, omitted);
                    if (attempt.StatusCode == 200 || cap == 0)
                    {
                        return attempt;
                    }
                    cap = cap == 1 ? 0 : cap / 2;
                }
            }
            return resInspect;
        }

        private Gh2Result HandleErrors(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            var severity = (GetString(req, "severity") ?? "all").Trim().ToLowerInvariant();
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var errorsResult = _runtime.RunOnUiThread(() =>
            {
                if (expectedRhinoSerial.HasValue)
                {
                    var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                    if (actualSerial != expectedRhinoSerial.Value)
                    {
                        return new ErrorsUiResult(false, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "", 0L, 0L, new List<object>());
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new ErrorsUiResult(false, errCode!, errMsg!, "", 0L, 0L, new List<object>());
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var items = new List<object>();

                void AddMsgsForObject(IDocumentObject target, string scope, string? parentId)
                {
                    var st = target.State;
                    if (st?.FaultException != null && (severity == "all" || severity == "error"))
                    {
                        items.Add(new
                        {
                            objectId = target.InstanceId.ToString("D"),
                            parentObjectId = parentId,
                            userName = target.UserName ?? target.Nomen.Name,
                            scope,
                            level = "Error",
                            text = st.FaultException.GetBaseException().Message,
                            info = st.FaultException.GetType().FullName,
                        });
                    }

                    var msgs = st?.Data?.Messages;
                    if (msgs != null)
                    {
                        for (var mi = 0; mi < msgs.Count; mi++)
                        {
                            var m = msgs[mi];
                            var lvl = m.Level.ToString();
                            if (severity != "all" && !string.Equals(lvl, severity, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            items.Add(new
                            {
                                objectId = target.InstanceId.ToString("D"),
                                parentObjectId = parentId,
                                userName = target.UserName ?? target.Nomen.Name,
                                scope,
                                level = lvl,
                                text = m.Text,
                                info = m.Info,
                            });
                        }
                    }
                }

                foreach (var obj in doc.Objects.Forwards)
                {
                    AddMsgsForObject(obj, "object", null);
                    if (obj is Component comp)
                    {
                        var pid = obj.InstanceId.ToString("D");
                        foreach (var inp in comp.Parameters.Inputs) AddMsgsForObject(inp, "input_param", pid);
                        foreach (var outp in comp.Parameters.Outputs) AddMsgsForObject(outp, "output_param", pid);
                    }
                }

                return new ErrorsUiResult(true, "", "", doc.Identity.ToString("D"), rec.Epoch, rec.SolveGeneration, items);
            });

            if (!errorsResult.Ok)
            {
                var status = errorsResult.ErrCode == "rhino_doc_serial_mismatch" ? 409 : 404;
                var next = errorsResult.ErrCode == "rhino_doc_serial_mismatch"
                    ? "Refresh rhino_sessions / gh2_status and rebind before retrying."
                    : "Open a GH2 document first.";
                return Gh2Responses.Error(status, errorsResult.ErrCode, errorsResult.ErrMsg, next);
            }

            var versionKey = $"{errorsResult.DocId}:{errorsResult.Epoch}:s{errorsResult.SolveGen}";
            var filterHash = Gh2Json.ComputeSha256Hex($"sev={severity}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "errors", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_errors without cursor.");
            }

            return Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                errorsResult.Items,
                token!.Offset,
                hostGen,
                "errors",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = errorsResult.DocId,
                    ["epoch"] = errorsResult.Epoch,
                    ["severity"] = severity,
                    ["totalMatching"] = errorsResult.Items.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["errors"] = page,
                });
        }

    }
}
