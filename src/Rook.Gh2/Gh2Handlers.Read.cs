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
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.SpecialObjects;
using Grasshopper2.UI;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino;
using Rhino.Geometry;
using Rook.Gh2.Support;
using EtoPointF = Eto.Drawing.PointF;
using GhColour = Grasshopper2.Types.Colour.Colour;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;
using SysAction = System.Action;
using SysText = System.Text;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private Gh2Result HandleSnapshot(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            var includeWires = GetBool(req, "include_wires") ?? true;
            var includeLayout = GetBool(req, "include_layout") ?? false;
            var includeScriptSource = GetBool(req, "include_script_source") ?? false;
            var wireOffset = Math.Max(0, GetInt(req, "wire_offset") ?? 0);
            var wiresOnly = GetBool(req, "wires_only") ?? false;
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            if (!Gh2EditValueParsers.TryParseClusterPath(req, out var clusterPathGuids, out var cpErrCode, out var cpErrMsg))
            {
                return Gh2Responses.Error(400, cpErrCode!, cpErrMsg!, "Pass either 'cluster_id' OR 'cluster_path' (<= 8 unique cluster GUIDs).");
            }
            var clusterPathKey = Gh2EditValueParsers.FormatClusterPathKey(clusterPathGuids);

            HashSet<Guid>? objectIdFilter = null;
            var canonicalOids = "";
            if (req.TryGetProperty("object_ids", out var oidsEl) && oidsEl.ValueKind != JsonValueKind.Null)
            {
                if (oidsEl.ValueKind != JsonValueKind.Array)
                {
                    return Gh2Responses.Error(400, "invalid_object_ids", "'object_ids' must be an array of GUID strings.", "Pass object_ids as GUID strings or omit it.");
                }
                objectIdFilter = new HashSet<Guid>();
                foreach (var oidEl in oidsEl.EnumerateArray())
                {
                    if (oidEl.ValueKind != JsonValueKind.String || !Guid.TryParse(oidEl.GetString(), out var og))
                    {
                        return Gh2Responses.Error(400, "invalid_object_ids", "Every entry in 'object_ids' must be a valid GUID string.", "Check instanceId values in gh2_snapshot.");
                    }
                    objectIdFilter.Add(og);
                }
                canonicalOids = string.Join(",", objectIdFilter.OrderBy(g => g).Select(g => g.ToString("D")));
            }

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
                            "", 0L, false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>(), new List<object>());
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new SnapshotUiResult(404, errCode!, errMsg!, "Open or create a GH2 document via gh2_document.",
                        "", 0L, false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>(), new List<object>());
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                if (!TryResolveClusterTargetOnUiThread(
                    doc,
                    clusterPathGuids,
                    out var targetDoc,
                    out var resolvedClusterPath,
                    out var innerRevToken,
                    out var clStatus,
                    out var clErrCode,
                    out var clErrMsg,
                    out var clNextAction))
                {
                    return new SnapshotUiResult(clStatus, clErrCode!, clErrMsg!, clNextAction!,
                        "", 0L, false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>(), new List<object>());
                }

                var items = new List<object>();
                var groups = new List<object>();

                foreach (var obj in targetDoc!.Objects.Forwards)
                {
                    if (objectIdFilter != null && !objectIdFilter.Contains(obj.InstanceId))
                    {
                        continue;
                    }

                    if (obj is GroupObject grp)
                    {
                        groups.Add(new
                        {
                            groupId = grp.InstanceId.ToString("D"),
                            instanceId = grp.InstanceId.ToString("D"),
                            name = grp.UserName,
                            userName = grp.UserName,
                            colour = grp.GroupColour.ToString(),
                            memberIds = grp.ContentIds.Select(id => id.ToString("D")).ToList(),
                        });
                    }

                    double? sliderMin = null, sliderMax = null, sliderVal = null;
                    int? sliderDecimals = null;
                    if (obj is NumberSliderObject slider)
                    {
                        var lim = slider.InternalSlider.Limits;
                        sliderMin = lim.HasLowerLimit ? (double)lim.Lower : null;
                        sliderMax = lim.HasUpperLimit ? (double)lim.Upper : null;
                        sliderVal = (double)slider.InternalSlider.Values.Average;
                        sliderDecimals = lim.Decimals;
                    }

                    IReadOnlyList<object>? inParams = null;
                    IReadOnlyList<object>? outParams = null;
                    if (obj is Component comp)
                    {
                        inParams = comp.Parameters.Inputs
                            .Select((p, idx) => SerializeSnapshotParam(p, idx, includeRefs: true, doc.Identity))
                            .ToList();
                        outParams = comp.Parameters.Outputs
                            .Select((p, idx) => SerializeSnapshotParam(p, idx, includeRefs: false, doc.Identity))
                            .ToList();
                    }

                    var directAp = obj as AbstractParameter;
                    var directMods = directAp != null ? SerializeParameterModifiers(directAp) : null;
                    var directPersistent = directAp != null && obj is not DataPanelObject and not ToggleObject and not ColourSwatchObject and not ValueListObject and not NumberSliderObject
                        ? SerializePersistentDataSummary(directAp.PersistentDataWeak)
                        : null;
                    var directRefs = directAp != null ? ExtractRhinoReferencesSummary(directAp.PersistentDataWeak, doc.Identity, directAp.InstanceId) : null;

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
                    var inputState = ExtractSnapshotInputState(obj);
                    var scriptSource = includeScriptSource ? ExtractScriptSource(obj, maxBytes) : null;

                    items.Add(new
                    {
                        instanceId = obj.InstanceId.ToString("D"),
                        ioId = proxy?.Id.ToString("D"),
                        pluginId = proxy?.Plugin?.Id.ToString("D"),
                        pluginVersion = proxy?.Plugin?.Version?.ToString(),
                        typeName = obj.GetType().FullName,
                        userName = obj.UserName,
                        nomenName = obj.Nomen.Name,
                        displayName = obj.DisplayName,
                        innerDocIdentity = obj is Cluster clusterItem && clusterItem.InnerDocument != null
                            ? clusterItem.InnerDocument.Identity.ToString("D")
                            : null,
                        phase = obj.Phase.ToString(),
                        enabled = obj.Activity == ObjectActivity.Enabled,
                        previewVisible = obj.DisplayCapable ? (bool?)(obj.Display == ObjectDisplay.Visible) : null,
                        pivot = includeLayout ? new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y } : null,
                        slider = sliderVal.HasValue ? new { value = sliderVal, min = sliderMin, max = sliderMax, decimals = sliderDecimals } : null,
                        inputState,
                        modifiers = directMods,
                        persistentDataSummary = directPersistent,
                        rhinoReferences = directRefs,
                        scriptSource,
                        listen = listenInfo,
                        shout = shoutInfo,
                        inputs = inParams,
                        outputs = outParams,
                    });
                }

                var wires = includeWires
                    ? targetDoc.Objects.AllWires.Select(w => (object)new { sourceParamId = w.Source.ToString("D"), targetParamId = w.Target.ToString("D") }).ToList()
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
                    wires,
                    groups,
                    targetDoc.Identity.ToString("D"),
                    resolvedClusterPath,
                    innerRevToken,
                    rec.SolveGeneration);
            });

            if (snapData.Status != 200)
            {
                return Gh2Responses.Error(snapData.Status, snapData.ErrCode, snapData.ErrMsg, snapData.NextAction);
            }

            var resolvedClusterPathArr = snapData.ClusterPath is { Length: > 0 } cpArr ? cpArr : null;
            var innerDocIdField = resolvedClusterPathArr != null ? snapData.TargetDocId : null;
            var versionKey = resolvedClusterPathArr != null
                ? $"{snapData.DocId}:{snapData.Epoch}:s{snapData.SolveGen}|cp={clusterPathKey}|in={snapData.InnerRevisionToken}"
                : $"{snapData.DocId}:{snapData.Epoch}:s{snapData.SolveGen}";
            var filterHash = Gh2Json.ComputeSha256Hex($"wires={includeWires}|layout={includeLayout}|woff={wireOffset}|wo={wiresOnly}|src={includeScriptSource}|oids={canonicalOids}|cp={clusterPathKey}");
            var wireFilterHash = Gh2Json.ComputeSha256Hex($"wires={includeWires}|layout={includeLayout}|src={includeScriptSource}|oids={canonicalOids}|cp={clusterPathKey}");

            Gh2CursorToken? token;
            if (wireOffset > 0)
            {
                if (string.IsNullOrWhiteSpace(cursorStr))
                {
                    return Gh2Responses.Error(
                        409,
                        "stale_cursor",
                        "wire_offset > 0 requires a valid nextWireCursor token from the prior gh2_snapshot response.",
                        "Retry gh2_snapshot from wire_offset=0 or pass the returned nextWireCursor as cursor.");
                }
                if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "snapshot_wires", versionKey, wireFilterHash, out token, out var wireCursorErr))
                {
                    return Gh2Responses.Error(409, "stale_cursor", wireCursorErr!, "Retry gh2_snapshot from wire_offset=0.");
                }
                if (token!.Offset != wireOffset)
                {
                    return Gh2Responses.Error(
                        409,
                        "stale_cursor",
                        $"wire_offset {wireOffset} does not match cursor wire offset {token.Offset}.",
                        "Pass the exact nextWireOffset paired with nextWireCursor, or retry from wire_offset=0.");
                }
            }
            else if (wiresOnly)
            {
                if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "snapshot_wires", versionKey, wireFilterHash, out token, out var wireCursorErr))
                {
                    return Gh2Responses.Error(409, "stale_cursor", wireCursorErr!, "Retry gh2_snapshot without cursor.");
                }
                if (token!.Offset != 0)
                {
                    return Gh2Responses.Error(
                        409,
                        "stale_cursor",
                        $"wire_offset 0 does not match cursor wire offset {token.Offset}.",
                        "Retry gh2_snapshot without cursor.");
                }
            }
            else
            {
                if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "snapshot", versionKey, filterHash, out token, out var cursorErr))
                {
                    return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_snapshot without cursor.");
                }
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

            string? EncodeNextWireCursor(int nextOffset) =>
                Gh2Cursor.Encode(new Gh2CursorToken(hostGen, "snapshot_wires", versionKey, wireFilterHash, nextOffset));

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
                var initialWireCursor = sendWiresOnPage && wireCandidates.Count > 0 ? EncodeNextWireCursor(wireOffset) : null;
                Gh2Result BuildSnapshotObjectsPage(bool includeGroupsOnPage, int omittedGroupsCount) => Gh2Responses.BuildPagedEnvelope(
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
                        ["clusterPath"] = resolvedClusterPathArr,
                        ["innerDocIdentity"] = innerDocIdField,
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
                        ["nextWireCursor"] = initialWireCursor,
                        ["wiresRequiresWiresOnly"] = sendWiresOnPage && wireCandidates.Count > 0 ? (bool?)true : null,
                        ["serializedUtf8Bytes"] = utf8Bytes,
                        ["groups"] = includeGroupsOnPage && token.Offset == 0 && snapData.Groups.Count > 0 ? snapData.Groups : null,
                        ["groupsOmittedCount"] = token.Offset == 0 && omittedGroupsCount > 0 ? omittedGroupsCount : (int?)null,
                        ["objects"] = page,
                        ["wires"] = sendWiresOnPage ? Array.Empty<object>() : null,
                    });

                objResult = BuildSnapshotObjectsPage(includeGroupsOnPage: true, omittedGroupsCount: 0);
                if (objResult.StatusCode == 413 && token!.Offset == 0 && snapData.Groups.Count > 0)
                {
                    objResult = BuildSnapshotObjectsPage(includeGroupsOnPage: false, omittedGroupsCount: snapData.Groups.Count);
                }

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
                var nextWireCursor = nextWOff.HasValue || reqWiresOnly
                    ? EncodeNextWireCursor(nextWOff ?? wireOffset)
                    : null;
                Dictionary<string, object?> BuildDict(int byteCount) => new()
                {
                    ["docIdentity"] = snapData.DocId,
                    ["epoch"] = snapData.Epoch,
                    ["clusterPath"] = resolvedClusterPathArr,
                    ["innerDocIdentity"] = innerDocIdField,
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
                    ["nextWireCursor"] = nextWireCursor,
                    ["wiresRequiresWiresOnly"] = reqWiresOnly ? (bool?)true : null,
                    ["serializedUtf8Bytes"] = byteCount,
                    ["groups"] = token!.Offset == 0 && !skipObjects && snapData.Groups.Count > 0 ? snapData.Groups : null,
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
            var includeMetadata = GetBool(req, "include_metadata") ?? true;
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            if (!Gh2EditValueParsers.TryParseClusterPath(req, out var clusterPathGuids, out var cpErrCode, out var cpErrMsg))
            {
                return Gh2Responses.Error(400, cpErrCode!, cpErrMsg!, "Pass either 'cluster_id' OR 'cluster_path' (<= 8 unique cluster GUIDs).");
            }
            var clusterPathKey = Gh2EditValueParsers.FormatClusterPathKey(clusterPathGuids);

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
                            "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new InspectOutputUiResult(404, errCode!, errMsg!, "Open a GH2 document.",
                        "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                if (!TryResolveClusterTargetOnUiThread(
                    doc,
                    clusterPathGuids,
                    out var targetDoc,
                    out var resolvedClusterPath,
                    out var innerRevToken,
                    out var clStatus,
                    out var clErrCode,
                    out var clErrMsg,
                    out var clNextAction))
                {
                    return new InspectOutputUiResult(clStatus, clErrCode!, clErrMsg!, clNextAction!,
                        "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                }

                var obj = targetDoc!.Objects.Find(objectGuid);
                if (obj == null)
                {
                    return new InspectOutputUiResult(404, "object_not_found", $"Object '{objectGuid:D}' was not found in document '{targetDoc.Identity:D}'.",
                        "Call gh2_snapshot to list current object IDs.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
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
                            "Inspect another component or parameter.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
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
                                "Use a valid param_name_or_index.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                        }
                        targetParam = outputs[idx];
                    }
                    else if (Guid.TryParse(selectorStr, out var pGuid))
                    {
                        targetParam = outputs.FirstOrDefault(p => p.InstanceId == pGuid);
                        if (targetParam == null)
                        {
                            return new InspectOutputUiResult(404, "parameter_not_found", $"Output parameter GUID '{pGuid:D}' not found on component.",
                                "Use gh2_snapshot to check output paramIds.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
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
                                "Pass an exact output name, GUID, or 0-based index.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                        }
                        if (matches.Count > 1)
                        {
                            var matchList = matches.Select(m => new { index = m.Index, paramId = m.Param.InstanceId.ToString("D"), userName = m.Param.UserName }).ToList();
                            return new InspectOutputUiResult(400, "ambiguous_parameter_selector",
                                $"Multiple outputs match '{selectorStr}'. Pass an explicit numeric index or paramId.",
                                "Retry with param_name_or_index set to one of the returned indices.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, matchList);
                        }
                        targetParam = matches[0].Param;
                    }
                }
                else
                {
                    return new InspectOutputUiResult(400, "object_not_inspectable", $"Object '{obj.GetType().Name}' does not expose parameters.",
                        "Select a component or standalone parameter.", "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                }

                var resolvedInspectClusterPath = resolvedClusterPath is { Length: > 0 } icpArr ? icpArr : null;
                var versionKey = resolvedInspectClusterPath != null
                    ? $"{doc.Identity:D}:{rec.Epoch}:s{rec.SolveGeneration}:{targetParam.InstanceId:D}|cp={clusterPathKey}|in={innerRevToken}"
                    : $"{doc.Identity:D}:{rec.Epoch}:s{rec.SolveGeneration}:{targetParam.InstanceId:D}";
                var filterHash = Gh2Json.ComputeSha256Hex($"obj={objectGuid:D}|p={targetParam.InstanceId:D}|cap={maxItemsPerTwig}|meta={includeMetadata}|cp={clusterPathKey}");
                if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "inspect_output", versionKey, filterHash, out var token, out var cursorErr))
                {
                    return new InspectOutputUiResult(409, "stale_cursor", cursorErr!, "Retry gh2_inspect_output without cursor.",
                        "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                }

                var st = targetParam.State;
                var phaseStr = st?.Phase.ToString() ?? targetParam.Phase.ToString();
                var data = st?.Data;
                var msgs = ExtractMessages(data, targetParam, ownerComp, out var ownerFaulted, out var ownerPhase);
                var stale = st == null || st.Phase != Phase.Completed || ownerFaulted;
                var tree = data?.Tree();
                var totalTwigs = tree?.PathCount ?? 0;
                var startOffset = token!.Offset;
                if (startOffset < 0 || startOffset > totalTwigs)
                {
                    return new InspectOutputUiResult(409, "stale_cursor",
                        $"Cursor offset {startOffset} is out of range for {totalTwigs} item(s).",
                        "Re-run the query without a cursor to start from offset 0.",
                        "", 0L, 0L, "", "", "", false, "", false, null, new List<object>(), new List<InspectTwigEntry>(), null, null);
                }

                string stateKind;
                var twigs = new List<InspectTwigEntry>();
                List<object>? commonMeta = null;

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
                    if (includeMetadata && startOffset == 0)
                    {
                        commonMeta = SerializeMetaDataEntries(tree.CommonMetaData, 32, 512, out _);
                    }

                    var paths = tree.Paths;
                    var accumulatedMinTwigBytes = 0;
                    for (var ti = startOffset; ti < totalTwigs; ti++)
                    {
                        var pathLabel = paths[ti].ToString();
                        var twig = tree.Twigs[ti];
                        var itemCount = twig.LeafCount;
                        var cap = Math.Min(itemCount, maxItemsPerTwig);
                        var serializedItems = new List<object?>();
                        List<object>? itemMetaList = null;
                        var totalMetaEntries = 0;

                        for (var ii = 0; ii < cap; ii++)
                        {
                            serializedItems.Add(FormatDataItem(twig.ItemAt(ii)));
                            if (includeMetadata)
                            {
                                var itemMd = twig.MetaAt(ii);
                                var serializedMd = SerializeMetaDataEntries(itemMd, 16, 256, out var itemOmitted);
                                if (serializedMd != null)
                                {
                                    itemMetaList ??= new List<object>();
                                    itemMetaList.Add(new
                                    {
                                        index = ii,
                                        meta = serializedMd,
                                        metaOmitted = itemOmitted > 0 ? (int?)itemOmitted : null,
                                    });
                                    totalMetaEntries += serializedMd.Count + itemOmitted;
                                }
                            }
                        }

                        var twigMetaOmitted = 0;
                        var twigMetaList = includeMetadata ? SerializeMetaDataEntries(twig.CommonMetaData, 32, 512, out twigMetaOmitted) : null;
                        if (twigMetaList != null)
                        {
                            totalMetaEntries += twigMetaList.Count + twigMetaOmitted;
                        }

                        var hasMeta = twigMetaList != null || itemMetaList != null;
                        var fullTwig = new
                        {
                            path = pathLabel,
                            totalItems = itemCount,
                            nullCount = twig.NullCount,
                            omittedItems = itemCount - cap,
                            items = serializedItems,
                            twigMeta = twigMetaList,
                            itemMeta = itemMetaList,
                        };
                        var strippedTwig = hasMeta
                            ? (object)new
                            {
                                path = pathLabel,
                                totalItems = itemCount,
                                nullCount = twig.NullCount,
                                omittedItems = itemCount - cap,
                                items = serializedItems,
                                metaTruncated = true,
                                metaOmittedCount = totalMetaEntries,
                            }
                            : fullTwig;
                        twigs.Add(new InspectTwigEntry(fullTwig, strippedTwig, hasMeta));

                        // Track lower-bound serialized twig payload so subsequent pages stop collecting once maxBytes is exceeded.
                        var minTwigObj = ti == startOffset && hasMeta ? strippedTwig : fullTwig;
                        accumulatedMinTwigBytes += Gh2Json.Utf8ByteCount(Gh2Json.Serialize(minTwigObj)) + 1;
                        if (accumulatedMinTwigBytes > maxBytes)
                        {
                            break;
                        }
                    }
                }

                return new InspectOutputUiResult(200, "", "", "", doc.Identity.ToString("D"), rec.Epoch, rec.SolveGeneration,
                    targetParam.InstanceId.ToString("D"), targetParam.UserName ?? targetParam.Nomen.Name,
                    phaseStr, stale, stateKind, ownerFaulted, ownerPhase,
                    startOffset == 0 ? msgs : new List<object>(),
                    twigs, commonMeta, null,
                    targetDoc.Identity.ToString("D"), resolvedClusterPath, innerRevToken,
                    totalTwigs, startOffset, versionKey, filterHash);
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

            var resolvedInspectClusterPath = inspectData.ClusterPath is { Length: > 0 } icpArr ? icpArr : null;
            var inspectInnerDocId = resolvedInspectClusterPath != null ? inspectData.TargetDocId : null;

            Gh2Result RunPagedInspect(
                IReadOnlyList<object> pageMsgs,
                int omittedMsgs,
                IReadOnlyList<object>? pageCommonMeta,
                int omittedCommonMeta) => Gh2EditValueParsers.BuildPagedInspectWithMetaFallback(
                maxBytes,
                inspectData.Twigs,
                inspectData.StartOffset,
                hostGen,
                inspectData.VersionKey,
                inspectData.FilterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = inspectData.DocId,
                    ["epoch"] = inspectData.Epoch,
                    ["solveGeneration"] = inspectData.SolveGen,
                    ["clusterPath"] = resolvedInspectClusterPath,
                    ["innerDocIdentity"] = inspectInnerDocId,
                    ["objectId"] = objectGuid.ToString("D"),
                    ["paramId"] = inspectData.ParamId,
                    ["paramName"] = inspectData.ParamName,
                    ["phase"] = inspectData.Phase,
                    ["stale"] = inspectData.Stale,
                    ["stateKind"] = inspectData.StateKind,
                    ["componentFaulted"] = inspectData.ComponentFaulted,
                    ["componentPhase"] = inspectData.ComponentPhase,
                    ["message"] = (string.Equals(inspectData.Phase, "Expired", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(inspectData.StateKind, "unavailable_unsolved", StringComparison.OrdinalIgnoreCase))
                        ? "This Grasshopper 2 output parameter is expired or unsolved, so no output values are available yet."
                        : null,
                    ["nextAction"] = (string.Equals(inspectData.Phase, "Expired", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(inspectData.StateKind, "unavailable_unsolved", StringComparison.OrdinalIgnoreCase))
                        ? "Run a Grasshopper 2 solve on this document before inspecting outputs."
                        : null,
                    ["commonMeta"] = inspectData.StartOffset == 0 && pageCommonMeta is { Count: > 0 } ? pageCommonMeta : null,
                    ["commonMetaOmittedCount"] = inspectData.StartOffset == 0 && omittedCommonMeta > 0 ? omittedCommonMeta : (int?)null,
                    ["messages"] = inspectData.StartOffset == 0 ? pageMsgs : null,
                    ["messagesOmittedCount"] = inspectData.StartOffset == 0 && omittedMsgs > 0 ? omittedMsgs : (int?)null,
                    ["totalTwigs"] = inspectData.TotalTwigs,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                },
                totalItemCount: inspectData.TotalTwigs,
                sliceBaseOffset: inspectData.StartOffset);

            var fullCommonMeta = inspectData.CommonMeta;
            var totalCommonMeta = fullCommonMeta?.Count ?? 0;
            var resInspect = RunPagedInspect(inspectData.Messages, 0, fullCommonMeta, 0);
            if (resInspect.StatusCode == 413 && inspectData.StartOffset == 0 && (inspectData.Messages.Count > 0 || totalCommonMeta > 0))
            {
                if (inspectData.Messages.Count > 0)
                {
                    var msgCap = Math.Max(1, inspectData.Messages.Count / 2);
                    while (msgCap >= 0)
                    {
                        var subset = msgCap == 0 ? new List<object>() : inspectData.Messages.Take(msgCap).ToList();
                        var omittedMsgs = inspectData.Messages.Count - subset.Count;
                        var attempt = RunPagedInspect(subset, omittedMsgs, fullCommonMeta, 0);
                        if (attempt.StatusCode == 200)
                        {
                            return attempt;
                        }
                        if (msgCap == 0)
                        {
                            resInspect = attempt;
                            break;
                        }
                        msgCap = msgCap == 1 ? 0 : msgCap / 2;
                    }
                }

                if (resInspect.StatusCode == 413 && totalCommonMeta > 0)
                {
                    var emptyMsgs = Array.Empty<object>();
                    var omittedAllMsgs = inspectData.Messages.Count;
                    var metaCap = totalCommonMeta / 2;
                    while (metaCap >= 0)
                    {
                        var metaSubset = metaCap == 0 ? new List<object>() : fullCommonMeta!.Take(metaCap).ToList();
                        var omittedMeta = totalCommonMeta - metaSubset.Count;
                        var attempt = RunPagedInspect(emptyMsgs, omittedAllMsgs, metaSubset, omittedMeta);
                        if (attempt.StatusCode == 200 || metaCap == 0)
                        {
                            return attempt;
                        }
                        metaCap = metaCap == 1 ? 0 : metaCap / 2;
                    }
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

            if (!Gh2EditValueParsers.TryParseClusterPath(req, out var clusterPathGuids, out var cpErrCode, out var cpErrMsg))
            {
                return Gh2Responses.Error(400, cpErrCode!, cpErrMsg!, "Pass either 'cluster_id' OR 'cluster_path' (<= 8 unique cluster GUIDs).");
            }
            var clusterPathKey = Gh2EditValueParsers.FormatClusterPathKey(clusterPathGuids);

            var errorsResult = _runtime.RunOnUiThread(() =>
            {
                if (expectedRhinoSerial.HasValue)
                {
                    var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                    if (actualSerial != expectedRhinoSerial.Value)
                    {
                        return new ErrorsUiResult(false, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "", 0L, 0L, new List<object>(), 409, "Refresh rhino_sessions / gh2_status and rebind before retrying.");
                    }
                }

                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new ErrorsUiResult(false, errCode!, errMsg!, "", 0L, 0L, new List<object>(), 404, "Open a GH2 document first.");
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                if (!TryResolveClusterTargetOnUiThread(
                    doc,
                    clusterPathGuids,
                    out var targetDoc,
                    out var resolvedClusterPath,
                    out var innerRevToken,
                    out var clStatus,
                    out var clErrCode,
                    out var clErrMsg,
                    out var clNextAction))
                {
                    return new ErrorsUiResult(false, clErrCode!, clErrMsg!, "", 0L, 0L, new List<object>(), clStatus, clNextAction!);
                }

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

                foreach (var obj in targetDoc!.Objects.Forwards)
                {
                    AddMsgsForObject(obj, "object", null);
                    if (obj is Component comp)
                    {
                        var pid = obj.InstanceId.ToString("D");
                        foreach (var inp in comp.Parameters.Inputs) AddMsgsForObject(inp, "input_param", pid);
                        foreach (var outp in comp.Parameters.Outputs) AddMsgsForObject(outp, "output_param", pid);
                    }
                }

                return new ErrorsUiResult(true, "", "", doc.Identity.ToString("D"), rec.Epoch, rec.SolveGeneration, items,
                    200, "", targetDoc.Identity.ToString("D"), resolvedClusterPath, innerRevToken);
            });

            if (!errorsResult.Ok)
            {
                var status = errorsResult.Status != 200
                    ? errorsResult.Status
                    : (errorsResult.ErrCode == "rhino_doc_serial_mismatch" ? 409 : 404);
                var next = !string.IsNullOrWhiteSpace(errorsResult.NextAction)
                    ? errorsResult.NextAction
                    : (errorsResult.ErrCode == "rhino_doc_serial_mismatch"
                        ? "Refresh rhino_sessions / gh2_status and rebind before retrying."
                        : "Open a GH2 document first.");
                return Gh2Responses.Error(status, errorsResult.ErrCode, errorsResult.ErrMsg, next);
            }

            var resolvedErrClusterPath = errorsResult.ClusterPath is { Length: > 0 } ecpArr ? ecpArr : null;
            var errInnerDocId = resolvedErrClusterPath != null ? errorsResult.TargetDocId : null;
            var versionKey = resolvedErrClusterPath != null
                ? $"{errorsResult.DocId}:{errorsResult.Epoch}:s{errorsResult.SolveGen}|cp={clusterPathKey}|in={errorsResult.InnerRevisionToken}"
                : $"{errorsResult.DocId}:{errorsResult.Epoch}:s{errorsResult.SolveGen}";
            var filterHash = Gh2Json.ComputeSha256Hex($"sev={severity}|cp={clusterPathKey}");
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
                    ["clusterPath"] = resolvedErrClusterPath,
                    ["innerDocIdentity"] = errInnerDocId,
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

        private static object SerializeSnapshotParam(IParameter p, int idx, bool includeRefs, Guid rootDocId)
        {
            var ap = p as AbstractParameter;
            var isScriptPin = string.Equals(p.GetType().FullName, "ScriptComponents.Parameters.ScriptVariableParameter", StringComparison.Ordinal);
            return new
            {
                index = idx,
                paramId = p.InstanceId.ToString("D"),
                userName = p.UserName,
                name = p.Nomen.Name,
                variableName = isScriptPin ? GetVariableName(p) : null,
                access = p.Access.ToString(),
                typeHint = isScriptPin ? ReadPinTypeHint(p) : null,
                phase = p.Phase.ToString(),
                modifiers = ap != null ? SerializeParameterModifiers(ap) : null,
                persistentDataSummary = ap != null ? SerializePersistentDataSummary(ap.PersistentDataWeak) : null,
                rhinoReferences = includeRefs && ap != null ? ExtractRhinoReferencesSummary(ap.PersistentDataWeak, rootDocId, ap.InstanceId) : null,
            };
        }

        private static object? SerializeParameterModifiers(AbstractParameter ap)
        {
            var m = ap.Modifiers;
            if (m.IsEmpty && !ap.ExpressionEnabled && string.IsNullOrEmpty(ap.ExpressionText))
            {
                return null;
            }
            return new
            {
                graft = m.Graft,
                flatten = m.Flatten,
                simplify = m.Simplify,
                reverse = m.Reverse,
                removeNulls = m.RemoveNullItems,
                removeEmptyTwigs = m.RemoveEmptyTwigs,
                removeInvalidItems = m.RemoveInvalidItems,
                sort = m.Sort,
                expressionEnabled = ap.ExpressionEnabled,
                expressionText = string.IsNullOrEmpty(ap.ExpressionText) ? null : ap.ExpressionText,
            };
        }

        private static object? SerializePersistentDataSummary(ITree? tree)
        {
            if (tree == null || (tree.PathCount == 0 && tree.LeafCount == 0))
            {
                return null;
            }

            var preview = new List<object?>();
            for (var ti = 0; ti < tree.PathCount && preview.Count < 5; ti++)
            {
                var twig = tree.Twigs[ti];
                for (var ii = 0; ii < twig.LeafCount && preview.Count < 5; ii++)
                {
                    var formatted = FormatDataItem(twig.ItemAt(ii));
                    if (formatted is string s && s.Length > 80)
                    {
                        formatted = s[..80] + "...";
                    }
                    preview.Add(formatted);
                }
            }

            return new
            {
                hasData = true,
                pathCount = tree.PathCount,
                itemCount = tree.ItemCount,
                nullCount = tree.NullCount,
                samplePreview = preview,
            };
        }

        private static object? ExtractRhinoReferencesSummary(ITree? tree, Guid rootDocId = default, Guid paramInstanceId = default)
        {
            var seen = new HashSet<Guid>();
            var refs = new List<object>();
            var activeDoc = RhinoDoc.ActiveDoc;
            void AddGuidRef(Guid rId)
            {
                if (rId != Guid.Empty && seen.Add(rId))
                {
                    var rObj = activeDoc?.Objects.FindId(rId);
                    refs.Add(new
                    {
                        rhinoObjectGuid = rId.ToString("D"),
                        existsInActiveDoc = rObj != null && !rObj.IsDeleted,
                        objectType = rObj?.ObjectType.ToString(),
                    });
                }
            }

            if (tree != null && tree.LeafCount > 0)
            {
                var scanned = 0;
                for (var ti = 0; ti < tree.PathCount && scanned < 100; ti++)
                {
                    var twig = tree.Twigs[ti];
                    var path = tree.Paths[ti];
                    for (var ii = 0; ii < twig.LeafCount && scanned < 100; ii++)
                    {
                        scanned++;
                        var md = twig.MetaAt(ii);
                        if (md == null && rootDocId != Guid.Empty && paramInstanceId != Guid.Empty && twig.ItemAt(ii) == null &&
                            Gh2PreservedNullBindingStore.TryGet(rootDocId, paramInstanceId, path.ToString(), ii, out var cachedMeta))
                        {
                            md = cachedMeta as MetaData;
                        }
                        if (md != null && md.Get(StandardNames.Rhino.Id, out Guid rId))
                        {
                            AddGuidRef(rId);
                        }
                    }
                }
            }
            else if (rootDocId != Guid.Empty && paramInstanceId != Guid.Empty)
            {
                foreach (var entry in Gh2PreservedNullBindingStore.GetEntriesForParam(rootDocId, paramInstanceId).Take(100))
                {
                    AddGuidRef(entry.RhinoId);
                }
            }

            return refs.Count > 0 ? refs : null;
        }

        private static object? ExtractSnapshotInputState(IDocumentObject obj)
        {
            switch (obj)
            {
                case DataPanelObject panel:
                {
                    var tree = panel.PersistentDataWeak;
                    var lines = new List<string>();
                    if (tree != null)
                    {
                        for (var ti = 0; ti < tree.PathCount && lines.Count < 64; ti++)
                        {
                            var twig = tree.Twigs[ti];
                            for (var ii = 0; ii < twig.LeafCount && lines.Count < 64; ii++)
                            {
                                lines.Add(twig.ItemAt(ii)?.ToString() ?? "");
                            }
                        }
                    }
                    return new
                    {
                        kind = "panel",
                        lines,
                        text = string.Join("\n", lines),
                    };
                }
                case ToggleObject toggle:
                    return new
                    {
                        kind = "toggle",
                        value = toggle.ToggleState,
                    };
                case ColourSwatchObject swatch:
                {
                    var (r, g, b, a, hex) = FromGhColour(swatch.Colour);
                    return new
                    {
                        kind = "colour_swatch",
                        rgba = new[] { (int)r, (int)g, (int)b, (int)a },
                        hex,
                    };
                }
                case ValueListObject vlist:
                {
                    var pears = vlist.Items.ToList();
                    var entries = new List<object>(pears.Count);
                    var selectedIndices = new List<int>();
                    for (var i = 0; i < pears.Count; i++)
                    {
                        var sel = vlist.ItemSelected(i);
                        if (sel) selectedIndices.Add(i);
                        entries.Add(new
                        {
                            index = i,
                            label = pears[i]?.Item?.ToString() ?? pears[i]?.ToString() ?? "",
                            selected = sel,
                        });
                    }
                    return new
                    {
                        kind = "value_list",
                        mode = vlist.Mode.ToString(),
                        itemCount = vlist.ItemCount,
                        selectedIndices,
                        items = entries,
                    };
                }
                default:
                    return null;
            }
        }

        private static object? ExtractScriptSource(IDocumentObject obj, int maxBytes)
        {
            var iscType = obj.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");
            if (iscType == null)
            {
                return null;
            }

            var body = iscType.GetProperty("Text")?.GetValue(obj) as string ?? "";
            var langSpec = iscType.GetProperty("LanguageSpec")?.GetValue(obj)?.ToString() ?? "";
            var language = NormalizeLanguageSpecToContract(langSpec, obj);
            var bodyCap = Math.Clamp(maxBytes / 2, 2048, 65_536);
            var bounded = TruncateUtf8String(body, bodyCap, out var truncated, out var totalUtf8Bytes);
            return new
            {
                language,
                title = obj.UserName ?? obj.Nomen.Name,
                languageSpec = langSpec,
                body = bounded,
                bodyTruncated = truncated,
                bodyTotalUtf8Bytes = totalUtf8Bytes,
            };
        }

        private static string TruncateUtf8String(string input, int maxUtf8Bytes, out bool truncated, out int totalBytes)
        {
            totalBytes = SysText.Encoding.UTF8.GetByteCount(input);
            if (totalBytes <= maxUtf8Bytes)
            {
                truncated = false;
                return input;
            }

            truncated = true;
            var byteCount = 0;
            var charCount = 0;
            while (charCount < input.Length)
            {
                var step = char.IsHighSurrogate(input[charCount]) && charCount + 1 < input.Length && char.IsLowSurrogate(input[charCount + 1]) ? 2 : 1;
                var segBytes = SysText.Encoding.UTF8.GetByteCount(input.AsSpan(charCount, step));
                if (byteCount + segBytes > maxUtf8Bytes)
                {
                    break;
                }
                byteCount += segBytes;
                charCount += step;
            }
            return input[..charCount];
        }

        private static List<object>? SerializeMetaDataEntries(MetaData? md, int maxEntries, int maxStrLen, out int omittedCount)
        {
            omittedCount = 0;
            if (md == null || md.Count == 0)
            {
                return null;
            }

            md.GetNamesAndValues(out MetaName[] names, out MetaValue[] values);
            var list = new List<object>();
            var cap = Math.Min(names.Length, maxEntries);
            omittedCount = Math.Max(0, names.Length - cap);
            for (var i = 0; i < cap; i++)
            {
                list.Add(new
                {
                    key = names[i].ToString(),
                    type = values[i].Type.ToString(),
                    value = FormatMetaValue(values[i], maxStrLen),
                });
            }
            return list.Count > 0 ? list : null;
        }

        private static object? FormatMetaValue(MetaValue mv, int maxStrLen)
        {
            if (mv.Type == MetaType.None) return null;
            if (mv.Get(out string sVal))
            {
                return sVal != null && sVal.Length > maxStrLen ? sVal[..maxStrLen] + "..." : sVal;
            }
            if (mv.Get(out bool bVal)) return bVal;
            if (mv.Get(out int iVal)) return iVal;
            if (mv.Get(out double dVal)) return dVal;
            if (mv.Get(out GhColour ghCol))
            {
                var (r, g, b, a, _) = FromGhColour(ghCol);
                return new[] { (int)r, (int)g, (int)b, (int)a };
            }
            if (mv.Get(out Eto.Drawing.Color etoCol))
            {
                return new[]
                {
                    (int)Math.Clamp((int)Math.Round(etoCol.R * 255.0), 0, 255),
                    (int)Math.Clamp((int)Math.Round(etoCol.G * 255.0), 0, 255),
                    (int)Math.Clamp((int)Math.Round(etoCol.B * 255.0), 0, 255),
                    (int)Math.Clamp((int)Math.Round(etoCol.A * 255.0), 0, 255),
                };
            }
            if (mv.Get(out Guid gVal)) return gVal.ToString("D");
            if (mv.Get(out Point3d pVal)) return new[] { pVal.X, pVal.Y, pVal.Z };
            if (mv.Get(out Vector3d vVal)) return new[] { vVal.X, vVal.Y, vVal.Z };

            var text = MetaValue.FormatValue(mv.IntendedData ?? mv.InternalData);
            return text != null && text.Length > maxStrLen ? text[..maxStrLen] + "..." : text;
        }

        private bool TryResolveClusterTargetOnUiThread(
            Document rootDoc,
            IReadOnlyList<Guid> clusterPath,
            out Document? targetDoc,
            out string[] resolvedPath,
            out string innerRevisionToken,
            out int errStatus,
            out string? errCode,
            out string? errMsg,
            out string? nextAction)
        {
            targetDoc = rootDoc;
            resolvedPath = Array.Empty<string>();
            innerRevisionToken = "";
            errStatus = 200;
            errCode = null;
            errMsg = null;
            nextAction = null;

            if (clusterPath.Count == 0)
            {
                return true;
            }

            var current = rootDoc;
            var resolved = new string[clusterPath.Count];
            var chainTokens = new List<string>(clusterPath.Count);

            for (var i = 0; i < clusterPath.Count; i++)
            {
                var stepId = clusterPath[i];
                var obj = current.Objects.Find(stepId);
                if (obj == null)
                {
                    errStatus = 404;
                    errCode = "cluster_not_found";
                    errMsg = $"Cluster '{stepId:D}' was not found in document '{current.Identity:D}'.";
                    nextAction = "Inspect gh2_snapshot to verify cluster instanceId values.";
                    targetDoc = null;
                    return false;
                }

                if (obj is not Cluster clusterObj)
                {
                    errStatus = 400;
                    errCode = "not_a_cluster";
                    errMsg = $"Object '{stepId:D}' is '{obj.GetType().Name}', not a Cluster.";
                    nextAction = "Pass the instanceId of a Cluster object from gh2_snapshot.";
                    targetDoc = null;
                    return false;
                }

                var innerDoc = clusterObj.InnerDocument;
                if (innerDoc == null)
                {
                    errStatus = 400;
                    errCode = "cluster_has_no_inner_document";
                    errMsg = $"Cluster '{stepId:D}' has no InnerDocument.";
                    nextAction = "Verify the cluster object in gh2_snapshot.";
                    targetDoc = null;
                    return false;
                }

                var (innerEpoch, innerSolveGen) = _runtime.EnsureInnerDocumentTrackedOnUiThread(innerDoc, rootDoc.Identity);
                resolved[i] = stepId.ToString("D");
                chainTokens.Add($"{innerDoc.Identity:D}:{innerEpoch}:{innerSolveGen}");
                current = innerDoc;
            }

            targetDoc = current;
            resolvedPath = resolved;
            innerRevisionToken = $"{string.Join(";", chainTokens)}|fp={ComputeInnerDocumentFingerprint(current)}";
            return true;
        }

        private static string ComputeInnerDocumentFingerprint(Document innerDoc)
        {
            var sb = new SysText.StringBuilder(256);
            sb.Append(innerDoc.Identity.ToString("D")).Append('|')
              .Append(innerDoc.Objects.Count).Append('|')
              .Append(innerDoc.Objects.AllWires.Count()).Append('|')
              .Append(innerDoc.Modifications).Append('|')
              .Append(innerDoc.Hash.ToString("D"));

            foreach (var obj in innerDoc.Objects.Forwards)
            {
                sb.Append(';').Append(obj.InstanceId.ToString("D"))
                  .Append('|').Append(obj.UserName ?? "")
                  .Append('|').Append((int)obj.Phase)
                  .Append('|').Append((int)obj.Activity);

                var st = obj.State;
                if (st != null)
                {
                    sb.Append('|').Append((int)st.Phase)
                      .Append('|').Append(st.Data?.Tree()?.LeafCount ?? 0)
                      .Append('|').Append(st.Data?.Messages?.Count ?? 0)
                      .Append('|').Append(st.FaultException?.Message ?? "");
                }

                switch (obj)
                {
                    case NumberSliderObject s:
                        sb.Append("|sl=").Append(s.InternalSlider.Values.Average.ToString(CultureInfo.InvariantCulture));
                        break;
                    case ToggleObject t:
                        sb.Append("|tg=").Append(t.ToggleState ? '1' : '0');
                        break;
                    case GroupObject g:
                        sb.Append("|gp=").Append(g.GroupColour).Append(':')
                          .Append(string.Join(",", g.ContentIds.OrderBy(id => id).Select(id => id.ToString("D"))));
                        break;
                    case Component c:
                        foreach (var op in c.Parameters.Outputs)
                        {
                            sb.Append("|op=").Append(op.InstanceId.ToString("D"))
                              .Append(':').Append(op.UserName ?? "")
                              .Append(':').Append(op.State?.Data?.Tree()?.LeafCount ?? 0);
                        }
                        break;
                }
            }

            return Gh2Json.ComputeSha256Hex(sb.ToString())[..16];
        }

    }
}
