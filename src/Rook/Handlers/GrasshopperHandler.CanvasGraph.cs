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
        #region Canvas Graph Protocol

        /// <summary>
        /// POST /gh/snapshot - Get the complete canvas state as a structured document.
        /// Returns all components, connections (as flow strings), groups, and diagnostics.
        /// </summary>
        public ApiResponse TakeSnapshot(string? body)
        {
            bool includeData = true;
            int maxPreviewItems = 3;
            string? readinessReceiptId = null;
            var fenced = false;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        return new ApiResponse { Success = false, Data = "Invalid gh_snapshot request body" };

                    var json = document.RootElement;
                    fenced = json.TryGetProperty("readiness_receipt_id", out var receiptElement);
                    if (fenced)
                    {
                        if (receiptElement.ValueKind != JsonValueKind.String)
                            return ReadinessIssueFailure("readiness_receipt_id_invalid");
                        readinessReceiptId = receiptElement.GetString();
                        if (string.IsNullOrWhiteSpace(readinessReceiptId))
                            return ReadinessIssueFailure("readiness_receipt_id_invalid");

                        if (!json.TryGetProperty("include_data", out var fencedIncludeData) ||
                            fencedIncludeData.ValueKind != JsonValueKind.True)
                        {
                            return ReadinessIssueFailure("readiness_snapshot_request_invalid");
                        }
                        includeData = true;

                        if (!json.TryGetProperty("max_preview_items", out var fencedMaxPreview) ||
                            fencedMaxPreview.ValueKind != JsonValueKind.Number ||
                            !fencedMaxPreview.TryGetInt32(out maxPreviewItems) ||
                            maxPreviewItems < 1 ||
                            maxPreviewItems > 1000)
                        {
                            return ReadinessIssueFailure("readiness_snapshot_request_invalid");
                        }
                    }
                    else
                    {
                        if (json.TryGetProperty("include_data", out var incData) &&
                            incData.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            includeData = incData.GetBoolean();
                        }
                        if (json.TryGetProperty("max_preview_items", out var maxPrev) &&
                            maxPrev.ValueKind == JsonValueKind.Number &&
                            maxPrev.TryGetInt32(out var legacyMaxPreview))
                        {
                            maxPreviewItems = legacyMaxPreview;
                        }
                    }
                }
                catch (JsonException)
                {
                    return new ApiResponse { Success = false, Data = "Invalid gh_snapshot request body" };
                }
            }

            GrasshopperContext gh;
            GhFencedReadGate? readinessGate = null;
            if (fenced)
            {
                gh = GetGrasshopper();
                if (!gh.Success)
                    return GrasshopperNotReadyResponse("gh_snapshot", null, gh.Error);

                var gate = _solveReceiptRegistry.CheckFencedRead(
                    readinessReceiptId!,
                    gh.Document!,
                    GrasshopperDispatchContext.Current?.DocumentId.ToString("D"));
                if (!gate.Allowed)
                    return ReadinessFenceFailure(gate);
                readinessGate = gate;

                var notReady = EnsureGrasshopperReadyForEdit("gh_snapshot");
                if (notReady != null)
                    return notReady;
            }
            else
            {
                var notReady = EnsureGrasshopperReadyForEdit("gh_snapshot");
                if (notReady != null)
                    return notReady;

                gh = GetGrasshopper();
                if (!gh.Success)
                    return GrasshopperNotReadyResponse("gh_snapshot", null, gh.Error);
            }

            try
            {
                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = (objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable)?
                    .Cast<object>().ToList() ?? new List<object>();

                // Resolve GH types
                var groupType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Group");
                var relayType = gh.Assembly.GetType("Grasshopper.Kernel.Special.GH_Relay");

                // Phase 1: Build ID registry from all objects
                var objectGuids = new List<(Guid guid, bool isGroup)>();
                var guidToObj = new Dictionary<Guid, object>();
                foreach (var obj in objects)
                {
                    try
                    {
                        var guid = (Guid)obj.GetType().GetProperty("InstanceGuid")!.GetValue(obj)!;
                        bool isGroup = groupType?.IsInstanceOfType(obj) ?? false;
                        objectGuids.Add((guid, isGroup));
                        guidToObj[guid] = obj;
                    }
                    catch
                    {
                        // Skip objects with inaccessible InstanceGuid (corrupted, placeholder, etc.)
                    }
                }
                var epoch = _idRegistry.Rebuild(objectGuids, gh.Document);

                // Phase 2: Single pass — classify objects, extract components, groups, relays
                var components = new List<object>();
                var panelTextBudget = new PanelTextBudget();
                var flows = new List<string>();
                var groups = new List<object>();
                var relayIds = new List<string>();
                var errorIds = new List<string>();
                var warningIds = new List<string>();
                int errorCount = 0;
                int warningCount = 0;
                var behavioralPointOutputs = fenced ? new List<object>() : null;

                // Build a set of relay GUIDs for flow traversal
                var relayGuids = new HashSet<Guid>();
                foreach (var obj in objects)
                {
                    try
                    {
                        if (relayType?.IsInstanceOfType(obj) == true)
                        {
                            var guid = (Guid)obj.GetType().GetProperty("InstanceGuid")!.GetValue(obj)!;
                            relayGuids.Add(guid);
                        }
                    }
                    catch
                    {
                        // Skip objects with inaccessible InstanceGuid
                    }
                }

                foreach (var obj in objects)
                {
                    // Per-component try/catch: one broken component must not kill the entire snapshot
                    string? shortId = null;
                    try
                    {
                        var instanceGuid = (Guid)obj.GetType().GetProperty("InstanceGuid")!.GetValue(obj)!;
                        shortId = _idRegistry.ResolveReverse(instanceGuid);
                        if (shortId == null) continue;

                        var typeName = obj.GetType().Name;

                        // Skip wire display objects
                        if (typeName.Contains("Wire")) continue;

                        // Handle groups
                        if (groupType?.IsInstanceOfType(obj) == true)
                        {
                            var groupEntry = BuildGroupEntry(obj, shortId);
                            if (groupEntry != null) groups.Add(groupEntry);
                            continue;
                        }

                        // Handle relays — track but don't include as components
                        if (relayType?.IsInstanceOfType(obj) == true)
                        {
                            relayIds.Add(shortId);
                            continue;
                        }

                        // Handle placeholder components (from missing plugins)
                        if (typeName == "GH_PlaceholderComponent")
                        {
                            var phName = obj.GetType().GetProperty("Name")?.GetValue(obj)?.ToString();
                            float[]? phPos = GetPosition(obj);
                            var phEntry = new Dictionary<string, object?>
                            {
                                ["id"] = shortId,
                                ["type"] = "PlaceholderComponent",
                                ["name"] = phName ?? "Unknown",
                                ["pos"] = phPos,
                                ["is_placeholder"] = true,
                                ["errors"] = new List<string> { "Missing plugin: component is a placeholder" }
                            };
                            components.Add(phEntry);
                            errorIds.Add(shortId);
                            errorCount++;
                            // Still extract flows — GH preserves wiring on placeholders
                            ExtractComponentFlows(obj, shortId, guidToObj, relayGuids, flows);
                            continue;
                        }

                        // Handle Scribble annotations — capture their text content
                        if (typeName == "GH_Scribble")
                        {
                            var scribbleText = obj.GetType().GetProperty("Text")?.GetValue(obj)?.ToString();
                            var scribbleEntry = new Dictionary<string, object?>
                            {
                                ["id"] = shortId,
                                ["type"] = "Scribble",
                                ["nick"] = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString(),
                                ["pos"] = GetPosition(obj),
                                ["is_annotation"] = true,
                                ["text"] = scribbleText ?? ""
                            };
                            components.Add(scribbleEntry);
                            continue;
                        }

                        // Handle Markup (Sketch) annotations
                        if (typeName == "GH_Markup")
                        {
                            var markupText = obj.GetType().GetProperty("Text")?.GetValue(obj)?.ToString();
                            var markupEntry = new Dictionary<string, object?>
                            {
                                ["id"] = shortId,
                                ["type"] = "Markup",
                                ["nick"] = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString(),
                                ["pos"] = GetPosition(obj),
                                ["is_annotation"] = true,
                                ["text"] = markupText ?? ""
                            };
                            components.Add(markupEntry);
                            continue;
                        }

                        // Determine if this is a simple param (slider, panel, toggle, value list)
                        bool isSimpleParam = IsSimpleParam(typeName);

                        // Extract position
                        float[]? pos = GetPosition(obj);

                        // Extract runtime messages
                        var msgs = GetRuntimeMessages(obj);
                        var errors = new List<string>();
                        var warnings = new List<string>();
                        if (msgs != null)
                        {
                            // msgs is anonymous type with Warnings and Errors
                            var msgType = msgs.GetType();
                            var warnProp = msgType.GetProperty("Warnings");
                            var errProp = msgType.GetProperty("Errors");
                            if (warnProp?.GetValue(msgs) is List<string> w) warnings = w;
                            if (errProp?.GetValue(msgs) is List<string> e) errors = e;
                        }

                        if (errors.Count > 0) { errorIds.Add(shortId); errorCount += errors.Count; }
                        if (warnings.Count > 0) { warningIds.Add(shortId); warningCount += warnings.Count; }

                        if (isSimpleParam)
                        {
                            // Build simple param entry (slider, panel, toggle, value list)
                            var entry = BuildSimpleParamEntry(
                                obj, shortId, typeName, pos, errors, warnings, includeData, maxPreviewItems, panelTextBudget);
                            if (entry != null) components.Add(entry);

                            // Extract flows for simple params with Sources (receiving data)
                            ExtractSimpleParamFlows(obj, shortId, instanceGuid, guidToObj, relayGuids, flows);
                        }
                        else
                        {
                            // Build regular component entry
                            var entry = BuildComponentEntry(
                                obj,
                                shortId,
                                typeName,
                                pos,
                                errors,
                                warnings,
                                includeData,
                                maxPreviewItems,
                                behavioralPointOutputs);
                            if (entry != null) components.Add(entry);

                            // Extract flows from this component's input params
                            ExtractComponentFlows(obj, shortId, guidToObj, relayGuids, flows);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Emit a degraded entry so the component is visible but marked as broken
                        var fallbackId = shortId ?? "C?";
                        var fallbackName = "Unknown";
                        try { fallbackName = obj.GetType().GetProperty("Name")?.GetValue(obj)?.ToString() ?? obj.GetType().Name; } catch { }
                        float[]? fallbackPos = null;
                        try { fallbackPos = GetPosition(obj); } catch { }
                        components.Add(new Dictionary<string, object?>
                        {
                            ["id"] = fallbackId,
                            ["type"] = "BROKEN",
                            ["name"] = fallbackName,
                            ["pos"] = fallbackPos,
                            ["errors"] = new List<string> { $"Snapshot error: {ex.Message}" }
                        });
                        errorIds.Add(fallbackId);
                        errorCount++;
                    }
                }

                // Build document info
                string? docName = null, docPath = null, runtimeId = null;
                try
                {
                    docName = gh.Document.GetType().GetProperty("DisplayName")?.GetValue(gh.Document)?.ToString();
                    docPath = gh.Document.GetType().GetProperty("FilePath")?.GetValue(gh.Document)?.ToString();
                    runtimeId = gh.Document.GetType().GetProperty("RuntimeID")?.GetValue(gh.Document)?.ToString();
                }
                catch { }

                var snapshot = new Dictionary<string, object?>
                {
                    ["version"] = "1.0.0",
                    ["document"] = new { name = docName ?? "untitled", path = docPath ?? "", runtime_id = runtimeId },
                    ["epoch"] = epoch,
                    ["components"] = components,
                    ["flows"] = flows,
                    ["gh_edit_options"] = GhEditOptions
                };

                if (groups.Count > 0)
                    snapshot["groups"] = groups;

                if (relayIds.Count > 0)
                    snapshot["relays"] = relayIds;

                snapshot["diagnostics"] = new
                {
                    total = components.Count,
                    errors = errorCount,
                    warnings = warningCount,
                    error_ids = errorIds.Count > 0 ? errorIds : null,
                    warning_ids = warningIds.Count > 0 ? warningIds : null
                };

                if (readinessGate?.Receipt is GhSolveReadinessReceipt receipt)
                {
                    snapshot["readiness_fence"] = receipt.GhDocumentId is null
                        ? (object)new
                        {
                            readiness_receipt_id = receipt.ReceiptId,
                            document_session_id = receipt.DocumentSessionId,
                            mutation_epoch = receipt.MutationEpoch,
                            solution_run_epoch = receipt.SolutionRunEpoch,
                            completed_solution_run_epoch = receipt.CompletedSolutionRunEpoch,
                        }
                        : new
                        {
                            readiness_receipt_id = receipt.ReceiptId,
                            document_session_id = receipt.DocumentSessionId,
                            mutation_epoch = receipt.MutationEpoch,
                            solution_run_epoch = receipt.SolutionRunEpoch,
                            completed_solution_run_epoch = receipt.CompletedSolutionRunEpoch,
                            gh_document_id = receipt.GhDocumentId,
                        };
                    snapshot["behavioral_point_outputs"] = behavioralPointOutputs!;
                }

                return new ApiResponse { Success = true, Data = snapshot };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"TakeSnapshot failed: {ex.Message}" };
            }
        }

        private ApiResponse TakeStructuralSnapshot()
        {
            return TakeSnapshot("{\"include_data\":false,\"max_preview_items\":0}");
        }

        private bool IsSimpleParam(string typeName)
        {
            return typeName is "GH_NumberSlider" or "GH_Panel" or "GH_BooleanToggle"
                or "GH_ValueList" or "GH_ColourSwatch" or "GH_MultiDimensionalSlider";
        }

        private float[]? GetPosition(object obj)
        {
            try
            {
                var attr = obj.GetType().GetProperty("Attributes")?.GetValue(obj);
                if (attr == null) return null;
                var pivot = attr.GetType().GetProperty("Pivot")?.GetValue(attr);
                if (pivot is PointF pf)
                    return new[] { (float)Math.Round(pf.X, 1), (float)Math.Round(pf.Y, 1) };
            }
            catch { }
            return null;
        }

        private object? BuildSimpleParamEntry(object obj, string shortId, string typeName,
            float[]? pos, List<string> errors, List<string> warnings,
            bool includeData, int maxPreviewItems, PanelTextBudget panelTextBudget)
        {
            var name = obj.GetType().GetProperty("Name")?.GetValue(obj)?.ToString();
            var nick = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString();

            // Clean type name: strip "GH_" prefix for readability
            var cleanType = typeName.StartsWith("GH_") ? typeName.Substring(3) : typeName;

            var entry = new Dictionary<string, object?>
            {
                ["id"] = shortId,
                ["type"] = cleanType,
                ["nick"] = nick ?? name,
                ["pos"] = pos,
                ["is_param"] = true
            };

            // Extract value based on type
            var value = ExtractParamValue(obj, typeName);
            if (value != null)
                entry["value"] = value;

            if (typeName == "GH_NumberSlider")
                entry["slider_settings"] = ReadOrUnreadable(() => ReadSliderSettings(obj));
            if (typeName == "GH_Panel" && includeData)
            {
                // Beside the typed text in "value", which a wired panel does not show.
                var output = ReadOrUnreadable(() => ReadPanelOutput(obj, maxPreviewItems, panelTextBudget));
                if (output != null)
                    entry["panel_output"] = output;
            }

            if (errors.Count > 0) entry["errors"] = errors;
            if (warnings.Count > 0) entry["warnings"] = warnings;

            return entry;
        }

        private object? ExtractParamValue(object obj, string typeName)
        {
            try
            {
                switch (typeName)
                {
                    case "GH_NumberSlider":
                    {
                        var slider = obj.GetType().GetProperty("Slider")?.GetValue(obj);
                        if (slider == null) return null;
                        var val = slider.GetType().GetProperty("Value")?.GetValue(slider);
                        var min = slider.GetType().GetProperty("Minimum")?.GetValue(slider);
                        var max = slider.GetType().GetProperty("Maximum")?.GetValue(slider);
                        return new { type = "slider", val, min, max };
                    }
                    case "GH_Panel":
                    {
                        var content = obj.GetType().GetProperty("UserText")?.GetValue(obj)?.ToString() ?? "";
                        return new { type = "panel", val = content };
                    }
                    case "GH_BooleanToggle":
                    {
                        var val = obj.GetType().GetProperty("Value")?.GetValue(obj);
                        return new { type = "toggle", val };
                    }
                    case "GH_ValueList":
                    {
                        var selected = obj.GetType().GetProperty("FirstSelectedItem")?.GetValue(obj);
                        if (selected == null) return new { type = "valuelist" };
                        var selName = selected.GetType().GetProperty("Name")?.GetValue(selected)?.ToString();
                        var selVal = selected.GetType().GetProperty("Value")?.GetValue(selected)?.ToString();
                        return new { type = "valuelist", name = selName, val = selVal };
                    }
                    case "GH_ColourSwatch":
                    {
                        var colour = obj.GetType().GetProperty("SwatchColour")?.GetValue(obj);
                        if (colour is Color c)
                            return new { type = "colour", val = $"#{c.R:X2}{c.G:X2}{c.B:X2}" };
                        return new { type = "colour" };
                    }
                    default:
                        return null;
                }
            }
            catch { return null; }
        }

        private object? BuildComponentEntry(object obj, string shortId, string typeName,
            float[]? pos, List<string> errors, List<string> warnings,
            bool includeData, int maxPreviewItems, List<object>? behavioralPointOutputs = null)
        {
            var name = obj.GetType().GetProperty("Name")?.GetValue(obj)?.ToString();
            var nick = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString();
            var category = obj.GetType().GetProperty("Category")?.GetValue(obj)?.ToString();
            var subCategory = obj.GetType().GetProperty("SubCategory")?.GetValue(obj)?.ToString();
            var description = obj.GetType().GetProperty("Description")?.GetValue(obj)?.ToString();

            // Extract component TYPE GUID (stable across installs, identifies the component kind)
            var componentGuid = obj.GetType().GetProperty("ComponentGuid")?.GetValue(obj)?.ToString();

            // Clean type name
            var cleanType = typeName.StartsWith("GH_") ? typeName.Substring(3) : typeName;

            var entry = new Dictionary<string, object?>
            {
                ["id"] = shortId,
                ["type"] = cleanType,
                ["name"] = name
            };

            // Only include nick if different from name
            if (nick != null && nick != name)
                entry["nick"] = nick;

            if (componentGuid != null)
                entry["componentGuid"] = componentGuid;

            if (string.Equals(componentGuid, ExpressionComponentGuid, StringComparison.OrdinalIgnoreCase))
                entry["expression"] = ReadOrUnreadable(() => ReadExpressionSettings(obj));

            if (category != null)
                entry["category"] = category;

            if (!string.IsNullOrEmpty(subCategory))
                entry["subCategory"] = subCategory;

            if (!string.IsNullOrWhiteSpace(description))
                entry["description"] = description;

            if (pos != null)
                entry["pos"] = pos;

            // Extract input/output params
            var paramsProp = obj.GetType().GetProperty("Params");
            if (paramsProp != null)
            {
                var paramsServer = paramsProp.GetValue(obj);
                if (paramsServer != null)
                {
                    var inputs = ExtractParams(paramsServer, true, includeData, maxPreviewItems, null, null);
                    var outputs = ExtractParams(
                        paramsServer,
                        false,
                        includeData,
                        maxPreviewItems,
                        shortId,
                        behavioralPointOutputs);

                    if (inputs != null && ((List<object>)inputs).Count > 0)
                        entry["inputs"] = inputs;
                    if (outputs != null && ((List<object>)outputs).Count > 0)
                        entry["outputs"] = outputs;
                }
            }

            if (errors.Count > 0) entry["errors"] = errors;
            if (warnings.Count > 0) entry["warnings"] = warnings;

            return entry;
        }

        private List<object>? ExtractParams(object paramsServer, bool isInput,
            bool includeData, int maxPreviewItems,
            string? componentShortId = null,
            List<object>? behavioralPointOutputs = null)
        {
            try
            {
                var propName = isInput ? "Input" : "Output";
                var paramList = paramsServer.GetType().GetProperty(propName)?
                    .GetValue(paramsServer) as System.Collections.IEnumerable;
                if (paramList == null) return null;

                var result = new List<object>();
                int idx = 0;
                foreach (var param in paramList)
                {
                    var pName = param.GetType().GetProperty("Name")?.GetValue(param)?.ToString();
                    var pNick = param.GetType().GetProperty("NickName")?.GetValue(param)?.ToString();
                    var pType = param.GetType().GetProperty("TypeName")?.GetValue(param)?.ToString();

                    var entry = new Dictionary<string, object?>
                    {
                        ["idx"] = idx,
                        ["name"] = pName
                    };

                    if (pNick != null && pNick != pName)
                        entry["nick"] = pNick;
                    if (pType != null)
                        entry["type"] = pType;

                    var access = GetParamAccessString(param);
                    if (access != null)
                        entry["access"] = access;

                    var optional = GetParamOptionalFlag(param);
                    if (optional.HasValue)
                        entry["optional"] = optional.Value;

                    var description = param.GetType().GetProperty("Description")?.GetValue(param)?.ToString();
                    if (!string.IsNullOrWhiteSpace(description))
                        entry["description"] = description;

                    if (param.GetType().GetProperty("Hidden")?.GetValue(param) is bool hidden)
                        entry["hidden"] = hidden;

                    if (isInput)
                    {
                        var sources = param.GetType().GetProperty("Sources")?.GetValue(param)
                            as System.Collections.IEnumerable;
                        var sourceCount = sources?.Cast<object>().Count() ?? 0;
                        entry["sources"] = sourceCount;
                    }
                    else
                    {
                        var recipients = param.GetType().GetProperty("Recipients")?.GetValue(param)
                            as System.Collections.IEnumerable;
                        var recipientCount = recipients?.Cast<object>().Count() ?? 0;
                        entry["recipients"] = recipientCount;

                        // Include data preview for outputs
                        if (includeData)
                        {
                            if (behavioralPointOutputs is not null && componentShortId is not null)
                            {
                                var projection = ExtractFencedOutputData(
                                    param,
                                    maxPreviewItems,
                                    componentShortId,
                                    idx);
                                if (projection.LegacyPreview != null)
                                    entry["data"] = projection.LegacyPreview;
                                if (projection.BehavioralPointOutput != null)
                                    behavioralPointOutputs.Add(projection.BehavioralPointOutput);
                            }
                            else
                            {
                                var dataPreview = ExtractDataPreview(param, maxPreviewItems);
                                if (dataPreview != null)
                                    entry["data"] = dataPreview;
                            }
                        }
                    }

                    result.Add(entry);
                    idx++;
                }
                return result;
            }
            catch { return null; }
        }

        /// <summary>The data of a parameter, or null if it has none or can't be read.</summary>
        private static object? ExtractDataPreview(object param, int maxItems) =>
            TryReadDataPreview(param, maxItems, out var preview, out _) ? preview : null;

        /// <summary>
        /// Reads the data of a parameter. True with null means it has none; false means it can't be read.
        /// Not complete means that a part Grasshopper always has was missing, and its default was used.
        /// </summary>
        private static bool TryReadDataPreview(
            object param, int maxItems, out Dictionary<string, object?>? data, out bool complete)
        {
            data = null;
            complete = false;
            try
            {
                var volatileData = param.GetType().GetProperty("VolatileData")?.GetValue(param);
                if (volatileData == null) return false;

                if (volatileData.GetType().GetProperty("IsEmpty")?.GetValue(volatileData) is not bool isEmpty)
                    return false;
                complete = isEmpty;
                if (isEmpty) return true;

                var allRead = true;
                int ReadCount(string name)
                {
                    if (volatileData.GetType().GetProperty(name)?.GetValue(volatileData) is int number)
                        return number;
                    allRead = false;
                    return 0;
                }
                var pathCount = ReadCount("PathCount");
                var dataCount = ReadCount("DataCount");

                string structure;
                if (pathCount == 1 && dataCount == 1) structure = "single";
                else if (pathCount == 1) structure = "list";
                else structure = "tree";

                var result = new Dictionary<string, object?>
                {
                    ["structure"] = structure,
                    ["count"] = dataCount
                };

                if (structure == "tree")
                    result["paths"] = pathCount;

                // Get value previews
                var allData = volatileData.GetType().GetMethod("AllData", new[] { typeof(bool) })
                    ?.Invoke(volatileData, new object[] { false }) as System.Collections.IEnumerable;
                if (allData == null)
                {
                    allRead = false;
                }
                else
                {
                    var preview = new List<string>();
                    int count = 0;
                    foreach (var item in allData)
                    {
                        if (count >= maxItems) break;
                        var valueProp = item?.GetType().GetProperty("Value");
                        var value = valueProp?.GetValue(item);
                        preview.Add(value?.ToString() ?? item?.ToString() ?? "null");
                        count++;
                    }
                    if (preview.Count > 0)
                        result["preview"] = preview;
                }

                data = result;
                complete = allRead;
                return true;
            }
            catch { return false; }
        }

        private const int MaxPanelTextLength = 200;

        // The native side takes a reply of at most 1 MiB. Counted as sent, where one character can take six.
        private const int MaxPanelTextTotal = 200_000;

        private sealed class PanelTextBudget
        {
            public int Remaining { get; set; } = MaxPanelTextTotal;
        }

        private static readonly object Unreadable = new { error = "unreadable" };

        private static object? ReadOrUnreadable(Func<object?> read)
        {
            try { return read(); }
            catch { return Unreadable; }
        }

        private static object ReadExpressionSettings(object component)
        {
            static string ReadText(object source, string name) =>
                source.GetType().GetProperty(name)?.GetValue(source) as string ??
                throw new InvalidOperationException($"{name} can't be read.");

            var formula = ReadText(component, "Expression");
            var parameters = component.GetType().GetProperty("Params")!.GetValue(component)!;
            var inputs = (System.Collections.IEnumerable)parameters.GetType().GetProperty("Input")!.GetValue(parameters)!;
            var variables = inputs.Cast<object>()
                .Select(input => ReadText(input, "NickName"))
                .ToList();
            return new { formula, variables };
        }

        private static object ReadSliderSettings(object obj)
        {
            var slider = obj.GetType().GetProperty("Slider")!.GetValue(obj)!;
            return new
            {
                decimals = (int)slider.GetType().GetProperty("DecimalPlaces")!.GetValue(slider)!,
                accuracy = slider.GetType().GetProperty("Type")!.GetValue(slider)!.ToString(),
            };
        }

        /// <summary>What a wired panel shows. Null if it has no wire or no data.</summary>
        private static object? ReadPanelOutput(object panel, int maxItems, PanelTextBudget budget)
        {
            var sources = (System.Collections.IEnumerable)panel.GetType().GetProperty("Sources")!.GetValue(panel)!;
            if (!sources.Cast<object>().Any())
                return null;
            if (!TryReadDataPreview(panel, maxItems, out var data, out var complete) || !complete)
                return Unreadable;
            // A branch without items is not "empty" to Grasshopper, but the panel shows nothing.
            if (data == null || data["count"] is 0)
                return null;
            if (!data.TryGetValue("preview", out var value) || value is not List<string> texts)
                return data;

            var shown = new List<string>();
            foreach (var text in texts)
            {
                var cut = CutPanelText(text);
                var size = JsonEncodedText.Encode(cut).EncodedUtf8Bytes.Length + 3; // quotes and comma
                if (size > budget.Remaining)
                {
                    data["truncated"] = true;
                    break;
                }
                budget.Remaining -= size;
                shown.Add(cut);
            }
            if (shown.Count > 0)
                data["preview"] = shown;
            else
                data.Remove("preview");
            return data;
        }

        private static string CutPanelText(string text)
        {
            if (text.Length <= MaxPanelTextLength)
                return text;
            // Don't cut a character in two that takes two places in the string.
            var length = char.IsHighSurrogate(text[MaxPanelTextLength - 1]) ? MaxPanelTextLength - 1 : MaxPanelTextLength;
            return text.Substring(0, length) + "\u2026";
        }

        private sealed class FencedOutputProjection
        {
            public object? LegacyPreview { get; init; }
            public object? BehavioralPointOutput { get; init; }
        }

        private FencedOutputProjection ExtractFencedOutputData(
            object param,
            int maxItems,
            string componentShortId,
            int outputIndex)
        {
            try
            {
                var volatileData = param.GetType().GetProperty("VolatileData")?.GetValue(param);
                if (volatileData == null)
                    return new FencedOutputProjection();

                if (volatileData.GetType().GetProperty("DataCount")?.GetValue(volatileData) is not int dataCount ||
                    dataCount < 0)
                {
                    return new FencedOutputProjection();
                }

                var isEmpty = volatileData.GetType().GetProperty("IsEmpty")?.GetValue(volatileData) as bool? ?? true;
                if (isEmpty)
                    return new FencedOutputProjection();

                var pathCount = volatileData.GetType().GetProperty("PathCount")?.GetValue(volatileData) as int? ?? 0;
                var structure = pathCount == 1 && dataCount == 1
                    ? "single"
                    : pathCount == 1
                        ? "list"
                        : "tree";
                var legacy = new Dictionary<string, object?>
                {
                    ["structure"] = structure,
                    ["count"] = dataCount,
                };
                if (structure == "tree")
                    legacy["paths"] = pathCount;

                var allDataMethod = volatileData.GetType().GetMethod("AllData", new[] { typeof(bool) });
                var allData = allDataMethod?.Invoke(volatileData, new object[] { false })
                    as System.Collections.IEnumerable;
                if (allData == null)
                    return new FencedOutputProjection { LegacyPreview = legacy };

                var preview = new List<string>();
                var points = new List<double[]>();
                var observedCount = 0;
                var sawPoint = false;
                var sawNonPoint = false;
                var sawNonfinitePoint = false;
                var dataUnavailable = false;
                var enumerator = allData.GetEnumerator();
                try
                {
                    while (observedCount < maxItems && enumerator.MoveNext())
                    {
                        var item = enumerator.Current;
                        var value = item?.GetType().GetProperty("Value")?.GetValue(item);
                        preview.Add(value?.ToString() ?? item?.ToString() ?? "null");
                        observedCount++;

                        if (value is Rhino.Geometry.Point3d point)
                        {
                            sawPoint = true;
                            if (IsFinite(point.X) && IsFinite(point.Y) && IsFinite(point.Z))
                            {
                                points.Add(new[] { point.X, point.Y, point.Z });
                            }
                            else
                            {
                                sawNonfinitePoint = true;
                            }
                        }
                        else
                        {
                            sawNonPoint = true;
                        }
                    }
                    if (dataCount <= maxItems &&
                        observedCount == maxItems &&
                        enumerator.MoveNext())
                    {
                        observedCount++;
                    }
                }
                catch
                {
                    dataUnavailable = true;
                }
                finally
                {
                    try { (enumerator as IDisposable)?.Dispose(); }
                    catch { dataUnavailable = true; }
                }

                if (preview.Count > 0)
                    legacy["preview"] = preview;

                if (!sawPoint ||
                    param.GetType().GetProperty("Name")?.GetValue(param) is not string outputName)
                {
                    return new FencedOutputProjection { LegacyPreview = legacy };
                }

                string? error = dataUnavailable
                    ? "data_unavailable"
                    : dataCount > maxItems
                        ? "truncated"
                        : observedCount != dataCount
                            ? "count_mismatch"
                            : sawNonPoint
                                ? "non_point_item"
                                : sawNonfinitePoint
                                    ? "nonfinite_coordinate"
                                    : null;

                return new FencedOutputProjection
                {
                    LegacyPreview = legacy,
                    BehavioralPointOutput = new Dictionary<string, object?>
                    {
                        ["component_id"] = componentShortId,
                        ["output_index"] = outputIndex,
                        ["output_name"] = outputName,
                        ["count"] = dataCount,
                        ["complete"] = error is null,
                        ["points"] = points,
                        ["error"] = error,
                    },
                };
            }
            catch
            {
                return new FencedOutputProjection();
            }
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        /// <summary>
        /// Extract flow strings from a regular component's input params.
        /// Scans each input's Sources to build "CX.OY>CZ.IW" flow strings.
        /// </summary>
        private void ExtractComponentFlows(object obj, string tgtShortId,
            Dictionary<Guid, object> guidToObj, HashSet<Guid> relayGuids, List<string> flows)
        {
            try
            {
                var paramsServer = obj.GetType().GetProperty("Params")?.GetValue(obj);
                if (paramsServer == null) return;

                var inputs = paramsServer.GetType().GetProperty("Input")?
                    .GetValue(paramsServer) as System.Collections.IEnumerable;
                if (inputs == null) return;

                int inputIdx = 0;
                foreach (var input in inputs)
                {
                    var sources = input.GetType().GetProperty("Sources")?
                        .GetValue(input) as System.Collections.IEnumerable;
                    if (sources != null)
                    {
                        foreach (var source in sources)
                        {
                            var flow = BuildFlowString(source, tgtShortId, inputIdx, guidToObj, relayGuids);
                            if (flow != null) flows.Add(flow);
                        }
                    }
                    inputIdx++;
                }
            }
            catch { }
        }

        /// <summary>
        /// Extract flow strings for a simple param (slider/panel) that receives input via Sources.
        /// </summary>
        private void ExtractSimpleParamFlows(object obj, string tgtShortId, Guid tgtGuid,
            Dictionary<Guid, object> guidToObj, HashSet<Guid> relayGuids, List<string> flows)
        {
            try
            {
                var sources = obj.GetType().GetProperty("Sources")?
                    .GetValue(obj) as System.Collections.IEnumerable;
                if (sources == null) return;

                foreach (var source in sources)
                {
                    var flow = BuildFlowString(source, tgtShortId, 0, guidToObj, relayGuids);
                    if (flow != null) flows.Add(flow);
                }
            }
            catch { }
        }

        /// <summary>
        /// Build a single flow string from a source param to a target component's input.
        /// Handles relay erasure: if the source owner is a relay, follows through to find the real source.
        /// </summary>
        private string? BuildFlowString(object sourceParam, string tgtShortId, int tgtInputIdx,
            Dictionary<Guid, object> guidToObj, HashSet<Guid> relayGuids)
        {
            try
            {
                // Get the source param's owner component
                var (ownerGuid, outputIdx) = GetParamOwnerAndIndex(sourceParam);
                if (ownerGuid == null) return null;

                // Relay erasure: if owner is a relay, follow through to the real source
                var visited = new HashSet<Guid>();
                while (relayGuids.Contains(ownerGuid.Value) && !visited.Contains(ownerGuid.Value))
                {
                    visited.Add(ownerGuid.Value);
                    if (!guidToObj.TryGetValue(ownerGuid.Value, out var relay)) break;

                    // Get the relay's sources (what feeds into it)
                    var relaySources = relay.GetType().GetProperty("Sources")?
                        .GetValue(relay) as System.Collections.IEnumerable;
                    if (relaySources == null) break;

                    var firstSource = relaySources.Cast<object>().FirstOrDefault();
                    if (firstSource == null) break;

                    var (nextOwner, nextIdx) = GetParamOwnerAndIndex(firstSource);
                    if (nextOwner == null) break;

                    ownerGuid = nextOwner;
                    outputIdx = nextIdx;
                }

                // If we ended up at a relay with no further source, skip
                if (relayGuids.Contains(ownerGuid.Value)) return null;

                var srcShortId = _idRegistry.ResolveReverse(ownerGuid.Value);
                if (srcShortId == null) return null;

                return $"{srcShortId}.O{outputIdx}>{tgtShortId}.I{tgtInputIdx}";
            }
            catch { return null; }
        }

        /// <summary>
        /// Get the owner component's GUID and the output index of a param within that owner.
        /// For simple params (sliders), the param IS the owner and output index is 0.
        /// </summary>
        private (Guid? ownerGuid, int outputIdx) GetParamOwnerAndIndex(object param)
        {
            try
            {
                // Try to find owner via Attributes.Parent.DocObject
                var attr = param.GetType().GetProperty("Attributes")?.GetValue(param);
                var parentAttr = attr?.GetType().GetProperty("Parent")?.GetValue(attr);
                var owner = parentAttr?.GetType().GetProperty("DocObject")?.GetValue(parentAttr);

                // If no parent, the param itself is the doc object (simple param like slider)
                if (owner == null)
                {
                    owner = attr?.GetType().GetProperty("DocObject")?.GetValue(attr);
                }
                if (owner == null) owner = param;

                var ownerGuid = owner.GetType().GetProperty("InstanceGuid")?.GetValue(owner) as Guid?;
                if (ownerGuid == null) return (null, 0);

                // Determine output index: find param in owner's output list
                int outputIdx = 0;

                // Check if owner has Params (regular component)
                var paramsProp = owner.GetType().GetProperty("Params");
                if (paramsProp != null)
                {
                    var paramsServer = paramsProp.GetValue(owner);
                    var outputs = paramsServer?.GetType().GetProperty("Output")?
                        .GetValue(paramsServer) as System.Collections.IEnumerable;
                    if (outputs != null)
                    {
                        int idx = 0;
                        var paramGuid = param.GetType().GetProperty("InstanceGuid")?.GetValue(param) as Guid?;
                        foreach (var output in outputs)
                        {
                            var outGuid = output.GetType().GetProperty("InstanceGuid")?.GetValue(output) as Guid?;
                            if (outGuid == paramGuid)
                            {
                                outputIdx = idx;
                                break;
                            }
                            idx++;
                        }
                    }
                }
                // else: simple param — output index stays 0

                return (ownerGuid, outputIdx);
            }
            catch { return (null, 0); }
        }

        /// <summary>
        /// POST /gh/edit - Apply batch mutations atomically to the canvas.
        /// Accepts create/delete/set_values/connect/disconnect/groups in one call.
        /// Returns updated snapshot.
        /// </summary>
        public ApiResponse ApplyEdit(string? body)
        {
            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            Dictionary<string, JsonElement>? args;
            try
            {
                args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args == null)
                    return new ApiResponse { Success = false, Data = "Invalid JSON body" };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"Invalid JSON: {ex.Message}" };
            }

            var admissionFailure = ValidateEditAdmission(args);
            if (admissionFailure != null)
                return admissionFailure;

            var notReady = EnsureGrasshopperReadyForEdit("gh_edit");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_edit", null, gh.Error);

            // Validate epoch
            if (!args.TryGetValue("epoch", out var epochEl))
                return new ApiResponse { Success = false, Data = "Missing required parameter: epoch" };

            int requestedEpoch = epochEl.GetInt32();
            if (requestedEpoch != _idRegistry.Epoch)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new
                    {
                        error = "epoch_mismatch",
                        current_epoch = _idRegistry.Epoch,
                        requested_epoch = requestedEpoch,
                        message = "Canvas has changed since last snapshot. Call gh_snapshot first."
                    }
                };
            }
            if (!_idRegistry.IsFor(gh.Document!))
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new
                    {
                        error = "gh_target_changed",
                        message = "Another Grasshopper document is active than the one gh_snapshot last read. It may be another open copy of the same file. Nothing was changed. If the active document is the right one, call gh_snapshot again."
                    }
                };
            }

            var requirementFailure = CheckEditRequirements(gh, args);
            if (requirementFailure != null)
                return requirementFailure;

            var preparedObjects = new Dictionary<int, object>();
            var preparationFailure = PrepareEditObjects(gh, args, preparedObjects);
            if (preparationFailure != null)
                return preparationFailure;

            var errors = new List<string>();
            var tempIdMap = new Dictionary<string, Guid>();
            int created = 0, deleted = 0, valuesSet = 0, connected = 0, disconnected = 0;
            var dirtyObjects = new List<object>();
            string? readinessReceiptId = null;
            GhSolveReadinessReceipt? readinessReceipt = null;
            GhScheduleResult? scheduleResult = null;
            bool postMutationSolveAttempted = false;
            bool mutationCommitUnknown = false;

            bool HasNonEmptyArray(string key) =>
                args.TryGetValue(key, out var value) &&
                value.ValueKind == JsonValueKind.Array &&
                value.GetArrayLength() > 0;

            var solveRelevantMutationRequested =
                HasNonEmptyArray("create") ||
                HasNonEmptyArray("delete") ||
                HasNonEmptyArray("set_values") ||
                HasNonEmptyArray("connect") ||
                HasNonEmptyArray("disconnect");
            if (solveRelevantMutationRequested)
            {
                var issue = BeginMutationReceipt(gh.Document!, gh.Canvas!);
                if (!issue.Issued)
                    return ReadinessIssueFailure(issue.Error!);
                readinessReceiptId = issue.Receipt!.ReceiptId;
            }

            void AddDirty(object? candidate)
            {
                if (candidate != null && !dirtyObjects.Any(existing => ReferenceEquals(existing, candidate)))
                {
                    dirtyObjects.Add(candidate);
                }
            }

            // Each phase records undo BEFORE making changes:
            //   Phase 1 (Create):     RecordAddObjectEvent (after add)
            //   Phase 2 (Disconnect): RecordWireEvent
            //   Phase 3 (Delete):     RecordRemoveObjectEvent
            //   Phase 4 (Set values): RecordGenericObjectEvent
            //   Phase 5 (Connect):    RecordWireEvent
            //   Phase 6 (Groups):     RecordAddObjectEvent / RecordRemoveObjectEvent / RecordGenericObjectEvent
            //
            // GH SDK: "Do not hang on to [UndoUtil], ask for a new one every time you need it."
            // Each phase gets a fresh UndoUtil instance via this helper.
            //
            // DESIGN DECISION: Sub-operation undo granularity.
            // Phases 1 (create), 2 (disconnect), 3 (delete), and 5 (connect) batch
            // their items into one undo record per phase. However, phase 4 (set_values)
            // records per item (fresh UndoUtil inside the loop), and phase 6 (groups)
            // records per group operation (fresh UndoUtil per EditGroup call).
            // A single /gh/edit may therefore require multiple Ctrl+Z presses.
            // This gives users fine-grained control. To merge into a single undo
            // record, use Create*Event (returns GH_UndoRecord) instead of Record*Event
            // and manually merge records — not implemented.
            object? GetFreshUndoUtil()
            {
                try { return gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document); }
                catch { return null; }
            }

            GhMutationSolveSuspension? solveSuspension = null;
            GhSolverRestoreResult? standaloneRestore = null;

            try
            {
                solveSuspension = BeginPostMutationBatchSolveSuspension(gh.Document!);

                // Phase 1: Create components
                var createdObjects = new List<object>();
                if (args.TryGetValue("create", out var createEl) && createEl.ValueKind == JsonValueKind.Array)
                {
                    var createIndex = -1;
                    foreach (var item in createEl.EnumerateArray())
                    {
                        createIndex++;
                        try
                        {
                            preparedObjects.TryGetValue(createIndex, out var preparedObject);
                            var result = EditCreateComponent(gh, item, preparedObject);
                            if (result.guid != null)
                            {
                                var tempId = item.TryGetProperty("temp_id", out var tid)
                                    ? tid.GetString() : null;
                                if (tempId != null)
                                    tempIdMap[tempId] = result.guid.Value;
                                _idRegistry.Register(result.guid.Value);
                                created++;

                                // Track created object for undo recording
                                if (result.component != null)
                                {
                                    createdObjects.Add(result.component);
                                    AddDirty(result.component);
                                }
                            }
                            else
                            {
                                errors.Add($"Create failed: {result.error}");
                            }
                        }
                        catch (Exception ex)
                        {
                            mutationCommitUnknown = true;
                            errors.Add($"Create exception: {ex.Message}");
                        }
                    }

                    // Record undo event for all created objects as a single batch
                    if (createdObjects.Count > 0)
                    {
                        try
                        {
                            var uu = GetFreshUndoUtil();
                            if (uu != null)
                                RecordUndoEvent(uu, "Rook: create components", createdObjects, isAdd: true);
                        }
                        catch { /* undo recording is best-effort */ }
                    }
                }

                // Phase 2: Disconnect (before delete so users can unwire then remove in one batch)
                // Phase 3: Delete
                // Phase 4: Set values

                // --- Phase 2: Disconnect ---
                if (args.TryGetValue("disconnect", out var discEl) && discEl.ValueKind == JsonValueKind.Array)
                {
                    // Collect target params for batch undo recording, then disconnect
                    var disconnectOps = new List<(object sourceOutput, object targetInput, string flowStr)>();
                    var disconnectParams = new List<object>();

                    foreach (var item in discEl.EnumerateArray())
                    {
                        var flowStr = item.GetString();
                        if (flowStr == null) continue;

                        try
                        {
                            var (srcId, srcIdx, tgtId, tgtIdx) = ParseFlowString(flowStr);
                            var srcGuid = ResolveEditId(srcId, tempIdMap);
                            var tgtGuid = ResolveEditId(tgtId, tempIdMap);
                            if (srcGuid == null) { errors.Add($"disconnect: unknown source '{srcId}'"); continue; }
                            if (tgtGuid == null) { errors.Add($"disconnect: unknown target '{tgtId}'"); continue; }

                            var srcObj = FindObjectById(gh.Document!, srcGuid.Value.ToString());
                            var tgtObj = FindObjectById(gh.Document!, tgtGuid.Value.ToString());
                            if (srcObj == null || tgtObj == null) { errors.Add($"disconnect: object not found for '{flowStr}'"); continue; }

                            var sourceOutput = GetParam(srcObj, false, srcIdx, null);
                            var targetInput = GetParam(tgtObj, true, tgtIdx, null);
                            if (sourceOutput == null || targetInput == null) { errors.Add($"disconnect: param not found for '{flowStr}'"); continue; }

                            disconnectOps.Add((sourceOutput, targetInput, flowStr));
                            disconnectParams.Add(targetInput);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"disconnect '{flowStr}': {ex.Message}");
                        }
                    }

                    // Record wire undo BEFORE disconnecting
                    if (disconnectParams.Count > 0)
                    {
                        try
                        {
                            var uu = GetFreshUndoUtil();
                            if (uu != null)
                                RecordWireUndoEvent(uu, "Rook: disconnect wires", disconnectParams);
                        }
                        catch { /* undo recording is best-effort */ }
                    }

                    // Now perform the disconnects
                    foreach (var (sourceOutput, targetInput, flowStr) in disconnectOps)
                    {
                        try
                        {
                            var paramType = gh.Assembly!.GetType("Grasshopper.Kernel.IGH_Param");
                            var removeMethod = paramType is null
                                ? null
                                : targetInput.GetType().GetMethod("RemoveSource", new[] { paramType });
                            if (removeMethod is null)
                            {
                                errors.Add($"disconnect '{flowStr}': RemoveSource mutator unavailable");
                                continue;
                            }

                            try
                            {
                                removeMethod.Invoke(targetInput, new[] { sourceOutput });
                            }
                            catch
                            {
                                mutationCommitUnknown = true;
                                throw;
                            }
                            disconnected++;
                            AddDirty(targetInput);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"disconnect '{flowStr}': {ex.Message}");
                        }
                    }
                }

                // --- Phase 3: Delete ---
                if (args.TryGetValue("delete", out var deleteEl) && deleteEl.ValueKind == JsonValueKind.Array)
                {
                    // Hoist RemoveObject method lookup outside the loop
                    var removeMethod = gh.Document!.GetType().GetMethods()
                        .FirstOrDefault(m => m.Name == "RemoveObject" &&
                            m.GetParameters().Length == 2 &&
                            m.GetParameters()[1].ParameterType == typeof(bool));

                    // First pass: collect objects to delete (for undo recording BEFORE removal)
                    var deletedObjects = new List<object>();
                    var deletedAttrs = new List<(object attributes, string shortId)>();

                    foreach (var item in deleteEl.EnumerateArray())
                    {
                        var shortId = item.GetString();
                        if (shortId == null) continue;

                        var guid = _idRegistry.Resolve(shortId);
                        if (guid == null)
                        {
                            errors.Add($"Delete: unknown ID '{shortId}'");
                            continue;
                        }

                        var obj = FindObjectById(gh.Document!, guid.Value.ToString());
                        if (obj == null)
                        {
                            errors.Add($"Delete: object '{shortId}' not found on canvas");
                            continue;
                        }

                        var attrProp = obj.GetType().GetProperty("Attributes");
                        var attributes = attrProp?.GetValue(obj);
                        if (attributes != null)
                        {
                            deletedObjects.Add(obj);
                            deletedAttrs.Add((attributes, shortId));
                        }
                        else
                        {
                            errors.Add($"Delete: object '{shortId}' has no attributes");
                        }
                    }

                    // Record undo BEFORE deletion so it captures wire state
                    if (deletedObjects.Count > 0)
                    {
                        try
                        {
                            var uu = GetFreshUndoUtil();
                            if (uu != null)
                                RecordUndoEvent(uu, "Rook: delete components", deletedObjects, isAdd: false);
                        }
                        catch { /* undo recording is best-effort */ }
                    }

                    // Second pass: actually remove the objects
                    foreach (var (attributes, shortId) in deletedAttrs)
                    {
                        if (removeMethod is null)
                        {
                            errors.Add($"Delete: RemoveObject mutator unavailable for '{shortId}'");
                            continue;
                        }

                        try
                        {
                            var removeResult = removeMethod.Invoke(gh.Document, new object[] { attributes, true });
                            if (removeResult is not bool removed)
                            {
                                mutationCommitUnknown = true;
                                errors.Add($"Delete '{shortId}': RemoveObject returned a non-Boolean result");
                                continue;
                            }
                            if (!removed)
                            {
                                errors.Add($"Delete '{shortId}': RemoveObject returned false");
                                continue;
                            }
                            deleted++;
                        }
                        catch (Exception ex)
                        {
                            mutationCommitUnknown = true;
                            errors.Add($"Delete '{shortId}' exception: {ex.Message}");
                        }
                    }
                }

                // --- Phase 4: Set values ---
                if (args.TryGetValue("set_values", out var setValEl) && setValEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in setValEl.EnumerateArray())
                    {
                        var itemCommitted = false;
                        try
                        {
                            var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                            if (id == null) { errors.Add("set_values: missing 'id'"); continue; }

                            var guid = ResolveEditId(id, tempIdMap);
                            if (guid == null) { errors.Add($"set_values: unknown ID '{id}'"); continue; }

                            var obj = FindObjectById(gh.Document!, guid.Value.ToString());
                            if (obj == null) { errors.Add($"set_values: object '{id}' not found"); continue; }

                            // Record generic object undo BEFORE changing values
                            try
                            {
                                var uu = GetFreshUndoUtil();
                                if (uu != null)
                                    RecordGenericObjectUndoEvent(uu, "Rook: set values", obj);
                            }
                            catch { /* undo recording is best-effort */ }

                            var typeName = obj.GetType().Name;
                            var requestedMutableField = false;

                            void MarkItemCommitted()
                            {
                                if (!itemCommitted)
                                {
                                    valuesSet++;
                                    itemCommitted = true;
                                    AddDirty(obj);
                                }
                            }

                            void SetRequiredProperty(object target, string propertyName, object? value)
                            {
                                var property = target.GetType().GetProperty(propertyName);
                                if (property is null)
                                {
                                    errors.Add($"set_values '{id}': {propertyName} mutator unavailable");
                                    return;
                                }

                                try
                                {
                                    property.SetValue(target, value);
                                }
                                catch
                                {
                                    if (!itemCommitted)
                                        mutationCommitUnknown = true;
                                    throw;
                                }

                                MarkItemCommitted();
                            }

                            // NickName — works on any component type (base class property)
                            if (item.TryGetProperty("nick", out var nickEl2))
                            {
                                requestedMutableField = true;
                                var nickVal = nickEl2.GetString();
                                if (nickVal != null)
                                {
                                    SetRequiredProperty(obj, "NickName", nickVal);
                                }
                            }

                            if (typeName == "GH_NumberSlider")
                            {
                                var slider = obj.GetType().GetProperty("Slider")?.GetValue(obj);
                                if (slider != null)
                                {
                                    var sliderType = slider.GetType();
                                    // Batch edits defer solving until the end of the edit.
                                    // Doing per-control ExpireSolution calls here can re-enter
                                    // the GH UI callback and has caused bridge timeouts in practice.
                                    // Set max before min to avoid transient min>max state
                                    // when expanding range upward (e.g. [0,10] → [20,30])
                                    if (item.TryGetProperty("max", out var maxEl))
                                    {
                                        requestedMutableField = true;
                                        SetRequiredProperty(slider, "Maximum", maxEl.GetDecimal());
                                    }
                                    if (item.TryGetProperty("min", out var minEl))
                                    {
                                        requestedMutableField = true;
                                        SetRequiredProperty(slider, "Minimum", minEl.GetDecimal());
                                    }
                                    if (item.TryGetProperty("value", out var valEl2))
                                    {
                                        requestedMutableField = true;
                                        SetRequiredProperty(slider, "Value", valEl2.GetDecimal());
                                    }
                                }
                                else
                                {
                                    errors.Add($"set_values '{id}': Slider object unavailable");
                                }
                            }
                            else if (typeName == "GH_Panel")
                            {
                                if (item.TryGetProperty("value", out var valEl2))
                                {
                                    requestedMutableField = true;
                                    SetRequiredProperty(obj, "UserText", valEl2.GetString());
                                }
                            }
                            else if (typeName == "GH_BooleanToggle")
                            {
                                if (item.TryGetProperty("value", out var valEl2))
                                {
                                    requestedMutableField = true;
                                    SetRequiredProperty(obj, "Value", valEl2.GetBoolean());
                                }
                            }

                            if (!requestedMutableField)
                                errors.Add($"set_values '{id}': no mutable fields supplied");
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"set_values exception: {ex.Message}");
                        }
                    }
                }

                // --- Phase 5: Connect ---
                if (args.TryGetValue("connect", out var connEl) && connEl.ValueKind == JsonValueKind.Array)
                {
                    // Collect target params for batch undo recording, then connect
                    var connectOps = new List<(object sourceOutput, object targetInput, string flowStr)>();
                    var connectParams = new List<object>();

                    foreach (var item in connEl.EnumerateArray())
                    {
                        var flowStr = item.GetString();
                        if (flowStr == null) continue;

                        try
                        {
                            var (srcId, srcIdx, tgtId, tgtIdx) = ParseFlowString(flowStr);
                            var srcGuid = ResolveEditId(srcId, tempIdMap);
                            var tgtGuid = ResolveEditId(tgtId, tempIdMap);
                            if (srcGuid == null) { errors.Add($"connect: unknown source '{srcId}'"); continue; }
                            if (tgtGuid == null) { errors.Add($"connect: unknown target '{tgtId}'"); continue; }

                            var srcObj = FindObjectById(gh.Document!, srcGuid.Value.ToString());
                            var tgtObj = FindObjectById(gh.Document!, tgtGuid.Value.ToString());
                            if (srcObj == null || tgtObj == null) { errors.Add($"connect: object not found for '{flowStr}'"); continue; }

                            var sourceOutput = GetParam(srcObj, false, srcIdx, null);
                            var targetInput = GetParam(tgtObj, true, tgtIdx, null);
                            if (sourceOutput == null || targetInput == null) { errors.Add($"connect: param not found for '{flowStr}'"); continue; }

                            connectOps.Add((sourceOutput, targetInput, flowStr));
                            connectParams.Add(targetInput);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"connect '{flowStr}': {ex.Message}");
                        }
                    }

                    // Record wire undo BEFORE connecting
                    if (connectParams.Count > 0)
                    {
                        try
                        {
                            var uu = GetFreshUndoUtil();
                            if (uu != null)
                                RecordWireUndoEvent(uu, "Rook: connect wires", connectParams);
                        }
                        catch { /* undo recording is best-effort */ }
                    }

                    // Now perform the connections
                    foreach (var (sourceOutput, targetInput, flowStr) in connectOps)
                    {
                        try
                        {
                            var paramType = gh.Assembly!.GetType("Grasshopper.Kernel.IGH_Param");
                            var addMethod = paramType is null
                                ? null
                                : targetInput.GetType().GetMethod("AddSource", new[] { paramType });
                            if (addMethod is null)
                            {
                                errors.Add($"connect '{flowStr}': AddSource mutator unavailable");
                                continue;
                            }

                            try
                            {
                                addMethod.Invoke(targetInput, new[] { sourceOutput });
                            }
                            catch
                            {
                                mutationCommitUnknown = true;
                                throw;
                            }
                            connected++;
                            AddDirty(targetInput);
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"connect '{flowStr}': {ex.Message}");
                        }
                    }
                }

                // --- Phase 6: Groups ---
                if (args.TryGetValue("groups", out var grpEl) && grpEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in grpEl.EnumerateArray())
                    {
                        try
                        {
                            EditGroup(gh, item, tempIdMap, GetFreshUndoUtil());
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"group: {ex.Message}");
                        }
                    }
                }

                // Phase 7: Mark changed objects dirty, but do not schedule yet. The
                // response snapshot must be captured before any scheduled Chirp solve
                // can monopolize the UI thread and trip the native callback timeout.
                var solveRelevantCommitCount = created + deleted + valuesSet + connected + disconnected;
                var changedObjects = solveRelevantCommitCount > 0;
                ExpirePostMutationDirtyObjects(dirtyObjects);
                RefreshCanvas(gh.Canvas!, scheduleSolution: false);

                // Phase 8: Capture committed topology before scheduling the solve.
                // Do not read output previews here: after dirty expiration, data
                // preview extraction can force expensive Chirp solve paths inside
                // the native callback.
                var snapshotResult = TakeStructuralSnapshot();

                // Phase 9: Restore standalone solver ownership exactly once,
                // then request exactly one positive-delay schedule.
                const int postEditSolveDelayMs = 1;
                standaloneRestore = solveSuspension.Restore();
                postMutationSolveAttempted = changedObjects;
                scheduleResult = RequestPostMutationSolve(
                    gh.Document!,
                    dirtyObjects,
                    requestSolve: changedObjects,
                    delayMs: postEditSolveDelayMs,
                    expireDirtyObjects: false,
                    standaloneRestore: standaloneRestore);
                var solveResult = scheduleResult.Value;
                if (readinessReceiptId is not null)
                {
                    readinessReceipt = changedObjects
                        ? FinalizeMutationReceipt(readinessReceiptId, solveResult)
                        : mutationCommitUnknown
                            ? FinalizeUnknownCommitReceipt(readinessReceiptId)
                            : FinalizeNoCommitReceipt(readinessReceiptId);
                }

                var editSummary = new
                {
                    created, deleted, values_set = valuesSet,
                    connected, disconnected,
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
                    rir_repair_attempted = false,
                    rir_repair_held = false,
                    rir_repair_reason = (string?)null,
                    solve_warnings = solveResult.Warnings.Select(GhScheduleWire.ToWire).ToArray(),
                    standalone_restore_attempted = standaloneRestore.Value.Attempted,
                    standalone_restore_succeeded = standaloneRestore.Value.Succeeded,
                    observed_document_enabled = standaloneRestore.Value.ObservedDocumentEnabled,
                    errors = errors.Count > 0 ? errors : null,
                    temp_id_map = tempIdMap.Count > 0
                        ? tempIdMap.ToDictionary(
                            kv => kv.Key,
                            kv => _idRegistry.ResolveReverse(kv.Value) ?? kv.Value.ToString())
                        : null,
                    instance_guids = tempIdMap.Count > 0
                        ? tempIdMap.ToDictionary(
                            kv => kv.Key,
                            kv => kv.Value.ToString())
                        : null
                };

                if (snapshotResult.Success && snapshotResult.Data is Dictionary<string, object?> snapData)
                {
                    snapData["edit_summary"] = editSummary;
                    if (readinessReceipt is not null)
                        snapData["solve_readiness_receipt"] = ReceiptSnapshot(readinessReceipt);
                }
                else if (snapshotResult.Success)
                {
                    // Snapshot returned non-dictionary data, wrap it
                    var wrappedSuccess = new Dictionary<string, object?>
                    {
                        ["snapshot"] = snapshotResult.Data,
                        ["edit_summary"] = editSummary,
                    };
                    if (readinessReceipt is not null)
                        wrappedSuccess["solve_readiness_receipt"] = ReceiptSnapshot(readinessReceipt);
                    snapshotResult.Data = wrappedSuccess;
                }
                else
                {
                    var snapshotFailure = snapshotResult.Data;
                    var wrappedFailure = new Dictionary<string, object?>
                    {
                        ["snapshot_failure"] = snapshotFailure,
                        ["edit_summary"] = editSummary,
                    };
                    if (readinessReceipt is not null)
                        wrappedFailure["solve_readiness_receipt"] = ReceiptSnapshot(readinessReceipt);
                    snapshotResult.Data = wrappedFailure;
                }

                return snapshotResult;
            }
            catch (Exception ex)
            {
                if (!standaloneRestore.HasValue && solveSuspension != null)
                    standaloneRestore = solveSuspension.Restore();

                var solveRelevantCommitCount = created + deleted + valuesSet + connected + disconnected;
                bool? solveRelevantMutationCommitted = solveRelevantCommitCount > 0
                    ? true
                    : mutationCommitUnknown
                        ? null
                        : false;
                if (readinessReceiptId is not null && readinessReceipt is null)
                {
                    if (solveRelevantMutationCommitted == false)
                    {
                        readinessReceipt = FinalizeNoCommitReceipt(readinessReceiptId);
                    }
                    else if (solveRelevantMutationCommitted is null)
                    {
                        readinessReceipt = FinalizeUnknownCommitReceipt(readinessReceiptId);
                    }
                    else if (scheduleResult.HasValue)
                    {
                        readinessReceipt = FinalizeMutationReceipt(readinessReceiptId, scheduleResult.Value);
                    }
                    else if (postMutationSolveAttempted)
                    {
                        readinessReceipt = FinalizePostReservationFailureReceipt(
                            readinessReceiptId,
                            solveRelevantMutationCommitted: true);
                    }
                    else
                    {
                        readinessReceipt = FinalizePostReservationFailureReceipt(
                            readinessReceiptId,
                            solveRelevantMutationCommitted: true,
                            scheduleCommittedMutation: () =>
                            {
                                postMutationSolveAttempted = true;
                                scheduleResult = RequestPostMutationSolve(
                                    gh.Document!,
                                    dirtyObjects,
                                    requestSolve: true,
                                    delayMs: 1,
                                    expireDirtyObjects: false,
                                    standaloneRestore: standaloneRestore);
                                return scheduleResult.Value;
                            });
                    }
                }

                var registration = new GhDocumentLifecycle().InspectRegistration(gh.Document!);
                var effectiveSchedule = scheduleResult ?? new GhScheduleResult
                {
                    RegistrationKnown = registration.Known,
                    DocumentRegistered = registration.Known ? registration.Registered : (bool?)null,
                    ScheduleClassification = GhScheduleClassification.SolveNotRequested,
                    ScheduleAcceptance = GhScheduleAcceptance.NotAttempted,
                    ScheduleFailureCode = standaloneRestore.HasValue &&
                        standaloneRestore.Value.Attempted &&
                        !standaloneRestore.Value.Succeeded
                            ? GhScheduleFailureCode.StandaloneSolverRestoreFailed
                            : null,
                    VerificationDeferred = solveRelevantMutationCommitted == true,
                    Warnings = standaloneRestore.HasValue &&
                        standaloneRestore.Value.Attempted &&
                        !standaloneRestore.Value.Succeeded
                            ? new[] { GhScheduleWarning.StandaloneRestoreFailed }
                            : Array.Empty<GhScheduleWarning>(),
                };
                var failureSummary = new
                {
                    created,
                    deleted,
                    values_set = valuesSet,
                    connected,
                    disconnected,
                    schedule_classification = GhScheduleWire.ToWire(effectiveSchedule.ScheduleClassification),
                    schedule_acceptance = GhScheduleWire.ToWire(effectiveSchedule.ScheduleAcceptance),
                    schedule_failure_code = effectiveSchedule.ScheduleFailureCode.HasValue
                        ? GhScheduleWire.ToWire(effectiveSchedule.ScheduleFailureCode.Value)
                        : null,
                    solve_scheduled = effectiveSchedule.SolveScheduled,
                    registration_known = effectiveSchedule.RegistrationKnown,
                    document_registered = effectiveSchedule.DocumentRegistered,
                    solver_locked = effectiveSchedule.SolverLocked,
                    solver_state_known = effectiveSchedule.SolverStateKnown,
                    verification_deferred = effectiveSchedule.VerificationDeferred,
                    solve_warnings = effectiveSchedule.Warnings.Select(GhScheduleWire.ToWire).ToArray(),
                    standalone_restore_attempted = standaloneRestore?.Attempted ?? false,
                    standalone_restore_succeeded = standaloneRestore?.Succeeded,
                    observed_document_enabled = standaloneRestore?.ObservedDocumentEnabled,
                    errors = errors.Count > 0 ? errors : null,
                    temp_id_map = tempIdMap.Count > 0
                        ? tempIdMap.ToDictionary(
                            kv => kv.Key,
                            kv => _idRegistry.ResolveReverse(kv.Value) ?? kv.Value.ToString())
                        : null,
                    instance_guids = tempIdMap.Count > 0
                        ? tempIdMap.ToDictionary(kv => kv.Key, kv => kv.Value.ToString())
                        : null,
                };

                var failureData = new Dictionary<string, object?>
                {
                    ["error"] = "apply_edit_failed",
                    ["message"] = ex.Message,
                    ["edit_summary"] = failureSummary,
                };
                if (readinessReceipt is not null)
                    failureData["solve_readiness_receipt"] = ReceiptSnapshot(readinessReceipt);

                return new ApiResponse { Success = false, Data = failureData };
            }
        }

        private ApiResponse? ValidateEditAdmission(Dictionary<string, JsonElement> args)
        {
            var issues = new List<Dictionary<string, object?>>();
            var declared = new HashSet<string>(StringComparer.Ordinal);

            void AddIssue(string path, string code, object? value)
            {
                issues.Add(new Dictionary<string, object?>
                {
                    ["path"] = path,
                    ["code"] = code,
                    ["value"] = value,
                });
            }

            object? Retain(JsonElement value) =>
                value.ValueKind == JsonValueKind.Undefined ? null : value.Clone();

            void ScanReference(string path, object? value)
            {
                if (value is string text && GhEditTempIdRegex.IsMatch(text))
                {
                    if (!declared.Contains(text))
                        AddIssue(path, "unresolved_temp_reference", text);
                    return;
                }
                if (value is string componentId && GhEditComponentIdRegex.IsMatch(componentId))
                    return;
                AddIssue(path, "invalid_component_reference", value);
            }

            if (args.TryGetValue("create", out var createElement))
            {
                if (createElement.ValueKind != JsonValueKind.Array)
                {
                    AddIssue("/create", "invalid_temp_id", Retain(createElement));
                }
                else
                {
                    var index = 0;
                    foreach (var item in createElement.EnumerateArray())
                    {
                        var path = $"/create/{index}/temp_id";
                        JsonElement tempElement = default;
                        var hasTemp = item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("temp_id", out tempElement);
                        var value = hasTemp && tempElement.ValueKind == JsonValueKind.String
                            ? tempElement.GetString()
                            : null;
                        if (value == null || !GhEditTempIdRegex.IsMatch(value))
                        {
                            AddIssue(path, "invalid_temp_id", hasTemp ? Retain(tempElement) : null);
                        }
                        else if (!declared.Add(value))
                        {
                            AddIssue(path, "duplicate_temp_id", value);
                        }
                        index++;
                    }
                }
            }

            void ScanFlows(string field)
            {
                if (!args.TryGetValue(field, out var flows))
                    return;
                if (flows.ValueKind != JsonValueKind.Array)
                {
                    AddIssue($"/{field}", "invalid_flow", Retain(flows));
                    return;
                }

                var index = 0;
                foreach (var item in flows.EnumerateArray())
                {
                    var path = $"/{field}/{index}";
                    var flow = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                    if (flow == null)
                    {
                        AddIssue(path, "invalid_flow", Retain(item));
                        index++;
                        continue;
                    }
                    try
                    {
                        var (sourceId, _, targetId, _) = ParseFlowString(flow);
                        ScanReference(path, sourceId);
                        ScanReference(path, targetId);
                    }
                    catch
                    {
                        AddIssue(path, "invalid_flow", flow);
                    }
                    index++;
                }
            }

            ScanFlows("disconnect");

            if (args.TryGetValue("set_values", out var setValues))
            {
                if (setValues.ValueKind != JsonValueKind.Array)
                {
                    AddIssue("/set_values", "invalid_component_reference", Retain(setValues));
                }
                else
                {
                    var index = 0;
                    foreach (var item in setValues.EnumerateArray())
                    {
                        JsonElement idElement = default;
                        var hasId = item.ValueKind == JsonValueKind.Object &&
                            item.TryGetProperty("id", out idElement);
                        object? value = hasId && idElement.ValueKind == JsonValueKind.String
                            ? idElement.GetString()
                            : hasId ? Retain(idElement) : null;
                        ScanReference($"/set_values/{index}/id", value);
                        index++;
                    }
                }
            }

            ScanFlows("connect");

            if (args.TryGetValue("groups", out var groups))
            {
                if (groups.ValueKind != JsonValueKind.Array)
                {
                    AddIssue("/groups", "invalid_component_reference", Retain(groups));
                }
                else
                {
                    var groupIndex = 0;
                    foreach (var group in groups.EnumerateArray())
                    {
                        if (group.ValueKind != JsonValueKind.Object ||
                            !group.TryGetProperty("members", out var members))
                        {
                            groupIndex++;
                            continue;
                        }
                        if (members.ValueKind != JsonValueKind.Array)
                        {
                            AddIssue(
                                $"/groups/{groupIndex}/members",
                                "invalid_component_reference",
                                Retain(members));
                            groupIndex++;
                            continue;
                        }

                        var memberIndex = 0;
                        foreach (var member in members.EnumerateArray())
                        {
                            object? value = member.ValueKind == JsonValueKind.String
                                ? member.GetString()
                                : Retain(member);
                            ScanReference(
                                $"/groups/{groupIndex}/members/{memberIndex}",
                                value);
                            memberIndex++;
                        }
                        groupIndex++;
                    }
                }
            }

            ValidateEditRequirements(args, AddIssue);
            if (args.TryGetValue("create", out var createSettings))
            {
                foreach (var (path, code, value) in ValidateCreateSettings(createSettings))
                    AddIssue(path, code, value);
            }

            return issues.Count == 0 ? null : EditAdmissionFailure(issues);
        }

        private static ApiResponse EditAdmissionFailure(List<Dictionary<string, object?>> issues)
        {
            return new ApiResponse
            {
                Success = false,
                Data = new Dictionary<string, object?>
                {
                    ["error"] = "gh_edit_admission_failed",
                    ["issues"] = issues,
                },
            };
        }

        /// <summary>
        /// Parse a flow string "C1.O0>C2.I1" into (srcId, srcIdx, tgtId, tgtIdx).
        /// </summary>
        private (string srcId, int srcIdx, string tgtId, int tgtIdx) ParseFlowString(string flow)
        {
            var parts = flow.Split('>');
            if (parts.Length != 2)
                throw new ArgumentException($"Invalid flow string: '{flow}'");

            var src = parts[0].Split('.');
            var tgt = parts[1].Split('.');
            if (src.Length != 2 || tgt.Length != 2)
                throw new ArgumentException($"Invalid flow string format: '{flow}'");

            var srcId = src[0];
            var tgtId = tgt[0];

            // Parse O0/I1 notation
            var srcRef = src[1];
            var tgtRef = tgt[1];

            if (srcRef.Length < 2 || (srcRef[0] != 'O' && srcRef[0] != 'o'))
                throw new ArgumentException($"Invalid source param ref '{srcRef}' in '{flow}' (expected O{{n}})");
            if (tgtRef.Length < 2 || (tgtRef[0] != 'I' && tgtRef[0] != 'i'))
                throw new ArgumentException($"Invalid target param ref '{tgtRef}' in '{flow}' (expected I{{n}})");

            int srcIdx = int.Parse(srcRef.Substring(1));
            int tgtIdx = int.Parse(tgtRef.Substring(1));

            if (srcIdx < 0) throw new ArgumentException($"Negative output index in '{flow}'");
            if (tgtIdx < 0) throw new ArgumentException($"Negative input index in '{flow}'");

            return (srcId, srcIdx, tgtId, tgtIdx);
        }

        /// <summary>
        /// Resolve a short ID (C*) or temp ID (T*) to a GUID.
        /// </summary>
        private Guid? ResolveEditId(string id, Dictionary<string, Guid> tempIdMap)
        {
            if (id.StartsWith("T", StringComparison.OrdinalIgnoreCase) && tempIdMap.TryGetValue(id, out var tempGuid))
                return tempGuid;
            return _idRegistry.Resolve(id);
        }

        /// <summary>
        /// Create a single component from a batch edit entry.
        /// Returns the new InstanceGuid, the component object (for undo recording), or an error message.
        /// </summary>
        private (Guid? guid, object? component, string? error) EditCreateComponent(GrasshopperContext gh, JsonElement item, object? prepared = null)
        {
            if (prepared != null)
                return AddCreatedObject(gh, prepared);

            float x = 100, y = 100;
            if (item.TryGetProperty("pos", out var posEl) && posEl.ValueKind == JsonValueKind.Array)
            {
                var posArr = posEl.EnumerateArray().ToList();
                if (posArr.Count >= 2)
                {
                    x = posArr[0].GetSingle();
                    y = posArr[1].GetSingle();
                }
            }

            // Determine creation type
            string? specialType = item.TryGetProperty("type", out var typeEl) ? typeEl.GetString() : null;
            string? guidStr = item.TryGetProperty("guid", out var guidEl) ? guidEl.GetString() : null;
            string? name = item.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;

            object? component = null;

            if (specialType == "slider")
            {
                var sliderType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_NumberSlider");
                if (sliderType == null) return (null, null, "GH_NumberSlider type not found");

                component = Activator.CreateInstance(sliderType);
                if (component == null) return (null, null, "Failed to create slider");

                // Set nickname
                var nick = item.TryGetProperty("nick", out var nickEl) ? nickEl.GetString() : "Slider";
                sliderType.GetProperty("NickName")?.SetValue(component, nick);

                // Set range/value
                var sliderProp = sliderType.GetProperty("Slider");
                var sliderObj = sliderProp?.GetValue(component);
                if (sliderObj != null)
                {
                    var st = sliderObj.GetType();
                    // Set max before min to avoid transient min>max state
                    if (item.TryGetProperty("max", out var maxEl)) st.GetProperty("Maximum")?.SetValue(sliderObj, maxEl.GetDecimal());
                    if (item.TryGetProperty("min", out var minEl)) st.GetProperty("Minimum")?.SetValue(sliderObj, minEl.GetDecimal());
                    if (item.TryGetProperty("value", out var valEl)) st.GetProperty("Value")?.SetValue(sliderObj, valEl.GetDecimal());
                }
            }
            else if (specialType == "panel")
            {
                var panelType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Panel");
                if (panelType == null) return (null, null, "GH_Panel type not found");

                component = Activator.CreateInstance(panelType);
                if (component == null) return (null, null, "Failed to create panel");

                var content = item.TryGetProperty("content", out var contentEl)
                    ? contentEl.GetString() ?? "" : "";
                panelType.GetProperty("UserText")?.SetValue(component, content);
            }
            else if (specialType == "toggle")
            {
                var toggleType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_BooleanToggle");
                if (toggleType == null) return (null, null, "GH_BooleanToggle type not found");

                component = Activator.CreateInstance(toggleType);
                if (component == null) return (null, null, "Failed to create toggle");

                if (item.TryGetProperty("value", out var valEl))
                    toggleType.GetProperty("Value")?.SetValue(component, valEl.GetBoolean());
            }
            else if (!string.IsNullOrEmpty(guidStr) && Guid.TryParse(guidStr, out var componentGuid))
            {
                // Create by GUID — proxy-first resolution (handles GhPython + native)
                var instancesType = gh.Assembly!.GetType("Grasshopper.Instances");
                var server = instancesType?.GetProperty("ComponentServer", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (server == null) return (null, null, "ComponentServer not available");

                component = CreateComponentFromGuid(server, componentGuid, name);
                if (component == null) return (null, null, $"Failed to create component for GUID '{guidStr}'");
            }
            else if (!string.IsNullOrEmpty(name))
            {
                // Create by name
                var instancesType = gh.Assembly!.GetType("Grasshopper.Instances");
                var server = instancesType?.GetProperty("ComponentServer", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
                if (server == null) return (null, null, "ComponentServer not available");

                var proxies = server.GetType().GetProperty("ObjectProxies")?.GetValue(server)
                    as System.Collections.IEnumerable;
                if (proxies == null) return (null, null, "ObjectProxies not available");

                var nameLower = name.ToLowerInvariant();
                const int maxMatches = 5;
                var matches = new List<(object proxy, string fullName)>();
                foreach (var proxy in proxies)
                {
                    var desc = proxy.GetType().GetProperty("Desc")?.GetValue(proxy);
                    var pName = desc?.GetType().GetProperty("Name")?.GetValue(desc)?.ToString() ?? "";
                    var pNick = desc?.GetType().GetProperty("NickName")?.GetValue(desc)?.ToString() ?? "";
                    if (pName.ToLowerInvariant() == nameLower || pNick.ToLowerInvariant() == nameLower)
                    {
                        var compGuid = desc?.GetType().GetProperty("Guid")?.GetValue(desc)?.ToString() ?? "?";
                        var category = desc?.GetType().GetProperty("Category")?.GetValue(desc)?.ToString() ?? "";
                        var subcat = desc?.GetType().GetProperty("SubCategory")?.GetValue(desc)?.ToString() ?? "";
                        matches.Add((proxy, $"{pName} ({category}/{subcat}) GUID={compGuid}"));
                        if (matches.Count >= maxMatches)
                            break;
                    }
                }

                if (matches.Count == 0)
                    return (null, null, $"Component '{name}' not found");

                if (matches.Count > 1)
                    return (null, null, $"Ambiguous component name '{name}'. Use GUID instead. Matches: [{string.Join(", ", matches.Select(m => m.fullName))}]");

                component = matches[0].proxy.GetType().GetMethod("CreateInstance")?.Invoke(matches[0].proxy, null);
                if (component == null)
                    return (null, null, $"Component '{name}' found but CreateInstance returned null");
            }
            else
            {
                return (null, null, "Create entry needs 'type', 'guid', or 'name'");
            }

            // Set nickname if provided (for non-special types)
            if (specialType == null && item.TryGetProperty("nick", out var nickProp))
            {
                component!.GetType().GetProperty("NickName")?.SetValue(component, nickProp.GetString());
            }

            // Position and add to document
            PlaceEditObject(component!, new PointF(x, y));
            return AddCreatedObject(gh, component!);
        }

        private (Guid? guid, object? component, string? error) AddCreatedObject(GrasshopperContext gh, object component)
        {
            var guidResult = AddObjectToDocument(gh.Document!, component);
            if (guidResult == null) return (null, null, "AddObjectToDocument returned null");

            var instanceGuid = (Guid)component.GetType().GetProperty("InstanceGuid")!.GetValue(component)!;
            return (instanceGuid, component, null);
        }

        /// <summary>
        /// Handle a single group operation from a batch edit.
        /// </summary>
        private void EditGroup(GrasshopperContext gh, JsonElement item, Dictionary<string, Guid> tempIdMap, object? undoUtil = null)
        {
            var action = item.TryGetProperty("action", out var actEl) ? actEl.GetString() : null;
            if (action == null) return;

            switch (action)
            {
                case "create":
                {
                    var groupType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Group");
                    if (groupType == null) return;

                    var group = Activator.CreateInstance(groupType);
                    if (group == null) return;

                    if (item.TryGetProperty("nick", out var nickEl))
                        groupType.GetProperty("NickName")?.SetValue(group, nickEl.GetString());

                    if (item.TryGetProperty("colour", out var colEl))
                    {
                        var hex = colEl.GetString();
                        if (hex != null && hex.StartsWith("#") && hex.Length >= 7)
                        {
                            var r = Convert.ToInt32(hex.Substring(1, 2), 16);
                            var g2 = Convert.ToInt32(hex.Substring(3, 2), 16);
                            var b = Convert.ToInt32(hex.Substring(5, 2), 16);
                            // Support #RRGGBBAA format; default alpha=150 (GH group semi-transparency)
                            var a = hex.Length >= 9
                                ? Convert.ToInt32(hex.Substring(7, 2), 16)
                                : 150;
                            groupType.GetProperty("Colour")?.SetValue(group, Color.FromArgb(a, r, g2, b));
                        }
                    }
                    else
                    {
                        // Default: dark grey like a rook (semi-transparent)
                        groupType.GetProperty("Colour")?.SetValue(group, Color.FromArgb(150, 45, 45, 45));
                    }

                    // Create attributes
                    groupType.GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance)?
                        .Invoke(group, null);

                    // Add members
                    if (item.TryGetProperty("members", out var membersEl) && membersEl.ValueKind == JsonValueKind.Array)
                    {
                        var addIdMethod = groupType.GetMethod("AddObject", new[] { typeof(Guid) });
                        foreach (var member in membersEl.EnumerateArray())
                        {
                            var memberId = member.GetString();
                            if (memberId == null) continue;
                            var memberGuid = ResolveEditId(memberId, tempIdMap);
                            if (memberGuid == null) continue;
                            addIdMethod?.Invoke(group, new object[] { memberGuid.Value });
                        }
                    }

                    AddObjectToDocument(gh.Document!, group!);
                    var groupGuid = (Guid)group!.GetType().GetProperty("InstanceGuid")!.GetValue(group)!;
                    _idRegistry.Register(groupGuid, isGroup: true);

                    // Record undo for group creation
                    if (undoUtil != null)
                    {
                        try { RecordUndoEvent(undoUtil, "Rook: create group", new List<object> { group }, isAdd: true); }
                        catch { /* undo recording is best-effort */ }
                    }
                    break;
                }
                case "delete":
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (id == null) return;
                    var guid = _idRegistry.Resolve(id);
                    if (guid == null) return;
                    var obj = FindObjectById(gh.Document!, guid.Value.ToString());
                    if (obj == null) return;

                    // Record undo BEFORE deletion
                    if (undoUtil != null)
                    {
                        try { RecordUndoEvent(undoUtil, "Rook: delete group", new List<object> { obj }, isAdd: false); }
                        catch { /* undo recording is best-effort */ }
                    }

                    var attrP = obj.GetType().GetProperty("Attributes")?.GetValue(obj);
                    if (attrP != null)
                    {
                        var removeMethod = gh.Document!.GetType().GetMethods()
                            .FirstOrDefault(m => m.Name == "RemoveObject" &&
                                m.GetParameters().Length == 2 &&
                                m.GetParameters()[1].ParameterType == typeof(bool));
                        removeMethod?.Invoke(gh.Document, new object[] { attrP, true });
                    }
                    break;
                }
                case "add_members":
                case "remove_members":
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    if (id == null) return;
                    var guid = _idRegistry.Resolve(id);
                    if (guid == null) return;
                    var groupObj = FindObjectById(gh.Document!, guid.Value.ToString());
                    if (groupObj == null) return;

                    // Record group state undo BEFORE membership change
                    if (undoUtil != null)
                    {
                        try { RecordGenericObjectUndoEvent(undoUtil, "Rook: modify group members", groupObj); }
                        catch { /* undo recording is best-effort */ }
                    }

                    var methodName = action == "add_members" ? "AddObject" : "RemoveObject";
                    var method = groupObj.GetType().GetMethod(methodName, new[] { typeof(Guid) });

                    if (item.TryGetProperty("members", out var membersEl) && membersEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var member in membersEl.EnumerateArray())
                        {
                            var memberId = member.GetString();
                            if (memberId == null) continue;
                            var memberGuid = ResolveEditId(memberId, tempIdMap);
                            if (memberGuid == null) continue;
                            method?.Invoke(groupObj, new object[] { memberGuid.Value });
                        }
                    }
                    break;
                }
            }
        }

        private object? BuildGroupEntry(object obj, string shortId)
        {
            try
            {
                var nick = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString();
                var description = obj.GetType().GetProperty("Description")?.GetValue(obj)?.ToString();

                // Get colour
                string? colourHex = null;
                var colour = obj.GetType().GetProperty("Colour")?.GetValue(obj);
                if (colour is Color c)
                    colourHex = c.A < 255
                        ? $"#{c.R:X2}{c.G:X2}{c.B:X2}{c.A:X2}"
                        : $"#{c.R:X2}{c.G:X2}{c.B:X2}";

                // Get member GUIDs and map to short IDs
                var memberShortIds = new List<string>();
                var objectIdsMethod = obj.GetType().GetMethod("ObjectIDs");
                if (objectIdsMethod != null)
                {
                    var ids = objectIdsMethod.Invoke(obj, null) as System.Collections.IEnumerable;
                    if (ids != null)
                    {
                        foreach (var id in ids)
                        {
                            if (id is Guid memberGuid)
                            {
                                var memberShortId = _idRegistry.ResolveReverse(memberGuid);
                                if (memberShortId != null)
                                    memberShortIds.Add(memberShortId);
                            }
                            else
                            {
                                // Try parsing string GUID
                                if (Guid.TryParse(id.ToString(), out var parsed))
                                {
                                    var memberShortId = _idRegistry.ResolveReverse(parsed);
                                    if (memberShortId != null)
                                        memberShortIds.Add(memberShortId);
                                }
                            }
                        }
                    }
                }
                else
                {
                    // Fallback: try Objects() method
                    var objectsMethod = obj.GetType().GetMethod("Objects");
                    if (objectsMethod != null)
                    {
                        var members = objectsMethod.Invoke(obj, null) as System.Collections.IEnumerable;
                        if (members != null)
                        {
                            foreach (var member in members)
                            {
                                var memberGuid = member.GetType().GetProperty("InstanceGuid")?
                                    .GetValue(member) as Guid?;
                                if (memberGuid.HasValue)
                                {
                                    var memberShortId = _idRegistry.ResolveReverse(memberGuid.Value);
                                    if (memberShortId != null)
                                        memberShortIds.Add(memberShortId);
                                }
                            }
                        }
                    }
                }

                return new
                {
                    id = shortId,
                    nick = nick,
                    description = string.IsNullOrWhiteSpace(description) ? null : description,
                    colour = colourHex,
                    members = memberShortIds
                };
            }
            catch { return null; }
        }

        #endregion
    }
}
