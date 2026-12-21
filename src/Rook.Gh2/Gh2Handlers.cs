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
        private readonly Gh2PolicyGuard _policy;
        private readonly Gh2RuntimeService _runtime;
        private readonly Gh2OperationRegistry _ops;
        private readonly Gh2BakeLedger _bakeLedger = new();
        private readonly Gh2ExecutionReceiptStore _receiptStore;

        public Gh2Handlers(Gh2PolicyGuard policy, Gh2RuntimeService runtime, Gh2OperationRegistry ops)
        {
            _policy = policy;
            _runtime = runtime;
            _ops = ops;
            _receiptStore = new Gh2ExecutionReceiptStore(_policy.ResolveDataDirectory());
            _runtime.OnExternalUndoRepair = RepairExternalReplaceUndo;
        }

        public Gh2Result Handle(JsonElement req, int maxCapacityBytes)
        {
            var op = GetString(req, "op") ?? "";
            var nativeHostGen = GetString(req, "_native_host_generation_id");
            var hostGen = _runtime.GetHostGenerationId(nativeHostGen);
            var clientHostGen = GetString(req, "host_generation_id");
            if (!string.IsNullOrWhiteSpace(clientHostGen) &&
                !string.Equals(clientHostGen, hostGen, StringComparison.Ordinal))
            {
                return Gh2Responses.Error(
                    409,
                    "host_generation_mismatch",
                    $"Request host_generation_id '{clientHostGen}' does not match current Rhino host generation '{hostGen}'.",
                    "Refresh rhino_sessions / gh2_status before retrying.");
            }

            if (op == "status")
            {
                return HandleStatus(req, hostGen, expectedRhinoSerial: null);
            }

            if (!TryParseExpectedRhinoDocSerial(req, out var expectedRhinoSerial, out var serialParseErr))
            {
                return serialParseErr!;
            }

            var (ok, initErr) = _runtime.EnsureInitialized();
            if (!ok)
            {
                return Gh2Responses.Error(
                    503,
                    "gh2_runtime_init_failed",
                    $"Grasshopper 2 runtime failed to initialize: {initErr}",
                    "Check Rhino 9 Grasshopper 2 installation and call gh2_status.");
            }

            return op switch
            {
                "document" => HandleDocument(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "library" => HandleLibrary(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "snapshot" => HandleSnapshot(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "inspect_output" => HandleInspectOutput(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "errors" => HandleErrors(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "edit" => HandleEdit(req, maxCapacityBytes, expectedRhinoSerial),
                "undo" => HandleUndo(req, expectedRhinoSerial),
                "create_script" => HandleCreateScript(req, maxCapacityBytes, expectedRhinoSerial),
                "update_script" => HandleUpdateScript(req, maxCapacityBytes, expectedRhinoSerial),
                "bake" => HandleBake(req, maxCapacityBytes, expectedRhinoSerial),
                "reference" => HandleReference(req, maxCapacityBytes, expectedRhinoSerial),
                "cluster" => HandleCluster(req, maxCapacityBytes, expectedRhinoSerial),
                "graphroots_snapshot" => HandleGraphRootsSnapshot(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                "provenance_check" => HandleProvenanceCheck(req, hostGen, maxCapacityBytes, expectedRhinoSerial),
                _ => Gh2Responses.Error(
                    400,
                    "unknown_gh2_op",
                    $"Unsupported GH2 operation '{op}'.",
                    "Use one of: status, document, library, snapshot, inspect_output, errors, edit, undo, create_script, update_script, bake, reference, cluster, graphroots_snapshot, provenance_check."),
            };
        }

        private sealed record SnapshotUiResult(
            int Status, string ErrCode, string ErrMsg, string NextAction, string DocId, long Epoch,
            bool Mod, int Mods, string Hash, string? FilePath, string CustodyMode,
            int UndoDepth, string? FirstUndo, string? FirstRedo,
            List<object> Items, List<object> Wires, List<object> Groups,
            string TargetDocId = "", string[]? ClusterPath = null, string InnerRevisionToken = "", long SolveGen = 0);

        private sealed record InspectOutputUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string DocId, long Epoch, long SolveGen, string ParamId, string ParamName,
            string Phase, bool Stale, string StateKind,
            bool ComponentFaulted, string? ComponentPhase,
            List<object> Messages, List<InspectTwigEntry> Twigs, List<object>? CommonMeta, object? AmbiguousMatches,
            string TargetDocId = "", string[]? ClusterPath = null, string InnerRevisionToken = "",
            int TotalTwigs = 0, int StartOffset = 0, string VersionKey = "", string FilterHash = "");

        private sealed record ErrorsUiResult(
            bool Ok, string ErrCode, string ErrMsg, string DocId, long Epoch, long SolveGen, List<object> Items,
            int Status = 200, string NextAction = "", string TargetDocId = "", string[]? ClusterPath = null, string InnerRevisionToken = "");

        private sealed record EditMutationUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            bool Changed, bool UndoMerged, long Epoch,
            Dictionary<string, string> CreatedIds, int FailedIdx, bool RollbackVerified);

        private sealed record UndoUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string? RecordName, List<string> AssociatedIds,
            int PreDepth, int PostDepth, long Epoch, bool MergedDetected);

        private sealed record CreateScriptUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string ObjectId, string ConsoleOutId, string Language, long Epoch,
            bool Changed, List<object> InPins, List<object> OutPins);

        private static object BuildLiveKey(string hostGen, uint rhinoDocSerial, string docId, long epoch) => new
        {
            hostGenerationId = hostGen,
            rhinoDocSerial,
            gh2DocIdentity = docId,
            epoch,
        };

        private static object BuildDocumentLocator(string? path, string? sha256, string custodyMode) => new
        {
            path,
            contentSha256 = sha256,
            custodyMode,
        };

        private static Gh2Result BuildBudgetedCommittedReceipt(int maxCapacityBytes, object fullData, Func<object> compactDataFactory)
        {
            var effectiveMax = Math.Min(Gh2Responses.MaxAllowedBytes, maxCapacityBytes > 0 ? maxCapacityBytes : Gh2Responses.MaxAllowedBytes);
            var fullRes = Gh2Responses.Ok(fullData);
            if (Gh2Json.Utf8ByteCount(fullRes.ResponseJson) <= effectiveMax)
            {
                return fullRes;
            }
            return Gh2Responses.Ok(compactDataFactory());
        }

        private static IReadOnlyList<T> CapReceiptList<T>(IReadOnlyList<T> source, int cap, out int omitted)
        {
            if (source.Count <= cap)
            {
                omitted = 0;
                return source;
            }
            omitted = source.Count - cap;
            return source.Take(cap).ToList();
        }

        private static Gh2Result EpochMismatch(Guid docId, long expected, long current) =>
            Gh2Responses.Error(
                409,
                "epoch_mismatch",
                $"Stale expected_epoch={expected}; document '{docId:D}' is at epoch={current}.",
                "Call gh2_snapshot to read the current epoch before retrying.");

        private static bool TryGetExpectedEpoch(JsonElement req, out long epoch, out Gh2Result? error)
        {
            epoch = 0;
            error = null;
            if (!req.TryGetProperty("expected_epoch", out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out epoch) || epoch < 1)
            {
                error = Gh2Responses.Error(400, "invalid_expected_epoch", "Mutating routes require integer 'expected_epoch' >= 1.", "Call gh2_snapshot or gh2_document to get the current epoch.");
                return false;
            }
            return true;
        }

        private static IDocumentObject? ResolveObjRef(Document doc, string? idOrTemp, HashSet<string> tempIds)
        {
            if (string.IsNullOrWhiteSpace(idOrTemp) || tempIds.Contains(idOrTemp))
            {
                return null;
            }

            return doc.Objects.Find(ParseGuidOrEmpty(idOrTemp));
        }

        private static IDocumentObject? ResolveObject(Document doc, string idOrTemp, Dictionary<string, IDocumentObject> byTemp)
        {
            if (byTemp.TryGetValue(idOrTemp, out var created))
            {
                return created;
            }

            return doc.Objects.Find(ParseGuidOrEmpty(idOrTemp));
        }

        private static IParameter ResolveParam(
            Document doc,
            Dictionary<string, IDocumentObject> byTemp,
            string objectIdOrTemp,
            JsonElement opItem,
            string selectorKey,
            bool isInput)
        {
            var obj = ResolveObject(doc, objectIdOrTemp, byTemp)
                ?? throw new KeyNotFoundException($"Object '{objectIdOrTemp}' not found.");

            if (obj is IParameter direct)
            {
                return direct;
            }

            if (obj is not Component comp)
            {
                throw new InvalidOperationException($"Object '{objectIdOrTemp}' has no parameters.");
            }

            var list = (isInput ? comp.Parameters.Inputs : comp.Parameters.Outputs).ToList();
            if (list.Count == 0)
            {
                throw new InvalidOperationException($"Component '{comp.UserName}' has no {(isInput ? "inputs" : "outputs")}.");
            }

            if (!opItem.TryGetProperty(selectorKey, out var selEl) || selEl.ValueKind == JsonValueKind.Null)
            {
                // Default to first output (skipping Console if C# script) or first input
                if (!isInput && list.Count > 1 && list[0].GetType().Name.Contains("Console", StringComparison.OrdinalIgnoreCase))
                {
                    return list[1];
                }
                return list[0];
            }

            if (selEl.ValueKind == JsonValueKind.Number && selEl.TryGetInt32(out var idx))
            {
                if (idx < 0 || idx >= list.Count)
                {
                    throw new ArgumentOutOfRangeException(selectorKey, $"Index {idx} out of range [0..{list.Count - 1}].");
                }
                return list[idx];
            }

            var s = selEl.GetString() ?? "";
            if (Guid.TryParse(s, out var pid))
            {
                return list.FirstOrDefault(p => p.InstanceId == pid)
                    ?? throw new KeyNotFoundException($"Parameter GUID '{pid:D}' not found.");
            }

            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx) &&
                parsedIdx >= 0 && parsedIdx < list.Count)
            {
                return list[parsedIdx];
            }

            var matches = list
                .Where(p => string.Equals(p.UserName, s, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Nomen.Name, s, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
            {
                throw new KeyNotFoundException($"Parameter '{s}' not found.");
            }
            if (matches.Count > 1)
            {
                throw new InvalidOperationException($"Ambiguous parameter selector '{s}'.");
            }
            return matches[0];
        }

        private static List<object> ExtractMessages(
            SolutionData? data,
            IParameter param,
            Component? ownerComp,
            out bool ownerFaulted,
            out string? ownerPhase)
        {
            var result = new List<object>();
            var faulted = false;
            ownerPhase = ownerComp?.Phase.ToString();

            void AppendFrom(SolutionData? d, Exception? faultEx, string scope)
            {
                if (faultEx != null)
                {
                    faulted = faulted || scope == "component";
                    result.Add(new
                    {
                        scope,
                        level = "Error",
                        text = faultEx.GetBaseException().Message,
                        info = faultEx.GetType().FullName ?? "FaultException",
                    });
                }

                if (d != null)
                {
                    var msgs = d.Messages;
                    for (var i = 0; i < msgs.Count; i++)
                    {
                        var m = msgs[i];
                        var lvl = m.Level.ToString();
                        if (scope == "component" && string.Equals(lvl, "Error", StringComparison.OrdinalIgnoreCase))
                        {
                            faulted = true;
                        }
                        result.Add(new { scope, level = lvl, text = m.Text, info = m.Info });
                    }
                }
            }

            if (ownerComp != null)
            {
                var compState = ownerComp.State;
                if (compState?.Phase == Phase.Faulted || ownerComp.Phase == Phase.Faulted)
                {
                    faulted = true;
                }
                AppendFrom(compState?.Data, compState?.FaultException, "component");
            }

            AppendFrom(data, param.State?.FaultException, "output_param");
            ownerFaulted = faulted;
            return result;
        }

        private static HashSet<Guid> CollectParameterIds(IDocumentObject obj)
        {
            var ids = new HashSet<Guid>();
            if (obj is IParameter dp)
            {
                ids.Add(dp.InstanceId);
            }
            if (obj is Component comp)
            {
                foreach (var p in comp.Parameters.Inputs) ids.Add(p.InstanceId);
                foreach (var p in comp.Parameters.Outputs) ids.Add(p.InstanceId);
            }
            return ids;
        }

        private static IParameter? FindParameterById(Document doc, Guid paramId)
        {
            foreach (var obj in doc.Objects.Forwards)
            {
                if (obj is IParameter direct && direct.InstanceId == paramId)
                {
                    return direct;
                }
                if (obj is Component comp)
                {
                    foreach (var inp in comp.Parameters.Inputs)
                    {
                        if (inp.InstanceId == paramId) return inp;
                    }
                    foreach (var outp in comp.Parameters.Outputs)
                    {
                        if (outp.InstanceId == paramId) return outp;
                    }
                }
            }
            return null;
        }

        private static readonly MethodInfo? ObjectListInsertMethod =
            typeof(ObjectList).GetMethod(
                "Insert",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                new[] { typeof(IDocumentObject), typeof(int), typeof(Dictionary<Guid, Guid>) },
                null);

        private static readonly FieldInfo? ObjectListObjectsField =
            typeof(ObjectList).GetField("_objects", BindingFlags.Instance | BindingFlags.NonPublic);

        private static readonly FieldInfo? RecordActionsField =
            typeof(Grasshopper2.Undo.Record).GetField("_actions", BindingFlags.Instance | BindingFlags.NonPublic);

        private Gh2Result BuildBlockedSolveResponse(
            SolveSettlementResult settlement,
            string operationId,
            bool committed,
            string? createdObjectId = null)
        {
            var finalState = settlement.BlockedStatus == 409 ? "conflict" : "policy_blocked";
            _ops.Complete(operationId, "failed", committed, finalState, settlement.ErrorMessage);
            object details = createdObjectId != null
                ? new { editCommitted = committed, solveBlockedByPolicy = settlement.BlockedStatus != 409, epoch = settlement.PostEpoch, objectId = createdObjectId }
                : new { editCommitted = committed, solveBlockedByPolicy = settlement.BlockedStatus != 409, epoch = settlement.PostEpoch };
            return Gh2Responses.Error(
                settlement.BlockedStatus,
                settlement.BlockedCode!,
                settlement.ErrorMessage!,
                settlement.BlockedNextAction!,
                changed: committed,
                operationId: operationId,
                details: details);
        }

        private Gh2Result HandleUiDispatchTimeout(string operationId, bool committed, UiDispatchInProgressException uiEx)
        {
            _ops.MarkTimedOutCancelling(operationId, committed, uiEx.Message, state: "timed_out_running");
            if (committed)
            {
                return Gh2Responses.Error(
                    504,
                    "ui_dispatch_in_progress",
                    uiEx.Message,
                    "Poll gh2_status(operation_id=...) and gh2_snapshot before retrying.",
                    changed: true,
                    operationId: operationId,
                    details: new { editCommitted = true, uiDispatchInProgress = true, timedOut = true });
            }

            return Gh2Responses.ErrorIndeterminateChange(
                504,
                "ui_dispatch_in_progress",
                uiEx.Message,
                "Poll gh2_status(operation_id=...) and gh2_snapshot before retrying.",
                operationId: operationId,
                details: new { uiDispatchInProgress = true, timedOut = true });
        }

        private (int Status, string Code, string Message, string NextAction)? ValidateDocumentTargetsOnUiThread(Document doc)
        {
            var visited = new HashSet<Guid>();
            return ValidateDocumentTargetsRecursive(doc, visited);
        }

        private (int Status, string Code, string Message, string NextAction)? ValidateDocumentTargetsRecursive(Document doc, HashSet<Guid> visited)
        {
            if (!visited.Add(doc.Identity))
            {
                return null;
            }

            foreach (var obj in doc.Objects.Forwards)
            {
                if (obj.Activity == ObjectActivity.Disabled)
                {
                    continue;
                }

                if (obj is Listen li)
                {
                    var st = new SimListenState(li.DependencyIndex, li.DependencyA, li.DependencyB, li.DependencyC, li.DependencyD);
                    var lErr = ValidateListenStateAgainstPolicy(doc, st, explicitFallbackTarget: null, opIdx: -1);
                    if (lErr != null)
                    {
                        return lErr;
                    }
                }
                else if (obj is Shout sh && sh.StreamData && !string.IsNullOrWhiteSpace(sh.StreamPath))
                {
                    if (_policy.IsProtectedInternalWritePath(sh.StreamPath, out var reason))
                    {
                        return (403, "protected_internal_path",
                            reason ?? $"Shout '{sh.UserName}' stream_path targets a protected internal path.",
                            "Disable streaming or choose a stream_path outside Rook's internal GH2 data store.");
                    }

                    var pathCheck = _policy.CheckPathAgainstPolicy(sh.StreamPath, forWrite: true);
                    if (!pathCheck.Allowed)
                    {
                        return (403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                            pathCheck.Message ?? $"Shout '{sh.UserName}' stream_path denied by policy.",
                            "Disable streaming or choose a stream_path within configured trusted roots.");
                    }
                }
                else if (obj is DataToFile dtf && !string.IsNullOrWhiteSpace(dtf.FilePath))
                {
                    if (_policy.IsProtectedInternalWritePath(dtf.FilePath, out var reason))
                    {
                        return (403, "protected_internal_path",
                            reason ?? $"DataToFile '{dtf.UserName}' targets a protected internal path.",
                            "Choose a FilePath outside Rook's internal GH2 data store.");
                    }

                    var pathCheck = _policy.CheckPathAgainstPolicy(dtf.FilePath, forWrite: true);
                    if (!pathCheck.Allowed)
                    {
                        return (403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                            pathCheck.Message ?? $"DataToFile '{dtf.UserName}' destination denied by policy.",
                            "Choose a FilePath within configured trusted roots.");
                    }
                }
                else if (obj is DataFromFile dff)
                {
                    var srcPath = dff.GetFile(dff.ActiveSlot);
                    if (!string.IsNullOrWhiteSpace(srcPath))
                    {
                        var pathCheck = _policy.CheckPathAgainstPolicy(srcPath, forWrite: false);
                        if (!pathCheck.Allowed)
                        {
                            return (403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                                pathCheck.Message ?? $"DataFromFile '{dff.UserName}' source denied by policy.",
                                "Choose a source file within configured trusted roots.");
                        }
                    }
                }
                else if (obj is Cluster cluster && cluster.InnerDocument != null)
                {
                    var innerErr = ValidateDocumentTargetsRecursive(cluster.InnerDocument, visited);
                    if (innerErr != null)
                    {
                        return innerErr;
                    }
                }
            }

            return null;
        }

        private Gh2Result? VerifyRhinoSerialOnUiThread(uint? expectedRhinoSerial)
        {
            if (!expectedRhinoSerial.HasValue)
            {
                return null;
            }

            var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
            if (actualSerial != expectedRhinoSerial.Value)
            {
                return Gh2Responses.Error(
                    409,
                    "rhino_doc_serial_mismatch",
                    $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                    "Refresh rhino_sessions / gh2_status and rebind before retrying.");
            }

            return null;
        }

        private static bool TryParseExpectedRhinoDocSerial(JsonElement req, out uint? serial, out Gh2Result? error)
        {
            serial = null;
            error = null;

            bool TryReadUintField(string name, out uint? val, out Gh2Result? fieldErr)
            {
                val = null;
                fieldErr = null;
                if (req.ValueKind != JsonValueKind.Object || !req.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
                {
                    return true;
                }

                if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out var raw) || raw < 0 || raw > uint.MaxValue)
                {
                    fieldErr = Gh2Responses.Error(
                        400,
                        "invalid_rhino_doc_serial",
                        $"Parameter '{name}' must be an integer in [0, {uint.MaxValue}].",
                        "Pass the numeric RuntimeSerialNumber from rhino_sessions or gh2_status.");
                    return false;
                }

                val = (uint)raw;
                return true;
            }

            if (!TryReadUintField("rhino_doc_serial", out var s1, out error))
            {
                return false;
            }
            if (!TryReadUintField("documentSerialNumber", out var s2, out error))
            {
                return false;
            }

            if (s1.HasValue && s2.HasValue && s1.Value != s2.Value)
            {
                error = Gh2Responses.Error(
                    400,
                    "invalid_rhino_doc_serial",
                    $"Conflicting rhino_doc_serial ({s1.Value}) and documentSerialNumber ({s2.Value}) values.",
                    "Supply a single consistent Rhino document serial number.");
                return false;
            }

            serial = s1 ?? s2;
            return true;
        }

        private static StoredPath? ToStoredPath(FileSystemPath? fsp)
        {
            if (fsp == null)
            {
                return null;
            }
            return new StoredPath(fsp.Folders ?? Array.Empty<string>(), fsp.File ?? "", fsp.Extension ?? "");
        }

        private static readonly Type? SliderNumberUndoActionType =
            typeof(NumberSliderObject).GetNestedType("SliderNumberUndoAction", BindingFlags.NonPublic | BindingFlags.Public);

        private static readonly Type? SliderLimitsUndoActionType =
            typeof(NumberSliderObject).GetNestedType("SliderLimitsUndoAction", BindingFlags.NonPublic | BindingFlags.Public);

        private static Grasshopper2.Undo.Action CreateSliderNumberUndoAction(NumberSliderObject slider)
        {
            if (SliderNumberUndoActionType != null &&
                Activator.CreateInstance(SliderNumberUndoActionType, slider) is Grasshopper2.Undo.Action act)
            {
                return act;
            }
            throw new InvalidOperationException("GH2 NumberSliderObject.SliderNumberUndoAction could not be instantiated.");
        }

        private static Grasshopper2.Undo.Action CreateSliderLimitsUndoAction(NumberSliderObject slider)
        {
            if (SliderLimitsUndoActionType != null &&
                Activator.CreateInstance(SliderLimitsUndoActionType, slider) is Grasshopper2.Undo.Action act)
            {
                return act;
            }
            throw new InvalidOperationException("GH2 NumberSliderObject.SliderLimitsUndoAction could not be instantiated.");
        }

        private static object? FormatDataItem(object? item)
        {
            if (item == null) return null;
            if (item is bool or int or long or double or float or decimal or string)
            {
                return item;
            }
            return new { type = item.GetType().FullName, text = item.ToString() };
        }

        private static object? SerializeAbsRelPaths(AbsRelPaths? paths)
        {
            if (paths == null)
            {
                return null;
            }
            return new
            {
                absolute = paths.HasAbsolute ? paths.Absolute?.ToString() : null,
                relative = paths.HasRelative ? paths.Relative?.ToString() : null,
            };
        }

        private static bool TryParseListenDependency(JsonElement opItem, out Listen.Dependency dep, out bool hasSlot)
        {
            dep = Listen.Dependency.Local;
            hasSlot = false;
            if (!opItem.TryGetProperty("slot", out var slotEl) || slotEl.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            hasSlot = true;
            if (slotEl.ValueKind == JsonValueKind.Number && slotEl.TryGetInt32(out var slotInt))
            {
                switch (slotInt)
                {
                    case 0: dep = Listen.Dependency.FileA; return true;
                    case 1: dep = Listen.Dependency.FileB; return true;
                    case 2: dep = Listen.Dependency.FileC; return true;
                    case 3: dep = Listen.Dependency.FileD; return true;
                    case -1: dep = Listen.Dependency.Local; return true;
                    default: return false;
                }
            }

            if (slotEl.ValueKind == JsonValueKind.String)
            {
                var raw = (slotEl.GetString() ?? "").Trim().ToLowerInvariant();
                switch (raw)
                {
                    case "a":
                    case "filea":
                    case "0":
                        dep = Listen.Dependency.FileA; return true;
                    case "b":
                    case "fileb":
                    case "1":
                        dep = Listen.Dependency.FileB; return true;
                    case "c":
                    case "filec":
                    case "2":
                        dep = Listen.Dependency.FileC; return true;
                    case "d":
                    case "filed":
                    case "3":
                        dep = Listen.Dependency.FileD; return true;
                    case "local":
                    case "-1":
                        dep = Listen.Dependency.Local; return true;
                    default:
                        return false;
                }
            }

            return false;
        }

        private static Guid ParseGuidOrEmpty(string? raw) => Guid.TryParse(raw, out var g) ? g : Guid.Empty;

        private static string? GetString(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;

        private static bool? GetBool(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) &&
               (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)
                ? p.GetBoolean()
                : null;

        private static int? GetInt(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
                ? v
                : null;

        private static long? GetInt64(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)
                ? v
                : null;

        private static double? GetDouble(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v)
                ? v
                : null;
    }
}
