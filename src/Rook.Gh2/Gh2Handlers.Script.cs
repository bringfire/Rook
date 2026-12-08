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
        private Gh2Result HandleCreateScript(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_create_script requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var title = GetString(req, "title") ?? "";
            var body = GetString(req, "body") ?? "";
            var x = (float)(GetDouble(req, "x") ?? 0.0);
            var y = (float)(GetDouble(req, "y") ?? 0.0);
            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            var inputs = ParsePinSpecs(req, "inputs");
            var outputs = ParsePinSpecs(req, "outputs");
            var (valid, valErrCode, valErrMsg) = Gh2ScriptValidator.ValidatePinsAndBody(title, body, inputs, outputs);
            if (!valid)
            {
                return Gh2Responses.Error(400, valErrCode!, valErrMsg!, "Fix pin names/access ('item' only) or RunScript body and retry.");
            }

            var csType = _runtime.CSharpComponentType;
            var createMethod = csType?.GetMethod("Create", new[] { typeof(string), typeof(string) });
            if (createMethod == null)
            {
                return Gh2Responses.Error(503, "csharp_component_type_unavailable", "G2ScriptComponents CSharpComponent.Create was not resolved.", "Call gh2_status to inspect loaded GH2 plugins.");
            }

            if (!_ops.TryReserve("create_script", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            Document? targetDoc = null;
            bool scriptCommitted = false;
            try
            {
                var createRes = _runtime.RunOnUiThreadTracked(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return new CreateScriptUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                "", "", 0L, false, new List<object>(), new List<object>());
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new CreateScriptUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            "", "", 0L, false, new List<object>(), new List<object>());
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new CreateScriptUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot and retry.", "", "", curEpoch, false, new List<object>(), new List<object>());
                    }

                    if (createMethod.Invoke(null, new object[] { title, body }) is not Component comp)
                    {
                        return new CreateScriptUiResult(500, "create_script_failed", "CSharpComponent.Create returned null or non-Component.",
                            "Verify script syntax.", "", "", curEpoch, false, new List<object>(), new List<object>());
                    }

                    var dropped = false;
                    var undoCommitted = false;
                    var scopeExited = false;
                    var scriptLease = _runtime.EnterRookMutationScope(doc);
                    try
                    {
                        var al = new ActionList();
                        doc.Methods.DropObject(comp, new EtoPointF(x, y), al);
                        dropped = true;

                        while (comp.Parameters.InputCount < inputs.Count)
                        {
                            comp.DoCreateParameter(Side.Input, comp.Parameters.InputCount, al);
                        }
                        while (comp.Parameters.InputCount > inputs.Count && comp.CanRemoveParameter(Side.Input, comp.Parameters.InputCount - 1))
                        {
                            comp.DoRemoveParameter(Side.Input, comp.Parameters.InputCount - 1, al);
                        }

                        for (var i = 0; i < inputs.Count; i++)
                        {
                            var p = comp.Parameters.Input(i);
                            SetPinNames(p, inputs[i].Name);
                        }

                        // Output 0 is ConsoleOutParameter; map requested outputs to physical 1..outputs.Count
                        var targetOutTotal = 1 + outputs.Count;
                        while (comp.Parameters.OutputCount < targetOutTotal)
                        {
                            comp.DoCreateParameter(Side.Output, comp.Parameters.OutputCount, al);
                        }
                        while (comp.Parameters.OutputCount > targetOutTotal && comp.CanRemoveParameter(Side.Output, comp.Parameters.OutputCount - 1))
                        {
                            comp.DoRemoveParameter(Side.Output, comp.Parameters.OutputCount - 1, al);
                        }

                        for (var i = 0; i < outputs.Count; i++)
                        {
                            var p = comp.Parameters.Output(1 + i);
                            SetPinNames(p, outputs[i].Name);
                        }

                        comp.VariableParameterMaintenance();
                        doc.Undo.Do(new VerbNoun("Create", "CSharpScript"), al);
                        undoCommitted = true;

                        var inList = comp.Parameters.Inputs
                            .Select((p, idx) => (object)new { index = idx, paramId = p.InstanceId.ToString("D"), name = p.UserName, variableName = GetVariableName(p) })
                            .ToList();
                        var outList = comp.Parameters.Outputs
                            .Skip(1)
                            .Select((p, idx) => (object)new { index = 1 + idx, paramId = p.InstanceId.ToString("D"), name = p.UserName, variableName = GetVariableName(p) })
                            .ToList();
                        var consoleOutId = comp.Parameters.OutputCount > 0 ? comp.Parameters.Output(0).InstanceId.ToString("D") : "";
                        scopeExited = true;
                        var nextEpoch = _runtime.ExitRookMutationScope(doc, scriptLease, mutated: true);

                        return new CreateScriptUiResult(200, "", "", "", comp.InstanceId.ToString("D"), consoleOutId, nextEpoch, true, inList, outList);
                    }
                    catch (Exception ex)
                    {
                        bool compensated;
                        if (undoCommitted)
                        {
                            compensated = false;
                        }
                        else if (!dropped)
                        {
                            compensated = true;
                        }
                        else
                        {
                            try
                            {
                                doc.Objects.Remove(comp);
                                compensated = doc.Objects.Find(comp.InstanceId) == null;
                            }
                            catch
                            {
                                compensated = false;
                            }
                        }

                        var persisted = dropped && !compensated;
                        scopeExited = true;
                        var failEpoch = _runtime.ExitRookMutationScope(doc, scriptLease, mutated: persisted);
                        return new CreateScriptUiResult(500, "create_script_failed", ex.Message, "Check RunScript pins and retry.",
                            persisted ? comp.InstanceId.ToString("D") : "", "", failEpoch, persisted, new List<object>(), new List<object>());
                    }
                    finally
                    {
                        if (!scopeExited)
                        {
                            scopeExited = true;
                            _runtime.ExitRookMutationScope(doc, scriptLease, mutated: dropped || undoCommitted);
                        }
                    }
                },
                onLateComplete: (lateRes, lateEx) =>
                {
                    if (lateEx != null || lateRes == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", false, message: lateEx?.Message ?? "Late create_script UI dispatch failed.");
                    }
                    else if (lateRes.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", lateRes.Changed, message: lateRes.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", true, "late_ui_settled_unsolved",
                            $"Late create_script finished ({lateRes.ObjectId}); inspect gh2_snapshot.", extra: new { objectId = lateRes.ObjectId });
                    }
                });

                if (createRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", createRes.Changed, message: createRes.ErrMsg);
                    return Gh2Responses.Error(createRes.Status, createRes.ErrCode, createRes.ErrMsg, createRes.Next,
                        changed: createRes.Changed, operationId: opRecord.OperationId,
                        details: !string.IsNullOrWhiteSpace(createRes.ObjectId)
                            ? new { objectId = createRes.ObjectId, epoch = createRes.Epoch }
                            : null);
                }

                scriptCommitted = true;
                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage),
                        expectedPreSolveEpoch: createRes.Epoch,
                        expectedRhinoSerial: expectedRhinoSerial,
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread);
                    if (settlement.BlockedStatus != 0)
                    {
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: true, createdObjectId: createRes.ObjectId);
                    }

                    if (settlement.TimedOut)
                    {
                        _ops.MarkTimedOutCancelling(opRecord!.OperationId, true, settlement.ErrorMessage!);
                        return Gh2Responses.Error(
                            504,
                            "solve_timed_out",
                            settlement.ErrorMessage!,
                            "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                            changed: true,
                            operationId: opRecord.OperationId,
                            details: new { editCommitted = true, timedOut = true, objectId = createRes.ObjectId, epoch = settlement.PostEpoch });
                    }
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                var effectiveMax = Math.Min(Gh2Responses.MaxAllowedBytes, maxCapacityBytes > 0 ? maxCapacityBytes : Gh2Responses.MaxAllowedBytes);
                var fullCreateRes = Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    objectId = createRes.ObjectId,
                    consoleOutputId = createRes.ConsoleOutId,
                    title,
                    inputs = createRes.InPins,
                    outputs = createRes.OutPins,
                    epoch = solve ? settlement?.PostEpoch : createRes.Epoch,
                    postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                    operationId = opRecord.OperationId,
                    changed = true,
                    solveState = settlement?.SolveState ?? "not_requested",
                    solutionId = settlement?.SolutionId,
                    concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                });
                if (Gh2Json.Utf8ByteCount(fullCreateRes.ResponseJson) <= effectiveMax)
                {
                    return fullCreateRes;
                }

                return Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    objectId = createRes.ObjectId,
                    consoleOutputId = createRes.ConsoleOutId,
                    epoch = solve ? settlement?.PostEpoch : createRes.Epoch,
                    postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                    operationId = opRecord.OperationId,
                    changed = true,
                    pinsOmitted = true,
                    inputCount = createRes.InPins.Count,
                    outputCount = createRes.OutPins.Count,
                    solveState = settlement?.SolveState ?? "not_requested",
                    solutionId = settlement?.SolutionId,
                    concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, scriptCommitted, uiEx);
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", scriptCommitted, message: ex.Message);
                return Gh2Responses.Error(500, "create_script_failed", ex.Message, "Check RunScript body syntax and retry.",
                    changed: scriptCommitted, operationId: opRecord.OperationId);
            }
        }

        private static void SetPinNames(IParameter p, string name)
        {
            p.UserName = name;
            var prop = p.GetType().GetProperty("VariableName");
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(p, name);
            }
        }

        private static string? GetVariableName(IParameter p)
        {
            return p.GetType().GetProperty("VariableName")?.GetValue(p) as string;
        }

        private static List<ScriptPinSpec> ParsePinSpecs(JsonElement req, string key)
        {
            var list = new List<ScriptPinSpec>();
            if (!req.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(new ScriptPinSpec(item.GetString() ?? ""));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new ScriptPinSpec(GetString(item, "name") ?? "", GetString(item, "access") ?? "item"));
                }
            }
            return list;
        }

    }
}
