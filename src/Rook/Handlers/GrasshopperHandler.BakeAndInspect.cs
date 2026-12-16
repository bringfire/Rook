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
        #region Bake & Inspect

        /// <summary>
        /// GET /gh/inspect-output?guid=xxx&amp;param=S or &amp;outputIndex=0 - Inspect output data structure
        /// Returns detailed info about output data: type, structure (single/list/tree), paths, counts
        /// </summary>
        public ApiResponse InspectOutput(string? guid, string? param, string? readinessReceiptId = null)
        {
            var selector = param is null
                ? default
                : new GhInspectOutputSelector(param, outputIndex: null);
            return InspectOutput(guid, selector, readinessReceiptId);
        }

        internal ApiResponse InspectOutput(
            string? guid,
            GhInspectOutputSelector selector,
            string? readinessReceiptId = null)
        {
            if (!GhInspectOutputSelectorResolver.TryValidate(selector, out var selectorError))
                return selectorError!.ToApiResponse();

            var notReady = EnsureGrasshopperReadyForEdit("gh_inspect_output");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_inspect_output", null, gh.Error);

            GhFencedReadGate? readinessGate = null;
            if (readinessReceiptId is not null)
            {
                if (string.IsNullOrWhiteSpace(readinessReceiptId))
                    return ReadinessIssueFailure("readiness_receipt_id_invalid");

                var gate = _solveReceiptRegistry.CheckFencedRead(
                    readinessReceiptId,
                    gh.Document!,
                    GrasshopperDispatchContext.Current?.DocumentId.ToString("D"));
                if (!gate.Allowed)
                    return ReadinessFenceFailure(gate);
                readinessGate = gate;
            }

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var target = FindObjectById(gh.Document!, guid);
                if (target == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                // Get params
                var paramsProp = target.GetType().GetProperty("Params");
                if (paramsProp == null)
                    return new ApiResponse { Success = false, Data = "Object has no Params property (may be a slider/panel)" };

                var paramsVal = paramsProp.GetValue(target);
                var outputProp = paramsVal?.GetType().GetProperty("Output");
                var outputs = outputProp?.GetValue(paramsVal) as System.Collections.IList;

                if (outputs == null || outputs.Count == 0)
                    return new ApiResponse { Success = false, Data = "No outputs available" };

                if (!GhInspectOutputSelectorResolver.TryResolve(
                        outputs,
                        selector,
                        out var resolvedOutput,
                        out selectorError))
                {
                    return selectorError!.ToApiResponse();
                }

                var targetOutput = resolvedOutput.Value!;
                var outputIndex = resolvedOutput.Index;

                // Get output info
                var outputName = targetOutput.GetType().GetProperty("Name")?.GetValue(targetOutput)?.ToString();
                var outputNickname = targetOutput.GetType().GetProperty("NickName")?.GetValue(targetOutput)?.ToString();
                var typeName = targetOutput.GetType().GetProperty("TypeName")?.GetValue(targetOutput)?.ToString();

                // Try to get volatile data
                var volatileDataProp = targetOutput.GetType().GetProperty("VolatileData");
                var volatileData = volatileDataProp?.GetValue(targetOutput);

                var dataInfo = new Dictionary<string, object?>
                {
                    ["param_name"] = outputName,
                    ["param_nickname"] = outputNickname,
                    ["type_name"] = typeName,
                    ["index"] = outputIndex
                };

                if (volatileData != null)
                {
                    // Get structure info from the data tree
                    var isEmptyProp = volatileData.GetType().GetProperty("IsEmpty");
                    var isEmpty = isEmptyProp?.GetValue(volatileData) as bool? ?? true;

                    var pathCountProp = volatileData.GetType().GetProperty("PathCount");
                    var pathCount = pathCountProp?.GetValue(volatileData) as int? ?? 0;

                    var dataCountProp = volatileData.GetType().GetProperty("DataCount");
                    var dataCount = dataCountProp?.GetValue(volatileData) as int? ?? 0;

                    dataInfo["is_empty"] = isEmpty;
                    dataInfo["path_count"] = pathCount;
                    dataInfo["data_count"] = dataCount;

                    // Determine structure type
                    if (isEmpty)
                    {
                        dataInfo["structure"] = "empty";
                    }
                    else if (pathCount == 1 && dataCount == 1)
                    {
                        dataInfo["structure"] = "single";
                    }
                    else if (pathCount == 1)
                    {
                        dataInfo["structure"] = "list";
                    }
                    else
                    {
                        dataInfo["structure"] = "tree";
                    }

                    // Try to get branch paths
                    var pathsProp = volatileData.GetType().GetProperty("Paths");
                    var paths = pathsProp?.GetValue(volatileData) as System.Collections.IEnumerable;
                    if (paths != null)
                    {
                        var branchInfo = new List<object>();
                        foreach (var path in paths)
                        {
                            var pathStr = path?.ToString() ?? "";

                            // Get branch for this path
                            var getBranchMethod = volatileData.GetType().GetMethod("get_Branch", new[] { path.GetType() });
                            var branch = getBranchMethod?.Invoke(volatileData, new[] { path });
                            var branchCount = (branch as System.Collections.IList)?.Count ?? 0;

                            branchInfo.Add(new { path = pathStr, count = branchCount });
                        }
                        dataInfo["branches"] = branchInfo;
                    }

                    // Try to get first few values for preview
                    if (!isEmpty)
                    {
                        var allDataMethod = volatileData.GetType().GetMethod("AllData", new[] { typeof(bool) });
                        if (allDataMethod != null)
                        {
                            var allData = allDataMethod.Invoke(volatileData, new object[] { false }) as System.Collections.IEnumerable;
                            if (allData != null)
                            {
                                var preview = new List<string>();
                                int previewCount = 0;
                                foreach (var item in allData)
                                {
                                    if (previewCount >= 5) break;  // Limit preview to 5 items

                                    // Try to get the actual value
                                    var valueProp = item?.GetType().GetProperty("Value");
                                    var value = valueProp?.GetValue(item);
                                    preview.Add(value?.ToString() ?? item?.ToString() ?? "null");
                                    previewCount++;
                                }
                                dataInfo["preview"] = preview;
                                dataInfo["preview_note"] = dataCount > 5 ? $"Showing first 5 of {dataCount} items" : null;
                            }
                        }
                    }
                }
                else
                {
                    dataInfo["structure"] = "unknown";
                    dataInfo["note"] = "Could not access VolatileData";
                }

                if (readinessGate?.Receipt is GhSolveReadinessReceipt receipt)
                {
                    dataInfo["readiness_fenced"] = true;
                    dataInfo["readiness_receipt_id"] = receipt.ReceiptId;
                    dataInfo["document_session_id"] = receipt.DocumentSessionId;
                    dataInfo["mutation_epoch"] = receipt.MutationEpoch;
                    dataInfo["solution_run_epoch"] = receipt.SolutionRunEpoch;
                    dataInfo["completed_solution_run_epoch"] = receipt.CompletedSolutionRunEpoch;
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = dataInfo
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"InspectOutput failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/bake - Bake GH output geometry into the Rhino document with layer control.
        /// Explicit mode: { targets: [{ instanceGuid, outputIndex, outputName? }], layerName?, createSublayers?, clearExisting?, clearMode? }
        /// Convenience mode: { bakeAll: true, layerName?, createSublayers?, clearExisting?, clearMode? }
        /// </summary>
        public ApiResponse BakeOutput(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_bake_output");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_bake_output", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            // Parse request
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

            try
            {
                // Parse optional fields with ValueKind checks to avoid InvalidOperationException
                // on malformed input (e.g. "bakeAll":"yes" instead of true)
                bool hasTargets = args.TryGetValue("targets", out var targetsEl) && targetsEl.ValueKind == JsonValueKind.Array;
                bool hasBakeAll = args.TryGetValue("bakeAll", out var bakeAllEl) &&
                    bakeAllEl.ValueKind is JsonValueKind.True or JsonValueKind.False && bakeAllEl.GetBoolean();

                if (hasTargets && hasBakeAll)
                    return new ApiResponse { Success = false, Data = "Cannot specify both 'targets' and 'bakeAll'" };
                if (!hasTargets && !hasBakeAll)
                    return new ApiResponse { Success = false, Data = "Must specify either 'targets' or 'bakeAll'" };

                string layerName = args.TryGetValue("layerName", out var ln) && ln.ValueKind == JsonValueKind.String
                    ? ln.GetString() ?? "RookBake" : "RookBake";
                bool createSublayers = !args.TryGetValue("createSublayers", out var cs) ||
                    cs.ValueKind is not (JsonValueKind.True or JsonValueKind.False) || cs.GetBoolean();
                bool clearExisting = args.TryGetValue("clearExisting", out var ce) &&
                    ce.ValueKind is JsonValueKind.True or JsonValueKind.False && ce.GetBoolean();
                string? clearMode = args.TryGetValue("clearMode", out var cm) && cm.ValueKind == JsonValueKind.String
                    ? cm.GetString() : null;
                // Resolve targets
                List<BakeTargetDto> targets;
                if (hasBakeAll)
                {
                    targets = DiscoverBakeAllTargets(gh);
                    if (targets.Count == 0)
                        return new ApiResponse { Success = false, Data = "bakeAll found no component outputs with bakeable geometry" };
                }
                else
                {
                    var resolveResult = ResolveExplicitBakeTargets(gh, targetsEl);
                    if (!resolveResult.Success)
                        return new ApiResponse { Success = false, Data = resolveResult.Error };
                    targets = resolveResult.Targets;
                }

                // Delegate to BakeService
                var request = new BakeRequest
                {
                    Targets = targets,
                    LayerName = layerName,
                    CreateSublayers = createSublayers,
                    ClearExisting = clearExisting,
                    ClearMode = clearMode
                };

                var result = BakeService.Execute(request);

                return new ApiResponse
                {
                    Success = result.Success,
                    Data = result.Success
                        ? new Dictionary<string, object?>
                        {
                            ["totalBaked"] = result.TotalBaked,
                            ["totalAdded"] = result.TotalAdded,
                            ["totalReplaced"] = result.TotalReplaced,
                            ["totalUnchanged"] = result.TotalUnchanged,
                            ["totalRemoved"] = result.TotalRemoved,
                            ["totalSkipped"] = result.TotalSkipped,
                            ["perTarget"] = result.PerTarget.Select(t => new Dictionary<string, object?>
                            {
                                ["instanceGuid"] = t.InstanceGuid,
                                ["outputIndex"] = t.OutputIndex,
                                ["sublayer"] = t.Sublayer,
                                ["bakedCount"] = t.BakedCount,
                                ["addedCount"] = t.AddedCount,
                                ["replacedCount"] = t.ReplacedCount,
                                ["unchangedCount"] = t.UnchangedCount,
                                ["removedCount"] = t.RemovedCount,
                                ["bakedIds"] = t.BakedIds,
                                ["geometryTypes"] = t.GeometryTypes,
                                ["skippedCount"] = t.SkippedCount,
                                ["skippedReasons"] = t.SkippedReasons
                            }).ToList()
                        }
                        : (object?)result.Error
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"BakeOutput failed: {ex.Message}"
                };
            }
        }

        #region Bake Helpers

        private record BakeTargetResolveResult(bool Success, string? Error, List<BakeTargetDto> Targets);

        /// <summary>
        /// Resolve explicit targets from the request JSON. Validates instanceGuid, outputIndex,
        /// and optional outputName mismatch.
        /// </summary>
        private BakeTargetResolveResult ResolveExplicitBakeTargets(GrasshopperContext gh, JsonElement targetsEl)
        {
            var targets = new List<BakeTargetDto>();
            int idx = 0;

            foreach (var targetEl in targetsEl.EnumerateArray())
            {
                if (!targetEl.TryGetProperty("instanceGuid", out var guidEl))
                    return new BakeTargetResolveResult(false, $"targets[{idx}]: missing 'instanceGuid'", targets);

                string instanceGuid = guidEl.GetString() ?? "";

                // Resolve by short ID if needed
                var resolvedGuid = _idRegistry.Resolve(instanceGuid);
                string fullGuid = resolvedGuid?.ToString() ?? instanceGuid;

                var component = FindObjectById(gh.Document!, fullGuid);
                if (component == null)
                    return new BakeTargetResolveResult(false, $"targets[{idx}]: component not found: {instanceGuid}", targets);

                // Must have Params.Output
                var paramsProp = component.GetType().GetProperty("Params");
                if (paramsProp == null)
                    return new BakeTargetResolveResult(false, $"targets[{idx}]: object has no Params (not a component)", targets);

                var paramsVal = paramsProp.GetValue(component);
                var outputs = paramsVal?.GetType().GetProperty("Output")?.GetValue(paramsVal) as System.Collections.IList;
                if (outputs == null || outputs.Count == 0)
                    return new BakeTargetResolveResult(false, $"targets[{idx}]: component has no outputs", targets);

                bool hasOutputIndex = targetEl.TryGetProperty("outputIndex", out var outIdxEl) &&
                    outIdxEl.ValueKind == JsonValueKind.Number;
                string? requestedOutputName = targetEl.TryGetProperty("outputName", out var nameEl) &&
                    nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;

                if (!hasOutputIndex && string.IsNullOrEmpty(requestedOutputName))
                    return new BakeTargetResolveResult(false, $"targets[{idx}]: must specify 'outputIndex' or 'outputName'", targets);

                int outputIndex;
                object output;

                if (hasOutputIndex)
                {
                    // Primary path: resolve by index
                    outputIndex = outIdxEl.GetInt32();
                    if (outputIndex < 0 || outputIndex >= outputs.Count)
                        return new BakeTargetResolveResult(false, $"targets[{idx}]: outputIndex {outputIndex} out of range (0..{outputs.Count - 1})", targets);

                    output = outputs[outputIndex]!;

                    // Validate outputName if also supplied (mismatch → reject)
                    if (!string.IsNullOrEmpty(requestedOutputName))
                    {
                        var actualName = output.GetType().GetProperty("Name")?.GetValue(output)?.ToString();
                        var actualNickname = output.GetType().GetProperty("NickName")?.GetValue(output)?.ToString();
                        if (!string.Equals(requestedOutputName, actualName, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(requestedOutputName, actualNickname, StringComparison.OrdinalIgnoreCase))
                        {
                            return new BakeTargetResolveResult(false,
                                $"targets[{idx}]: outputName mismatch — requested '{requestedOutputName}' but output[{outputIndex}] is '{actualName}' (nickname: '{actualNickname}')",
                                targets);
                        }
                    }
                }
                else
                {
                    // Convenience path: resolve by name only
                    outputIndex = -1;
                    output = null!;
                    for (int i = 0; i < outputs.Count; i++)
                    {
                        var outParam = outputs[i]!;
                        var name = outParam.GetType().GetProperty("Name")?.GetValue(outParam)?.ToString();
                        var nick = outParam.GetType().GetProperty("NickName")?.GetValue(outParam)?.ToString();
                        if (string.Equals(requestedOutputName, name, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(requestedOutputName, nick, StringComparison.OrdinalIgnoreCase))
                        {
                            outputIndex = i;
                            output = outParam;
                            break;
                        }
                    }
                    if (outputIndex < 0)
                        return new BakeTargetResolveResult(false,
                            $"targets[{idx}]: no output named '{requestedOutputName}' on component {instanceGuid}", targets);
                }

                // Get component nickname for sublayer naming
                string? nickname = component.GetType().GetProperty("NickName")?.GetValue(component)?.ToString();

                // Extract items from VolatileData
                var items = ExtractBakeItems(output);
                if (items.Count == 0)
                {
                    // Not fatal — include with empty items so perTarget reports it
                }

                targets.Add(new BakeTargetDto
                {
                    InstanceGuid = fullGuid,
                    OutputIndex = outputIndex,
                    Nickname = nickname,
                    Items = items
                });

                idx++;
            }

            return new BakeTargetResolveResult(true, null, targets);
        }

        /// <summary>
        /// Discover bake targets for bakeAll mode. Only considers component outputs
        /// (objects with Params.Output), not standalone params or other canvas objects.
        /// </summary>
        private List<BakeTargetDto> DiscoverBakeAllTargets(GrasshopperContext gh)
        {
            var targets = new List<BakeTargetDto>();

            var objectsProp = gh.Document!.GetType().GetProperty("Objects");
            var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
            if (objects == null) return targets;

            foreach (var obj in objects)
            {
                // Must have Params property (components only)
                var paramsProp = obj.GetType().GetProperty("Params");
                if (paramsProp == null) continue;

                var paramsVal = paramsProp.GetValue(obj);
                var outputs = paramsVal?.GetType().GetProperty("Output")?.GetValue(paramsVal) as System.Collections.IList;
                if (outputs == null || outputs.Count == 0) continue;

                var instanceGuid = obj.GetType().GetProperty("InstanceGuid")?.GetValue(obj)?.ToString();
                if (string.IsNullOrEmpty(instanceGuid)) continue;

                var nickname = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString();

                for (int i = 0; i < outputs.Count; i++)
                {
                    var output = outputs[i]!;
                    var items = ExtractBakeItems(output);
                    if (items.Count == 0) continue;  // Skip empty outputs

                    // Check if any items contain bakeable geometry
                    bool hasBakeable = false;
                    foreach (var item in items)
                    {
                        if (BakeService.TryNormalizeBakeGeometry(item.Value, out _, out _, out _))
                        {
                            hasBakeable = true;
                            break;
                        }
                    }
                    if (!hasBakeable) continue;

                    targets.Add(new BakeTargetDto
                    {
                        InstanceGuid = instanceGuid,
                        OutputIndex = i,
                        Nickname = nickname,
                        Items = items
                    });
                }
            }

            return targets;
        }

        /// <summary>
        /// Extract BakeItems from a GH output parameter's VolatileData.
        /// Uses reflection to traverse the data tree: Paths → get_Branch → items → .Value
        /// Falls back to ScriptVariable() if .Value returns null.
        /// </summary>
        private List<BakeItem> ExtractBakeItems(object outputParam)
        {
            var items = new List<BakeItem>();

            try
            {
                var volatileData = outputParam.GetType().GetProperty("VolatileData")?.GetValue(outputParam);
                if (volatileData == null) return items;

                var isEmpty = volatileData.GetType().GetProperty("IsEmpty")?.GetValue(volatileData) as bool? ?? true;
                if (isEmpty) return items;

                var paths = volatileData.GetType().GetProperty("Paths")?.GetValue(volatileData) as System.Collections.IEnumerable;
                if (paths == null) return items;

                foreach (var path in paths)
                {
                    var pathStr = path?.ToString() ?? "{0}";

                    var getBranchMethod = volatileData.GetType().GetMethod("get_Branch", new[] { path!.GetType() });
                    var branch = getBranchMethod?.Invoke(volatileData, new[] { path }) as System.Collections.IList;
                    if (branch == null) continue;

                    for (int i = 0; i < branch.Count; i++)
                    {
                        var ghItem = branch[i];
                        if (ghItem == null) continue;

                        // Primary: read .Value
                        object? rawValue = null;
                        var valueProp = ghItem.GetType().GetProperty("Value");
                        if (valueProp != null)
                            rawValue = valueProp.GetValue(ghItem);

                        // Fallback: try ScriptVariable() if Value is null
                        if (rawValue == null)
                        {
                            var scriptVarMethod = ghItem.GetType().GetMethod("ScriptVariable");
                            if (scriptVarMethod != null)
                            {
                                try { rawValue = scriptVarMethod.Invoke(ghItem, null); }
                                catch { /* ignore fallback failure */ }
                            }
                        }

                        items.Add(new BakeItem
                        {
                            Value = rawValue,
                            BranchPath = pathStr,
                            ItemIndex = i
                        });
                    }
                }
            }
            catch
            {
                // Return whatever items we collected before failure
            }

            return items;
        }

        #endregion

        #endregion
    }
}
