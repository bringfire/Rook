using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    public partial class GrasshopperHandler
    {
        #region Scripts & References

        /// <summary>
        /// POST /gh/script - Set or get the script source on a script component.
        /// Body: { guid: string, script?: string }
        /// If script is provided, sets it (SetSource). If omitted, returns current source (TryGetSource).
        /// Supports any component with SetSource/TryGetSource methods:
        ///   Python3Component, GhPythonComponent, CSharpScriptComponent, Component_CSNET_Script
        /// </summary>
        public ApiResponse SetScript(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_set_script");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_set_script", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string? guid = null;
            string? script = null;
            string? readinessReceiptId = null;
            bool? solveRelevantMutationCommitted = false;
            object? mutationTarget = null;
            GhScheduleResult? scheduleResult = null;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args != null)
                {
                    if (args.TryGetValue("guid", out var g)) guid = g.GetString();
                    if (args.TryGetValue("script", out var s)) script = s.GetString();
                }
            }
            catch
            {
                return new ApiResponse { Success = false, Data = "Invalid body format" };
            }

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var obj = FindObjectById(gh.Document!, guid);
                if (obj == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                var typeName = obj.GetType().Name;

                // Detect script component API capability via reflection:
                //   RhinoCode (Rhino 8+): SetSource(string) / TryGetSource(out string)
                //   GH1 legacy:           ScriptSource property with ScriptCode sub-property
                var setSourceMethod = obj.GetType().GetMethod("SetSource", new[] { typeof(string) });
                var tryGetSourceMethod = obj.GetType().GetMethod("TryGetSource");
                var scriptSourceProp = obj.GetType().GetProperty("ScriptSource",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

                bool isRhinoCode = setSourceMethod != null || tryGetSourceMethod != null;
                bool isGh1Script = scriptSourceProp != null;

                if (!isRhinoCode && !isGh1Script)
                    return new ApiResponse { Success = false, Data = $"Not a script component (no SetSource or ScriptSource): {typeName}" };

                if (script == null)
                {
                    // --- READ ---
                    if (isRhinoCode && tryGetSourceMethod != null)
                    {
                        var parameters = new object?[] { null };
                        var success = (bool)(tryGetSourceMethod.Invoke(obj, parameters) ?? false);
                        if (!success)
                            return new ApiResponse { Success = false, Data = "Failed to retrieve script source" };
                        var currentSource = parameters[0] as string ?? "";
                        return new ApiResponse
                        {
                            Success = true,
                            Data = new { Guid = guid, Type = typeName, Action = "get", Script = currentSource, ScriptLength = currentSource.Length }
                        };
                    }
                    if (isGh1Script)
                    {
                        var sourceObj = scriptSourceProp!.GetValue(obj);
                        if (sourceObj != null)
                        {
                            var codeProp = sourceObj.GetType().GetProperty("ScriptCode");
                            var currentSource = codeProp?.GetValue(sourceObj) as string ?? "";
                            return new ApiResponse
                            {
                                Success = true,
                                Data = new { Guid = guid, Type = typeName, Action = "get", Script = currentSource, ScriptLength = currentSource.Length }
                            };
                        }
                    }
                    return new ApiResponse { Success = false, Data = $"Cannot read script from {typeName}" };
                }
                else
                {
                    // --- WRITE ---
                    var issue = BeginMutationReceipt(gh.Document!, gh.Canvas!);
                    if (!issue.Issued)
                        return ReadinessIssueFailure(issue.Error!);
                    readinessReceiptId = issue.Receipt!.ReceiptId;
                    mutationTarget = obj;

                    // Record generic undo BEFORE changing script
                    try
                    {
                        var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                        if (undoUtil != null)
                            RecordGenericObjectUndoEvent(undoUtil, "Rook: set script", obj);
                    }
                    catch { /* undo recording is best-effort */ }

                    // Capture existing pin descriptions BEFORE recompile. RhinoCode's recompile
                    // resets pin Description to the framework default ("No conversion"), so we
                    // save them and re-apply after ExpireSolution. Name-based FIFO matching
                    // (via ApplyPinDescriptions) is robust against duplicate pin names AND
                    // against any pin reordering a recompile might introduce — index-based
                    // matching would silently land descriptions on the wrong pin if the
                    // recompile ever shuffles params.
                    var savedInputDescriptions = CapturePinDescriptionsByName(obj, isInput: true);
                    var savedOutputDescriptions = CapturePinDescriptionsByName(obj, isInput: false, skipFirstN: 1);

                    if (isRhinoCode && setSourceMethod != null)
                    {
                        try
                        {
                            setSourceMethod.Invoke(obj, new object[] { script });
                            solveRelevantMutationCommitted = true;
                        }
                        catch
                        {
                            solveRelevantMutationCommitted = null;
                            throw;
                        }
                    }
                    else if (isGh1Script)
                    {
                        var sourceObj = scriptSourceProp!.GetValue(obj);
                        if (sourceObj != null)
                        {
                            var codeProp = sourceObj.GetType().GetProperty("ScriptCode");
                            if (codeProp != null && codeProp.CanWrite)
                            {
                                try
                                {
                                    codeProp.SetValue(sourceObj, script);
                                    solveRelevantMutationCommitted = true;
                                }
                                catch
                                {
                                    solveRelevantMutationCommitted = null;
                                    throw;
                                }
                            }
                            else
                            {
                                // Fallback: try field-level access
                                var codeField = sourceObj.GetType().GetField("ScriptCode",
                                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                                if (codeField != null)
                                {
                                    try
                                    {
                                        codeField.SetValue(sourceObj, script);
                                        solveRelevantMutationCommitted = true;
                                    }
                                    catch
                                    {
                                        solveRelevantMutationCommitted = null;
                                        throw;
                                    }
                                }
                                else
                                    throw new InvalidOperationException($"Cannot set script on {typeName}: ScriptCode not writable");
                            }
                        }
                        else
                        {
                            throw new InvalidOperationException($"ScriptSource is null on {typeName}");
                        }
                    }
                    else
                    {
                        throw new InvalidOperationException($"SetSource not available on {typeName}");
                    }

                    // Mark dirty without recompute before restoring metadata. Scheduling
                    // waits until the restored descriptions have been read back.
                    ExpirePostMutationDirtyObjects(new[] { obj });

                    // Restore saved descriptions — must happen AFTER recompile + ExpireSolution
                    // or they get clobbered back to framework defaults.
                    var restoreWarnings = new List<string>();
                    int restoredInputDescriptions = 0, droppedInputDescriptions = 0;
                    int restoredOutputDescriptions = 0, droppedOutputDescriptions = 0;

                    var paramsProp = obj.GetType().GetProperty("Params");
                    var paramsObjForRestore = paramsProp?.GetValue(obj);
                    if (paramsObjForRestore != null)
                    {
                        var inputListProp = paramsObjForRestore.GetType().GetProperty("Input");
                        var outputListProp = paramsObjForRestore.GetType().GetProperty("Output");
                        ApplyPinDescriptions(
                            inputListProp?.GetValue(paramsObjForRestore),
                            savedInputDescriptions,
                            "input",
                            restoreWarnings,
                            out restoredInputDescriptions,
                            out droppedInputDescriptions);
                        ApplyPinDescriptions(
                            outputListProp?.GetValue(paramsObjForRestore),
                            savedOutputDescriptions,
                            "output",
                            restoreWarnings,
                            out restoredOutputDescriptions,
                            out droppedOutputDescriptions,
                            skipFirstN: 1); // skip 'out' print stream
                    }

                    // Repaint only, then request exactly one asynchronous solve after
                    // all response-authoritative metadata has been restored.
                    RefreshCanvas(gh.Canvas!, scheduleSolution: false);
                    scheduleResult = RequestPostMutationSolve(
                        gh.Document!,
                        new[] { obj },
                        requestSolve: true,
                        expireDirtyObjects: false);
                    var solveResult = scheduleResult.Value;
                    var receipt = FinalizeMutationReceipt(readinessReceiptId, solveResult);

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = typeName,
                            Action = "set",
                            ScriptLength = script.Length,
                            RestoredInputDescriptions = restoredInputDescriptions,
                            DroppedInputDescriptions = droppedInputDescriptions,
                            RestoredOutputDescriptions = restoredOutputDescriptions,
                            DroppedOutputDescriptions = droppedOutputDescriptions,
                            Warnings = restoreWarnings,
                            schedule_classification = GhScheduleWire.ToWire(solveResult.ScheduleClassification),
                            schedule_acceptance = GhScheduleWire.ToWire(solveResult.ScheduleAcceptance),
                            schedule_failure_code = solveResult.ScheduleFailureCode.HasValue
                                ? GhScheduleWire.ToWire(solveResult.ScheduleFailureCode.Value)
                                : null,
                            solve_scheduled = solveResult.SolveScheduled,
                            registration_known = solveResult.RegistrationKnown,
                            document_registered = solveResult.DocumentRegistered,
                            solver_locked = solveResult.SolverLocked,
                            solver_state_known = solveResult.SolverStateKnown,
                            verification_deferred = solveResult.VerificationDeferred,
                            solve_warnings = solveResult.Warnings.Select(GhScheduleWire.ToWire).ToArray(),
                            solve_relevant_mutation_committed = true,
                            solve_readiness_receipt = ReceiptSnapshot(receipt)
                        }
                    };
                }
            }
            catch (Exception ex)
            {
                if (readinessReceiptId is null)
                {
                    return new ApiResponse
                    {
                        Success = false,
                        Data = $"SetScript failed: {ex.Message}",
                    };
                }

                var receipt = FinalizePostReservationFailureReceipt(
                    readinessReceiptId,
                    solveRelevantMutationCommitted,
                    priorScheduleResult: scheduleResult,
                    scheduleCommittedMutation: mutationTarget is null
                        ? null
                        : () => RequestPostMutationSolve(
                            gh.Document!,
                            new[] { mutationTarget },
                            requestSolve: true,
                            expireDirtyObjects: false));

                return new ApiResponse
                {
                    Success = false,
                    Data = DirectMutationFailureData(
                        "set_script_failed",
                        ex.Message,
                        solveRelevantMutationCommitted,
                        receipt),
                };
            }
        }

        private static string? GetParamAccessString(object param)
        {
            var access = param.GetType().GetProperty("Access")?.GetValue(param);
            var raw = access?.ToString();
            return string.IsNullOrWhiteSpace(raw) ? null : raw.ToLowerInvariant();
        }

        private static bool? GetParamOptionalFlag(object param)
        {
            var optional = param.GetType().GetProperty("Optional")?.GetValue(param);
            return optional is bool value ? value : null;
        }

        private static Dictionary<string, Queue<List<object>>> CaptureNamedParamLinks(
            object? paramCollection,
            string linkPropertyName,
            int startIndex = 0)
        {
            var captured = new Dictionary<string, Queue<List<object>>>(StringComparer.OrdinalIgnoreCase);
            if (paramCollection == null)
                return captured;

            var collectionType = paramCollection.GetType();
            var count = (int)(collectionType.GetProperty("Count")?.GetValue(paramCollection) ?? 0);
            var indexer = collectionType.GetProperty("Item");
            for (int i = startIndex; i < count; i++)
            {
                var param = indexer?.GetValue(paramCollection, new object[] { i });
                if (param == null)
                    continue;

                var name = param.GetType().GetProperty("Name")?.GetValue(param) as string;
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var links = param.GetType().GetProperty(linkPropertyName)?.GetValue(param)
                    as System.Collections.IEnumerable;
                if (links == null)
                    continue;

                var linkList = links.Cast<object>().ToList();
                if (linkList.Count == 0)
                    continue;

                var key = name.Trim();
                if (!captured.TryGetValue(key, out var queue))
                {
                    queue = new Queue<List<object>>();
                    captured[key] = queue;
                }

                queue.Enqueue(linkList);
            }

            return captured;
        }

        private static List<object>? TakeCapturedParamLinks(
            Dictionary<string, Queue<List<object>>> capturedLinks,
            string paramName)
        {
            if (!capturedLinks.TryGetValue(paramName, out var queue) || queue.Count == 0)
                return null;

            var links = queue.Dequeue();
            if (queue.Count == 0)
                capturedLinks.Remove(paramName);

            return links;
        }

        private static void ReattachInputSources(
            object inputParam,
            string paramName,
            Dictionary<string, Queue<List<object>>> capturedSources,
            Type ighParamType,
            List<string> warnings,
            out int restoredCount,
            out int droppedCount)
        {
            restoredCount = 0;
            droppedCount = 0;
            var savedSources = TakeCapturedParamLinks(capturedSources, paramName);
            if (savedSources == null || savedSources.Count == 0)
                return;

            var addSourceMethod = inputParam.GetType().GetMethod("AddSource", new[] { ighParamType });
            if (addSourceMethod == null)
            {
                droppedCount = savedSources.Count;
                warnings.Add($"Failed to restore {savedSources.Count} source connection(s) for input '{paramName}': AddSource not found");
                return;
            }

            foreach (var source in savedSources)
            {
                try
                {
                    addSourceMethod.Invoke(inputParam, new[] { source });
                    restoredCount++;
                }
                catch (Exception ex)
                {
                    droppedCount++;
                    var message = ex.InnerException?.Message ?? ex.Message;
                    warnings.Add($"Failed to restore source connection for input '{paramName}': {message}");
                }
            }
        }

        private static void ReattachOutputRecipients(
            object outputParam,
            string paramName,
            Dictionary<string, Queue<List<object>>> capturedRecipients,
            Type ighParamType,
            List<string> warnings,
            out int restoredCount,
            out int droppedCount)
        {
            restoredCount = 0;
            droppedCount = 0;
            var savedRecipients = TakeCapturedParamLinks(capturedRecipients, paramName);
            if (savedRecipients == null || savedRecipients.Count == 0)
                return;

            foreach (var recipient in savedRecipients)
            {
                var addSourceMethod = recipient.GetType().GetMethod("AddSource", new[] { ighParamType });
                if (addSourceMethod == null)
                {
                    droppedCount++;
                    warnings.Add($"Failed to restore recipient connection for output '{paramName}': AddSource not found");
                    continue;
                }

                try
                {
                    addSourceMethod.Invoke(recipient, new[] { outputParam });
                    restoredCount++;
                }
                catch (Exception ex)
                {
                    droppedCount++;
                    var message = ex.InnerException?.Message ?? ex.Message;
                    warnings.Add($"Failed to restore recipient connection for output '{paramName}': {message}");
                }
            }
        }

        private static Dictionary<string, Queue<string>> CapturePinDescriptionsByName(
            object component,
            bool isInput,
            int skipFirstN = 0)
        {
            var result = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
            var paramsProp = component.GetType().GetProperty("Params");
            if (paramsProp == null) return result;
            var paramsObj = paramsProp.GetValue(component);
            if (paramsObj == null) return result;
            var listProp = paramsObj.GetType().GetProperty(isInput ? "Input" : "Output");
            if (listProp == null) return result;
            if (listProp.GetValue(paramsObj) is not System.Collections.IEnumerable list) return result;

            int idx = -1;
            foreach (var param in list)
            {
                idx++;
                if (idx < skipFirstN) continue;
                if (param == null) continue;
                var paramType = param.GetType();
                var name = paramType.GetProperty("Name")?.GetValue(param) as string;
                if (string.IsNullOrEmpty(name)) continue;
                var desc = paramType.GetProperty("Description")?.GetValue(param) as string;
                if (string.IsNullOrEmpty(desc)) continue;
                if (!result.TryGetValue(name, out var queue))
                {
                    queue = new Queue<string>();
                    result[name] = queue;
                }
                queue.Enqueue(desc);
            }
            return result;
        }

        private static void ApplyPinDescriptions(
            object? paramsCollection,
            Dictionary<string, Queue<string>> descriptionsByName,
            string direction,
            List<string> warnings,
            out int appliedCount,
            out int droppedCount,
            int skipFirstN = 0)
        {
            appliedCount = 0;
            droppedCount = 0;

            if (descriptionsByName.Count == 0)
                return;

            if (paramsCollection is System.Collections.IEnumerable enumerable)
            {
                int index = -1;
                foreach (var param in enumerable)
                {
                    index++;
                    if (index < skipFirstN)
                        continue;
                    if (param == null)
                        continue;
                    var paramType = param.GetType();
                    var nameValue = paramType.GetProperty("Name")?.GetValue(param) as string;
                    if (nameValue == null ||
                        !descriptionsByName.TryGetValue(nameValue, out var queue) ||
                        queue.Count == 0)
                        continue;
                    var description = queue.Dequeue();
                    try
                    {
                        var descriptionProp = paramType.GetProperty("Description");
                        if (descriptionProp?.CanWrite == true)
                        {
                            descriptionProp.SetValue(param, description);
                            appliedCount++;
                        }
                        else
                        {
                            droppedCount++;
                            warnings.Add($"Could not set description on {direction} '{nameValue}': Description property not writable");
                        }
                    }
                    catch (Exception ex)
                    {
                        droppedCount++;
                        var message = ex.InnerException?.Message ?? ex.Message;
                        warnings.Add($"Failed to set description on {direction} '{nameValue}': {message}");
                    }
                    if (queue.Count == 0)
                        descriptionsByName.Remove(nameValue);
                }
            }

            // Any descriptions left in queues had no matching param (renamed-out pin, typo).
            foreach (var kvp in descriptionsByName)
            {
                if (kvp.Value.Count == 0)
                    continue;
                droppedCount += kvp.Value.Count;
                warnings.Add($"Could not set description: no matching {direction} named '{kvp.Key}' (dropped {kvp.Value.Count})");
            }
        }

        // Pre-validates a script pin definition BEFORE any destructive component
        // mutation. Mirrors the runtime checks in TryApplyScriptPinDefinition plus
        // the JSON type checks that were previously implicit (and threw post-unregister).
        // See issue #39. Existing error text for pre-existing branches is preserved.
        private static string? ValidateScriptPinDef(JsonElement pinDef, int idx, string direction)
        {
            if (pinDef.ValueKind != JsonValueKind.Object)
                return $"{direction} pin at index {idx} must be an object";

            if (!pinDef.TryGetProperty("name", out var nameEl))
                return "Pin definition is missing 'name'";
            if (nameEl.ValueKind != JsonValueKind.String)
                return $"{direction} pin at index {idx}: 'name' must be a string";
            var name = nameEl.GetString();
            if (string.IsNullOrWhiteSpace(name))
                return "Pin definition has an empty 'name'";

            if (pinDef.TryGetProperty("nick", out var nickEl)
                && nickEl.ValueKind != JsonValueKind.String
                && nickEl.ValueKind != JsonValueKind.Null)
                return $"{direction} pin '{name}': 'nick' must be a string when present";

            if (pinDef.TryGetProperty("current_name", out var currentNameEl)
                && currentNameEl.ValueKind != JsonValueKind.String
                && currentNameEl.ValueKind != JsonValueKind.Null)
                return $"{direction} pin '{name}': 'current_name' must be a string when present";

            if (pinDef.TryGetProperty("access", out var accessEl))
            {
                if (accessEl.ValueKind != JsonValueKind.String && accessEl.ValueKind != JsonValueKind.Null)
                    return $"{direction} pin '{name}': 'access' must be a string when present";
                var accessText = accessEl.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(accessText)
                    && accessText != "item" && accessText != "single"
                    && accessText != "list" && accessText != "tree")
                    return $"Invalid access '{accessText}' for pin '{name}'";
            }

            if (pinDef.TryGetProperty("description", out var descriptionEl)
                && descriptionEl.ValueKind != JsonValueKind.String
                && descriptionEl.ValueKind != JsonValueKind.Null)
                return $"{direction} pin '{name}': 'description' must be a string when present";

            return null;
        }

        private static bool TryApplyScriptPinDefinition(
            object param,
            JsonElement pinDef,
            bool isInput,
            out string error)
        {
            error = string.Empty;

            if (!pinDef.TryGetProperty("name", out var nameEl))
            {
                error = "Pin definition is missing 'name'";
                return false;
            }

            var name = nameEl.GetString();
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "Pin definition has an empty 'name'";
                return false;
            }

            var paramType = param.GetType();
            var nick = pinDef.TryGetProperty("nick", out var nickEl)
                ? nickEl.GetString()
                : name;

            paramType.GetProperty("Name")?.SetValue(param, name);
            paramType.GetProperty("NickName")?.SetValue(param, string.IsNullOrWhiteSpace(nick) ? name : nick);

            if (pinDef.TryGetProperty("access", out var accessEl))
            {
                var accessText = accessEl.GetString()?.Trim().ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(accessText))
                {
                    var accessProp = paramType.GetProperty("Access");
                    if (accessProp?.CanWrite == true)
                    {
                        object? accessValue = accessText switch
                        {
                            "item" or "single" => Enum.ToObject(accessProp.PropertyType, 0),
                            "list" => Enum.ToObject(accessProp.PropertyType, 1),
                            "tree" => Enum.ToObject(accessProp.PropertyType, 2),
                            _ => null
                        };

                        if (accessValue == null)
                        {
                            error = $"Invalid access '{accessText}' for pin '{name}'";
                            return false;
                        }

                        accessProp.SetValue(param, accessValue);
                    }
                }
            }

            if (pinDef.TryGetProperty("optional", out var optionalEl) &&
                optionalEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                var optionalProp = paramType.GetProperty("Optional");
                if (optionalProp?.CanWrite == true)
                    optionalProp.SetValue(param, optionalEl.GetBoolean());
            }
            else if (isInput)
            {
                var optionalProp = paramType.GetProperty("Optional");
                if (optionalProp?.CanWrite == true)
                    optionalProp.SetValue(param, true);
            }

            if (pinDef.TryGetProperty("description", out var descriptionEl))
            {
                var description = descriptionEl.GetString();
                var descriptionProp = paramType.GetProperty("Description");
                if (descriptionProp?.CanWrite == true)
                    descriptionProp.SetValue(param, description ?? string.Empty);
            }

            if (pinDef.TryGetProperty("hidden", out var hiddenEl) &&
                hiddenEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                var hiddenProp = paramType.GetProperty("Hidden");
                if (hiddenProp?.CanWrite == true)
                    hiddenProp.SetValue(param, hiddenEl.GetBoolean());
            }

            return true;
        }

        /// <summary>
        /// POST /gh/script-params - Configure input/output parameters on a script component.
        /// Body: { guid: string, inputs: [{name, nick?, access?, optional?, description?, hidden?}], outputs: [...] }
        /// Replaces all variable inputs and outputs (keeps 'out' print stream).
        /// </summary>
        internal ApiResponse ScriptParams(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_set_script_pins");
            if (notReady != null)
                return notReady;

            try
            {
                var gh = GetGrasshopper();
                if (!gh.Success)
                    return GrasshopperNotReadyResponse("gh_set_script_pins", null, gh.Error);

                if (string.IsNullOrWhiteSpace(body))
                    return new ApiResponse { Success = false, Data = "Missing request body" };

                using var jsonDoc = JsonDocument.Parse(body);
                var root = jsonDoc.RootElement;

                if (!root.TryGetProperty("guid", out var guidEl))
                    return new ApiResponse { Success = false, Data = "Missing guid parameter" };
                if (guidEl.ValueKind != JsonValueKind.String)
                    return new ApiResponse { Success = false, Data = "'guid' must be a string" };

                var guid = guidEl.GetString()!;
                var obj = FindObjectById(gh.Document, guid);
                if (obj == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                var objType = obj.GetType();
                var typeName = objType.Name;

                // Check for Params property (IGH_Component)
                var paramsProp = objType.GetProperty("Params");
                if (paramsProp == null)
                    return new ApiResponse { Success = false, Data = $"Not a component (no Params): {typeName}" };

                var paramsObj = paramsProp.GetValue(obj);
                if (paramsObj == null)
                    return new ApiResponse { Success = false, Data = $"Params is null: {typeName}" };

                // Check for IGH_VariableParameterComponent via VariableParameterMaintenance method
                var maintMethod = objType.GetMethod("VariableParameterMaintenance");
                if (maintMethod == null)
                    return new ApiResponse { Success = false, Data = $"Not a variable-parameter component: {typeName}" };

                var paramsType = paramsObj.GetType();

                // Get Input and Output lists
                var inputProp = paramsType.GetProperty("Input");
                var outputProp = paramsType.GetProperty("Output");
                if (inputProp == null || outputProp == null)
                    return new ApiResponse { Success = false, Data = $"Cannot access Input/Output params: {typeName}" };

                var ighParamType = gh.Assembly!.GetType("Grasshopper.Kernel.IGH_Param");
                if (ighParamType == null)
                    return new ApiResponse { Success = false, Data = "Grasshopper.Kernel.IGH_Param type not found" };

                var paramElementType = inputProp.PropertyType.IsGenericType
                    ? inputProp.PropertyType.GetGenericArguments()[0]
                    : typeof(object);
                var unregInput = paramsType.GetMethod("UnregisterInputParameter",
                    new[] { paramElementType });
                var unregOutput = paramsType.GetMethod("UnregisterOutputParameter",
                    new[] { outputProp.PropertyType.IsGenericType
                        ? outputProp.PropertyType.GetGenericArguments()[0]
                        : paramElementType });
                var regInput = paramsType.GetMethod("RegisterInputParam",
                    BindingFlags.Public | BindingFlags.Instance,
                    null, new Type[] { paramElementType }, null);
                var regOutput = paramsType.GetMethod("RegisterOutputParam",
                    BindingFlags.Public | BindingFlags.Instance,
                    null, new Type[] { outputProp.PropertyType.IsGenericType
                        ? outputProp.PropertyType.GetGenericArguments()[0]
                        : paramElementType }, null);

                // C4: Fail early if any registration method is missing
                if (unregInput == null || unregOutput == null || regInput == null || regOutput == null)
                    return new ApiResponse
                    {
                        Success = false,
                        Data = $"Cannot find parameter registration methods on {paramsType.Name}: " +
                               $"UnregIn={unregInput != null}, UnregOut={unregOutput != null}, " +
                               $"RegIn={regInput != null}, RegOut={regOutput != null}"
                    };

                // Use CreateParameter from IGH_VariableParameterComponent to create
                // the correct parameter type for this component (e.g. ScriptVariableParam
                // for RhinoCode, Param_GenericObject for standard ZUI components).
                // GH_ParameterSide: Input=0, Output=1
                var createParamMethod = objType.GetMethod("CreateParameter",
                    BindingFlags.Public | BindingFlags.Instance);
                Type? paramSideType = null;
                if (createParamMethod != null)
                {
                    var cpParams = createParamMethod.GetParameters();
                    if (cpParams.Length >= 2)
                        paramSideType = cpParams[0].ParameterType; // GH_ParameterSide enum
                }

                if (createParamMethod == null || paramSideType == null)
                    return new ApiResponse { Success = false, Data = $"Cannot find CreateParameter on {typeName}" };

                var sideInput = Enum.ToObject(paramSideType, 0);   // GH_ParameterSide.Input
                var sideOutput = Enum.ToObject(paramSideType, 1);  // GH_ParameterSide.Output
                var restoreWarnings = new List<string>();
                int restoredInputSourceCount = 0;
                int droppedInputSourceCount = 0;
                int restoredOutputRecipientCount = 0;
                int droppedOutputRecipientCount = 0;

                // Pre-validate all user-provided JSON BEFORE any destructive mutation.
                // See issue #39 — previously, invalid fields (non-string name/access/nick/
                // current_name/description or non-array inputs/outputs) threw inside the
                // unregister→reregister loops below, leaving the component stripped and
                // surfacing as a generic "ScriptParams failed" via the top-level catch.
                // Now: all shape + value checks run first; any failure returns
                // Success=false with the component untouched.
                if (root.TryGetProperty("nick", out var rootNickEl)
                    && rootNickEl.ValueKind != JsonValueKind.String
                    && rootNickEl.ValueKind != JsonValueKind.Null)
                    return new ApiResponse { Success = false, Data = "'nick' must be a string when present" };

                if (root.TryGetProperty("inputs", out var preInputsEl))
                {
                    if (preInputsEl.ValueKind != JsonValueKind.Array)
                        return new ApiResponse { Success = false, Data = "'inputs' must be an array when present" };
                    int pinIdx = 0;
                    foreach (var pinDef in preInputsEl.EnumerateArray())
                    {
                        var err = ValidateScriptPinDef(pinDef, pinIdx, "input");
                        if (err != null)
                            return new ApiResponse { Success = false, Data = err };
                        pinIdx++;
                    }
                }
                if (root.TryGetProperty("outputs", out var preOutputsEl))
                {
                    if (preOutputsEl.ValueKind != JsonValueKind.Array)
                        return new ApiResponse { Success = false, Data = "'outputs' must be an array when present" };
                    int pinIdx = 0;
                    foreach (var pinDef in preOutputsEl.EnumerateArray())
                    {
                        var err = ValidateScriptPinDef(pinDef, pinIdx, "output");
                        if (err != null)
                            return new ApiResponse { Success = false, Data = err };
                        pinIdx++;
                    }
                }

                // Remove all existing inputs (iterate backwards)
                var inputs = inputProp.GetValue(paramsObj);
                var capturedInputSources = CaptureNamedParamLinks(inputs, "Sources");
                var inputCount = (int)(inputs?.GetType().GetProperty("Count")?.GetValue(inputs) ?? 0);
                var inputIndexer = inputs?.GetType().GetProperty("Item");
                for (int i = inputCount - 1; i >= 0; i--)
                {
                    var param = inputIndexer?.GetValue(inputs, new object[] { i });
                    if (param != null)
                        unregInput.Invoke(paramsObj, new[] { param });
                }

                // Remove all existing outputs except index 0 ('out' — print stream)
                var outputs = outputProp.GetValue(paramsObj);
                var capturedOutputRecipients = CaptureNamedParamLinks(outputs, "Recipients", startIndex: 1);
                var outputCount = (int)(outputs?.GetType().GetProperty("Count")?.GetValue(outputs) ?? 0);
                var outputIndexer = outputs?.GetType().GetProperty("Item");
                for (int i = outputCount - 1; i >= 1; i--)
                {
                    var param = outputIndexer?.GetValue(outputs, new object[] { i });
                    if (param != null)
                        unregOutput.Invoke(paramsObj, new[] { param });
                }

                // RhinoCode's VariableParameterMaintenance and SetSource recompile both
                // reset pin Description to the framework default ("No conversion"), so we
                // defer description application to AFTER the recompile/maintenance chain.
                // FIFO queue per name handles the edge case of two pins sharing a Name.
                var pendingInputDescriptions = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);
                var pendingOutputDescriptions = new Dictionary<string, Queue<string>>(StringComparer.Ordinal);

                // Add new inputs using CreateParameter (gets correct param type)
                if (root.TryGetProperty("inputs", out var inputsEl))
                {
                    int idx = 0;
                    foreach (var inputDef in inputsEl.EnumerateArray())
                    {
                        var name = inputDef.TryGetProperty("name", out var nameEl)
                            ? nameEl.GetString() ?? $"Input{idx}"
                            : $"Input{idx}";
                        var lookupName = inputDef.TryGetProperty("current_name", out var currentNameEl) &&
                                         !string.IsNullOrWhiteSpace(currentNameEl.GetString())
                            ? currentNameEl.GetString()!
                            : name;
                        var newParam = createParamMethod.Invoke(obj, new[] { sideInput, idx });
                        if (newParam == null)
                            return new ApiResponse { Success = false, Data = $"CreateParameter returned null for input '{name}'" };
                        if (!TryApplyScriptPinDefinition(newParam, inputDef, isInput: true, out var error))
                            return new ApiResponse { Success = false, Data = error };
                        if (inputDef.TryGetProperty("description", out var descEl) &&
                            descEl.ValueKind == JsonValueKind.String)
                        {
                            if (!pendingInputDescriptions.TryGetValue(name, out var queue))
                            {
                                queue = new Queue<string>();
                                pendingInputDescriptions[name] = queue;
                            }
                            queue.Enqueue(descEl.GetString() ?? string.Empty);
                        }
                        regInput.Invoke(paramsObj, new[] { newParam });
                        ReattachInputSources(
                            newParam,
                            lookupName,
                            capturedInputSources,
                            ighParamType,
                            restoreWarnings,
                            out var restoredCount,
                            out var droppedCount);
                        restoredInputSourceCount += restoredCount;
                        droppedInputSourceCount += droppedCount;
                        idx++;
                    }
                }

                // Add new outputs using CreateParameter
                if (root.TryGetProperty("outputs", out var outputsEl))
                {
                    int idx = 1; // index 0 is the 'out' print stream
                    foreach (var outputDef in outputsEl.EnumerateArray())
                    {
                        var name = outputDef.TryGetProperty("name", out var nameEl)
                            ? nameEl.GetString() ?? $"Output{idx}"
                            : $"Output{idx}";
                        var lookupName = outputDef.TryGetProperty("current_name", out var currentNameEl) &&
                                         !string.IsNullOrWhiteSpace(currentNameEl.GetString())
                            ? currentNameEl.GetString()!
                            : name;
                        var newParam = createParamMethod.Invoke(obj, new[] { sideOutput, idx });
                        if (newParam == null)
                            return new ApiResponse { Success = false, Data = $"CreateParameter returned null for output '{name}'" };
                        if (!TryApplyScriptPinDefinition(newParam, outputDef, isInput: false, out var error))
                            return new ApiResponse { Success = false, Data = error };
                        if (outputDef.TryGetProperty("description", out var descEl) &&
                            descEl.ValueKind == JsonValueKind.String)
                        {
                            if (!pendingOutputDescriptions.TryGetValue(name, out var queue))
                            {
                                queue = new Queue<string>();
                                pendingOutputDescriptions[name] = queue;
                            }
                            queue.Enqueue(descEl.GetString() ?? string.Empty);
                        }
                        regOutput.Invoke(paramsObj, new[] { newParam });
                        ReattachOutputRecipients(
                            newParam,
                            lookupName,
                            capturedOutputRecipients,
                            ighParamType,
                            restoreWarnings,
                            out var restoredCount,
                            out var droppedCount);
                        restoredOutputRecipientCount += restoredCount;
                        droppedOutputRecipientCount += droppedCount;
                        idx++;
                    }
                }

                // Set NickName if provided
                if (root.TryGetProperty("nick", out var nickEl))
                {
                    var nickVal = nickEl.GetString();
                    if (nickVal != null)
                        objType.GetProperty("NickName")?.SetValue(obj, nickVal);
                }

                // Defer component Description until after maintenance — same reset behavior
                // observed on pin descriptions applies to the component Description.
                string? pendingComponentDescription = null;
                if (root.TryGetProperty("description", out var descriptionEl) &&
                    descriptionEl.ValueKind == JsonValueKind.String)
                {
                    pendingComponentDescription = descriptionEl.GetString() ?? string.Empty;
                }

                // Finalize
                maintMethod.Invoke(obj, null);
                paramsType.GetMethod("OnParametersChanged")?.Invoke(paramsObj, null);

                // Force RhinoCode script recompilation so RunScript parameter bindings
                // match the new pin configuration. Without this, the compiled script
                // has stale bindings and won't re-solve when upstream inputs change.
                var tryGetSource = objType.GetMethod("TryGetSource");
                var setSource = objType.GetMethod("SetSource", new[] { typeof(string) });
                if (tryGetSource != null && setSource != null)
                {
                    var sourceArgs = new object?[] { null };
                    var gotSource = (bool)(tryGetSource.Invoke(obj, sourceArgs) ?? false);
                    if (gotSource && sourceArgs[0] is string currentSource)
                    {
                        setSource.Invoke(obj, new object[] { currentSource });
                    }
                }

                objType.GetMethod("ExpireSolution", new[] { typeof(bool) })?.Invoke(obj, new object[] { true });

                // Re-apply pin and component descriptions AFTER maintenance + recompile.
                // VariableParameterMaintenance and RhinoCode SetSource both reset Description
                // back to the framework default, so the value has to be stamped last to stick.
                int appliedInputDescriptions = 0, droppedInputDescriptions = 0;
                int appliedOutputDescriptions = 0, droppedOutputDescriptions = 0;
                bool componentDescriptionApplied = false;

                ApplyPinDescriptions(
                    inputProp.GetValue(paramsObj),
                    pendingInputDescriptions,
                    "input",
                    restoreWarnings,
                    out appliedInputDescriptions,
                    out droppedInputDescriptions);
                ApplyPinDescriptions(
                    outputProp.GetValue(paramsObj),
                    pendingOutputDescriptions,
                    "output",
                    restoreWarnings,
                    out appliedOutputDescriptions,
                    out droppedOutputDescriptions,
                    skipFirstN: 1); // skip 'out' print stream (always index 0)

                if (pendingComponentDescription != null)
                {
                    try
                    {
                        var descriptionProp = objType.GetProperty("Description");
                        if (descriptionProp?.CanWrite == true)
                        {
                            descriptionProp.SetValue(obj, pendingComponentDescription);
                            componentDescriptionApplied = true;
                        }
                        else
                        {
                            restoreWarnings.Add("Could not set component description: Description property not writable");
                        }
                    }
                    catch (Exception ex)
                    {
                        var message = ex.InnerException?.Message ?? ex.Message;
                        restoreWarnings.Add($"Failed to set component description: {message}");
                    }
                }

                if (gh.Canvas != null)
                    RefreshCanvas(gh.Canvas);

                // Re-read counts after modification
                inputs = inputProp.GetValue(paramsObj);
                outputs = outputProp.GetValue(paramsObj);
                var finalInputCount = (int)(inputs?.GetType().GetProperty("Count")?.GetValue(inputs) ?? 0);
                var finalOutputCount = (int)(outputs?.GetType().GetProperty("Count")?.GetValue(outputs) ?? 0);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Guid = guid,
                        Inputs = finalInputCount,
                        Outputs = finalOutputCount,
                        RestoredInputSources = restoredInputSourceCount,
                        DroppedInputSources = droppedInputSourceCount,
                        RestoredOutputRecipients = restoredOutputRecipientCount,
                        DroppedOutputRecipients = droppedOutputRecipientCount,
                        AppliedInputDescriptions = appliedInputDescriptions,
                        DroppedInputDescriptions = droppedInputDescriptions,
                        AppliedOutputDescriptions = appliedOutputDescriptions,
                        DroppedOutputDescriptions = droppedOutputDescriptions,
                        ComponentDescriptionApplied = componentDescriptionApplied,
                        Warnings = restoreWarnings
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"ScriptParams failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/set-reference - Set a Rhino geometry object as persistent data on a GH parameter
        /// Body: { guid: string (GH parameter component), rhinoId: string (Rhino object GUID) }
        /// Supports: Param_Curve, Param_Point, Param_Surface, Param_Brep, Param_Geometry, Param_Mesh
        /// </summary>
        public ApiResponse SetReference(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_set_reference");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_set_reference", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string? guid = null;
            string? rhinoId = null;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args != null)
                {
                    // Accept both naming conventions
                    if (args.TryGetValue("guid", out var g)) guid = g.GetString();
                    else if (args.TryGetValue("paramGuid", out g)) guid = g.GetString();
                    if (args.TryGetValue("rhinoId", out var r)) rhinoId = r.GetString();
                    else if (args.TryGetValue("rhinoObjectId", out r)) rhinoId = r.GetString();
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body format: {ex.Message}. Body was: {body}" };
            }

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = $"Missing guid parameter. Body was: {body}" };
            if (string.IsNullOrEmpty(rhinoId))
                return new ApiResponse { Success = false, Data = "Missing rhinoId parameter" };

            try
            {
                // Find the GH parameter component
                var param = FindObjectById(gh.Document!, guid);
                if (param == null)
                    return new ApiResponse { Success = false, Data = $"GH parameter not found: {guid}" };

                var typeName = param.GetType().Name;

                // Get the Rhino object
                if (!Guid.TryParse(rhinoId, out var rhinoGuid))
                    return new ApiResponse { Success = false, Data = $"Invalid Rhino GUID: {rhinoId}" };

                var rhinoObj = DocumentContext.GetDocument()?.Objects.FindId(rhinoGuid);
                if (rhinoObj == null)
                    return new ApiResponse { Success = false, Data = $"Rhino object not found: {rhinoId}" };

                var geometry = rhinoObj.Geometry;
                if (geometry == null)
                    return new ApiResponse { Success = false, Data = "Rhino object has no geometry" };

                // Get PersistentData property
                var persistentDataProp = param.GetType().GetProperty("PersistentData");
                if (persistentDataProp == null)
                    return new ApiResponse { Success = false, Data = $"Component {typeName} does not support persistent data" };

                var persistentData = persistentDataProp.GetValue(param);
                if (persistentData == null)
                    return new ApiResponse { Success = false, Data = "Could not get persistent data" };

                // Clear existing data
                var clearMethod = persistentData.GetType().GetMethod("Clear");
                clearMethod?.Invoke(persistentData, null);

                // Create appropriate GH wrapper based on geometry type and parameter type
                object? ghWrapper = null;
                string geometryType = "";

                // Get the Grasshopper.Kernel.Types namespace
                var ghTypesAssembly = gh.Assembly!;

                if (typeName == "Param_Curve" && geometry is Rhino.Geometry.Curve curve)
                {
                    var ghCurveType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Curve");
                    if (ghCurveType != null)
                    {
                        ghWrapper = Activator.CreateInstance(ghCurveType, curve);
                        geometryType = "Curve";
                    }
                }
                else if (typeName == "Param_Point" && geometry is Rhino.Geometry.Point point)
                {
                    var ghPointType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Point");
                    if (ghPointType != null)
                    {
                        ghWrapper = Activator.CreateInstance(ghPointType, point.Location);
                        geometryType = "Point";
                    }
                }
                else if (typeName == "Param_Surface" && geometry is Rhino.Geometry.BrepFace face)
                {
                    var ghSurfaceType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Surface");
                    if (ghSurfaceType != null)
                    {
                        ghWrapper = Activator.CreateInstance(ghSurfaceType, face);
                        geometryType = "Surface";
                    }
                }
                else if (typeName == "Param_Brep" && geometry is Rhino.Geometry.Brep brep)
                {
                    var ghBrepType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Brep");
                    if (ghBrepType != null)
                    {
                        ghWrapper = Activator.CreateInstance(ghBrepType, brep);
                        geometryType = "Brep";
                    }
                }
                else if (typeName == "Param_Mesh" && geometry is Rhino.Geometry.Mesh mesh)
                {
                    var ghMeshType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Mesh");
                    if (ghMeshType != null)
                    {
                        ghWrapper = Activator.CreateInstance(ghMeshType, mesh);
                        geometryType = "Mesh";
                    }
                }
                else if (typeName == "Param_Geometry")
                {
                    // Generic geometry param can accept various types
                    var ghGeomType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_GeometricGoo`1");

                    // Try to wrap based on actual geometry type
                    if (geometry is Rhino.Geometry.Curve crv)
                    {
                        var ghCurveType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Curve");
                        if (ghCurveType != null)
                        {
                            ghWrapper = Activator.CreateInstance(ghCurveType, crv);
                            geometryType = "Curve";
                        }
                    }
                    else if (geometry is Rhino.Geometry.Brep b)
                    {
                        var ghBrepType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Brep");
                        if (ghBrepType != null)
                        {
                            ghWrapper = Activator.CreateInstance(ghBrepType, b);
                            geometryType = "Brep";
                        }
                    }
                    else if (geometry is Rhino.Geometry.Mesh m)
                    {
                        var ghMeshType = ghTypesAssembly.GetType("Grasshopper.Kernel.Types.GH_Mesh");
                        if (ghMeshType != null)
                        {
                            ghWrapper = Activator.CreateInstance(ghMeshType, m);
                            geometryType = "Mesh";
                        }
                    }
                }

                if (ghWrapper == null)
                    return new ApiResponse
                    {
                        Success = false,
                        Data = $"Cannot set {geometry.GetType().Name} on {typeName}. Type mismatch or unsupported combination."
                    };

                // Stamp ReferenceID so gh_get_reference and other wrapper introspection paths
                // see the wrapper as tied to a real Rhino doc object. Without this stamp, wrappers
                // start with ReferenceID == Guid.Empty, and gh_get_reference's
                // `refId.ToString() != Guid.Empty.ToString()` check at ~line 1500 treats them as
                // unreferenced local geometry. Defensive: only write if the property exists,
                // is writable, and is a Guid type — best-effort on failure since the wrapper
                // still holds geometry by value.
                //
                // NOTE: This does NOT fix issue #45 (RhinoCode Python 3 list-access emits
                // ephemeral random guids that don't correspond to ReferenceID). That needs a
                // separate preamble-level workaround using ghenv.Component.Params.Input[i].VolatileData
                // to read raw wrappers before RhinoCode's automatic guid-conversion.
                //
                // WARNING: Do NOT "helpfully" add a LoadGeometry() call here. Stamping ReferenceID
                // alone is deliberate — the wrapper keeps the by-value geometry we just constructed
                // and advertises doc identity for introspection only. LoadGeometry() would force
                // GH to re-fetch from the active doc, which could fail if the object is deleted
                // between set and solve.
                try
                {
                    var refIdProp = ghWrapper.GetType().GetProperty("ReferenceID");
                    if (refIdProp?.CanWrite == true && refIdProp.PropertyType == typeof(Guid))
                        refIdProp.SetValue(ghWrapper, rhinoGuid);
                }
                catch
                {
                    // best-effort
                }

                // Append to persistent data
                var appendMethod = persistentData.GetType().GetMethod("Append", new[] { ghWrapper.GetType().BaseType ?? ghWrapper.GetType() });
                if (appendMethod == null)
                {
                    // Try finding a generic Append method
                    var methods = persistentData.GetType().GetMethods().Where(m => m.Name == "Append").ToList();
                    foreach (var m in methods)
                    {
                        var parameters = m.GetParameters();
                        if (parameters.Length == 1)
                        {
                            try
                            {
                                m.Invoke(persistentData, new[] { ghWrapper });
                                appendMethod = m;
                                break;
                            }
                            catch { }
                        }
                    }
                }
                else
                {
                    appendMethod.Invoke(persistentData, new[] { ghWrapper });
                }

                // Expire the solution
                var expireMethod = param.GetType().GetMethod("ExpireSolution", new[] { typeof(bool) });
                expireMethod?.Invoke(param, new object[] { true });

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Guid = guid,
                        RhinoId = rhinoId,
                        ParameterType = typeName,
                        GeometryType = geometryType,
                        Message = $"Set {geometryType} reference on {typeName}"
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"SetReference failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// GET /gh/get-reference - Get the persistent geometry references from a GH parameter
        /// Query: ?guid=...
        /// Returns list of Rhino object IDs referenced by this parameter
        /// </summary>
        public ApiResponse GetReference(string? guid)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_get_reference");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_get_reference", null, gh.Error);

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var param = FindObjectById(gh.Document!, guid);
                if (param == null)
                    return new ApiResponse { Success = false, Data = $"GH parameter not found: {guid}" };

                var typeName = param.GetType().Name;

                // Get PersistentData property
                var persistentDataProp = param.GetType().GetProperty("PersistentData");
                if (persistentDataProp == null)
                    return new ApiResponse { Success = false, Data = $"Component {typeName} does not support persistent data" };

                var persistentData = persistentDataProp.GetValue(param);
                if (persistentData == null)
                    return new ApiResponse { Success = true, Data = new { Guid = guid, References = new List<object>() } };

                // Get the data from PersistentData
                var references = new List<object>();

                // Try to enumerate the persistent data
                if (persistentData is System.Collections.IEnumerable enumerable)
                {
                    foreach (var item in enumerable)
                    {
                        // Try to get ReferenceID or the underlying geometry
                        var refIdProp = item.GetType().GetProperty("ReferenceID");
                        var valueProp = item.GetType().GetProperty("Value");

                        var refInfo = new Dictionary<string, object?>();

                        if (refIdProp != null)
                        {
                            var refId = refIdProp.GetValue(item);
                            if (refId != null && refId.ToString() != Guid.Empty.ToString())
                            {
                                refInfo["rhinoId"] = refId.ToString();
                            }
                        }

                        if (valueProp != null)
                        {
                            var value = valueProp.GetValue(item);
                            if (value != null)
                            {
                                refInfo["geometryType"] = value.GetType().Name;
                            }
                        }

                        refInfo["wrapperType"] = item.GetType().Name;
                        references.Add(refInfo);
                    }
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Guid = guid,
                        ParameterType = typeName,
                        ReferenceCount = references.Count,
                        References = references
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetReference failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/clear-reference - Clear all persistent references from a GH parameter
        /// Body: { guid: string }
        /// </summary>
        public ApiResponse ClearReference(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_clear_reference");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_clear_reference", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string? guid = null;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args != null && args.TryGetValue("guid", out var g))
                    guid = g.GetString();
            }
            catch
            {
                return new ApiResponse { Success = false, Data = "Invalid body format" };
            }

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var param = FindObjectById(gh.Document!, guid);
                if (param == null)
                    return new ApiResponse { Success = false, Data = $"GH parameter not found: {guid}" };

                var typeName = param.GetType().Name;

                // Get PersistentData property
                var persistentDataProp = param.GetType().GetProperty("PersistentData");
                if (persistentDataProp == null)
                    return new ApiResponse { Success = false, Data = $"Component {typeName} does not support persistent data" };

                var persistentData = persistentDataProp.GetValue(param);
                if (persistentData == null)
                    return new ApiResponse { Success = true, Data = new { Guid = guid, Message = "No persistent data to clear" } };

                // Clear the data
                var clearMethod = persistentData.GetType().GetMethod("Clear");
                clearMethod?.Invoke(persistentData, null);

                // Expire the solution
                var expireMethod = param.GetType().GetMethod("ExpireSolution", new[] { typeof(bool) });
                expireMethod?.Invoke(param, new object[] { true });

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Guid = guid,
                        ParameterType = typeName,
                        Message = "Cleared persistent references"
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"ClearReference failed: {ex.Message}"
                };
            }
        }

        #endregion
    }
}
