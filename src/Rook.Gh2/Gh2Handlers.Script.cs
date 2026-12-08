using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Grasshopper2.Components;
using Grasshopper2.Doc;
using Grasshopper2.Parameters;
using Grasshopper2.UI;
using Grasshopper2.Undo;
using GrasshopperIO;
using Rhino.Geometry;
using Rook.Gh2.Support;
using EtoPointF = Eto.Drawing.PointF;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private static readonly ConcurrentDictionary<string, object?> ParamTypeCache = new(StringComparer.Ordinal);
        private static readonly object?[] NoMethodArgs = Array.Empty<object?>();

        private static readonly IReadOnlyDictionary<string, (string[] Candidates, Type? ClrType)> TypeHintLookup =
            new Dictionary<string, (string[] Candidates, Type? ClrType)>(StringComparer.Ordinal)
            {
                ["object"] = (new[] { "object", "System.Object" }, typeof(object)),
                ["double"] = (new[] { "double", "System.Double" }, typeof(double)),
                ["int"] = (new[] { "int", "System.Int32" }, typeof(int)),
                ["bool"] = (new[] { "bool", "System.Boolean" }, typeof(bool)),
                ["string"] = (new[] { "string", "System.String" }, typeof(string)),
                ["Point3d"] = (new[] { "Point3d", "Rhino.Geometry.Point3d" }, typeof(Point3d)),
                ["Vector3d"] = (new[] { "Vector3d", "Rhino.Geometry.Vector3d" }, typeof(Vector3d)),
                ["Plane"] = (new[] { "Plane", "Rhino.Geometry.Plane" }, typeof(Plane)),
                ["Interval"] = (new[] { "Interval", "Rhino.Geometry.Interval" }, typeof(Interval)),
                ["Line"] = (new[] { "Line", "Rhino.Geometry.Line" }, typeof(Line)),
                ["Circle"] = (new[] { "Circle", "Rhino.Geometry.Circle" }, typeof(Circle)),
                ["Curve"] = (new[] { "Curve", "Rhino.Geometry.Curve" }, typeof(Curve)),
                ["Surface"] = (new[] { "Surface", "Rhino.Geometry.Surface" }, typeof(Surface)),
                ["Brep"] = (new[] { "Brep", "Rhino.Geometry.Brep" }, typeof(Brep)),
                ["Mesh"] = (new[] { "Mesh", "Rhino.Geometry.Mesh" }, typeof(Mesh)),
                ["Box"] = (new[] { "Box", "Rhino.Geometry.Box" }, typeof(Box)),
                ["GeometryBase"] = (new[] { "GeometryBase", "Rhino.Geometry.GeometryBase" }, typeof(GeometryBase)),
                ["Color"] = (new[] { "System.Drawing.Color", "Eto.Drawing.Color", "Color" }, typeof(System.Drawing.Color)),
            };

        private static readonly string[] ScriptParamSearchNamespaces =
        {
            "System",
            "Rhino.Geometry",
            "System.Drawing",
            "Eto.Drawing",
        };

        private sealed record UpdateScriptPinSnapshot(
            Guid ParamId,
            string UserName,
            string? VariableName,
            Access Access,
            object? ParamTypeObj);

        private sealed record UpdateScriptUiResult(
            int Status,
            string ErrCode,
            string ErrMsg,
            string Next,
            string ObjectId,
            string ConsoleOutId,
            string Language,
            string Title,
            long Epoch,
            bool Changed,
            List<object> InPins,
            List<object> OutPins,
            int PreservedWireCount,
            int DisconnectedWireCount,
            object? ErrorDetails = null);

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

            var rawLang = GetString(req, "language");
            if (!Gh2ScriptValidator.TryNormalizeLanguage(rawLang, out var language))
            {
                return Gh2Responses.Error(
                    400,
                    "unsupported_script_language",
                    $"Unsupported script language '{rawLang}'. Use 'csharp' or 'python3'.",
                    "Set language to 'csharp' or 'python3'.");
            }

            var title = GetString(req, "title") ?? "";
            var body = GetString(req, "body") ?? "";
            var x = (float)(GetDouble(req, "x") ?? 0.0);
            var y = (float)(GetDouble(req, "y") ?? 0.0);
            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));
            var receiptMaxBytes = GetInt(req, "max_bytes") is int reqMaxCreate
                ? Gh2Responses.NormalizeMaxBytes(reqMaxCreate, maxCapacityBytes)
                : maxCapacityBytes;

            if (!TryParsePinSpecs(req, "inputs", requirePresent: false, out var inputsOpt, out var inParseErr))
            {
                return inParseErr!;
            }
            if (!TryParsePinSpecs(req, "outputs", requirePresent: false, out var outputsOpt, out var outParseErr))
            {
                return outParseErr!;
            }

            var inputs = inputsOpt ?? new List<ScriptPinSpec>();
            var outputs = outputsOpt ?? new List<ScriptPinSpec>();

            var (valid, valErrCode, valErrMsg) = Gh2ScriptValidator.ValidatePinsAndBody(title, body, inputs, outputs, language);
            if (!valid)
            {
                return Gh2Responses.Error(400, valErrCode!, valErrMsg!,
                    "Fix pin names/access ('item', 'list', 'tree'), type_hint allowlist, or script body and retry.");
            }

            var compType = language == "python3" ? _runtime.Python3ComponentType : _runtime.CSharpComponentType;
            var createMethod = compType?.GetMethod("Create", new[] { typeof(string), typeof(string) });
            if (createMethod == null)
            {
                return language == "python3"
                    ? Gh2Responses.Error(503, "python3_component_type_unavailable",
                        "G2ScriptComponents Python3Component.Create was not resolved.",
                        "Call gh2_status to inspect python3ScriptReady and loaded GH2 plugins.")
                    : Gh2Responses.Error(503, "csharp_component_type_unavailable",
                        "G2ScriptComponents CSharpComponent.Create was not resolved.",
                        "Call gh2_status to inspect loaded GH2 plugins.");
            }

            if (!_ops.TryReserve("create_script", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            var deadline = Gh2Deadline.Start(timeoutMs);
            Document? targetDoc = null;
            var scriptCommitted = false;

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
                                "", "", language, 0L, false, new List<object>(), new List<object>());
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new CreateScriptUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            "", "", language, 0L, false, new List<object>(), new List<object>());
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new CreateScriptUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot and retry.", "", "", language, curEpoch, false, new List<object>(), new List<object>());
                    }

                    // Pre-resolve every requested type_hint before mutating the document.
                    var resolvedHints = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var spec in inputs.Concat(outputs))
                    {
                        Gh2ScriptValidator.TryNormalizeTypeHint(spec.TypeHint, out var normHint);
                        if (!resolvedHints.ContainsKey(normHint))
                        {
                            if (!TryResolveParamType(normHint, _runtime.ScriptParamType, _runtime.ScriptVariableParameterType, out var ptObj, out var ptErr))
                            {
                                return new CreateScriptUiResult(400, "unsupported_type_hint",
                                    ptErr ?? $"Could not resolve type_hint '{normHint}' on Rhino 9 runtime.",
                                    "Use one of the documented type_hint allowlist values.",
                                    "", "", language, curEpoch, false, new List<object>(), new List<object>());
                            }
                            resolvedHints[normHint] = ptObj;
                        }
                    }

                    if (createMethod.Invoke(null, new object[] { title, body }) is not Component comp)
                    {
                        return new CreateScriptUiResult(500, "create_script_failed", $"{compType!.Name}.Create returned null or non-Component.",
                            "Verify script title and body.", "", "", language, curEpoch, false, new List<object>(), new List<object>());
                    }

                    var iscType = GetIScriptInterface(comp);
                    var langSpec = iscType?.GetProperty("LanguageSpec")?.GetValue(comp);

                    var dropped = false;
                    var undoCommitted = false;
                    var scopeExited = false;
                    var scriptLease = _runtime.EnterRookMutationScope(doc);
                    try
                    {
                        var al = new ActionList();
                        doc.Methods.DropObject(comp, new EtoPointF(x, y), al);
                        dropped = true;

                        comp.UserName = title;
                        if (iscType != null)
                        {
                            WriteScriptText(comp, iscType, body);
                        }
                        foreach (var marshalPropName in new[] { "MarshalInputs", "MarshalOutputs", "MarshalGuids" })
                        {
                            var mp = comp.GetType().GetProperty(marshalPropName, BindingFlags.Instance | BindingFlags.Public);
                            if (mp != null && mp.CanWrite && mp.PropertyType == typeof(bool))
                            {
                                mp.SetValue(comp, true);
                            }
                        }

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
                            Gh2ScriptValidator.TryNormalizeAccess(inputs[i].Access, out var normAcc);
                            Gh2ScriptValidator.TryNormalizeTypeHint(inputs[i].TypeHint, out var normHint);
                            SetPinNames(p, inputs[i].Name);
                            ApplyPinAccessAndTypeHint(p, langSpec, normAcc, normHint, resolvedHints[normHint]);
                        }

                        // Preserve physical output 0 if it is ConsoleOutParameter
                        var hasConsoleOut = comp.Parameters.OutputCount > 0 && IsConsoleOutput(comp.Parameters.Output(0));
                        var outOffset = hasConsoleOut ? 1 : 0;
                        var targetOutTotal = outOffset + outputs.Count;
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
                            var p = comp.Parameters.Output(outOffset + i);
                            Gh2ScriptValidator.TryNormalizeAccess(outputs[i].Access, out var normAcc);
                            Gh2ScriptValidator.TryNormalizeTypeHint(outputs[i].TypeHint, out var normHint);
                            SetPinNames(p, outputs[i].Name);
                            ApplyPinAccessAndTypeHint(p, langSpec, normAcc, normHint, resolvedHints[normHint]);
                        }

                        comp.VariableParameterMaintenance();

                        for (var i = 0; i < inputs.Count; i++)
                        {
                            Gh2ScriptValidator.TryNormalizeTypeHint(inputs[i].TypeHint, out var normHint);
                            if (normHint != "auto" && !string.Equals(ReadPinTypeHint(comp.Parameters.Input(i)), normHint, StringComparison.Ordinal))
                            {
                                ApplyPinTypeHint(comp.Parameters.Input(i), langSpec, normHint, resolvedHints[normHint]);
                            }
                        }

                        for (var i = 0; i < outputs.Count; i++)
                        {
                            Gh2ScriptValidator.TryNormalizeTypeHint(outputs[i].TypeHint, out var normHint);
                            if (normHint != "auto" && !string.Equals(ReadPinTypeHint(comp.Parameters.Output(outOffset + i)), normHint, StringComparison.Ordinal))
                            {
                                ApplyPinTypeHint(comp.Parameters.Output(outOffset + i), langSpec, normHint, resolvedHints[normHint]);
                            }
                        }

                        doc.Undo.Do(new VerbNoun("Create", language == "python3" ? "Python3Script" : "CSharpScript"), al);
                        undoCommitted = true;

                        var inList = SerializePinReceipts(comp.Parameters.Inputs, startIndex: 0);
                        var outList = SerializePinReceipts(comp.Parameters.Outputs.Skip(outOffset), startIndex: outOffset);
                        var consoleOutId = hasConsoleOut ? comp.Parameters.Output(0).InstanceId.ToString("D") : "";
                        scopeExited = true;
                        var nextEpoch = _runtime.ExitRookMutationScope(doc, scriptLease, mutated: true);

                        return new CreateScriptUiResult(200, "", "", "", comp.InstanceId.ToString("D"), consoleOutId, language, nextEpoch, true, inList, outList);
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
                        return new CreateScriptUiResult(500, "create_script_failed", ex.Message, "Check script pins and retry.",
                            persisted ? comp.InstanceId.ToString("D") : "", "", language, failEpoch, persisted, new List<object>(), new List<object>());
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
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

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
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                        deadline: deadline);
                    if (settlement.BlockedStatus != 0)
                    {
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: true, createdObjectId: createRes.ObjectId);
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
                            details: new { editCommitted = true, timedOut = true, solveState = settlement.SolveState, objectId = createRes.ObjectId, epoch = settlement.PostEpoch });
                    }
                }

                var compileErrors = new List<object>();
                var compileErrorsTruncated = false;
                if (solve && targetDoc != null && Guid.TryParse(createRes.ObjectId, out var createdObjGuid))
                {
                    (compileErrors, compileErrorsTruncated) = TryReadScriptCompileErrors(targetDoc, createdObjGuid, deadline);
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                return BuildBudgetedCommittedReceipt(
                    receiptMaxBytes,
                    fullData: new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = createRes.ObjectId,
                        consoleOutputId = createRes.ConsoleOutId,
                        language = createRes.Language,
                        title,
                        inputs = createRes.InPins,
                        outputs = createRes.OutPins,
                        compileErrors,
                        compileErrorsTruncated,
                        epoch = solve ? settlement?.PostEpoch : createRes.Epoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    },
                    compactDataFactory: () => new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = createRes.ObjectId,
                        consoleOutputId = createRes.ConsoleOutId,
                        language = createRes.Language,
                        titleOmitted = true,
                        epoch = solve ? settlement?.PostEpoch : createRes.Epoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        pinsOmitted = true,
                        inputCount = createRes.InPins.Count,
                        outputCount = createRes.OutPins.Count,
                        compileErrorsCount = compileErrors.Count,
                        compileErrorsTruncated = compileErrors.Count > 0 || compileErrorsTruncated,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, scriptCommitted, uiEx);
            }
            catch (TimeoutException tEx)
            {
                _ops.Complete(opRecord!.OperationId, "failed", scriptCommitted, message: tEx.Message);
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", tEx.Message, "Poll gh2_status and retry.",
                    changed: scriptCommitted, operationId: opRecord.OperationId);
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", scriptCommitted, message: ex.Message);
                return Gh2Responses.Error(500, "create_script_failed", ex.Message, "Check script syntax/pins and retry.",
                    changed: scriptCommitted, operationId: opRecord.OperationId);
            }
        }

        private Gh2Result HandleUpdateScript(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_update_script requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var objectIdStr = GetString(req, "object_id");
            if (string.IsNullOrWhiteSpace(objectIdStr) || !Guid.TryParse(objectIdStr, out var objectGuid))
            {
                return Gh2Responses.Error(400, "invalid_object_id", "gh2_update_script requires a valid GUID 'object_id'.", "Pass object_id from gh2_snapshot or gh2_create_script.");
            }

            var hasTitle = req.TryGetProperty("title", out var titleEl) && titleEl.ValueKind != JsonValueKind.Null;
            string? newTitle = null;
            if (hasTitle)
            {
                if (titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
                {
                    return Gh2Responses.Error(400, "invalid_script_title", "If supplied, 'title' must be a non-empty string.", "Pass a valid title string or omit 'title'.");
                }
                newTitle = titleEl.GetString()!;
            }

            var hasBody = req.TryGetProperty("body", out var bodyEl) && bodyEl.ValueKind != JsonValueKind.Null;
            string? newBody = null;
            if (hasBody)
            {
                if (bodyEl.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(bodyEl.GetString()))
                {
                    return Gh2Responses.Error(400, "invalid_script_body", "If supplied, 'body' must be a non-empty string.", "Pass a valid script body or omit 'body'.");
                }
                newBody = bodyEl.GetString()!;
                if (Gh2Json.Utf8ByteCount(newBody) > 262_144)
                {
                    return Gh2Responses.Error(400, "script_body_too_large", "Script body exceeds 262144 UTF-8 bytes.", "Shorten the script body.");
                }
            }

            if (!TryParsePinSpecs(req, "inputs", requirePresent: false, out var declarativeInputs, out var inParseErr))
            {
                return inParseErr!;
            }
            if (!TryParsePinSpecs(req, "outputs", requirePresent: false, out var declarativeOutputs, out var outParseErr))
            {
                return outParseErr!;
            }
            if (!TryParsePinOps(req, out var pinOps, out var opParseErr))
            {
                return opParseErr!;
            }

            if ((declarativeInputs != null || declarativeOutputs != null) && pinOps != null)
            {
                return Gh2Responses.Error(400, "ambiguous_pin_update_mode",
                    "Cannot pass both declarative 'inputs'/'outputs' and imperative 'pin_ops' in the same gh2_update_script call.",
                    "Use either declarative 'inputs'/'outputs' OR imperative 'pin_ops'.");
            }

            if (!hasTitle && !hasBody && declarativeInputs == null && declarativeOutputs == null && pinOps == null)
            {
                return Gh2Responses.Error(400, "no_updates_specified",
                    "gh2_update_script requires at least one of: 'title', 'body', 'inputs', 'outputs', or 'pin_ops'.",
                    "Provide the fields to update.");
            }

            var disconnectRemovedPins = GetBool(req, "disconnect_removed_pins") ?? false;
            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));
            var receiptMaxBytes = GetInt(req, "max_bytes") is int reqMaxUpdate
                ? Gh2Responses.NormalizeMaxBytes(reqMaxUpdate, maxCapacityBytes)
                : maxCapacityBytes;

            if (!_ops.TryReserve("update_script", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            var deadline = Gh2Deadline.Start(timeoutMs);
            Document? targetDoc = null;
            var updateCommitted = false;

            try
            {
                var updateRes = _runtime.RunOnUiThreadTracked(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return new UpdateScriptUiResult(409, "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying.",
                                objectGuid.ToString("D"), "", "", "", 0L, false, new List<object>(), new List<object>(), 0, 0);
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new UpdateScriptUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            objectGuid.ToString("D"), "", "", "", 0L, false, new List<object>(), new List<object>(), 0, 0);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new UpdateScriptUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot and retry.", objectGuid.ToString("D"), "", "", "", curEpoch, false, new List<object>(), new List<object>(), 0, 0);
                    }

                    var targetObj = doc.Objects.Find(objectGuid);
                    if (targetObj == null)
                    {
                        return new UpdateScriptUiResult(404, "object_not_found", $"Object '{objectGuid:D}' was not found in document '{doc.Identity:D}'.",
                            "Refresh gh2_snapshot.", objectGuid.ToString("D"), "", "", "", curEpoch, false, new List<object>(), new List<object>(), 0, 0);
                    }

                    var iscType = GetIScriptInterface(targetObj);
                    if (targetObj is not Component comp || iscType == null)
                    {
                        return new UpdateScriptUiResult(400, "object_not_script",
                            $"Object '{objectGuid:D}' ({targetObj.GetType().Name}) is not a Grasshopper 2 script component.",
                            "Target a CSharpComponent or Python3Component.",
                            objectGuid.ToString("D"), "", "", "", curEpoch, false, new List<object>(), new List<object>(), 0, 0);
                    }

                    var langSpec = iscType.GetProperty("LanguageSpec")?.GetValue(comp);
                    var langContract = NormalizeLanguageSpecToContract(langSpec?.ToString(), comp);
                    var validatorLang = langContract == "python3" ? "python3" : "csharp";

                    var hasConsoleOut = comp.Parameters.OutputCount > 0 && IsConsoleOutput(comp.Parameters.Output(0));
                    var outOffset = hasConsoleOut ? 1 : 0;
                    var consoleOutId = hasConsoleOut ? comp.Parameters.Output(0).InstanceId.ToString("D") : "";

                    var allWiresSnapshot = doc.Objects.AllWires.ToList();
                    var wiredPinIds = new HashSet<Guid>();
                    foreach (var w in allWiresSnapshot)
                    {
                        wiredPinIds.Add(w.Source);
                        wiredPinIds.Add(w.Target);
                    }

                    var existingInputs = comp.Parameters.Inputs
                        .Select(p => new ExistingScriptPin(
                            p.InstanceId,
                            p.UserName ?? GetVariableName(p) ?? p.Nomen.Name,
                            MapGh2AccessToContract(p.Access),
                            ReadPinTypeHint(p),
                            wiredPinIds.Contains(p.InstanceId) || p.Inputs.Count > 0 || p.Outputs.Count > 0))
                        .ToList();

                    var existingOutputs = comp.Parameters.Outputs
                        .Skip(outOffset)
                        .Select(p => new ExistingScriptPin(
                            p.InstanceId,
                            p.UserName ?? GetVariableName(p) ?? p.Nomen.Name,
                            MapGh2AccessToContract(p.Access),
                            ReadPinTypeHint(p),
                            wiredPinIds.Contains(p.InstanceId) || p.Inputs.Count > 0 || p.Outputs.Count > 0))
                        .ToList();

                    var plan = Gh2ScriptValidator.PlanScriptPinUpdate(
                        validatorLang,
                        existingInputs,
                        existingOutputs,
                        declarativeInputs,
                        declarativeOutputs,
                        pinOps,
                        disconnectRemovedPins);

                    if (!plan.Valid)
                    {
                        return new UpdateScriptUiResult(plan.StatusCode, plan.ErrorCode!, plan.Message!,
                            plan.StatusCode == 409 ? "Disconnect wires or set disconnect_removed_pins=true." : "Fix pin specifications and retry.",
                            objectGuid.ToString("D"), consoleOutId, langContract, comp.UserName ?? "", curEpoch, false,
                            new List<object>(), new List<object>(), 0, 0,
                            plan.BlockedWiredPins.Count > 0
                                ? new { blockedWiredPins = plan.BlockedWiredPins.Select(b => new { paramId = b.ParamId.ToString("D"), side = b.Side, name = b.Name }).ToList() }
                                : null);
                    }

                    // Pre-resolve any requested/changed type_hints before mutating.
                    var existingHintById = existingInputs.Concat(existingOutputs).ToDictionary(e => e.ParamId, e => e.TypeHint);
                    var resolvedHints = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var plannedPin in plan.FinalInputs.Concat(plan.FinalOutputs))
                    {
                        var needsConverterUpdate = !plannedPin.ExistingParamId.HasValue ||
                            !existingHintById.TryGetValue(plannedPin.ExistingParamId.Value, out var prevHint) ||
                            !string.Equals(prevHint, plannedPin.TypeHint, StringComparison.Ordinal);

                        if (!needsConverterUpdate)
                        {
                            continue;
                        }

                        if (!resolvedHints.ContainsKey(plannedPin.TypeHint))
                        {
                            if (!TryResolveParamType(plannedPin.TypeHint, _runtime.ScriptParamType, _runtime.ScriptVariableParameterType, out var ptObj, out var ptErr))
                            {
                                return new UpdateScriptUiResult(400, "unsupported_type_hint",
                                    ptErr ?? $"Could not resolve type_hint '{plannedPin.TypeHint}' on Rhino 9 runtime.",
                                    "Use one of the documented type_hint allowlist values.",
                                    objectGuid.ToString("D"), consoleOutId, langContract, comp.UserName ?? "", curEpoch, false,
                                    new List<object>(), new List<object>(), 0, 0);
                            }
                            resolvedHints[plannedPin.TypeHint] = ptObj;
                        }
                    }

                    // Capture full pre-mutation state for symmetric Undo/Redo and exception rollback.
                    var beforeTitle = comp.UserName ?? comp.Nomen.Name ?? "";
                    var beforeBody = ReadScriptText(comp, iscType);
                    var beforeInputSnaps = comp.Parameters.Inputs.Select(CapturePinSnapshot).ToList();
                    var beforeOutputSnaps = comp.Parameters.Outputs.Skip(outOffset).Select(CapturePinSnapshot).ToList();
                    var beforeInputIds = beforeInputSnaps.Select(s => s.ParamId).ToList();
                    var beforeOutputIds = beforeOutputSnaps.Select(s => s.ParamId).ToList();
                    var beforeIncidentWires = CaptureIncidentWiresForSet(doc, new[] { comp }, out var priorOutputsByParam, out var priorInputsByParam);

                    var allComponentPinIds = new HashSet<Guid>(
                        comp.Parameters.Inputs.Select(p => p.InstanceId)
                            .Concat(comp.Parameters.Outputs.Select(p => p.InstanceId)));
                    var beforeWires = allWiresSnapshot
                        .Where(w => allComponentPinIds.Contains(w.Source) || allComponentPinIds.Contains(w.Target))
                        .Select(w => (w.Source, w.Target))
                        .ToList();

                    var removedInSet = new HashSet<Guid>(plan.RemovedInputIds);
                    var removedOutSet = new HashSet<Guid>(plan.RemovedOutputIds);
                    var expectedPreservedWires = beforeWires
                        .Where(w => !removedInSet.Contains(w.Target) && !removedOutSet.Contains(w.Source))
                        .ToList();

                    var disconnectedByRollback = new List<(IParameter Src, IParameter Dst)>();
                    var createdPinsForRollback = new List<(Side Side, IParameter Param)>();
                    var anyRemovedOrMutated = false;
                    var undoCommitted = false;
                    var scopeExited = false;
                    var scriptLease = _runtime.EnterRookMutationScope(doc);
                    var al = new ActionList();
                    try
                    {
                        var beforeAction = new ScriptUpdateStateUndoAction(
                            comp, iscType, langSpec, outOffset,
                            restoreBeforeOnUndo: true,
                            beforeTitle, beforeBody, beforeInputSnaps, beforeOutputSnaps);
                        al.Add(beforeAction);

                        var disconnectedWireCount = 0;

                        // Disconnect incoming/outgoing wires touching explicitly removed pins (only reachable when disconnect_removed_pins == true).
                        foreach (var rmInId in plan.RemovedInputIds)
                        {
                            var pin = comp.Parameters.Inputs.FirstOrDefault(p => p.InstanceId == rmInId);
                            if (pin == null) continue;
                            foreach (var srcId in allWiresSnapshot.Where(w => w.Target == rmInId).Select(w => w.Source).ToList())
                            {
                                var srcParam = FindParameterById(doc, srcId);
                                if (srcParam != null && Connections.Disconnect(srcParam, pin, al))
                                {
                                    anyRemovedOrMutated = true;
                                    disconnectedWireCount++;
                                    disconnectedByRollback.Add((srcParam, pin));
                                }
                            }
                            foreach (var dstId in allWiresSnapshot.Where(w => w.Source == rmInId).Select(w => w.Target).ToList())
                            {
                                var dstParam = FindParameterById(doc, dstId);
                                if (dstParam != null && Connections.Disconnect(pin, dstParam, al))
                                {
                                    anyRemovedOrMutated = true;
                                    disconnectedWireCount++;
                                    disconnectedByRollback.Add((pin, dstParam));
                                }
                            }
                        }

                        foreach (var rmOutId in plan.RemovedOutputIds)
                        {
                            var pin = comp.Parameters.Outputs.Skip(outOffset).FirstOrDefault(p => p.InstanceId == rmOutId);
                            if (pin == null) continue;
                            foreach (var dstId in allWiresSnapshot.Where(w => w.Source == rmOutId).Select(w => w.Target).ToList())
                            {
                                var dstParam = FindParameterById(doc, dstId);
                                if (dstParam != null && Connections.Disconnect(pin, dstParam, al))
                                {
                                    anyRemovedOrMutated = true;
                                    disconnectedWireCount++;
                                    disconnectedByRollback.Add((pin, dstParam));
                                }
                            }
                            foreach (var srcId in allWiresSnapshot.Where(w => w.Target == rmOutId).Select(w => w.Source).ToList())
                            {
                                var srcParam = FindParameterById(doc, srcId);
                                if (srcParam != null && Connections.Disconnect(srcParam, pin, al))
                                {
                                    anyRemovedOrMutated = true;
                                    disconnectedWireCount++;
                                    disconnectedByRollback.Add((srcParam, pin));
                                }
                            }
                        }

                        // Remove unwanted pins in descending physical index order.
                        var rmInIndices = comp.Parameters.Inputs
                            .Select((p, idx) => (p.InstanceId, idx))
                            .Where(x => removedInSet.Contains(x.InstanceId))
                            .Select(x => x.idx)
                            .OrderByDescending(idx => idx)
                            .ToList();
                        foreach (var idx in rmInIndices)
                        {
                            if (!comp.CanRemoveParameter(Side.Input, idx))
                            {
                                throw new InvalidOperationException($"Component refused removing input parameter at index {idx}.");
                            }
                            anyRemovedOrMutated = true;
                            comp.DoRemoveParameter(Side.Input, idx, al);
                        }

                        var rmOutIndices = comp.Parameters.Outputs
                            .Select((p, idx) => (p.InstanceId, idx))
                            .Where(x => x.idx >= outOffset && removedOutSet.Contains(x.InstanceId))
                            .Select(x => x.idx)
                            .OrderByDescending(idx => idx)
                            .ToList();
                        foreach (var idx in rmOutIndices)
                        {
                            if (!comp.CanRemoveParameter(Side.Output, idx))
                            {
                                throw new InvalidOperationException($"Component refused removing output parameter at index {idx}.");
                            }
                            anyRemovedOrMutated = true;
                            comp.DoRemoveParameter(Side.Output, idx, al);
                        }

                        // Create new pins and map final pins -> exact IParameter instances.
                        var currentInById = comp.Parameters.Inputs.ToDictionary(p => p.InstanceId);
                        var orderedInputParams = new List<IParameter>(plan.FinalInputs.Count);
                        foreach (var pSpec in plan.FinalInputs)
                        {
                            IParameter pin;
                            if (pSpec.ExistingParamId.HasValue)
                            {
                                pin = currentInById[pSpec.ExistingParamId.Value];
                            }
                            else
                            {
                                var insertAt = comp.Parameters.InputCount;
                                anyRemovedOrMutated = true;
                                comp.DoCreateParameter(Side.Input, insertAt, al);
                                pin = comp.Parameters.Input(comp.Parameters.InputCount - 1);
                                createdPinsForRollback.Add((Side.Input, pin));
                            }
                            orderedInputParams.Add(pin);
                        }

                        var currentOutById = comp.Parameters.Outputs.Skip(outOffset).ToDictionary(p => p.InstanceId);
                        var orderedOutputParams = new List<IParameter>(plan.FinalOutputs.Count);
                        foreach (var pSpec in plan.FinalOutputs)
                        {
                            IParameter pin;
                            if (pSpec.ExistingParamId.HasValue)
                            {
                                pin = currentOutById[pSpec.ExistingParamId.Value];
                            }
                            else
                            {
                                var insertAt = comp.Parameters.OutputCount;
                                anyRemovedOrMutated = true;
                                comp.DoCreateParameter(Side.Output, insertAt, al);
                                pin = comp.Parameters.Output(comp.Parameters.OutputCount - 1);
                                createdPinsForRollback.Add((Side.Output, pin));
                            }
                            orderedOutputParams.Add(pin);
                        }

                        // Apply pin names, access, and type hints IN PLACE on each matched/created IParameter.
                        for (var i = 0; i < plan.FinalInputs.Count; i++)
                        {
                            var pSpec = plan.FinalInputs[i];
                            var pin = orderedInputParams[i];
                            anyRemovedOrMutated = true;
                            SetPinNames(pin, pSpec.Name);
                            var applyHint = !pSpec.ExistingParamId.HasValue ||
                                !existingHintById.TryGetValue(pSpec.ExistingParamId.Value, out var prevHint) ||
                                !string.Equals(prevHint, pSpec.TypeHint, StringComparison.Ordinal);
                            ApplyPinAccessOnly(pin, pSpec.Access);
                            if (applyHint)
                            {
                                ApplyPinTypeHint(pin, langSpec, pSpec.TypeHint, resolvedHints[pSpec.TypeHint]);
                            }
                        }

                        for (var i = 0; i < plan.FinalOutputs.Count; i++)
                        {
                            var pSpec = plan.FinalOutputs[i];
                            var pin = orderedOutputParams[i];
                            anyRemovedOrMutated = true;
                            SetPinNames(pin, pSpec.Name);
                            var applyHint = !pSpec.ExistingParamId.HasValue ||
                                !existingHintById.TryGetValue(pSpec.ExistingParamId.Value, out var prevHint) ||
                                !string.Equals(prevHint, pSpec.TypeHint, StringComparison.Ordinal);
                            ApplyPinAccessOnly(pin, pSpec.Access);
                            if (applyHint)
                            {
                                ApplyPinTypeHint(pin, langSpec, pSpec.TypeHint, resolvedHints[pSpec.TypeHint]);
                            }
                        }

                        // Reorder pins if physical order does not yet match planned order.
                        ReorderComponentPinsVerified(comp, orderedInputParams, orderedOutputParams, outOffset);

                        // Apply title & body updates in place.
                        if (hasTitle && newTitle != null)
                        {
                            anyRemovedOrMutated = true;
                            comp.UserName = newTitle;
                        }
                        if (hasBody && newBody != null)
                        {
                            anyRemovedOrMutated = true;
                            WriteScriptText(comp, iscType, newBody);
                        }

                        comp.VariableParameterMaintenance();
                        for (var i = 0; i < plan.FinalInputs.Count; i++)
                        {
                            var pSpec = plan.FinalInputs[i];
                            if (pSpec.TypeHint != "auto" &&
                                resolvedHints.TryGetValue(pSpec.TypeHint, out var pt) &&
                                !string.Equals(ReadPinTypeHint(orderedInputParams[i]), pSpec.TypeHint, StringComparison.Ordinal))
                            {
                                ApplyPinTypeHint(orderedInputParams[i], langSpec, pSpec.TypeHint, pt);
                            }
                        }
                        for (var i = 0; i < plan.FinalOutputs.Count; i++)
                        {
                            var pSpec = plan.FinalOutputs[i];
                            if (pSpec.TypeHint != "auto" &&
                                resolvedHints.TryGetValue(pSpec.TypeHint, out var pt) &&
                                !string.Equals(ReadPinTypeHint(orderedOutputParams[i]), pSpec.TypeHint, StringComparison.Ordinal))
                            {
                                ApplyPinTypeHint(orderedOutputParams[i], langSpec, pSpec.TypeHint, pt);
                            }
                        }
                        comp.Expire();

                        var afterTitle = comp.UserName ?? comp.Nomen.Name ?? "";
                        var afterBody = ReadScriptText(comp, iscType);
                        var afterInputSnaps = comp.Parameters.Inputs.Select(CapturePinSnapshot).ToList();
                        var afterOutputSnaps = comp.Parameters.Outputs.Skip(outOffset).Select(CapturePinSnapshot).ToList();

                        var afterAction = new ScriptUpdateStateUndoAction(
                            comp, iscType, langSpec, outOffset,
                            restoreBeforeOnUndo: false,
                            afterTitle, afterBody, afterInputSnaps, afterOutputSnaps);
                        al.Add(afterAction);

                        doc.Undo.Do(new VerbNoun("Update", langContract == "python3" ? "Python3Script" : "CSharpScript"), al);
                        undoCommitted = true;

                        // Verify surviving wire endpoints explicitly.
                        var currentWireSet = new HashSet<(Guid Source, Guid Target)>(doc.Objects.AllWires.Select(w => (w.Source, w.Target)));
                        var preservedWireCount = expectedPreservedWires.Count(w => currentWireSet.Contains(w));
                        if (preservedWireCount != expectedPreservedWires.Count)
                        {
                            throw new InvalidOperationException(
                                $"Expected {expectedPreservedWires.Count} preserved wires after script update, but only {preservedWireCount} survived.");
                        }

                        var finalInList = SerializePinReceipts(comp.Parameters.Inputs, startIndex: 0);
                        var finalOutList = SerializePinReceipts(comp.Parameters.Outputs.Skip(outOffset), startIndex: outOffset);

                        scopeExited = true;
                        var nextEpoch = _runtime.ExitRookMutationScope(doc, scriptLease, mutated: true);
                        return new UpdateScriptUiResult(
                            200, "", "", "",
                            comp.InstanceId.ToString("D"),
                            consoleOutId,
                            langContract,
                            afterTitle,
                            nextEpoch,
                            true,
                            finalInList,
                            finalOutList,
                            preservedWireCount,
                            disconnectedWireCount);
                    }
                    catch (Exception ex)
                    {
                        var rollbackOk = false;
                        if (!undoCommitted && anyRemovedOrMutated)
                        {
                            try
                            {
                                // Reverse recorded ActionList entries in reverse order so removed pins return with original IDs and created pins are removed.
                                var actions = al.ToArray();
                                for (var i = actions.Length - 1; i >= 0; i--)
                                {
                                    actions[i].PrepareUndo(doc);
                                    actions[i].PerformUndo(doc);
                                }

                                var inRestored = ApplyPinSnapshotsAndOrder(comp, Side.Input, beforeInputSnaps, langSpec, 0);
                                var outRestored = ApplyPinSnapshotsAndOrder(comp, Side.Output, beforeOutputSnaps, langSpec, outOffset);

                                // Reconnect all prior incident wires and restore exact multi-source input ordering.
                                RestoreCapturedWires(beforeIncidentWires, priorOutputsByParam, priorInputsByParam);

                                comp.UserName = beforeTitle;
                                WriteScriptText(comp, iscType, beforeBody);
                                comp.VariableParameterMaintenance();
                                comp.Expire();

                                var postWires = new HashSet<(Guid, Guid)>(doc.Objects.AllWires.Select(w => (w.Source, w.Target)));
                                var inIdsOk = comp.Parameters.Inputs.Select(p => p.InstanceId).SequenceEqual(beforeInputIds);
                                var outIdsOk = comp.Parameters.Outputs.Skip(outOffset).Select(p => p.InstanceId).SequenceEqual(beforeOutputIds);
                                var orderOk = priorInputsByParam.All(kv =>
                                {
                                    var targetParam = FindParameterById(doc, kv.Key);
                                    return targetParam != null && targetParam.Inputs.Forwards.SequenceEqual(kv.Value);
                                });
                                rollbackOk = inRestored && outRestored &&
                                             inIdsOk && outIdsOk &&
                                             string.Equals(comp.UserName ?? comp.Nomen.Name ?? "", beforeTitle, StringComparison.Ordinal) &&
                                             string.Equals(ReadScriptText(comp, iscType), beforeBody, StringComparison.Ordinal) &&
                                             beforeWires.All(w => postWires.Contains(w)) &&
                                             orderOk;
                            }
                            catch
                            {
                                rollbackOk = false;
                            }
                        }
                        else if (!anyRemovedOrMutated)
                        {
                            rollbackOk = true;
                        }

                        var persisted = undoCommitted || (anyRemovedOrMutated && !rollbackOk);
                        scopeExited = true;
                        var failEpoch = _runtime.ExitRookMutationScope(doc, scriptLease, mutated: persisted);
                        return new UpdateScriptUiResult(500, "update_script_failed", ex.Message,
                            "Inspect gh2_snapshot and retry.",
                            comp.InstanceId.ToString("D"), consoleOutId, langContract, comp.UserName ?? "", failEpoch,
                            persisted, new List<object>(), new List<object>(), 0, 0);
                    }
                    finally
                    {
                        if (!scopeExited)
                        {
                            scopeExited = true;
                            _runtime.ExitRookMutationScope(doc, scriptLease, mutated: undoCommitted || anyRemovedOrMutated);
                        }
                    }
                },
                onLateComplete: (lateRes, lateEx) =>
                {
                    if (lateEx != null || lateRes == null)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", false, message: lateEx?.Message ?? "Late update_script UI dispatch failed.");
                    }
                    else if (lateRes.Status != 200)
                    {
                        _ops.Complete(opRecord!.OperationId, "failed", lateRes.Changed, message: lateRes.ErrMsg);
                    }
                    else
                    {
                        _ops.Complete(opRecord!.OperationId, "completed", true, "late_ui_settled_unsolved",
                            $"Late update_script finished ({lateRes.ObjectId}); inspect gh2_snapshot.", extra: new { objectId = lateRes.ObjectId });
                    }
                },
                timeoutMs: Math.Max(1, deadline.RemainingMs));

                if (updateRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", updateRes.Changed, message: updateRes.ErrMsg);
                    return Gh2Responses.Error(updateRes.Status, updateRes.ErrCode, updateRes.ErrMsg, updateRes.Next,
                        changed: updateRes.Changed, operationId: opRecord.OperationId, details: updateRes.ErrorDetails);
                }

                updateCommitted = true;
                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage),
                        expectedPreSolveEpoch: updateRes.Epoch,
                        expectedRhinoSerial: expectedRhinoSerial,
                        validateTargetsOnUiThread: ValidateDocumentTargetsOnUiThread,
                        deadline: deadline);
                    if (settlement.BlockedStatus != 0)
                    {
                        return BuildBlockedSolveResponse(settlement, opRecord!.OperationId, committed: true, createdObjectId: updateRes.ObjectId);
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
                            details: new { editCommitted = true, timedOut = true, solveState = settlement.SolveState, objectId = updateRes.ObjectId, epoch = settlement.PostEpoch });
                    }
                }

                var compileErrors = new List<object>();
                var compileErrorsTruncated = false;
                if (solve && targetDoc != null)
                {
                    (compileErrors, compileErrorsTruncated) = TryReadScriptCompileErrors(targetDoc, objectGuid, deadline);
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                return BuildBudgetedCommittedReceipt(
                    receiptMaxBytes,
                    fullData: new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = updateRes.ObjectId,
                        consoleOutputId = updateRes.ConsoleOutId,
                        language = updateRes.Language,
                        title = updateRes.Title,
                        inputsCount = updateRes.InPins.Count,
                        outputsCount = updateRes.OutPins.Count,
                        inputs = updateRes.InPins,
                        inputsTruncated = false,
                        outputs = updateRes.OutPins,
                        outputsTruncated = false,
                        preservedWireCount = updateRes.PreservedWireCount,
                        disconnectedWireCount = updateRes.DisconnectedWireCount,
                        compileErrors,
                        compileErrorsTruncated,
                        epoch = solve ? settlement?.PostEpoch : updateRes.Epoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    },
                    compactDataFactory: () => new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        objectId = updateRes.ObjectId,
                        consoleOutputId = updateRes.ConsoleOutId,
                        language = updateRes.Language,
                        titleOmitted = true,
                        inputsCount = updateRes.InPins.Count,
                        outputsCount = updateRes.OutPins.Count,
                        inputsTruncated = updateRes.InPins.Count > 0,
                        outputsTruncated = updateRes.OutPins.Count > 0,
                        preservedWireCount = updateRes.PreservedWireCount,
                        disconnectedWireCount = updateRes.DisconnectedWireCount,
                        compileErrorsCount = compileErrors.Count,
                        compileErrorsTruncated = compileErrors.Count > 0 || compileErrorsTruncated,
                        epoch = solve ? settlement?.PostEpoch : updateRes.Epoch,
                        postEpochObserved = solve ? (bool?)settlement!.PostEpoch.HasValue : true,
                        operationId = opRecord.OperationId,
                        changed = true,
                        solveState = settlement?.SolveState ?? "not_requested",
                        solutionId = settlement?.SolutionId,
                        concurrentEditDuringSolve = settlement?.ConcurrentEditDuringSolve,
                    });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return HandleUiDispatchTimeout(opRecord!.OperationId, updateCommitted, uiEx);
            }
            catch (TimeoutException tEx)
            {
                _ops.Complete(opRecord!.OperationId, "failed", updateCommitted, message: tEx.Message);
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", tEx.Message, "Poll gh2_status and retry.",
                    changed: updateCommitted, operationId: opRecord.OperationId);
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", updateCommitted, message: ex.Message);
                return Gh2Responses.Error(500, "update_script_failed", ex.Message, "Inspect gh2_snapshot and retry.",
                    changed: updateCommitted, operationId: opRecord.OperationId);
            }
        }

        private (List<object> Errors, bool Truncated) TryReadScriptCompileErrors(Document doc, Guid compId, Gh2Deadline deadline)
        {
            const int cap = 32;
            var budgetMs = deadline.CapMs(2000);
            if (budgetMs <= 0)
            {
                return (new List<object>(), false);
            }

            try
            {
                return _runtime.RunOnUiThreadTracked(() =>
                {
                    var obj = doc.Objects.Find(compId);
                    if (obj is not Component comp)
                    {
                        return (new List<object>(), false);
                    }

                    var errs = new List<object>();
                    void CollectTarget(IDocumentObject target, string scope)
                    {
                        var st = target.State;
                        if (st?.FaultException != null)
                        {
                            errs.Add(new
                            {
                                scope,
                                objectId = target.InstanceId.ToString("D"),
                                userName = target.UserName ?? target.Nomen.Name,
                                level = "Error",
                                text = st.FaultException.GetBaseException().Message,
                                info = st.FaultException.GetType().FullName ?? "FaultException",
                            });
                        }

                        var msgs = st?.Data?.Messages;
                        if (msgs != null)
                        {
                            for (var i = 0; i < msgs.Count; i++)
                            {
                                var m = msgs[i];
                                var lvl = m.Level.ToString();
                                if (string.Equals(lvl, "Error", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(lvl, "Critical", StringComparison.OrdinalIgnoreCase))
                                {
                                    errs.Add(new
                                    {
                                        scope,
                                        objectId = target.InstanceId.ToString("D"),
                                        userName = target.UserName ?? target.Nomen.Name,
                                        level = lvl,
                                        text = m.Text,
                                        info = m.Info,
                                    });
                                }
                            }
                        }
                    }

                    CollectTarget(comp, "component");
                    foreach (var p in comp.Parameters.Inputs) CollectTarget(p, "input_param");
                    foreach (var p in comp.Parameters.Outputs) CollectTarget(p, "output_param");

                    if (errs.Count > cap)
                    {
                        return (errs.Take(cap).ToList(), true);
                    }
                    return (errs, false);
                }, onLateComplete: null, timeoutMs: budgetMs);
            }
            catch
            {
                return (new List<object>(), false);
            }
        }

        private static List<object> SerializePinReceipts(IEnumerable<IParameter> parameters, int startIndex)
        {
            var list = new List<object>();
            var idx = startIndex;
            foreach (var p in parameters)
            {
                list.Add(new
                {
                    index = idx++,
                    paramId = p.InstanceId.ToString("D"),
                    name = p.UserName,
                    variableName = GetVariableName(p),
                    access = MapGh2AccessToContract(p.Access),
                    typeHint = ReadPinTypeHint(p),
                });
            }
            return list;
        }

        private static Type? GetIScriptInterface(IDocumentObject obj)
            => obj.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");

        private static string NormalizeLanguageSpecToContract(string? langSpec, IDocumentObject obj)
        {
            var spec = langSpec ?? "";
            var typeName = obj.GetType().FullName ?? "";
            if (spec.Contains("python", StringComparison.OrdinalIgnoreCase) ||
                typeName.Contains("Python", StringComparison.OrdinalIgnoreCase))
            {
                return "python3";
            }
            if (spec.Contains("csharp", StringComparison.OrdinalIgnoreCase) ||
                spec.Contains("cs@", StringComparison.OrdinalIgnoreCase) ||
                typeName.Contains("CSharp", StringComparison.OrdinalIgnoreCase))
            {
                return "csharp";
            }
            return "unknown";
        }

        private static bool IsConsoleOutput(IParameter p)
            => p.GetType().Name.Contains("ConsoleOut", StringComparison.OrdinalIgnoreCase);

        private static string ReadScriptText(Component comp, Type iscType)
            => iscType.GetProperty("Text")?.GetValue(comp) as string ?? "";

        private static void WriteScriptText(Component comp, Type iscType, string text)
        {
            var prop = iscType.GetProperty("Text");
            if (prop == null || !prop.CanWrite)
            {
                return;
            }

            var compType = comp.GetType();
            var marshalNames = new[] { "MarshalInputs", "MarshalOutputs", "MarshalGuids" };
            var savedFlags = new (PropertyInfo Prop, bool Value)?[marshalNames.Length];
            for (var i = 0; i < marshalNames.Length; i++)
            {
                var mp = compType.GetProperty(marshalNames[i], BindingFlags.Instance | BindingFlags.Public);
                if (mp != null && mp.CanRead && mp.CanWrite && mp.PropertyType == typeof(bool) && mp.GetValue(comp) is bool b)
                {
                    savedFlags[i] = (mp, b);
                }
            }

            prop.SetValue(comp, text);

            for (var i = 0; i < savedFlags.Length; i++)
            {
                if (savedFlags[i] is { } entry)
                {
                    entry.Prop.SetValue(comp, entry.Value);
                }
            }
        }

        private static Access MapAccessToGh2(string normalizedAccess) => normalizedAccess switch
        {
            "list" => Access.Twig,
            "tree" => Access.Tree,
            _ => Access.Item,
        };

        private static string MapGh2AccessToContract(Access access) => access switch
        {
            Access.Twig => "list",
            Access.Tree => "tree",
            _ => "item",
        };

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
            => p.GetType().GetProperty("VariableName")?.GetValue(p) as string;

        private static void ApplyPinAccessOnly(IParameter p, string normalizedAccess)
        {
            var targetAccess = MapAccessToGh2(normalizedAccess);
            if (p.Access == targetAccess)
            {
                return;
            }

            if (p is AbstractParameter ap)
            {
                ap.OverrideAccess(targetAccess, expire: false);
            }
            else
            {
                throw new InvalidOperationException($"Parameter '{p.UserName}' ({p.GetType().Name}) does not support OverrideAccess.");
            }
        }

        private static void ApplyPinTypeHint(IParameter p, object? langSpec, string normalizedTypeHint, object? resolvedParamType)
        {
            if (langSpec == null)
            {
                return;
            }

            var pType = p.GetType();
            if (resolvedParamType != null)
            {
                var twoArg = pType.GetMethod("UpdateConverter", new[] { langSpec.GetType(), resolvedParamType.GetType() })
                    ?? pType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(m => m.Name == "UpdateConverter" && m.GetParameters().Length == 2);
                if (twoArg != null)
                {
                    twoArg.Invoke(p, new[] { langSpec, resolvedParamType });
                    return;
                }
            }

            if (normalizedTypeHint == "auto" && resolvedParamType == null)
            {
                var oneArg = pType.GetMethod("UpdateConverter", new[] { langSpec.GetType() })
                    ?? pType.GetMethods(BindingFlags.Instance | BindingFlags.Public)
                        .FirstOrDefault(m => m.Name == "UpdateConverter" && m.GetParameters().Length == 1);
                oneArg?.Invoke(p, new[] { langSpec });
            }
        }

        private static void ApplyPinAccessAndTypeHint(
            IParameter p,
            object? langSpec,
            string normalizedAccess,
            string normalizedTypeHint,
            object? resolvedParamType)
        {
            ApplyPinAccessOnly(p, normalizedAccess);
            if (normalizedTypeHint != "auto" || resolvedParamType != null)
            {
                ApplyPinTypeHint(p, langSpec, normalizedTypeHint, resolvedParamType);
            }
        }

        private static object? GetPinParamTypeObject(IParameter p)
        {
            var m = p.GetType().GetMethod("GetParamType", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            if (m == null)
            {
                return null;
            }
            try
            {
                return m.Invoke(p, NoMethodArgs);
            }
            catch
            {
                return null;
            }
        }

        private static object? GetPinElementParamTypeObject(IParameter p, out bool hasExplicitConverter)
        {
            hasExplicitConverter = false;
            var iscp = p.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptParameter");
            if (iscp != null)
            {
                try
                {
                    var conv = iscp.GetProperty("Converter")?.GetValue(p);
                    if (conv != null)
                    {
                        hasExplicitConverter = true;
                        var targetPt = conv.GetType().GetProperty("TargetType")?.GetValue(conv);
                        if (targetPt != null)
                        {
                            return targetPt;
                        }
                    }
                }
                catch
                {
                }
            }

            return GetPinParamTypeObject(p);
        }

        private static string ReadPinTypeHint(IParameter p)
        {
            var pt = GetPinElementParamTypeObject(p, out var hasExplicitConverter);
            if (pt == null)
            {
                return "auto";
            }

            // Inspect ParamType properties in priority order for a clean CLR Type or short name.
            var ptType = pt.GetType();
            foreach (var propName in new[] { "Type", "DataType", "TargetType", "RuntimeType" })
            {
                var val = ptType.GetProperty(propName)?.GetValue(pt) as Type;
                if (val != null)
                {
                    while (val.IsGenericType && val.GetGenericArguments().Length == 1)
                    {
                        val = val.GetGenericArguments()[0];
                    }
                    if (!hasExplicitConverter && val == typeof(object))
                    {
                        return "auto";
                    }
                    var mapped = MapClrTypeToHint(val);
                    if (mapped != null) return mapped;
                }
            }

            foreach (var propName in new[] { "Name", "FullName", "ShortName" })
            {
                var str = ptType.GetProperty(propName)?.GetValue(pt) as string;
                var mapped = MapTypeStringToHint(str);
                if (mapped != null) return mapped;
            }

            return MapTypeStringToHint(pt.ToString()) ?? "auto";
        }

        private static string? MapClrTypeToHint(Type t)
        {
            if (t == typeof(object)) return "object";
            if (t == typeof(double)) return "double";
            if (t == typeof(int)) return "int";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(string)) return "string";
            if (t == typeof(Point3d)) return "Point3d";
            if (t == typeof(Vector3d)) return "Vector3d";
            if (t == typeof(Plane)) return "Plane";
            if (t == typeof(Interval)) return "Interval";
            if (t == typeof(Line)) return "Line";
            if (t == typeof(Circle)) return "Circle";
            if (t == typeof(Curve)) return "Curve";
            if (t == typeof(Surface)) return "Surface";
            if (t == typeof(Brep)) return "Brep";
            if (t == typeof(Mesh)) return "Mesh";
            if (t == typeof(Box)) return "Box";
            if (t == typeof(GeometryBase)) return "GeometryBase";
            if (t == typeof(System.Drawing.Color) || string.Equals(t.FullName, "Eto.Drawing.Color", StringComparison.Ordinal)) return "Color";
            return null;
        }

        private static string? MapTypeStringToHint(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var trimmed = raw.Trim();
            if (Gh2ScriptValidator.TryNormalizeTypeHint(trimmed, out var direct))
            {
                return direct;
            }

            // Strip any RhinoCode generic/assembly decorations
            var lower = trimmed.ToLowerInvariant();
            if (lower is "float" or "system.double") return "double";
            if (lower is "system.int32" or "int32") return "int";
            if (lower is "system.boolean" or "boolean") return "bool";
            if (lower is "str" or "system.string") return "string";
            if (lower is "system.object") return "object";
            if (lower is "gh_hint_none" or "none" or "no type hint") return "auto";
            if (trimmed.Contains("Rhino.Geometry.", StringComparison.Ordinal))
            {
                var shortName = trimmed.Split('.')[^1].TrimEnd(')', ']', ' ');
                if (Gh2ScriptValidator.TryNormalizeTypeHint(shortName, out var geomHint)) return geomHint;
            }
            if (lower.Contains("drawing.color")) return "Color";
            return null;
        }

        private static bool TryResolveParamType(
            string normalizedTypeHint,
            Type? scriptParamType,
            Type? scriptVariableParameterType,
            out object? paramTypeObj,
            out string? errorMessage)
        {
            paramTypeObj = null;
            errorMessage = null;
            if (normalizedTypeHint == "auto")
            {
                return true;
            }

            if (!TypeHintLookup.TryGetValue(normalizedTypeHint, out var entry))
            {
                errorMessage = $"Unsupported type_hint '{normalizedTypeHint}'.";
                return false;
            }

            if (ParamTypeCache.TryGetValue(normalizedTypeHint, out var cached) && cached != null)
            {
                paramTypeObj = cached;
                return true;
            }

            var paramTypeClr = scriptVariableParameterType?.GetMethod("GetParamType", BindingFlags.Instance | BindingFlags.Public)?.ReturnType
                ?? scriptParamType?.GetProperty("ValueType", BindingFlags.Instance | BindingFlags.Public)?.PropertyType;

            if (scriptParamType != null)
            {
                var tryGet2 = scriptParamType.GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "TryGetParamType" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(string));
                var tryGet3 = scriptParamType.GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "TryGetParamType" && m.GetParameters().Length == 3 && m.GetParameters()[1].ParameterType == typeof(string));
                var tryConv = scriptParamType.GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "TryGetParamTypeFromConverter" && m.GetParameters().Length == 2);

                foreach (var candidate in entry.Candidates)
                {
                    if (tryGet2 != null)
                    {
                        var args = new object?[] { candidate, null };
                        if (tryGet2.Invoke(null, args) is true && args[1] != null)
                        {
                            paramTypeObj = args[1];
                            ParamTypeCache[normalizedTypeHint] = paramTypeObj;
                            return true;
                        }
                    }
                    if (tryGet3 != null)
                    {
                        var args = new object?[] { ScriptParamSearchNamespaces, candidate, null };
                        if (tryGet3.Invoke(null, args) is true && args[2] != null)
                        {
                            paramTypeObj = args[2];
                            ParamTypeCache[normalizedTypeHint] = paramTypeObj;
                            return true;
                        }
                    }
                    if (tryConv != null)
                    {
                        var args = new object?[] { candidate, null };
                        if (tryConv.Invoke(null, args) is true && args[1] != null)
                        {
                            paramTypeObj = args[1];
                            ParamTypeCache[normalizedTypeHint] = paramTypeObj;
                            return true;
                        }
                    }
                }
            }

            if (paramTypeClr != null && entry.ClrType != null)
            {
                var typeCtor = paramTypeClr.GetConstructor(new[] { typeof(Type) });
                if (typeCtor != null)
                {
                    try
                    {
                        paramTypeObj = typeCtor.Invoke(new object[] { entry.ClrType });
                        if (paramTypeObj != null)
                        {
                            ParamTypeCache[normalizedTypeHint] = paramTypeObj;
                            return true;
                        }
                    }
                    catch
                    {
                    }
                }

                foreach (var m in paramTypeClr.GetMethods(BindingFlags.Static | BindingFlags.Public))
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Type) && paramTypeClr.IsAssignableFrom(m.ReturnType))
                    {
                        try
                        {
                            paramTypeObj = m.Invoke(null, new object[] { entry.ClrType });
                            if (paramTypeObj != null)
                            {
                                ParamTypeCache[normalizedTypeHint] = paramTypeObj;
                                return true;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }

            errorMessage = $"Failed to resolve GH2 ParamType for allowlisted type_hint '{normalizedTypeHint}'.";
            return false;
        }

        private static UpdateScriptPinSnapshot CapturePinSnapshot(IParameter p)
        {
            var elemPt = GetPinElementParamTypeObject(p, out var hasExplicitConverter);
            return new(p.InstanceId, p.UserName ?? "", GetVariableName(p), p.Access, hasExplicitConverter ? elemPt : null);
        }

        private static void SortInputPinsVerified(Component comp, IReadOnlyList<IParameter> desiredInputs)
        {
            if (comp.Parameters.InputCount != desiredInputs.Count)
            {
                throw new InvalidOperationException($"Input pin count mismatch ({comp.Parameters.InputCount} != {desiredInputs.Count}).");
            }

            var needsInSort = false;
            for (var i = 0; i < desiredInputs.Count; i++)
            {
                if (comp.Parameters.Input(i).InstanceId != desiredInputs[i].InstanceId)
                {
                    needsInSort = true;
                    break;
                }
            }

            if (needsInSort)
            {
                var desiredPos = desiredInputs.Select((p, idx) => (p.InstanceId, idx)).ToDictionary(x => x.InstanceId, x => (double)x.idx);
                var keys = comp.Parameters.Inputs.Select(p => desiredPos[p.InstanceId]).ToArray();
                comp.Parameters.SortInputs(keys);

                for (var i = 0; i < desiredInputs.Count; i++)
                {
                    if (comp.Parameters.Input(i).InstanceId != desiredInputs[i].InstanceId)
                    {
                        throw new InvalidOperationException("ComponentParameters.SortInputs did not arrange inputs into the requested order.");
                    }
                }
            }
        }

        private static void SortOutputPinsVerified(Component comp, IReadOnlyList<IParameter> desiredOutputs, int outOffset)
        {
            if (comp.Parameters.OutputCount != outOffset + desiredOutputs.Count)
            {
                throw new InvalidOperationException($"Output pin count mismatch ({comp.Parameters.OutputCount} != {outOffset + desiredOutputs.Count}).");
            }

            var needsOutSort = false;
            for (var i = 0; i < desiredOutputs.Count; i++)
            {
                if (comp.Parameters.Output(outOffset + i).InstanceId != desiredOutputs[i].InstanceId)
                {
                    needsOutSort = true;
                    break;
                }
            }

            if (needsOutSort)
            {
                var desiredOutPos = desiredOutputs.Select((p, idx) => (p.InstanceId, idx)).ToDictionary(x => x.InstanceId, x => (double)x.idx);
                var keys = comp.Parameters.Outputs
                    .Select((p, idx) => idx < outOffset ? -1.0 : desiredOutPos[p.InstanceId])
                    .ToArray();
                comp.Parameters.SortOutputs(keys);

                if (outOffset > 0 && !IsConsoleOutput(comp.Parameters.Output(0)))
                {
                    throw new InvalidOperationException("ComponentParameters.SortOutputs moved ConsoleOutParameter away from physical index 0.");
                }
                for (var i = 0; i < desiredOutputs.Count; i++)
                {
                    if (comp.Parameters.Output(outOffset + i).InstanceId != desiredOutputs[i].InstanceId)
                    {
                        throw new InvalidOperationException("ComponentParameters.SortOutputs did not arrange outputs into the requested order.");
                    }
                }
            }
        }

        private static void ReorderComponentPinsVerified(
            Component comp,
            IReadOnlyList<IParameter> desiredInputs,
            IReadOnlyList<IParameter> desiredOutputs,
            int outOffset)
        {
            SortInputPinsVerified(comp, desiredInputs);
            SortOutputPinsVerified(comp, desiredOutputs, outOffset);
        }

        private static bool ApplyPinSnapshotsAndOrder(
            Component comp,
            Side side,
            IReadOnlyList<UpdateScriptPinSnapshot> snaps,
            object? langSpec,
            int physicalOffset)
        {
            var byId = (side == Side.Input ? comp.Parameters.Inputs : comp.Parameters.Outputs.Skip(physicalOffset))
                .ToDictionary(p => p.InstanceId);

            if (snaps.Count != byId.Count)
            {
                return false;
            }

            var ordered = new List<IParameter>(snaps.Count);
            foreach (var s in snaps)
            {
                if (!byId.TryGetValue(s.ParamId, out var p))
                {
                    return false;
                }

                SetPinNames(p, s.UserName);
                var varProp = p.GetType().GetProperty("VariableName");
                if (varProp != null && varProp.CanWrite && s.VariableName != null)
                {
                    varProp.SetValue(p, s.VariableName);
                }

                if (p.Access != s.Access)
                {
                    if (p is AbstractParameter ap)
                    {
                        ap.OverrideAccess(s.Access, expire: false);
                    }
                }

                if (langSpec != null)
                {
                    if (s.ParamTypeObj != null)
                    {
                        var twoArg = p.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                            .FirstOrDefault(m => m.Name == "UpdateConverter" && m.GetParameters().Length == 2);
                        twoArg?.Invoke(p, new[] { langSpec, s.ParamTypeObj });
                    }
                    else
                    {
                        var oneArg = p.GetType().GetMethods(BindingFlags.Instance | BindingFlags.Public)
                            .FirstOrDefault(m => m.Name == "UpdateConverter" && m.GetParameters().Length == 1);
                        oneArg?.Invoke(p, new[] { langSpec });
                    }
                }

                ordered.Add(p);
            }

            if (side == Side.Input)
            {
                SortInputPinsVerified(comp, ordered);
            }
            else
            {
                SortOutputPinsVerified(comp, ordered, physicalOffset);
            }
            return true;
        }

        private sealed class ScriptUpdateStateUndoAction : Grasshopper2.Undo.Action
        {
            private readonly Component _comp;
            private readonly Type _iscType;
            private readonly object? _langSpec;
            private readonly int _outOffset;
            private readonly bool _applyOnUndo;
            private readonly string _title;
            private readonly string _body;
            private readonly IReadOnlyList<UpdateScriptPinSnapshot> _inputs;
            private readonly IReadOnlyList<UpdateScriptPinSnapshot> _outputs;

            public ScriptUpdateStateUndoAction(
                Component comp,
                Type iscType,
                object? langSpec,
                int outOffset,
                bool restoreBeforeOnUndo,
                string title,
                string body,
                IReadOnlyList<UpdateScriptPinSnapshot> inputs,
                IReadOnlyList<UpdateScriptPinSnapshot> outputs)
                : base(Effects.ExpireSolution | Effects.ExpireLayout)
            {
                _comp = comp;
                _iscType = iscType;
                _langSpec = langSpec;
                _outOffset = outOffset;
                _applyOnUndo = restoreBeforeOnUndo;
                _title = title;
                _body = body;
                _inputs = inputs;
                _outputs = outputs;
            }

            public override void Store(IWriter writer)
            {
            }

            protected override void PerformUndoInternal(Document doc)
            {
                if (_applyOnUndo)
                {
                    ApplyState();
                }
            }

            protected override void PerformRedoInternal(Document doc)
            {
                if (!_applyOnUndo)
                {
                    ApplyState();
                }
            }

            private void ApplyState()
            {
                if (ApplyPinSnapshotsComplete(Side.Input, _inputs, 0))
                {
                    ApplyPinSnapshotsComplete(Side.Output, _outputs, _outOffset);
                }
                _comp.UserName = _title;
                WriteScriptText(_comp, _iscType, _body);
                _comp.VariableParameterMaintenance();
                _comp.Expire();
            }

            private bool ApplyPinSnapshotsComplete(Side side, IReadOnlyList<UpdateScriptPinSnapshot> snaps, int offset)
            {
                ApplyPinSnapshotsAndOrder(_comp, side, snaps, _langSpec, offset);
                return true;
            }
        }

        private static bool TryParsePinSpecs(
            JsonElement req,
            string key,
            bool requirePresent,
            out List<ScriptPinSpec>? result,
            out Gh2Result? error)
        {
            result = null;
            error = null;
            if (!req.TryGetProperty(key, out var el) || el.ValueKind == JsonValueKind.Null)
            {
                if (requirePresent)
                {
                    error = Gh2Responses.Error(400, "invalid_pins", $"Missing required '{key}' array.", $"Pass '{key}' as an array of pin objects.");
                    return false;
                }
                return true;
            }

            if (el.ValueKind != JsonValueKind.Array)
            {
                error = Gh2Responses.Error(400, "invalid_pins", $"Property '{key}' must be an array.", $"Pass '{key}' as an array of pin objects.");
                return false;
            }

            var list = new List<ScriptPinSpec>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(new ScriptPinSpec(item.GetString() ?? ""));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new ScriptPinSpec(
                        GetString(item, "name") ?? "",
                        GetString(item, "access"),
                        GetString(item, "type_hint"),
                        GetString(item, "param_id")));
                }
                else
                {
                    error = Gh2Responses.Error(400, "invalid_pins", $"Each entry in '{key}' must be an object or string.", "Check pin entry types.");
                    return false;
                }
            }

            result = list;
            return true;
        }

        private static bool TryParsePinOps(
            JsonElement req,
            out List<ScriptPinOpSpec>? result,
            out Gh2Result? error)
        {
            result = null;
            error = null;
            if (!req.TryGetProperty("pin_ops", out var el) || el.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            if (el.ValueKind != JsonValueKind.Array)
            {
                error = Gh2Responses.Error(400, "invalid_pin_ops", "Property 'pin_ops' must be an array of operations.", "Pass pin_ops as an array.");
                return false;
            }

            var list = new List<ScriptPinOpSpec>();
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = Gh2Responses.Error(400, "invalid_pin_ops", "Each entry in 'pin_ops' must be a JSON object.", "Pass pin_ops objects with action and side.");
                    return false;
                }

                list.Add(new ScriptPinOpSpec(
                    GetString(item, "action") ?? "",
                    GetString(item, "side") ?? "",
                    GetString(item, "param_id"),
                    GetString(item, "name"),
                    GetString(item, "new_name"),
                    GetString(item, "access"),
                    GetString(item, "type_hint"),
                    GetInt(item, "index")));
            }

            result = list;
            return true;
        }
    }
}
