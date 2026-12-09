using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    public partial class GrasshopperHandler
    {
        #region Canvas Objects & Groups

        /// <summary>
        /// GET /gh/selection - Get currently selected objects on the canvas
        /// </summary>
        public ApiResponse GetSelection()
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_selection");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_selection", null, gh.Error);

            return ToApiResponse(_bridgeCore.GetSelection());
        }

        /// <summary>
        /// POST /gh/create-slider - Create a number slider on the canvas
        /// Body: { nickname?: string, min?: number, max?: number, value?: number, x?: number, y?: number }
        /// </summary>
        internal ApiResponse CreateSlider(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_create_slider");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_create_slider", null, gh.Error);

            // Parse parameters
            string nickname = "Slider";
            decimal min = 0, max = 100, value = 50;
            float x = 100, y = 100;

            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                    if (args != null)
                    {
                        if (args.TryGetValue("nickname", out var nn)) nickname = nn.GetString() ?? nickname;
                        if (args.TryGetValue("min", out var minEl)) min = minEl.GetDecimal();
                        if (args.TryGetValue("max", out var maxEl)) max = maxEl.GetDecimal();
                        if (args.TryGetValue("value", out var valEl)) value = valEl.GetDecimal();
                        if (args.TryGetValue("x", out var xEl)) x = xEl.GetSingle();
                        if (args.TryGetValue("y", out var yEl)) y = yEl.GetSingle();
                    }
                }
                catch { /* Use defaults */ }
            }

            try
            {
                // Create GH_NumberSlider
                var sliderType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_NumberSlider");
                if (sliderType == null)
                    return new ApiResponse { Success = false, Data = "GH_NumberSlider type not found" };

                var slider = Activator.CreateInstance(sliderType);
                if (slider == null)
                    return new ApiResponse { Success = false, Data = "Failed to create slider instance" };

                // Set nickname
                var nicknameProp = sliderType.GetProperty("NickName");
                nicknameProp?.SetValue(slider, nickname);

                // Set slider range
                var sliderProp = sliderType.GetProperty("Slider");
                if (sliderProp != null)
                {
                    var sliderObj = sliderProp.GetValue(slider);
                    if (sliderObj != null)
                    {
                        var sliderObjType = sliderObj.GetType();
                        sliderObjType.GetProperty("Minimum")?.SetValue(sliderObj, min);
                        sliderObjType.GetProperty("Maximum")?.SetValue(sliderObj, max);
                        sliderObjType.GetProperty("Value")?.SetValue(sliderObj, value);
                    }
                }

                // Create attributes and set position
                var createAttrMethod = sliderType.GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance);
                createAttrMethod?.Invoke(slider, null);

                var attrProp = sliderType.GetProperty("Attributes");
                if (attrProp != null)
                {
                    var attr = attrProp.GetValue(slider);
                    var pivotProp = attr?.GetType().GetProperty("Pivot");
                    pivotProp?.SetValue(attr, new PointF(x, y));
                }

                // Add to document
                var guid = AddObjectToDocument(gh.Document!, slider);

                // Record undo for slider creation
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordUndoEvent(undoUtil, "Rook: create slider", new List<object> { slider }, isAdd: true);
                }
                catch { /* undo recording is best-effort */ }

                // Refresh canvas
                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Created = true,
                        Type = "GH_NumberSlider",
                        NickName = nickname,
                        Guid = guid,
                        Range = new { Min = min, Max = max, Value = value },
                        Position = new { X = x, Y = y }
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"CreateSlider failed: {ex.InnerException?.Message ?? ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/create-panel - Create a text panel on the canvas
        /// Body: { content?: string, x?: number, y?: number }
        /// </summary>
        internal ApiResponse CreatePanel(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_create_panel");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_create_panel", null, gh.Error);

            string content = "Panel";
            float x = 100, y = 100;

            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                    if (args != null)
                    {
                        if (args.TryGetValue("content", out var c)) content = c.GetString() ?? content;
                        if (args.TryGetValue("x", out var xEl)) x = xEl.GetSingle();
                        if (args.TryGetValue("y", out var yEl)) y = yEl.GetSingle();
                    }
                }
                catch { }
            }

            try
            {
                var panelType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Panel");
                if (panelType == null)
                    return new ApiResponse { Success = false, Data = "GH_Panel type not found" };

                var panel = Activator.CreateInstance(panelType);
                if (panel == null)
                    return new ApiResponse { Success = false, Data = "Failed to create panel instance" };

                // Set content via UserText property
                var userTextProp = panelType.GetProperty("UserText");
                userTextProp?.SetValue(panel, content);

                // Create attributes and set position
                var createAttrMethod = panelType.GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance);
                createAttrMethod?.Invoke(panel, null);

                var attrProp = panelType.GetProperty("Attributes");
                if (attrProp != null)
                {
                    var attr = attrProp.GetValue(panel);
                    var pivotProp = attr?.GetType().GetProperty("Pivot");
                    pivotProp?.SetValue(attr, new PointF(x, y));
                }

                var guid = AddObjectToDocument(gh.Document!, panel);

                // Record undo for panel creation
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordUndoEvent(undoUtil, "Rook: create panel", new List<object> { panel }, isAdd: true);
                }
                catch { /* undo recording is best-effort */ }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Created = true,
                        Type = "GH_Panel",
                        Content = content,
                        Guid = guid,
                        Position = new { X = x, Y = y }
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"CreatePanel failed: {ex.InnerException?.Message ?? ex.Message}"
                };
            }
        }

        /// <summary>
        /// GET /gh/value?guid=... - Get the current value of a slider, panel, or other input
        /// </summary>
        internal ApiResponse GetValue(string? guid)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_get_value");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_get_value", null, gh.Error);

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var obj = FindObjectById(gh.Document!, guid);
                if (obj == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                var typeName = obj.GetType().Name;

                // Handle Number Slider
                if (typeName == "GH_NumberSlider")
                {
                    var sliderProp = obj.GetType().GetProperty("Slider");
                    var slider = sliderProp?.GetValue(obj);
                    if (slider != null)
                    {
                        var value = slider.GetType().GetProperty("Value")?.GetValue(slider);
                        var min = slider.GetType().GetProperty("Minimum")?.GetValue(slider);
                        var max = slider.GetType().GetProperty("Maximum")?.GetValue(slider);

                        return new ApiResponse
                        {
                            Success = true,
                            Data = new
                            {
                                Guid = guid,
                                Type = "slider",
                                Value = value,
                                Min = min,
                                Max = max
                            }
                        };
                    }
                }

                // Handle Panel
                if (typeName == "GH_Panel")
                {
                    var userTextProp = obj.GetType().GetProperty("UserText");
                    var content = userTextProp?.GetValue(obj)?.ToString() ?? "";

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = "panel",
                            Value = content
                        }
                    };
                }

                // Handle Boolean Toggle
                if (typeName == "GH_BooleanToggle")
                {
                    var valueProp = obj.GetType().GetProperty("Value");
                    var value = valueProp?.GetValue(obj);

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = "toggle",
                            Value = value
                        }
                    };
                }

                // Handle Value List
                if (typeName == "GH_ValueList")
                {
                    var selectedProp = obj.GetType().GetProperty("FirstSelectedItem");
                    var selected = selectedProp?.GetValue(obj);
                    string? selectedName = null;
                    object? selectedValue = null;

                    if (selected != null)
                    {
                        selectedName = selected.GetType().GetProperty("Name")?.GetValue(selected)?.ToString();
                        selectedValue = selected.GetType().GetProperty("Value")?.GetValue(selected)?.ToString();
                    }

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = "valuelist",
                            SelectedName = selectedName,
                            SelectedValue = selectedValue
                        }
                    };
                }

                return new ApiResponse
                {
                    Success = false,
                    Data = $"Unsupported object type for value get: {typeName}"
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetValue failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/value - Set the value of a slider, panel, or toggle
        /// Body: { guid: string, value: number|string|bool }
        /// </summary>
        internal ApiResponse SetValue(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_set_value");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_set_value", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string? guid = null;
            JsonElement valueEl = default;
            decimal? minValue = null;
            decimal? maxValue = null;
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
                    if (args.TryGetValue("value", out var v)) valueEl = v;
                    if (args.TryGetValue("min", out var minEl)) minValue = minEl.GetDecimal();
                    if (args.TryGetValue("max", out var maxEl)) maxValue = maxEl.GetDecimal();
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

                // Handle Number Slider
                if (typeName == "GH_NumberSlider")
                {
                    var sliderProp = obj.GetType().GetProperty("Slider");
                    var slider = sliderProp?.GetValue(obj);
                    if (slider != null)
                    {
                        var sliderType = slider.GetType();
                        decimal newValue = valueEl.GetDecimal();
                        var issue = BeginSetValueReceipt(gh.Document!, gh.Canvas!);
                        if (!issue.Issued)
                            return ReadinessIssueFailure(issue.Error!);
                        readinessReceiptId = issue.Receipt!.ReceiptId;
                        mutationTarget = obj;

                        // Record generic undo after reservation and before changing the slider.
                        try
                        {
                            var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                            if (undoUtil != null)
                                RecordGenericObjectUndoEvent(undoUtil, "Rook: set value", obj);
                        }
                        catch { /* undo recording is best-effort */ }

                        // Set min/max first if provided (must be set before value)
                        if (minValue.HasValue)
                        {
                            var minimumProperty = sliderType.GetProperty("Minimum")
                                ?? throw new InvalidOperationException("Slider minimum property unavailable");
                            try
                            {
                                minimumProperty.SetValue(slider, minValue.Value);
                                solveRelevantMutationCommitted = true;
                            }
                            catch
                            {
                                if (solveRelevantMutationCommitted != true)
                                    solveRelevantMutationCommitted = null;
                                throw;
                            }
                        }
                        if (maxValue.HasValue)
                        {
                            var maximumProperty = sliderType.GetProperty("Maximum")
                                ?? throw new InvalidOperationException("Slider maximum property unavailable");
                            try
                            {
                                maximumProperty.SetValue(slider, maxValue.Value);
                                solveRelevantMutationCommitted = true;
                            }
                            catch
                            {
                                if (solveRelevantMutationCommitted != true)
                                    solveRelevantMutationCommitted = null;
                                throw;
                            }
                        }

                        // Set the value
                        var valueProperty = sliderType.GetProperty("Value")
                            ?? throw new InvalidOperationException("Slider value property unavailable");
                        try
                        {
                            valueProperty.SetValue(slider, newValue);
                            solveRelevantMutationCommitted = true;
                        }
                        catch
                        {
                            if (solveRelevantMutationCommitted != true)
                                solveRelevantMutationCommitted = null;
                            throw;
                        }

                        scheduleResult = RequestPostMutationSolve(gh.Document!, obj, requestSolve: true);
                        var solveOutcome = scheduleResult.Value;
                        var receipt = FinalizeSetValueReceipt(readinessReceiptId, solveOutcome);
                        RefreshCanvas(gh.Canvas!, scheduleSolution: false);

                        // Get the actual min/max for response
                        var actualMin = sliderType.GetProperty("Minimum")?.GetValue(slider);
                        var actualMax = sliderType.GetProperty("Maximum")?.GetValue(slider);

                        return new ApiResponse
                        {
                            Success = true,
                            Data = new
                            {
                                Guid = guid,
                                Type = "slider",
                                NewValue = newValue,
                                Min = actualMin,
                                Max = actualMax,
                                solve_relevant_mutation_committed = true,
                                solve_readiness_receipt = ReceiptSnapshot(receipt)
                            }
                        };
                    }
                }

                // Handle Panel
                if (typeName == "GH_Panel")
                {
                    var userTextProp = obj.GetType().GetProperty("UserText");
                    // Convert any JSON value type to string for panel
                    string newContent = valueEl.ValueKind switch
                    {
                        JsonValueKind.String => valueEl.GetString() ?? "",
                        JsonValueKind.Number => valueEl.GetRawText(),
                        JsonValueKind.True => "true",
                        JsonValueKind.False => "false",
                        JsonValueKind.Null => "",
                        _ => valueEl.GetRawText()
                    };
                    var issue = BeginSetValueReceipt(gh.Document!, gh.Canvas!);
                    if (!issue.Issued)
                        return ReadinessIssueFailure(issue.Error!);
                    readinessReceiptId = issue.Receipt!.ReceiptId;
                    mutationTarget = obj;

                    // Record generic undo after reservation and before changing the panel.
                    try
                    {
                        var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                        if (undoUtil != null)
                            RecordGenericObjectUndoEvent(undoUtil, "Rook: set value", obj);
                    }
                    catch { /* undo recording is best-effort */ }

                    if (userTextProp is null)
                        throw new InvalidOperationException("Panel value property unavailable");
                    try
                    {
                        userTextProp.SetValue(obj, newContent);
                        solveRelevantMutationCommitted = true;
                    }
                    catch
                    {
                        solveRelevantMutationCommitted = null;
                        throw;
                    }

                    scheduleResult = RequestPostMutationSolve(gh.Document!, obj, requestSolve: true);
                    var solveOutcome = scheduleResult.Value;
                    var receipt = FinalizeSetValueReceipt(readinessReceiptId, solveOutcome);
                    RefreshCanvas(gh.Canvas!, scheduleSolution: false);

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = "panel",
                            NewValue = newContent,
                            solve_relevant_mutation_committed = true,
                            solve_readiness_receipt = ReceiptSnapshot(receipt)
                        }
                    };
                }

                // Handle Boolean Toggle
                if (typeName == "GH_BooleanToggle")
                {
                    var valueProp = obj.GetType().GetProperty("Value");
                    bool newValue = valueEl.GetBoolean();
                    var issue = BeginSetValueReceipt(gh.Document!, gh.Canvas!);
                    if (!issue.Issued)
                        return ReadinessIssueFailure(issue.Error!);
                    readinessReceiptId = issue.Receipt!.ReceiptId;
                    mutationTarget = obj;

                    // Record generic undo after reservation and before changing the toggle.
                    try
                    {
                        var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                        if (undoUtil != null)
                            RecordGenericObjectUndoEvent(undoUtil, "Rook: set value", obj);
                    }
                    catch { /* undo recording is best-effort */ }

                    if (valueProp is null)
                        throw new InvalidOperationException("Toggle value property unavailable");
                    try
                    {
                        valueProp.SetValue(obj, newValue);
                        solveRelevantMutationCommitted = true;
                    }
                    catch
                    {
                        solveRelevantMutationCommitted = null;
                        throw;
                    }

                    scheduleResult = RequestPostMutationSolve(gh.Document!, obj, requestSolve: true);
                    var solveOutcome = scheduleResult.Value;
                    var receipt = FinalizeSetValueReceipt(readinessReceiptId, solveOutcome);
                    RefreshCanvas(gh.Canvas!, scheduleSolution: false);

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            Guid = guid,
                            Type = "toggle",
                            NewValue = newValue,
                            solve_relevant_mutation_committed = true,
                            solve_readiness_receipt = ReceiptSnapshot(receipt)
                        }
                    };
                }

                return new ApiResponse
                {
                    Success = false,
                    Data = $"Unsupported object type for value set: {typeName}"
                };
            }
            catch (Exception ex)
            {
                if (readinessReceiptId is null)
                {
                    return new ApiResponse
                    {
                        Success = false,
                        Data = $"SetValue failed: {ex.Message}",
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
                            mutationTarget,
                            requestSolve: true));

                return new ApiResponse
                {
                    Success = false,
                    Data = DirectMutationFailureData(
                        "set_value_failed",
                        ex.Message,
                        solveRelevantMutationCommitted,
                        receipt),
                };
            }
        }

        /// <summary>
        /// GET /gh/connections?guid=... - Get detailed connection info for a component
        /// Returns sources (what feeds into inputs) and recipients (what outputs feed)
        /// </summary>
        internal ApiResponse GetConnections(string? guid)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_connections");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_connections", null, gh.Error);

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var target = FindObjectById(gh.Document!, guid);
                if (target == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                var typeName = target.GetType().Name;
                var name = target.GetType().GetProperty("Name")?.GetValue(target)?.ToString();
                var nickname = target.GetType().GetProperty("NickName")?.GetValue(target)?.ToString();

                var inputConnections = new List<object>();
                var outputConnections = new List<object>();

                // Check if this is a simple param (slider, panel) that can be a source
                var sourcesProp = target.GetType().GetProperty("Sources");
                var recipientsProp = target.GetType().GetProperty("Recipients");

                // Simple params (sliders, panels) have Recipients directly
                if (recipientsProp != null)
                {
                    var recipients = recipientsProp.GetValue(target) as System.Collections.IEnumerable;
                    if (recipients != null)
                    {
                        foreach (var recipient in recipients)
                        {
                            var recipientInfo = GetParamConnectionInfo(recipient, "input");
                            if (recipientInfo != null)
                                outputConnections.Add(recipientInfo);
                        }
                    }
                }

                // Simple params might also have Sources (if wired as input)
                if (sourcesProp != null)
                {
                    var sources = sourcesProp.GetValue(target) as System.Collections.IEnumerable;
                    if (sources != null)
                    {
                        foreach (var source in sources)
                        {
                            var sourceInfo = GetParamConnectionInfo(source, "output");
                            if (sourceInfo != null)
                                inputConnections.Add(sourceInfo);
                        }
                    }
                }

                // Check if this is a component with Params property
                var paramsProp = target.GetType().GetProperty("Params");
                if (paramsProp != null)
                {
                    var paramsServer = paramsProp.GetValue(target);
                    if (paramsServer != null)
                    {
                        var inputProp = paramsServer.GetType().GetProperty("Input");
                        var outputProp = paramsServer.GetType().GetProperty("Output");

                        var inputs = inputProp?.GetValue(paramsServer) as System.Collections.IEnumerable;
                        var outputs = outputProp?.GetValue(paramsServer) as System.Collections.IEnumerable;

                        // Process inputs
                        if (inputs != null)
                        {
                            int idx = 0;
                            foreach (var input in inputs)
                            {
                                var inputName = input.GetType().GetProperty("Name")?.GetValue(input)?.ToString();
                                var inputNickname = input.GetType().GetProperty("NickName")?.GetValue(input)?.ToString();
                                var inputSources = input.GetType().GetProperty("Sources")?.GetValue(input) as System.Collections.IEnumerable;

                                var sourceList = new List<object>();
                                if (inputSources != null)
                                {
                                    foreach (var source in inputSources)
                                    {
                                        var sourceInfo = GetParamConnectionInfo(source, "output");
                                        if (sourceInfo != null)
                                            sourceList.Add(sourceInfo);
                                    }
                                }

                                if (sourceList.Count > 0)
                                {
                                    inputConnections.Add(new
                                    {
                                        ParamIndex = idx,
                                        ParamName = inputName,
                                        ParamNickName = inputNickname,
                                        Sources = sourceList
                                    });
                                }
                                idx++;
                            }
                        }

                        // Process outputs
                        if (outputs != null)
                        {
                            int idx = 0;
                            foreach (var output in outputs)
                            {
                                var outputName = output.GetType().GetProperty("Name")?.GetValue(output)?.ToString();
                                var outputNickname = output.GetType().GetProperty("NickName")?.GetValue(output)?.ToString();
                                var outputRecipients = output.GetType().GetProperty("Recipients")?.GetValue(output) as System.Collections.IEnumerable;

                                var recipientList = new List<object>();
                                if (outputRecipients != null)
                                {
                                    foreach (var recipient in outputRecipients)
                                    {
                                        var recipientInfo = GetParamConnectionInfo(recipient, "input");
                                        if (recipientInfo != null)
                                            recipientList.Add(recipientInfo);
                                    }
                                }

                                if (recipientList.Count > 0)
                                {
                                    outputConnections.Add(new
                                    {
                                        ParamIndex = idx,
                                        ParamName = outputName,
                                        ParamNickName = outputNickname,
                                        Recipients = recipientList
                                    });
                                }
                                idx++;
                            }
                        }
                    }
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Guid = guid,
                        Type = typeName,
                        Name = name,
                        NickName = nickname,
                        Inputs = inputConnections,
                        Outputs = outputConnections
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetConnections failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Helper to get connection info from a param (source or recipient)
        /// </summary>
        private object? GetParamConnectionInfo(object param, string role)
        {
            try
            {
                // Get the owner component of this param
                var attrProp = param.GetType().GetProperty("Attributes");
                var attr = attrProp?.GetValue(param);
                var parentProp = attr?.GetType().GetProperty("Parent");
                var parentAttr = parentProp?.GetValue(attr);

                // Get the owner component from parent attributes
                var ownerProp = parentAttr?.GetType().GetProperty("DocObject");
                var owner = ownerProp?.GetValue(parentAttr);

                // If no parent, the param itself might be the document object (like a slider)
                if (owner == null)
                {
                    var docObjProp = attr?.GetType().GetProperty("DocObject");
                    owner = docObjProp?.GetValue(attr);
                }

                if (owner == null)
                {
                    // Fallback: try to get from param directly
                    owner = param;
                }

                var ownerGuid = owner?.GetType().GetProperty("InstanceGuid")?.GetValue(owner)?.ToString();
                var ownerName = owner?.GetType().GetProperty("Name")?.GetValue(owner)?.ToString();
                var ownerNickname = owner?.GetType().GetProperty("NickName")?.GetValue(owner)?.ToString();
                var ownerType = owner?.GetType().Name;

                var paramName = param.GetType().GetProperty("Name")?.GetValue(param)?.ToString();
                var paramNickname = param.GetType().GetProperty("NickName")?.GetValue(param)?.ToString();

                return new
                {
                    ComponentGuid = ownerGuid,
                    ComponentName = ownerName,
                    ComponentNickName = ownerNickname,
                    ComponentType = ownerType,
                    ParamName = paramName,
                    ParamNickName = paramNickname
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// POST /gh/delete - Delete objects from the canvas
        /// Body: { guids: string[] }
        /// </summary>
        internal ApiResponse DeleteObjects(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_delete");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_delete", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing guids in body" };

            List<string> guidsToDelete;
            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var guidsEl = args?["guids"];
                guidsToDelete = guidsEl?.EnumerateArray().Select(g => g.GetString()!).ToList() ?? new List<string>();
            }
            catch
            {
                return new ApiResponse { Success = false, Data = "Invalid body format. Expected: { guids: string[] }" };
            }

            if (guidsToDelete.Count == 0)
                return new ApiResponse { Success = false, Data = "No guids provided" };

            try
            {
                // Pre-resolve short IDs and raw GUIDs into a lookup set
                var resolvedGuids = new HashSet<string>();
                foreach (var id in guidsToDelete)
                {
                    var resolved = ResolveObjectId(id);
                    if (resolved.HasValue)
                        resolvedGuids.Add(resolved.Value.ToString());
                }

                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;

                var toRemove = new List<object>();
                if (objects != null)
                {
                    foreach (var obj in objects)
                    {
                        var guidProp = obj.GetType().GetProperty("InstanceGuid");
                        var guid = guidProp?.GetValue(obj)?.ToString();
                        if (guid != null && resolvedGuids.Contains(guid))
                        {
                            toRemove.Add(obj);
                        }
                    }
                }

                // RemoveObject expects IGH_Attributes, not the document object
                var removeMethod = gh.Document.GetType().GetMethods()
                    .Where(m => m.Name == "RemoveObject")
                    .FirstOrDefault(m =>
                    {
                        var parms = m.GetParameters();
                        return parms.Length == 2 && parms[1].ParameterType == typeof(bool);
                    });

                // Record undo BEFORE deletion
                if (toRemove.Count > 0)
                {
                    try
                    {
                        var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                        if (undoUtil != null)
                            RecordUndoEvent(undoUtil, "Rook: delete objects", toRemove, isAdd: false);
                    }
                    catch { /* undo recording is best-effort */ }
                }

                int removed = 0;
                foreach (var obj in toRemove)
                {
                    var attrProp = obj.GetType().GetProperty("Attributes");
                    var attributes = attrProp?.GetValue(obj);
                    if (attributes != null)
                    {
                        removeMethod?.Invoke(gh.Document, new object[] { attributes, true });
                        removed++;
                    }
                }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Deleted = removed,
                        RequestedGuids = guidsToDelete
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"DeleteObjects failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/preview - Set preview visibility for objects on the canvas
        /// Body: { guids: string[], hidden: bool }
        /// If guids is empty/null, applies to all objects
        /// </summary>
        public ApiResponse SetPreview(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_preview");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_preview", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            List<string>? guids;
            bool hidden;
            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                hidden = args?.ContainsKey("hidden") == true && args["hidden"].GetBoolean();

                if (args?.ContainsKey("guids") == true && args["guids"].ValueKind == JsonValueKind.Array)
                {
                    guids = args["guids"].EnumerateArray()
                        .Where(g => g.ValueKind == JsonValueKind.String)
                        .Select(g => g.GetString()!)
                        .ToList();
                }
                else
                {
                    guids = null; // Apply to all
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body format: {ex.Message}" };
            }

            try
            {
                // Pre-resolve short IDs and raw GUIDs into a lookup set
                HashSet<string>? resolvedGuids = null;
                if (guids != null && guids.Count > 0)
                {
                    resolvedGuids = new HashSet<string>();
                    foreach (var id in guids)
                    {
                        var resolved = ResolveObjectId(id);
                        if (resolved.HasValue)
                            resolvedGuids.Add(resolved.Value.ToString());
                    }
                }

                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;

                int modified = 0;
                if (objects != null)
                {
                    foreach (var obj in objects)
                    {
                        // Check if we should modify this object
                        if (resolvedGuids != null && resolvedGuids.Count > 0)
                        {
                            var guidProp = obj.GetType().GetProperty("InstanceGuid");
                            var guid = guidProp?.GetValue(obj)?.ToString();
                            if (guid == null || !resolvedGuids.Contains(guid))
                                continue;
                        }

                        // Set Hidden property (controls preview visibility)
                        var hiddenProp = obj.GetType().GetProperty("Hidden");
                        if (hiddenProp != null && hiddenProp.CanWrite)
                        {
                            hiddenProp.SetValue(obj, hidden);
                            modified++;
                        }
                    }
                }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Modified = modified,
                        Hidden = hidden,
                        TargetGuids = guids,
                        AppliedToAll = guids == null || guids.Count == 0
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"SetPreview failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/move - Move objects to new positions on the canvas
        /// Body: { positions: [{guid: string, x: number, y: number}, ...] }
        /// </summary>
        public ApiResponse MoveObjects(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_move");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_move", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing positions in body" };

            List<(string guid, float x, float y)> positions;
            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var positionsEl = args?["positions"];
                positions = positionsEl?.EnumerateArray().Select(p => (
                    guid: p.GetProperty("guid").GetString()!,
                    x: (float)p.GetProperty("x").GetDouble(),
                    y: (float)p.GetProperty("y").GetDouble()
                )).ToList() ?? new List<(string, float, float)>();
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body format. Expected: {{ positions: [{{guid, x, y}}, ...] }}. Error: {ex.Message}" };
            }

            if (positions.Count == 0)
                return new ApiResponse { Success = false, Data = "No positions provided" };

            try
            {
                // Get UndoUtil for recording pivot changes (best-effort)
                object? undoUtil = null;
                try
                {
                    undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                }
                catch { /* undo recording is best-effort */ }

                int moved = 0;
                var results = new List<object>();

                // Phase 1: Resolve all objects to move (needed for batch undo recording)
                var moveTargets = new List<(object obj, object attr, PropertyInfo pivotProp, string guid, float x, float y)>();

                foreach (var pos in positions)
                {
                    var obj = FindObjectById(gh.Document!, pos.guid);
                    if (obj == null)
                    {
                        results.Add(new { guid = pos.guid, success = false, error = "Object not found" });
                        continue;
                    }

                    var attrProp = obj.GetType().GetProperty("Attributes");
                    var attr = attrProp?.GetValue(obj);
                    if (attr == null)
                    {
                        results.Add(new { guid = pos.guid, success = false, error = "No attributes" });
                        continue;
                    }

                    var pivotProp = attr.GetType().GetProperty("Pivot");
                    if (pivotProp == null || !pivotProp.CanWrite)
                    {
                        results.Add(new { guid = pos.guid, success = false, error = "Cannot set Pivot" });
                        continue;
                    }

                    moveTargets.Add((obj, attr, pivotProp, pos.guid, pos.x, pos.y));
                }

                // Phase 2: Record pivot undo BEFORE changing positions
                // RecordPivotEvent snapshots current pivots so Ctrl+Z can restore them.
                if (moveTargets.Count > 0 && undoUtil != null)
                {
                    try
                    {
                        RecordPivotUndoEvent(undoUtil, "Rook: move components",
                            moveTargets.Select(t => t.obj).ToList());
                    }
                    catch { /* undo recording is best-effort */ }
                }

                // Phase 3: Apply new positions
                foreach (var (obj, attr, pivotProp, guid, x, y) in moveTargets)
                {
                    pivotProp.SetValue(attr, new PointF(x, y));

                    // Force layout recalculation after pivot change
                    var expireLayoutMethod = attr.GetType().GetMethod("ExpireLayout");
                    expireLayoutMethod?.Invoke(attr, null);

                    // Also try PerformLayout if available
                    var performLayoutMethod = attr.GetType().GetMethod("PerformLayout");
                    performLayoutMethod?.Invoke(attr, null);

                    moved++;
                    results.Add(new { guid, success = true, x, y });
                }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Moved = moved,
                        Total = positions.Count,
                        Results = results
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"MoveObjects failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/group - Create a group containing specified objects
        /// Body: { guids: string[], nickname?: string, colour?: string (hex like "#FF5500") }
        /// </summary>
        internal ApiResponse CreateGroup(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_group");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_group", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            List<string> guids;
            string? nickname = null;
            string? colourHex = null;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var guidsEl = args?["guids"];
                guids = guidsEl?.EnumerateArray().Select(g => g.GetString()!).ToList() ?? new List<string>();
                if (args != null)
                {
                    if (args.TryGetValue("nickname", out var n)) nickname = n.GetString();
                    if (args.TryGetValue("colour", out var c)) colourHex = c.GetString();
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body format. Expected: {{ guids: string[], nickname?: string, colour?: string }}. Error: {ex.Message}" };
            }

            if (guids.Count == 0)
                return new ApiResponse { Success = false, Data = "No guids provided" };

            try
            {
                // Create GH_Group instance
                var groupType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Group");
                if (groupType == null)
                    return new ApiResponse { Success = false, Data = "GH_Group type not found" };

                var group = Activator.CreateInstance(groupType);
                if (group == null)
                    return new ApiResponse { Success = false, Data = "Failed to create GH_Group instance" };

                // Set nickname if provided
                if (!string.IsNullOrEmpty(nickname))
                {
                    var nicknameProp = group.GetType().GetProperty("NickName");
                    nicknameProp?.SetValue(group, nickname);
                }

                // Set colour if provided
                if (!string.IsNullOrEmpty(colourHex))
                {
                    try
                    {
                        var color = ColorTranslator.FromHtml(colourHex);
                        var colourProp = group.GetType().GetProperty("Colour");
                        colourProp?.SetValue(group, color);
                    }
                    catch { /* ignore invalid color */ }
                }

                // Add objects to group by GUID
                var addObjectMethod = group.GetType().GetMethod("AddObject", new[] { typeof(Guid) });
                int added = 0;
                foreach (var guidStr in guids)
                {
                    if (Guid.TryParse(guidStr, out var guid))
                    {
                        addObjectMethod?.Invoke(group, new object[] { guid });
                        added++;
                    }
                }

                // Create attributes for the group
                var createAttrMethod = group.GetType().GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance);
                createAttrMethod?.Invoke(group, null);

                // Add to document using the same helper as other components
                var groupGuid = AddObjectToDocument(gh.Document!, group);

                // Record undo for group creation
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordUndoEvent(undoUtil, "Rook: create group", new List<object> { group }, isAdd: true);
                }
                catch { /* undo recording is best-effort */ }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Created = true,
                        Type = "GH_Group",
                        Guid = groupGuid,
                        NickName = nickname,
                        ObjectsAdded = added
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"CreateGroup failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/cluster - Create a cluster from specified objects
        /// Body: { guids: string[], nickname?: string, x?: number, y?: number }
        /// </summary>
        public ApiResponse CreateCluster(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_cluster");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_cluster", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            List<string> guids;
            string? nickname = null;
            float x = 200, y = 200;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                var guidsEl = args?["guids"];
                guids = guidsEl?.EnumerateArray().Select(g => g.GetString()!).ToList() ?? new List<string>();
                if (args != null)
                {
                    if (args.TryGetValue("nickname", out var n)) nickname = n.GetString();
                    if (args.TryGetValue("x", out var xEl)) x = xEl.GetSingle();
                    if (args.TryGetValue("y", out var yEl)) y = yEl.GetSingle();
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body format. Error: {ex.Message}" };
            }

            if (guids.Count == 0)
                return new ApiResponse { Success = false, Data = "No guids provided" };

            try
            {
                // Get cluster type
                var clusterType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Cluster");
                if (clusterType == null)
                    return new ApiResponse { Success = false, Data = "GH_Cluster type not found" };

                // Collect objects to cluster
                var objectsToCluster = new List<object>();
                foreach (var guidStr in guids)
                {
                    var obj = FindObjectById(gh.Document!, guidStr);
                    if (obj != null)
                        objectsToCluster.Add(obj);
                }

                if (objectsToCluster.Count == 0)
                    return new ApiResponse { Success = false, Data = "No valid objects found for clustering" };

                // Create empty cluster
                var cluster = Activator.CreateInstance(clusterType);
                if (cluster == null)
                    return new ApiResponse { Success = false, Data = "Failed to create GH_Cluster instance" };

                // Set nickname
                if (!string.IsNullOrEmpty(nickname))
                {
                    var nicknameProp = cluster.GetType().GetProperty("NickName");
                    nicknameProp?.SetValue(cluster, nickname);
                }

                // Set Attributes.Selected = true on each object to cluster
                // SelectedObjects() iterates document objects and checks Attributes.Selected
                foreach (var obj in objectsToCluster)
                {
                    var attrProp = obj.GetType().GetProperty("Attributes");
                    var attr = attrProp?.GetValue(obj);
                    if (attr != null)
                    {
                        var selectedProp = attr.GetType().GetProperty("Selected");
                        selectedProp?.SetValue(attr, true);
                    }
                }

                // Call CreateFromSelection - encapsulates selected objects into cluster
                var createFromSelectionMethod = clusterType.GetMethod("CreateFromSelection");
                if (createFromSelectionMethod == null)
                    return new ApiResponse { Success = false, Data = "CreateFromSelection method not found" };

                // CreateFromSelection(document, deleteOriginals=true, reconnectSources=true, reconnectRecipients=true)
                createFromSelectionMethod.Invoke(cluster, new object[] { gh.Document!, true, true, true });

                // Deselect all after clustering
                var deselectAllMethod = gh.Document!.GetType().GetMethod("DeselectAll");
                deselectAllMethod?.Invoke(gh.Document, null);

                // Step 3: Set position and add to document
                var createAttrMethod = clusterType.GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance);
                createAttrMethod?.Invoke(cluster, null);

                var clusterAttrProp = clusterType.GetProperty("Attributes");
                if (clusterAttrProp != null)
                {
                    var attr = clusterAttrProp.GetValue(cluster);
                    var pivotProp = attr?.GetType().GetProperty("Pivot");
                    pivotProp?.SetValue(attr, new PointF(x, y));
                }

                var clusterGuid = AddObjectToDocument(gh.Document, cluster);
                RefreshCanvas(gh.Canvas!);

                // Get cluster info
                var paramsProp = clusterType.GetProperty("Params");
                var inputCount = 0;
                var outputCount = 0;
                if (paramsProp != null)
                {
                    var paramsObj = paramsProp.GetValue(cluster);
                    var inputProp = paramsObj?.GetType().GetProperty("Input");
                    var outputProp = paramsObj?.GetType().GetProperty("Output");
                    var inputs = inputProp?.GetValue(paramsObj) as System.Collections.IList;
                    var outputs = outputProp?.GetValue(paramsObj) as System.Collections.IList;
                    inputCount = inputs?.Count ?? 0;
                    outputCount = outputs?.Count ?? 0;
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Created = true,
                        Type = "GH_Cluster",
                        Guid = clusterGuid,
                        NickName = nickname,
                        ObjectsClustered = objectsToCluster.Count,
                        InputCount = inputCount,
                        OutputCount = outputCount
                    }
                };
            }
            catch (Exception ex)
            {
                var innerMsg = ex.InnerException?.Message ?? "";
                return new ApiResponse
                {
                    Success = false,
                    Data = new
                    {
                        Error = "CreateCluster failed",
                        Message = ex.Message,
                        InnerMessage = innerMsg
                    }
                };
            }
        }

        /// <summary>
        /// GET /gh/groups - Query all GH_Group objects on canvas with member GUIDs, nickname, colour, bounds
        /// </summary>
        public ApiResponse GetGroups()
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_groups");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_groups", null, gh.Error);

            try
            {
                var groupType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Group");
                if (groupType == null)
                    return new ApiResponse { Success = false, Data = "GH_Group type not found" };

                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                if (objects == null)
                    return new ApiResponse { Success = true, Data = new { Groups = new List<object>() } };

                var groups = new List<object>();
                foreach (var obj in objects)
                {
                    if (!groupType.IsInstanceOfType(obj))
                        continue;

                    var guidProp = obj.GetType().GetProperty("InstanceGuid");
                    var guid = guidProp?.GetValue(obj)?.ToString();

                    var nicknameProp = obj.GetType().GetProperty("NickName");
                    var nickname = nicknameProp?.GetValue(obj)?.ToString();

                    // Get colour
                    string? colourHex = null;
                    var colourProp = obj.GetType().GetProperty("Colour");
                    if (colourProp != null)
                    {
                        var colour = colourProp.GetValue(obj);
                        if (colour is Color c)
                            colourHex = c.A < 255
                                ? $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}"
                                : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
                    }

                    // Get member GUIDs via ObjectIDs property
                    var memberGuids = new List<string>();
                    var objectIdsProp = obj.GetType().GetMethod("ObjectIDs");
                    if (objectIdsProp != null)
                    {
                        var ids = objectIdsProp.Invoke(obj, null) as System.Collections.IEnumerable;
                        if (ids != null)
                        {
                            foreach (var id in ids)
                                memberGuids.Add(id.ToString()!);
                        }
                    }
                    else
                    {
                        // Fallback: try ObjectCount + Objects()
                        var objectsMethod = obj.GetType().GetMethod("Objects");
                        if (objectsMethod != null)
                        {
                            var memberObjects = objectsMethod.Invoke(obj, null) as System.Collections.IEnumerable;
                            if (memberObjects != null)
                            {
                                foreach (var member in memberObjects)
                                {
                                    var memberGuidProp = member.GetType().GetProperty("InstanceGuid");
                                    if (memberGuidProp != null)
                                        memberGuids.Add(memberGuidProp.GetValue(member)?.ToString()!);
                                }
                            }
                        }
                    }

                    // Get bounds from Attributes
                    float? x = null, y = null, width = null, height = null;
                    var attrProp = obj.GetType().GetProperty("Attributes");
                    if (attrProp != null)
                    {
                        var attr = attrProp.GetValue(obj);
                        if (attr != null)
                        {
                            var boundsProp = attr.GetType().GetProperty("Bounds");
                            if (boundsProp != null)
                            {
                                var bounds = boundsProp.GetValue(attr);
                                if (bounds is RectangleF rf)
                                {
                                    x = rf.X;
                                    y = rf.Y;
                                    width = rf.Width;
                                    height = rf.Height;
                                }
                            }
                        }
                    }

                    groups.Add(new
                    {
                        Guid = guid,
                        NickName = nickname,
                        Colour = colourHex,
                        Members = memberGuids,
                        Bounds = x.HasValue ? new { X = x.Value, Y = y!.Value, Width = width!.Value, Height = height!.Value } : null
                    });
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new { Groups = groups }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"GetGroups failed: {ex.Message}" };
            }
        }

        /// <summary>
        /// POST /gh/group-resize - Resize a group to fit its members plus padding
        /// Body: { guid: string, padding?: number }
        /// </summary>
        public ApiResponse ResizeGroupToFit(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_group_resize");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_group_resize", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string guidStr;
            float padding = 30f;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                guidStr = args!["guid"].GetString()!;
                if (args.TryGetValue("padding", out var p))
                    padding = (float)p.GetDouble();
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid body. Expected: {{ guid: string, padding?: number }}. Error: {ex.Message}" };
            }

            if (!Guid.TryParse(guidStr, out var groupGuid))
                return new ApiResponse { Success = false, Data = $"Invalid GUID: {guidStr}" };

            try
            {
                var groupType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Group");
                if (groupType == null)
                    return new ApiResponse { Success = false, Data = "GH_Group type not found" };

                // Find the group object
                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                if (objects == null)
                    return new ApiResponse { Success = false, Data = "No objects in document" };

                object? targetGroup = null;
                foreach (var obj in objects)
                {
                    if (!groupType.IsInstanceOfType(obj))
                        continue;
                    var gp = obj.GetType().GetProperty("InstanceGuid");
                    if (gp != null && ((Guid)gp.GetValue(obj)!) == groupGuid)
                    {
                        targetGroup = obj;
                        break;
                    }
                }

                if (targetGroup == null)
                    return new ApiResponse { Success = false, Data = $"Group not found: {guidStr}" };

                // Get member objects and compute union bounds
                RectangleF unionBounds = RectangleF.Empty;
                int memberCount = 0;

                // Try ObjectIDs first, then Objects() method
                var memberGuids = new List<Guid>();
                var objectIdsMethod = targetGroup.GetType().GetMethod("ObjectIDs");
                if (objectIdsMethod != null)
                {
                    var ids = objectIdsMethod.Invoke(targetGroup, null) as System.Collections.IEnumerable;
                    if (ids != null)
                    {
                        foreach (var id in ids)
                        {
                            if (id is Guid g) memberGuids.Add(g);
                        }
                    }
                }

                // Find member objects and compute union bounds
                foreach (var obj in objects)
                {
                    var gp = obj.GetType().GetProperty("InstanceGuid");
                    if (gp == null) continue;
                    var objGuid = (Guid)gp.GetValue(obj)!;

                    if (memberGuids.Count > 0 && !memberGuids.Contains(objGuid))
                        continue;
                    if (memberGuids.Count == 0)
                        continue; // Can't determine members

                    var attrProp = obj.GetType().GetProperty("Attributes");
                    if (attrProp == null) continue;
                    var attr = attrProp.GetValue(obj);
                    if (attr == null) continue;

                    var boundsProp = attr.GetType().GetProperty("Bounds");
                    if (boundsProp == null) continue;
                    var bounds = boundsProp.GetValue(attr);
                    if (bounds is RectangleF rf)
                    {
                        if (unionBounds.IsEmpty)
                            unionBounds = rf;
                        else
                            unionBounds = RectangleF.Union(unionBounds, rf);
                        memberCount++;
                    }
                }

                if (memberCount == 0)
                    return new ApiResponse { Success = false, Data = "No member objects found with bounds" };

                // Expand by padding
                unionBounds.Inflate(padding, padding);

                // Record layout undo BEFORE changing group bounds
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordLayoutUndoEvent(undoUtil, "Rook: resize group", targetGroup);
                }
                catch { /* undo recording is best-effort */ }

                // Set the group's bounds via Attributes
                var groupAttrProp = targetGroup.GetType().GetProperty("Attributes");
                if (groupAttrProp != null)
                {
                    var groupAttr = groupAttrProp.GetValue(targetGroup);
                    if (groupAttr != null)
                    {
                        var groupBoundsProp = groupAttr.GetType().GetProperty("Bounds");
                        if (groupBoundsProp != null && groupBoundsProp.CanWrite)
                        {
                            groupBoundsProp.SetValue(groupAttr, unionBounds);
                        }
                    }
                }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Resized = true,
                        Guid = guidStr,
                        Members = memberCount,
                        Bounds = new { X = unionBounds.X, Y = unionBounds.Y, Width = unionBounds.Width, Height = unionBounds.Height }
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"ResizeGroupToFit failed: {ex.Message}" };
            }
        }

        #endregion

        #region Wiring & Connections

        /// <summary>
        /// POST /gh/connect - Wire two components together
        /// Body: { sourceGuid: string, sourceParam?: string|int, sourceIndex?: int,
        ///         targetGuid: string, targetParam?: string|int, targetIndex?: int }
        /// </summary>
        internal ApiResponse ConnectComponents(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_connect");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_connect", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            if (!GhConnectionSelectorResolver.TryParseRequest(body!, out var request, out var parseError))
                return new ApiResponse { Success = false, Data = parseError };

            try
            {
                var sourceObj = FindObjectById(gh.Document!, request!.SourceGuid);
                if (sourceObj == null)
                    return new ApiResponse { Success = false, Data = $"Source object not found: {request.SourceGuid}" };
                var targetObj = FindObjectById(gh.Document!, request.TargetGuid);
                if (targetObj == null)
                    return new ApiResponse { Success = false, Data = $"Target object not found: {request.TargetGuid}" };

                if (!GhConnectionSelectorResolver.TryResolve(
                        sourceObj,
                        isInput: false,
                        request.SourceSelector,
                        out var resolvedSource,
                        out var sourceError))
                    return new ApiResponse { Success = false, Data = sourceError };
                if (!GhConnectionSelectorResolver.TryResolve(
                        targetObj,
                        isInput: true,
                        request.TargetSelector,
                        out var resolvedTarget,
                        out var targetError))
                    return new ApiResponse { Success = false, Data = targetError };

                var sourceOutput = resolvedSource.Value!;
                var targetInput = resolvedTarget.Value!;

                // Record wire undo BEFORE connecting
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordWireUndoEvent(undoUtil, "Rook: connect", new List<object> { targetInput });
                }
                catch { /* undo recording is best-effort */ }

                // Wire using AddSource
                var addSourceMethod = targetInput.GetType().GetMethod("AddSource",
                    new[] { gh.Assembly!.GetType("Grasshopper.Kernel.IGH_Param")! });

                if (addSourceMethod == null)
                    return new ApiResponse { Success = false, Data = "AddSource method not found" };

                addSourceMethod.Invoke(targetInput, new[] { sourceOutput });

                // Expire solution to recalculate
                var expireMethod = targetObj.GetType().GetMethod("ExpireSolution", new[] { typeof(bool) });
                expireMethod?.Invoke(targetObj, new object[] { true });

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Connected = true,
                        Source = new
                        {
                            Guid = request.SourceGuid,
                            Param = resolvedSource.Name,
                            Index = resolvedSource.Index
                        },
                        Target = new
                        {
                            Guid = request.TargetGuid,
                            Param = resolvedTarget.Name,
                            Index = resolvedTarget.Index
                        }
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"ConnectComponents failed: {ex.InnerException?.Message ?? ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/disconnect - Remove a wire between components
        /// Body: { sourceGuid: string, sourceParam?: string|int, sourceIndex?: int,
        ///         targetGuid: string, targetParam?: string|int, targetIndex?: int }
        /// </summary>
        internal ApiResponse DisconnectComponents(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_disconnect");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_disconnect", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            if (!GhConnectionSelectorResolver.TryParseRequest(body!, out var request, out var parseError))
                return new ApiResponse { Success = false, Data = parseError };

            try
            {
                var sourceObj = FindObjectById(gh.Document!, request!.SourceGuid);
                if (sourceObj == null)
                    return new ApiResponse { Success = false, Data = $"Source object not found: {request.SourceGuid}" };
                var targetObj = FindObjectById(gh.Document!, request.TargetGuid);
                if (targetObj == null)
                    return new ApiResponse { Success = false, Data = $"Target object not found: {request.TargetGuid}" };

                if (!GhConnectionSelectorResolver.TryResolve(
                        sourceObj,
                        isInput: false,
                        request.SourceSelector,
                        out var resolvedSource,
                        out var sourceError))
                    return new ApiResponse { Success = false, Data = sourceError };
                if (!GhConnectionSelectorResolver.TryResolve(
                        targetObj,
                        isInput: true,
                        request.TargetSelector,
                        out var resolvedTarget,
                        out var targetError))
                    return new ApiResponse { Success = false, Data = targetError };

                var sourceOutput = resolvedSource.Value!;
                var targetInput = resolvedTarget.Value!;

                // Record wire undo BEFORE disconnecting
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordWireUndoEvent(undoUtil, "Rook: disconnect", new List<object> { targetInput });
                }
                catch { /* undo recording is best-effort */ }

                // Remove source
                var removeSourceMethod = targetInput.GetType().GetMethod("RemoveSource",
                    new[] { gh.Assembly!.GetType("Grasshopper.Kernel.IGH_Param")! });

                if (removeSourceMethod == null)
                    return new ApiResponse { Success = false, Data = "RemoveSource method not found" };

                var result = removeSourceMethod.Invoke(targetInput, new[] { sourceOutput });

                var expireMethod = targetObj.GetType().GetMethod("ExpireSolution", new[] { typeof(bool) });
                expireMethod?.Invoke(targetObj, new object[] { true });

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Disconnected = true,
                        Result = result,
                        Source = new
                        {
                            Guid = request.SourceGuid,
                            Param = resolvedSource.Name,
                            Index = resolvedSource.Index
                        },
                        Target = new
                        {
                            Guid = request.TargetGuid,
                            Param = resolvedTarget.Name,
                            Index = resolvedTarget.Index
                        }
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"DisconnectComponents failed: {ex.InnerException?.Message ?? ex.Message}"
                };
            }
        }

        #endregion
    }
}
