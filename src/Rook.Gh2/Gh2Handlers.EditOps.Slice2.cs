using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Grasshopper2.Components;
using Grasshopper2.Data;
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.SpecialObjects;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino.Geometry;
using GhColour = Grasshopper2.Types.Colour.Colour;
using GhPath = Grasshopper2.Data.Path;
using OpenColorFamily = Grasshopper2.Eto.Drawing.OpenColor.Family;
using SysAction = System.Action;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private static readonly Type? ColourSwatchUndoActionType =
            typeof(ColourSwatchObject).GetNestedType("ColourSwatchUndoAction", BindingFlags.Public | BindingFlags.NonPublic);

        private sealed record ParsedPersistentBranch(int[] PathIndices, object?[] Values);

        private static bool IsSlice2EditOp(string kind) => kind is
            "set_panel" or
            "set_toggle" or
            "set_colour" or
            "set_value_picker" or
            "set_persistent_data" or
            "set_modifiers" or
            "set_preview" or
            "create_group" or
            "update_group" or
            "remove_group";

        private static GhColour ToGhColour(byte r, byte g, byte b, byte a)
            => GhColour.FromRgb(r / 255.0, g / 255.0, b / 255.0, (float)(a / 255.0));

        private static (byte R, byte G, byte B, byte A, string Hex) FromGhColour(GhColour colour)
        {
            var eto = colour.ToEto();
            var r = (byte)Math.Clamp((int)Math.Round(eto.R * 255.0), 0, 255);
            var g = (byte)Math.Clamp((int)Math.Round(eto.G * 255.0), 0, 255);
            var b = (byte)Math.Clamp((int)Math.Round(eto.B * 255.0), 0, 255);
            var a = (byte)Math.Clamp((int)Math.Round(eto.A * 255.0), 0, 255);
            return (r, g, b, a, $"#{r:X2}{g:X2}{b:X2}{a:X2}");
        }

        private static bool IsAccessAllowed(AccessVariability variability, Access target, Access current)
        {
            if (target == current)
            {
                return true;
            }
            return variability switch
            {
                AccessVariability.ItemsAndTwigs => target is Access.Item or Access.Twig,
                AccessVariability.ItemsAndTrees => target is Access.Item or Access.Tree,
                AccessVariability.TwigsAndTrees => target is Access.Twig or Access.Tree,
                AccessVariability.ItemsAndTwigsAndTrees => true,
                _ => false,
            };
        }

        private static bool TryConvertPersistentValue(
            JsonElement el,
            string? requestedHint,
            Type? targetClrType,
            out object? value,
            out string errorMsg)
        {
            value = null;
            if (!Gh2EditValueParsers.TryParseStructuredPersistentValue(el, requestedHint, targetClrType?.FullName, out var resolvedHint, out var rawVal, out errorMsg))
            {
                return false;
            }
            if (rawVal == null)
            {
                return true;
            }

            switch (rawVal)
            {
                case ParsedXyz xyz when resolvedHint == "point3d":
                    value = new Point3d(xyz.X, xyz.Y, xyz.Z);
                    return true;
                case ParsedXyz xyz when resolvedHint == "vector3d":
                    value = new Vector3d(xyz.X, xyz.Y, xyz.Z);
                    return true;
                case ParsedInterval iv:
                    value = new Interval(iv.T0, iv.T1);
                    return true;
                case ParsedPlaneSpec ps:
                    if (ps.Preset == "xy") { value = Plane.WorldXY; return true; }
                    if (ps.Preset == "xz") { value = Plane.WorldZX; return true; }
                    if (ps.Preset == "yz") { value = Plane.WorldYZ; return true; }
                    if (ps.Preset == "axes" && ps.Origin != null && ps.XAxis != null && ps.YAxis != null)
                    {
                        var pl = new Plane(
                            new Point3d(ps.Origin.X, ps.Origin.Y, ps.Origin.Z),
                            new Vector3d(ps.XAxis.X, ps.XAxis.Y, ps.XAxis.Z),
                            new Vector3d(ps.YAxis.X, ps.YAxis.Y, ps.YAxis.Z));
                        if (!pl.IsValid) { errorMsg = "Plane x_axis and y_axis must not be collinear."; return false; }
                        value = pl;
                        return true;
                    }
                    if (ps.Preset == "normal" && ps.Origin != null && ps.Normal != null)
                    {
                        var pl = new Plane(
                            new Point3d(ps.Origin.X, ps.Origin.Y, ps.Origin.Z),
                            new Vector3d(ps.Normal.X, ps.Normal.Y, ps.Normal.Z));
                        if (!pl.IsValid) { errorMsg = "Plane normal must be valid."; return false; }
                        value = pl;
                        return true;
                    }
                    errorMsg = "Invalid plane specification.";
                    return false;
                case ParsedColourRgba col:
                    value = ToGhColour(col.R, col.G, col.B, col.A);
                    return true;
                default:
                    value = rawVal;
                    return true;
            }
        }

        private static Grasshopper2.Undo.Action CreateColourSwatchUndoAction(ColourSwatchObject swatch)
        {
            if (ColourSwatchUndoActionType != null &&
                Activator.CreateInstance(ColourSwatchUndoActionType, swatch) is Grasshopper2.Undo.Action act)
            {
                return act;
            }
            throw new InvalidOperationException("GH2 ColourSwatchObject.ColourSwatchUndoAction could not be instantiated.");
        }

        private EditMutationUiResult? ValidateSlice2EditOp(
            Document doc,
            JsonElement opItem,
            string kind,
            int opIndex,
            long curEpoch,
            HashSet<string> tempIds,
            BatchWireOverlay overlay)
        {
            EditMutationUiResult Fail(int status, string code, string msg, string next)
                => new(status, code, $"op[{opIndex}] {kind}: {msg}", next, false, false, curEpoch, new Dictionary<string, string>(), opIndex, true);

            if (kind is "create_group" or "update_group" or "remove_group")
            {
                return ValidateGroupEditOp(doc, opItem, kind, Fail, tempIds, overlay);
            }

            var target = GetString(opItem, "object_id");
            if (string.IsNullOrWhiteSpace(target))
            {
                return Fail(400, "missing_object_id", "requires 'object_id'.", "Supply an existing object GUID or temp_id.");
            }

            if (overlay.IsRemoved(target))
            {
                return Fail(404, "object_not_found", $"object_id '{target}' was removed earlier in this batch.", "Do not reference removed objects.");
            }

            var isTemp = tempIds.Contains(target);
            IDocumentObject? existingObj = null;
            Type? targetType = null;
            if (isTemp)
            {
                overlay.TryGetTemp(target, out _, out targetType);
            }
            else
            {
                existingObj = doc.Objects.Find(ParseGuidOrEmpty(target));
                if (existingObj == null)
                {
                    return Fail(404, "object_not_found", $"object_id '{target}' not found.", "Verify object_id via gh2_snapshot.");
                }
                targetType = existingObj.GetType();
            }

            switch (kind)
            {
                case "set_panel":
                {
                    if (targetType != null && !typeof(DataPanelObject).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "invalid_object_kind", $"target '{target}' is {targetType.Name}, not a DataPanelObject.", "Target a Panel object.");
                    }
                    if (!TryParsePanelLines(opItem, out _, out var pErrCode, out var pErrMsg))
                    {
                        return Fail(400, pErrCode, pErrMsg, "Pass 'text' (string) or 'lines' (array of strings), not both.");
                    }
                    return null;
                }

                case "set_toggle":
                {
                    if (targetType != null && !typeof(ToggleObject).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "invalid_object_kind", $"target '{target}' is {targetType.Name}, not a ToggleObject.", "Target a Boolean Toggle object.");
                    }
                    if (GetBool(opItem, "value") == null)
                    {
                        return Fail(400, "missing_toggle_value", "requires boolean 'value'.", "Pass value: true or value: false.");
                    }
                    return null;
                }

                case "set_colour":
                {
                    if (targetType != null && !typeof(ColourSwatchObject).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "invalid_object_kind", $"target '{target}' is {targetType.Name}, not a ColourSwatchObject.", "Target a Colour Swatch object.");
                    }
                    if (!Gh2EditValueParsers.TryParseColourRgba(opItem, out _, out _, out _, out _, out var cCode, out var cMsg))
                    {
                        return Fail(400, cCode, cMsg, "Pass rgba: [r,g,b(,a)] in [0..255] or hex: '#RRGGBB(AA)'.");
                    }
                    return null;
                }

                case "set_value_picker":
                {
                    if (targetType != null && !typeof(ValueListObject).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "invalid_object_kind", $"target '{target}' is {targetType.Name}, not a ValueListObject.", "Target a Value List object.");
                    }
                    if ((opItem.TryGetProperty("entries", out var entEl) && entEl.ValueKind != JsonValueKind.Null) ||
                        (opItem.TryGetProperty("values", out var valEl) && valEl.ValueKind != JsonValueKind.Null))
                    {
                        return Fail(400, "value_picker_entries_unsupported",
                            "Modifying ValueList entries programmatically is unsupported in Rhino 9 because ValueListItem is internal.",
                            "Select existing entries by selected_index or selected_label.");
                    }
                    var hasIndex = opItem.TryGetProperty("selected_index", out var idxEl) && idxEl.ValueKind != JsonValueKind.Null;
                    var hasLabel = opItem.TryGetProperty("selected_label", out var lblEl) && lblEl.ValueKind != JsonValueKind.Null;
                    if (hasIndex && hasLabel)
                    {
                        return Fail(400, "conflicting_value_picker_fields", "Specify either 'selected_index' or 'selected_label', not both.", "Pass only one selector.");
                    }
                    if (!hasIndex && !hasLabel)
                    {
                        return Fail(400, "missing_value_picker_selection", "requires 'selected_index' or 'selected_label'.", "Pass an item index or label.");
                    }
                    if (hasIndex && (idxEl.ValueKind != JsonValueKind.Number || !idxEl.TryGetInt32(out _)))
                    {
                        return Fail(400, "invalid_value_picker_index", "'selected_index' must be an integer.", "Pass a valid 0-based integer index.");
                    }
                    if (hasLabel && lblEl.ValueKind != JsonValueKind.String)
                    {
                        return Fail(400, "invalid_value_picker_label", "'selected_label' must be a string.", "Pass a string item label.");
                    }
                    if (existingObj is ValueListObject existingVList)
                    {
                        if (!TryResolveValueListIndex(existingVList, opItem, out _, out var vlErrCode, out var vlErrMsg))
                        {
                            return Fail(400, vlErrCode, vlErrMsg, "Check available ValueList items via gh2_snapshot.");
                        }
                    }
                    return null;
                }

                case "set_preview":
                {
                    if (GetBool(opItem, "visible") == null)
                    {
                        return Fail(400, "missing_visible_flag", "requires boolean 'visible'.", "Pass visible: true or visible: false.");
                    }
                    if (existingObj != null && !existingObj.DisplayCapable)
                    {
                        return Fail(400, "object_has_no_preview", $"object '{target}' does not support preview visibility.", "Target a geometry/active object.");
                    }
                    if (existingObj == null && targetType != null && !typeof(ActiveObject).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "object_has_no_preview", $"temp object type '{targetType.Name}' does not support preview visibility.", "Target a geometry/active object.");
                    }
                    return null;
                }

                case "set_persistent_data":
                {
                    AbstractParameter? existingParam = null;
                    string paramKey;
                    if (existingObj != null)
                    {
                        if (!TryResolvePersistentTarget(existingObj, opItem, out existingParam, out var pCode, out var pMsg))
                        {
                            return Fail(400, pCode, pMsg, "Target a standalone parameter or component input via param_name_or_index.");
                        }
                        paramKey = BatchWireOverlay.ExistingParamKey(existingParam!.InstanceId);
                        overlay.SeedExistingIncomingWires(
                            BatchWireOverlay.ExistingObjectKey(existingObj.InstanceId),
                            paramKey,
                            existingParam.Inputs.Forwards.Select(g => BatchWireOverlay.ExistingParamKey(g)));
                    }
                    else
                    {
                        if (targetType != null && !typeof(IParameter).IsAssignableFrom(targetType) && !typeof(Component).IsAssignableFrom(targetType))
                        {
                            return Fail(400, "parameter_not_persistent_capable", $"temp object type '{targetType.Name}' has no parameters.", "Target a parameter or component.");
                        }
                        var selKey = NormalizeSelectorKey(opItem, "param_name_or_index");
                        paramKey = BatchWireOverlay.TempParamKey(target, selKey);
                    }

                    var mode = (GetString(opItem, "mode") ?? "set").Trim().ToLowerInvariant();
                    if (mode is not ("set" or "clear"))
                    {
                        return Fail(400, "invalid_persistent_data_mode", $"Unsupported mode '{mode}'.", "Use mode='set' or mode='clear'.");
                    }

                    var disconnectWires = GetBool(opItem, "disconnect_wires") ?? false;
                    if (overlay.HasIncomingWires(paramKey))
                    {
                        if (!disconnectWires)
                        {
                            return Fail(409, "parameter_has_wires",
                                $"Parameter '{paramKey}' has active incoming wires.",
                                "Disconnect incoming wires first or pass disconnect_wires: true.");
                        }
                    }

                    var typeHint = GetString(opItem, "type_hint") ?? "auto";
                    if (!Gh2EditValueParsers.IsSupportedTypeHint(typeHint))
                    {
                        return Fail(400, "unsupported_type_hint", $"Unsupported type_hint '{typeHint}'.",
                            "Use one of: auto, number, integer, text, bool, point3d, vector3d, plane, interval, colour.");
                    }

                    if (mode == "set")
                    {
                        var elemClrType = existingParam != null ? GetParameterElementClrType(existingParam) : null;
                        if (!TryParsePersistentPayload(opItem, typeHint, elemClrType, out _, out _, out var dataCode, out var dataMsg))
                        {
                            return Fail(400, dataCode, dataMsg, "Verify values/tree paths and value types against target parameter.");
                        }
                    }

                    if (disconnectWires)
                    {
                        overlay.ClearIncomingWires(paramKey);
                    }
                    return null;
                }

                case "set_modifiers":
                {
                    if (opItem.TryGetProperty("side", out var sideEl) && sideEl.ValueKind != JsonValueKind.Null)
                    {
                        var sideStr = (sideEl.ValueKind == JsonValueKind.String ? sideEl.GetString() : null)?.Trim().ToLowerInvariant();
                        if (sideStr is not ("input" or "output"))
                        {
                            return Fail(400, "invalid_parameter_side", "'side' must be 'input' or 'output'.", "Omit side or pass 'input'/'output'.");
                        }
                    }

                    AbstractParameter? existingParam = null;
                    if (existingObj != null)
                    {
                        if (!TryResolveModifierTarget(existingObj, opItem, out existingParam, out var mCode, out var mMsg))
                        {
                            return Fail(400, mCode, mMsg, "Pass an explicit param_name_or_index and side if needed.");
                        }
                    }
                    else if (targetType != null && !typeof(IParameter).IsAssignableFrom(targetType) && !typeof(Component).IsAssignableFrom(targetType))
                    {
                        return Fail(400, "invalid_modifier_target", $"temp object type '{targetType.Name}' has no parameters.", "Target a parameter or component.");
                    }

                    var curGraft = existingParam?.Modifiers.Graft ?? false;
                    var curFlatten = existingParam?.Modifiers.Flatten ?? false;
                    if (!Gh2EditValueParsers.ValidateModifierPatch(curGraft, curFlatten, opItem, out var patch, out var modCode, out var modMsg))
                    {
                        return Fail(400, modCode, modMsg, "Review modifier fields and ensure graft and flatten are not both true.");
                    }

                    if (patch.Access != null && existingParam != null)
                    {
                        var targetAccess = ParseAccessString(patch.Access);
                        if (!IsAccessAllowed(existingParam.AccessVariability, targetAccess, existingParam.Access))
                        {
                            return Fail(400, "unsupported_parameter_access",
                                $"Parameter '{existingParam.UserName}' has AccessVariability={existingParam.AccessVariability} and does not allow access='{patch.Access}'.",
                                "Check parameter AccessVariability or omit access.");
                        }
                    }
                    return null;
                }

                default:
                    return Fail(400, "unknown_edit_op", $"unsupported edit op '{kind}'.", "Use a supported gh2_edit op.");
            }
        }

        private static void ExecuteSlice2EditOp(
            Document doc,
            JsonElement opItem,
            string kind,
            Dictionary<string, IDocumentObject> createdByTemp,
            Dictionary<string, string> createdIds,
            List<SysAction> rollbacks,
            ActionList al)
        {
            if (kind is "create_group" or "update_group" or "remove_group")
            {
                ExecuteGroupEditOp(doc, opItem, kind, createdByTemp, createdIds, rollbacks, al);
                return;
            }

            var idStr = GetString(opItem, "object_id")!;
            var obj = ResolveObject(doc, idStr, createdByTemp)
                ?? throw new KeyNotFoundException($"Object '{idStr}' not found.");

            switch (kind)
            {
                case "set_panel":
                {
                    if (obj is not DataPanelObject panel)
                    {
                        throw new InvalidOperationException($"Object '{idStr}' is not a DataPanelObject.");
                    }
                    if (!TryParsePanelLines(opItem, out var lines, out _, out var errMsg))
                    {
                        throw new ArgumentException(errMsg);
                    }
                    var priorData = panel.PersistentDataWeak;
                    rollbacks.Add(() =>
                    {
                        panel.PersistentDataWeak = priorData;
                        panel.Expire();
                    });
                    al.Add(new PersistentDataAction(panel, Guid.NewGuid()));
                    panel.Set(lines.Cast<object>().ToArray());
                    panel.Expire();
                    break;
                }

                case "set_toggle":
                {
                    if (obj is not ToggleObject toggle)
                    {
                        throw new InvalidOperationException($"Object '{idStr}' is not a ToggleObject.");
                    }
                    var nextVal = GetBool(opItem, "value") ?? throw new ArgumentException("Missing toggle value.");
                    var priorState = toggle.ToggleState;
                    rollbacks.Add(() =>
                    {
                        toggle.ToggleState = priorState;
                        toggle.Expire();
                    });
                    al.Add(new PersistentDataAction(toggle, Guid.NewGuid()));
                    toggle.ToggleState = nextVal;
                    toggle.Expire();
                    break;
                }

                case "set_colour":
                {
                    if (obj is not ColourSwatchObject swatch)
                    {
                        throw new InvalidOperationException($"Object '{idStr}' is not a ColourSwatchObject.");
                    }
                    if (!Gh2EditValueParsers.TryParseColourRgba(opItem, out var r, out var g, out var b, out var a, out _, out var errMsg))
                    {
                        throw new ArgumentException(errMsg);
                    }
                    var priorColour = swatch.Colour;
                    rollbacks.Add(() =>
                    {
                        swatch.SetColour(priorColour, false);
                        swatch.Expire();
                    });
                    al.Add(CreateColourSwatchUndoAction(swatch));
                    swatch.SetColour(ToGhColour(r, g, b, a), false);
                    swatch.Expire();
                    break;
                }

                case "set_value_picker":
                {
                    if (obj is not ValueListObject vlist)
                    {
                        throw new InvalidOperationException($"Object '{idStr}' is not a ValueListObject.");
                    }
                    if (!TryResolveValueListIndex(vlist, opItem, out var targetIdx, out _, out var errMsg))
                    {
                        throw new ArgumentException(errMsg);
                    }

                    var priorSel = new bool[vlist.ItemCount];
                    for (var k = 0; k < vlist.ItemCount; k++)
                    {
                        priorSel[k] = vlist.ItemSelected(k);
                    }

                    var priorNode = GrasshopperIO.DataBase.Node.Create("obj", vlist);
                    var priorBytes = GrasshopperIO.IO.WriteNodeToByteArray(priorNode, "ValueListPrior");
                    var priorReader = GrasshopperIO.IO.ReadNodeFromByteArray(priorBytes, "ValueListPrior");
                    var priorClone = priorReader.Storable<IDocumentObject>("obj")
                        ?? throw new InvalidOperationException("Failed to snapshot ValueListObject for undo.");

                    rollbacks.Add(() =>
                    {
                        for (var k = 0; k < priorSel.Length && k < vlist.ItemCount; k++)
                        {
                            if (priorSel[k]) vlist.SelectItem(k);
                            else vlist.DeselectItem(k);
                        }
                        vlist.Expire();
                    });

                    if (!string.Equals(vlist.Mode.ToString(), "CheckList", StringComparison.OrdinalIgnoreCase))
                    {
                        for (var k = 0; k < vlist.ItemCount; k++)
                        {
                            if (k != targetIdx && vlist.ItemSelected(k))
                            {
                                vlist.DeselectItem(k);
                            }
                        }
                    }
                    vlist.SelectItem(targetIdx);
                    vlist.Expire();
                    al.Add(new ReplaceObjectAction(priorClone, vlist));
                    break;
                }

                case "set_persistent_data":
                {
                    if (!TryResolvePersistentTarget(obj, opItem, out var param, out _, out var pErr))
                    {
                        throw new InvalidOperationException(pErr);
                    }
                    var targetParam = param!;
                    var mode = (GetString(opItem, "mode") ?? "set").Trim().ToLowerInvariant();
                    var disconnectWires = GetBool(opItem, "disconnect_wires") ?? false;

                    if (targetParam.Inputs.Count > 0)
                    {
                        if (!disconnectWires)
                        {
                            throw new InvalidOperationException($"Parameter '{targetParam.InstanceId:D}' has active incoming wires.");
                        }

                        var sourceIds = targetParam.Inputs.Forwards.ToList();
                        foreach (var srcId in sourceIds)
                        {
                            var srcParam = FindParameterById(doc, srcId);
                            if (srcParam == null) continue;
                            var priorSrcOutputs = srcParam.Outputs.Forwards.ToList();
                            var priorDstInputs = targetParam.Inputs.Forwards.ToList();
                            rollbacks.Add(() =>
                            {
                                if (srcParam.Outputs.IndexOf(targetParam.InstanceId) < 0)
                                {
                                    var sIdx = ComputeOrderedInsertIndex(srcParam.Outputs.Forwards, priorSrcOutputs, targetParam.InstanceId);
                                    var tIdx = ComputeOrderedInsertIndex(targetParam.Inputs.Forwards, priorDstInputs, srcParam.InstanceId);
                                    Connections.Connect(srcParam, targetParam, sIdx, tIdx, new ActionList());
                                }
                            });
                            Connections.Disconnect(srcParam, targetParam, al);
                        }
                    }

                    var priorData = targetParam.PersistentDataWeak;
                    rollbacks.Add(() =>
                    {
                        targetParam.PersistentDataWeak = priorData;
                        targetParam.Expire();
                    });
                    al.Add(new PersistentDataAction(targetParam, Guid.NewGuid()));

                    if (mode == "clear")
                    {
                        targetParam.PersistentDataWeak = null;
                        targetParam.Expire();
                    }
                    else
                    {
                        var typeHint = GetString(opItem, "type_hint") ?? "auto";
                        var elemClrType = GetParameterElementClrType(targetParam);
                        if (!TryParsePersistentPayload(opItem, typeHint, elemClrType, out var branches, out var metaData, out _, out var payloadErr))
                        {
                            throw new ArgumentException(payloadErr);
                        }

                        AssignPersistentTree(targetParam, branches!, metaData);
                        targetParam.Expire();
                    }
                    break;
                }

                case "set_modifiers":
                {
                    if (!TryResolveModifierTarget(obj, opItem, out var param, out _, out var mErr))
                    {
                        throw new InvalidOperationException(mErr);
                    }
                    var targetParam = param!;
                    if (!Gh2EditValueParsers.ValidateModifierPatch(
                            targetParam.Modifiers.Graft,
                            targetParam.Modifiers.Flatten,
                            opItem,
                            out var patch,
                            out _,
                            out var modErr))
                    {
                        throw new ArgumentException(modErr);
                    }

                    var priorMods = targetParam.Modifiers;
                    var priorExprEnabled = targetParam.ExpressionEnabled;
                    var priorExprText = targetParam.ExpressionText;
                    var priorAccess = targetParam.Access;

                    Access? requestedAccess = patch.Access != null ? ParseAccessString(patch.Access) : null;
                    if (requestedAccess.HasValue &&
                        !IsAccessAllowed(targetParam.AccessVariability, requestedAccess.Value, priorAccess))
                    {
                        throw new InvalidOperationException($"Parameter '{targetParam.UserName}' does not allow access='{patch.Access}'.");
                    }

                    rollbacks.Add(() =>
                    {
                        targetParam.Modifiers = priorMods;
                        targetParam.ExpressionEnabled = priorExprEnabled;
                        targetParam.ExpressionText = priorExprText;
                        if (targetParam.Access != priorAccess)
                        {
                            targetParam.OverrideAccess(priorAccess, expire: false);
                        }
                        targetParam.Expire();
                    });

                    var nextMods = priorMods;
                    if (patch.Graft.HasValue) nextMods = patch.Graft.Value ? nextMods.WithGrafting() : nextMods.WithoutGrafting();
                    if (patch.Flatten.HasValue) nextMods = patch.Flatten.Value ? nextMods.WithFlatten() : nextMods.WithoutFlatten();
                    if (patch.Simplify.HasValue) nextMods = patch.Simplify.Value ? nextMods.WithSimplify() : nextMods.WithoutSimplify();
                    if (patch.Reverse.HasValue) nextMods = patch.Reverse.Value ? nextMods.WithReverse() : nextMods.WithoutReverse();
                    if (patch.RemoveNulls.HasValue) nextMods = patch.RemoveNulls.Value ? nextMods.WithNullItemRemoval() : nextMods.WithoutNullItemRemoval();
                    if (patch.RemoveEmptyTwigs.HasValue) nextMods = patch.RemoveEmptyTwigs.Value ? nextMods.WithEmptyTwigRemoval() : nextMods.WithoutEmptyTwigRemoval();
                    if (patch.RemoveInvalidItems.HasValue) nextMods = patch.RemoveInvalidItems.Value ? nextMods.WithInvalidItemRemoval() : nextMods.WithoutInvalidItemRemoval();
                    if (patch.Sort.HasValue) nextMods = patch.Sort.Value ? nextMods.WithSorting() : nextMods.WithoutSorting();

                    if (!Equals(nextMods, priorMods))
                    {
                        al.Add(new ParameterModifierAction(targetParam));
                        targetParam.Modifiers = nextMods;
                    }

                    if (patch.HasExpression)
                    {
                        var nextEnabled = patch.Expression != null;
                        var nextText = patch.Expression ?? "";
                        if (priorExprEnabled != nextEnabled)
                        {
                            al.Add(new ExpressionEnabledAction(targetParam));
                            targetParam.ExpressionEnabled = nextEnabled;
                        }
                        if (!string.Equals(priorExprText, nextText, StringComparison.Ordinal))
                        {
                            al.Add(new ExpressionTextAction(targetParam));
                            targetParam.ExpressionText = nextText;
                        }
                    }

                    if (requestedAccess.HasValue && requestedAccess.Value != priorAccess)
                    {
                        al.Add(new PropertyAction(targetParam, nameof(AbstractParameter.Access), Effects.ExpireSolution, false));
                        targetParam.OverrideAccess(requestedAccess.Value, expire: true);
                    }

                    targetParam.Expire();
                    break;
                }

                case "set_preview":
                {
                    if (!obj.DisplayCapable)
                    {
                        throw new InvalidOperationException($"Object '{idStr}' does not support preview visibility.");
                    }
                    var visible = GetBool(opItem, "visible") ?? throw new ArgumentException("Missing visible boolean.");
                    var priorDisplay = obj.Display;
                    rollbacks.Add(() => obj.Display = priorDisplay);
                    if (visible)
                    {
                        doc.Methods.ShowObjects(new[] { obj }, al);
                    }
                    else
                    {
                        doc.Methods.HideObjects(new[] { obj }, al);
                    }
                    break;
                }
            }
        }

        private static bool TryParsePanelLines(
            JsonElement opItem,
            out string[] lines,
            out string errorCode,
            out string errorMsg)
        {
            lines = Array.Empty<string>();
            errorCode = "";
            errorMsg = "";

            var hasText = opItem.TryGetProperty("text", out var textEl) && textEl.ValueKind != JsonValueKind.Null;
            var hasLines = opItem.TryGetProperty("lines", out var linesEl) && linesEl.ValueKind != JsonValueKind.Null;
            if (hasText && hasLines)
            {
                errorCode = "conflicting_panel_fields";
                errorMsg = "Specify either 'text' or 'lines', not both.";
                return false;
            }
            if (!hasText && !hasLines)
            {
                errorCode = "missing_panel_content";
                errorMsg = "set_panel requires 'text' or 'lines'.";
                return false;
            }

            if (hasLines)
            {
                if (linesEl.ValueKind != JsonValueKind.Array)
                {
                    errorCode = "invalid_panel_lines";
                    errorMsg = "'lines' must be an array of strings.";
                    return false;
                }
                var list = new List<string>();
                foreach (var el in linesEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String)
                    {
                        errorCode = "invalid_panel_lines";
                        errorMsg = "All items in 'lines' must be strings.";
                        return false;
                    }
                    list.Add(el.GetString() ?? "");
                }
                lines = list.ToArray();
                return true;
            }

            if (textEl.ValueKind != JsonValueKind.String)
            {
                errorCode = "invalid_panel_text";
                errorMsg = "'text' must be a string.";
                return false;
            }
            var raw = textEl.GetString() ?? "";
            var multiline = GetBool(opItem, "multiline") ?? true;
            lines = multiline
                ? raw.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
                : new[] { raw };
            return true;
        }

        private static bool TryResolveValueListIndex(
            ValueListObject vlist,
            JsonElement opItem,
            out int resolvedIndex,
            out string errorCode,
            out string errorMsg)
        {
            resolvedIndex = -1;
            errorCode = "";
            errorMsg = "";

            if (opItem.TryGetProperty("selected_index", out var idxEl) && idxEl.ValueKind != JsonValueKind.Null)
            {
                var idx = idxEl.GetInt32();
                if (idx < 0 || idx >= vlist.ItemCount)
                {
                    errorCode = "value_picker_index_out_of_range";
                    errorMsg = $"selected_index {idx} is outside [0..{Math.Max(0, vlist.ItemCount - 1)}].";
                    return false;
                }
                resolvedIndex = idx;
                return true;
            }

            var label = (GetString(opItem, "selected_label") ?? "").Trim();
            var items = vlist.Items.ToList();
            var matches = new List<int>();
            for (var i = 0; i < items.Count; i++)
            {
                var itemLabel = items[i]?.Item?.ToString() ?? items[i]?.ToString() ?? "";
                if (string.Equals(itemLabel.Trim(), label, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(i);
                }
            }

            if (matches.Count == 0)
            {
                errorCode = "value_picker_label_not_found";
                errorMsg = $"No ValueList item matched label '{label}'.";
                return false;
            }
            if (matches.Count > 1)
            {
                errorCode = "ambiguous_value_picker_label";
                errorMsg = $"Multiple ValueList items matched label '{label}'; pass selected_index instead.";
                return false;
            }

            resolvedIndex = matches[0];
            return true;
        }

        private static string NormalizeSelectorKey(JsonElement opItem, string selectorKey)
        {
            if (!opItem.TryGetProperty(selectorKey, out var el) || el.ValueKind == JsonValueKind.Null)
            {
                return "__default_0";
            }
            return el.ValueKind == JsonValueKind.Number
                ? el.GetInt32().ToString(CultureInfo.InvariantCulture)
                : (el.GetString() ?? "__default_0");
        }

        private static bool TryResolvePersistentTarget(
            IDocumentObject obj,
            JsonElement opItem,
            out AbstractParameter? param,
            out string errorCode,
            out string errorMsg)
        {
            param = null;
            errorCode = "";
            errorMsg = "";

            if (obj is AbstractParameter directParam)
            {
                param = directParam;
                return true;
            }

            if (obj is Component comp)
            {
                try
                {
                    var resolved = ResolveParam(obj.Document!, new Dictionary<string, IDocumentObject>(), obj.InstanceId.ToString("D"), opItem, "param_name_or_index", isInput: true);
                    if (resolved is AbstractParameter ap)
                    {
                        param = ap;
                        return true;
                    }
                    errorCode = "parameter_not_persistent_capable";
                    errorMsg = $"Input parameter '{resolved.UserName}' does not inherit AbstractParameter.";
                    return false;
                }
                catch (Exception ex)
                {
                    errorCode = ex is InvalidOperationException ? "ambiguous_parameter_selector" : "parameter_not_found";
                    errorMsg = ex.Message;
                    return false;
                }
            }

            errorCode = "parameter_not_persistent_capable";
            errorMsg = $"Object '{obj.GetType().Name}' is neither a standalone parameter nor a component with inputs.";
            return false;
        }

        private static bool TryResolveModifierTarget(
            IDocumentObject obj,
            JsonElement opItem,
            out AbstractParameter? param,
            out string errorCode,
            out string errorMsg)
        {
            param = null;
            errorCode = "";
            errorMsg = "";

            if (obj is AbstractParameter directParam)
            {
                param = directParam;
                return true;
            }

            if (obj is not Component comp)
            {
                errorCode = "invalid_modifier_target";
                errorMsg = $"Object '{obj.GetType().Name}' exposes no parameters.";
                return false;
            }

            var side = GetString(opItem, "side")?.Trim().ToLowerInvariant();
            if (side == "input")
            {
                return TrySelectComponentParamSide(comp.Parameters.Inputs.ToList(), opItem, out param, out errorCode, out errorMsg);
            }
            if (side == "output")
            {
                return TrySelectComponentParamSide(comp.Parameters.Outputs.ToList(), opItem, out param, out errorCode, out errorMsg);
            }

            var hasSel = opItem.TryGetProperty("param_name_or_index", out var selEl) && selEl.ValueKind != JsonValueKind.Null;
            if (!hasSel)
            {
                errorCode = "missing_parameter_selector";
                errorMsg = "set_modifiers on a component requires 'param_name_or_index' (and 'side' if ambiguous).";
                return false;
            }

            if (selEl.ValueKind == JsonValueKind.Number)
            {
                errorCode = "ambiguous_parameter_selector";
                errorMsg = "Numeric param_name_or_index on a component requires explicit 'side' ('input' or 'output').";
                return false;
            }

            var selStr = (selEl.GetString() ?? "").Trim();
            if (Guid.TryParse(selStr, out var pid))
            {
                var found = comp.Parameters.Inputs.Concat(comp.Parameters.Outputs).FirstOrDefault(p => p.InstanceId == pid);
                if (found is AbstractParameter ap)
                {
                    param = ap;
                    return true;
                }
                errorCode = "parameter_not_found";
                errorMsg = $"Parameter GUID '{pid:D}' not found on component.";
                return false;
            }

            var inMatches = comp.Parameters.Inputs
                .Where(p => string.Equals(p.UserName, selStr, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Nomen.Name, selStr, StringComparison.OrdinalIgnoreCase))
                .ToList();
            var outMatches = comp.Parameters.Outputs
                .Where(p => string.Equals(p.UserName, selStr, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Nomen.Name, selStr, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (inMatches.Count > 0 && outMatches.Count > 0)
            {
                errorCode = "ambiguous_parameter_selector";
                errorMsg = $"Selector '{selStr}' matches both input and output parameters; specify side='input' or side='output'.";
                return false;
            }
            if (inMatches.Count == 0 && outMatches.Count == 0)
            {
                errorCode = "parameter_not_found";
                errorMsg = $"Parameter '{selStr}' not found on component '{comp.UserName}'.";
                return false;
            }

            var chosen = inMatches.Count > 0 ? inMatches : outMatches;
            if (chosen.Count > 1)
            {
                errorCode = "ambiguous_parameter_selector";
                errorMsg = $"Multiple parameters match '{selStr}'; pass a GUID or explicit side + index.";
                return false;
            }

            if (chosen[0] is not AbstractParameter chosenAp)
            {
                errorCode = "invalid_modifier_target";
                errorMsg = $"Parameter '{chosen[0].UserName}' does not inherit AbstractParameter.";
                return false;
            }
            param = chosenAp;
            return true;
        }

        private static bool TrySelectComponentParamSide(
            List<IParameter> sideParams,
            JsonElement opItem,
            out AbstractParameter? param,
            out string errorCode,
            out string errorMsg)
        {
            param = null;
            errorCode = "";
            errorMsg = "";

            if (sideParams.Count == 0)
            {
                errorCode = "parameter_not_found";
                errorMsg = "Selected parameter side has zero parameters.";
                return false;
            }

            if (!opItem.TryGetProperty("param_name_or_index", out var selEl) || selEl.ValueKind == JsonValueKind.Null)
            {
                if (sideParams.Count > 1)
                {
                    errorCode = "ambiguous_parameter_selector";
                    errorMsg = "Component side has multiple parameters; specify 'param_name_or_index'.";
                    return false;
                }
                param = sideParams[0] as AbstractParameter;
                if (param == null)
                {
                    errorCode = "invalid_modifier_target";
                    errorMsg = "Target parameter does not inherit AbstractParameter.";
                    return false;
                }
                return true;
            }

            IParameter? matched = null;
            if (selEl.ValueKind == JsonValueKind.Number && selEl.TryGetInt32(out var idx))
            {
                if (idx < 0 || idx >= sideParams.Count)
                {
                    errorCode = "parameter_index_out_of_range";
                    errorMsg = $"Parameter index {idx} out of range [0..{sideParams.Count - 1}].";
                    return false;
                }
                matched = sideParams[idx];
            }
            else
            {
                var s = selEl.GetString() ?? "";
                if (Guid.TryParse(s, out var pid))
                {
                    matched = sideParams.FirstOrDefault(p => p.InstanceId == pid);
                }
                else if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx) &&
                         parsedIdx >= 0 && parsedIdx < sideParams.Count)
                {
                    matched = sideParams[parsedIdx];
                }
                else
                {
                    var nameMatches = sideParams
                        .Where(p => string.Equals(p.UserName, s, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(p.Nomen.Name, s, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (nameMatches.Count > 1)
                    {
                        errorCode = "ambiguous_parameter_selector";
                        errorMsg = $"Multiple parameters match '{s}'.";
                        return false;
                    }
                    matched = nameMatches.FirstOrDefault();
                }
            }

            if (matched == null)
            {
                errorCode = "parameter_not_found";
                errorMsg = "Requested parameter not found on specified side.";
                return false;
            }
            if (matched is not AbstractParameter ap)
            {
                errorCode = "invalid_modifier_target";
                errorMsg = $"Parameter '{matched.UserName}' does not inherit AbstractParameter.";
                return false;
            }
            param = ap;
            return true;
        }

        private static Access ParseAccessString(string accessStr) => accessStr switch
        {
            "item" => Access.Item,
            "list" or "twig" => Access.Twig,
            "tree" => Access.Tree,
            _ => throw new ArgumentException($"Invalid access '{accessStr}'."),
        };

        private static Type? GetParameterElementClrType(AbstractParameter param)
        {
            var t = param.GetType();
            while (t != null)
            {
                if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Parameter<>))
                {
                    return t.GetGenericArguments()[0];
                }
                t = t.BaseType;
            }
            return null;
        }

        private static bool TryParsePersistentPayload(
            JsonElement opItem,
            string typeHint,
            Type? elemClrType,
            out List<ParsedPersistentBranch>? branches,
            out MetaData? metaData,
            out string errorCode,
            out string errorMsg)
        {
            branches = null;
            metaData = null;
            errorCode = "";
            errorMsg = "";

            var hasValues = opItem.TryGetProperty("values", out var valuesEl) && valuesEl.ValueKind != JsonValueKind.Null;
            var hasTree = opItem.TryGetProperty("tree", out var treeEl) && treeEl.ValueKind != JsonValueKind.Null;
            if (hasValues && hasTree)
            {
                errorCode = "conflicting_persistent_data_fields";
                errorMsg = "Specify either 'values' or 'tree', not both.";
                return false;
            }
            if (!hasValues && !hasTree)
            {
                errorCode = "missing_persistent_data";
                errorMsg = "set_persistent_data with mode='set' requires 'values' or 'tree'.";
                return false;
            }

            if (opItem.TryGetProperty("meta", out var metaEl) && metaEl.ValueKind != JsonValueKind.Null)
            {
                if (metaEl.ValueKind != JsonValueKind.Object)
                {
                    errorCode = "invalid_metadata_entry";
                    errorMsg = "'meta' must be a JSON object mapping MetaName keys to values.";
                    return false;
                }
                if (!TryBuildMetaData(metaEl, out metaData, out errorMsg))
                {
                    errorCode = "invalid_metadata_entry";
                    return false;
                }
            }

            var parsedBranches = new List<ParsedPersistentBranch>();
            if (hasValues)
            {
                if (valuesEl.ValueKind != JsonValueKind.Array)
                {
                    errorCode = "invalid_persistent_data_values";
                    errorMsg = "'values' must be a JSON array.";
                    return false;
                }
                if (!TryParseBranchArray(new[] { 0 }, valuesEl, typeHint, elemClrType, out var parsedVals, out errorMsg))
                {
                    errorCode = "incompatible_persistent_value";
                    return false;
                }
                parsedBranches.Add(new ParsedPersistentBranch(new[] { 0 }, parsedVals));
            }
            else
            {
                if (treeEl.ValueKind != JsonValueKind.Object)
                {
                    errorCode = "invalid_persistent_data_tree";
                    errorMsg = "'tree' must be a JSON object mapping branch paths (e.g. '{0;0}') to item arrays.";
                    return false;
                }
                foreach (var prop in treeEl.EnumerateObject())
                {
                    if (!Gh2EditValueParsers.TryParseGhPath(prop.Name, out var pathIdx, out errorMsg))
                    {
                        errorCode = "invalid_branch_path";
                        return false;
                    }
                    if (prop.Value.ValueKind != JsonValueKind.Array)
                    {
                        errorCode = "invalid_persistent_data_tree";
                        errorMsg = $"Branch '{prop.Name}' must map to an array of values.";
                        return false;
                    }
                    if (!TryParseBranchArray(pathIdx, prop.Value, typeHint, elemClrType, out var parsedVals, out errorMsg))
                    {
                        errorCode = "incompatible_persistent_value";
                        return false;
                    }
                    parsedBranches.Add(new ParsedPersistentBranch(pathIdx, parsedVals));
                }
            }

            branches = parsedBranches;
            return true;
        }

        private static bool TryParseBranchArray(
            int[] pathIdx,
            JsonElement arrEl,
            string typeHint,
            Type? elemClrType,
            out object?[] values,
            out string errorMsg)
        {
            var list = new List<object?>();
            var idx = 0;
            foreach (var itemEl in arrEl.EnumerateArray())
            {
                if (!TryConvertPersistentValue(itemEl, typeHint, elemClrType, out var val, out errorMsg))
                {
                    errorMsg = $"Branch {{{string.Join(";", pathIdx)}}}[{idx}]: {errorMsg}";
                    values = Array.Empty<object?>();
                    return false;
                }
                if (elemClrType != null && val != null && !IsAssignableOrNumericConvertible(val, elemClrType))
                {
                    errorMsg = $"Branch {{{string.Join(";", pathIdx)}}}[{idx}]: value type '{val.GetType().Name}' is incompatible with parameter element type '{elemClrType.Name}'.";
                    values = Array.Empty<object?>();
                    return false;
                }
                list.Add(val);
                idx++;
            }
            values = list.ToArray();
            errorMsg = "";
            return true;
        }

        private static bool IsAssignableOrNumericConvertible(object val, Type targetType)
        {
            if (targetType == typeof(object) || targetType.IsInstanceOfType(val))
            {
                return true;
            }
            if (targetType == typeof(double) && val is int or long or float or decimal)
            {
                return true;
            }
            if (targetType == typeof(int) && val is double d && Math.Abs(d - Math.Truncate(d)) < 1e-12 && d >= int.MinValue && d <= int.MaxValue)
            {
                return true;
            }
            return false;
        }

        private static bool TryBuildMetaData(JsonElement metaObj, out MetaData? metaData, out string errorMsg)
        {
            errorMsg = "";
            var md = MetaData.Empty;
            foreach (var prop in metaObj.EnumerateObject())
            {
                var nameRes = MetaName.TryParse(prop.Name);
                if (!nameRes.Success)
                {
                    errorMsg = $"Invalid MetaName '{prop.Name}'.";
                    metaData = null;
                    return false;
                }
                var mName = nameRes.Value;
                var valEl = prop.Value;
                switch (valEl.ValueKind)
                {
                    case JsonValueKind.String:
                        md = md.Add(mName, valEl.GetString() ?? "");
                        break;
                    case JsonValueKind.True:
                    case JsonValueKind.False:
                        md = md.Add(mName, valEl.GetBoolean());
                        break;
                    case JsonValueKind.Number:
                        if (valEl.TryGetInt32(out var iv)) md = md.Add(mName, iv);
                        else md = md.Add(mName, valEl.GetDouble());
                        break;
                    case JsonValueKind.Array:
                        if (Gh2EditValueParsers.TryParseColourElement(valEl, out var r, out var g, out var b, out var a, out var cErr))
                        {
                            md = md.Add(mName, ToGhColour(r, g, b, a));
                        }
                        else
                        {
                            errorMsg = $"Unsupported metadata array for '{prop.Name}': {cErr}";
                            metaData = null;
                            return false;
                        }
                        break;
                    default:
                        errorMsg = $"Unsupported metadata value kind '{valEl.ValueKind}' for '{prop.Name}'.";
                        metaData = null;
                        return false;
                }
            }
            metaData = md;
            return true;
        }

        private static void AssignPersistentTree(AbstractParameter param, List<ParsedPersistentBranch> branches, MetaData? meta)
        {
            var elemType = GetParameterElementClrType(param);
            if (elemType != null && elemType != typeof(object))
            {
                var assignMethod = typeof(Gh2Handlers)
                    .GetMethod(nameof(AssignTypedTreeGeneric), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(elemType);
                assignMethod.Invoke(null, new object?[] { param, branches, meta });
                return;
            }

            if (branches.Count == 0)
            {
                param.PersistentDataWeak = Garden.ITreeEmpty();
                return;
            }

            var paths = new Paths(branches.Select(b => new GhPath(b.PathIndices)));
            var twigs = new List<ITwig>(branches.Count);
            foreach (var br in branches)
            {
                var pears = br.Values.Select(v => Garden.IPear(v, meta)).ToArray();
                twigs.Add(Garden.ITwigFromPears(pears));
            }
            var tree = Garden.ITreeFromITwigs(paths, twigs);
            if (param is Grasshopper2.Parameters.Parameter untypedParam)
            {
                untypedParam.Set(tree);
            }
            else
            {
                param.PersistentDataWeak = tree;
            }
        }

        private static void AssignTypedTreeGeneric<T>(Parameter<T> param, List<ParsedPersistentBranch> branches, MetaData? meta)
        {
            if (branches.Count == 0)
            {
                param.Set(Garden.TreeEmpty<T>());
                return;
            }

            var paths = new Paths(branches.Select(b => new GhPath(b.PathIndices)));
            var twigs = new List<Twig<T>>(branches.Count);
            foreach (var br in branches)
            {
                var values = new T[br.Values.Length];
                var nulls = new bool[br.Values.Length];
                var hasAnyNull = false;
                for (var i = 0; i < br.Values.Length; i++)
                {
                    var raw = br.Values[i];
                    if (raw == null)
                    {
                        nulls[i] = true;
                        hasAnyNull = true;
                        values[i] = default!;
                    }
                    else if (raw is T typed)
                    {
                        values[i] = typed;
                    }
                    else if (typeof(T) == typeof(double))
                    {
                        var dbl = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                        values[i] = (T)(object)dbl;
                    }
                    else if (typeof(T) == typeof(int))
                    {
                        var iv = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
                        values[i] = (T)(object)iv;
                    }
                    else
                    {
                        throw new InvalidCastException($"Cannot convert '{raw.GetType().Name}' to '{typeof(T).Name}'.");
                    }
                }
                var metas = meta != null ? Enumerable.Repeat(meta, br.Values.Length) : null;
                twigs.Add(Garden.TwigFromList(values, metas, hasAnyNull ? nulls : null));
            }

            var tree = Garden.TreeFromTwigs(paths, twigs);
            param.Set(tree);
        }

        private static EditMutationUiResult? ValidateGroupEditOp(
            Document doc,
            JsonElement opItem,
            string kind,
            Func<int, string, string, string, EditMutationUiResult> fail,
            HashSet<string> tempIds,
            BatchWireOverlay overlay)
        {
            bool TryCheckObjectRef(string? idOrTemp, string fieldName, out Type? refType, out EditMutationUiResult? err)
            {
                refType = null;
                err = null;
                if (string.IsNullOrWhiteSpace(idOrTemp))
                {
                    err = fail(400, "invalid_group_objects", $"'{fieldName}' entries must be non-empty GUIDs or temp_ids.", "Check object identifiers in gh2_snapshot.");
                    return false;
                }
                if (overlay.IsRemoved(idOrTemp))
                {
                    err = fail(404, "object_not_found", $"'{idOrTemp}' was removed earlier in this batch.", "Do not reference removed objects.");
                    return false;
                }
                if (tempIds.Contains(idOrTemp))
                {
                    overlay.TryGetTemp(idOrTemp, out _, out refType);
                    return true;
                }
                var existing = doc.Objects.Find(ParseGuidOrEmpty(idOrTemp));
                if (existing == null)
                {
                    err = fail(404, "object_not_found", $"object '{idOrTemp}' not found in document.", "Verify object IDs via gh2_snapshot.");
                    return false;
                }
                refType = existing.GetType();
                return true;
            }

            switch (kind)
            {
                case "create_group":
                {
                    if (!opItem.TryGetProperty("object_ids", out var oidsEl) || oidsEl.ValueKind != JsonValueKind.Array || oidsEl.GetArrayLength() == 0)
                    {
                        return fail(400, "invalid_group_objects", "create_group requires a non-empty 'object_ids' array.", "Supply at least one object GUID or temp_id.");
                    }

                    foreach (var el in oidsEl.EnumerateArray())
                    {
                        Type? refType = null;
                        EditMutationUiResult? refErr = null;
                        if (el.ValueKind != JsonValueKind.String || !TryCheckObjectRef(el.GetString(), "object_ids", out refType, out refErr))
                        {
                            return refErr ?? fail(400, "invalid_group_objects", "All entries in 'object_ids' must be valid strings.", "Check object_ids.");
                        }
                        if (refType != null && !typeof(IDocumentObject).IsAssignableFrom(refType))
                        {
                            return fail(400, "invalid_group_member", $"Target type '{refType.Name}' is not groupable.", "Pass document objects.");
                        }
                    }

                    if (opItem.TryGetProperty("colour", out var colEl) && colEl.ValueKind != JsonValueKind.Null)
                    {
                        if (!Gh2EditValueParsers.TryParseGroupColourFamily(colEl, out _, out var colErr))
                        {
                            return fail(400, "invalid_group_colour", colErr!, "Use an OpenColor.Family name or RGBA/hex colour.");
                        }
                    }

                    var tempId = GetString(opItem, "temp_id");
                    if (!string.IsNullOrWhiteSpace(tempId))
                    {
                        if (!tempIds.Add(tempId))
                        {
                            return fail(400, "duplicate_temp_id", $"duplicate temp_id '{tempId}'.", "Use distinct temp_id strings.");
                        }
                        overlay.RegisterTemp(tempId, new Guid("00000000-a510-4750-84a8-2494cf1a3b17"), typeof(GroupObject));
                    }
                    return null;
                }

                case "update_group":
                {
                    var groupId = GetString(opItem, "group_id") ?? GetString(opItem, "object_id");
                    if (string.IsNullOrWhiteSpace(groupId))
                    {
                        return fail(400, "missing_group_id", "update_group requires 'group_id'.", "Supply a GroupObject GUID or temp_id.");
                    }
                    if (!TryCheckObjectRef(groupId, "group_id", out var grpType, out var grpErr))
                    {
                        return grpErr!;
                    }
                    if (grpType != null && !typeof(GroupObject).IsAssignableFrom(grpType))
                    {
                        return fail(400, "invalid_group_target", $"target '{groupId}' is {grpType.Name}, not a GroupObject.", "Target a group from gh2_snapshot.groups.");
                    }

                    var hasName = opItem.TryGetProperty("name", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null;
                    var hasColour = opItem.TryGetProperty("colour", out var colEl) && colEl.ValueKind != JsonValueKind.Null;
                    var hasAdd = opItem.TryGetProperty("add_object_ids", out var addEl) && addEl.ValueKind != JsonValueKind.Null;
                    var hasRemove = opItem.TryGetProperty("remove_object_ids", out var remEl) && remEl.ValueKind != JsonValueKind.Null;

                    if (!hasName && !hasColour && !hasAdd && !hasRemove)
                    {
                        return fail(400, "empty_group_update", "update_group requires at least one of: name, colour, add_object_ids, remove_object_ids.", "Specify what to update.");
                    }
                    if (hasName && nameEl.ValueKind != JsonValueKind.String)
                    {
                        return fail(400, "invalid_group_name", "'name' must be a string.", "Pass a string group name.");
                    }
                    if (hasColour && !Gh2EditValueParsers.TryParseGroupColourFamily(colEl, out _, out var colErr))
                    {
                        return fail(400, "invalid_group_colour", colErr!, "Use an OpenColor.Family name or RGBA/hex colour.");
                    }
                    if (hasAdd)
                    {
                        if (addEl.ValueKind != JsonValueKind.Array)
                        {
                            return fail(400, "invalid_group_member", "'add_object_ids' must be an array.", "Pass an array of object GUIDs.");
                        }
                        foreach (var el in addEl.EnumerateArray())
                        {
                            EditMutationUiResult? addErr = null;
                            if (el.ValueKind != JsonValueKind.String || !TryCheckObjectRef(el.GetString(), "add_object_ids", out _, out addErr))
                            {
                                return addErr ?? fail(400, "invalid_group_member", "Each add_object_ids entry must be a string.", "Check add_object_ids.");
                            }
                            if (string.Equals(NormSimTargetKey(el.GetString()!), NormSimTargetKey(groupId), StringComparison.OrdinalIgnoreCase))
                            {
                                return fail(400, "invalid_group_member", "A group cannot contain itself.", "Remove group_id from add_object_ids.");
                            }
                        }
                    }
                    if (hasRemove)
                    {
                        if (remEl.ValueKind != JsonValueKind.Array)
                        {
                            return fail(400, "invalid_group_member", "'remove_object_ids' must be an array.", "Pass an array of member GUIDs.");
                        }
                        foreach (var el in remEl.EnumerateArray())
                        {
                            if (el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
                            {
                                return fail(400, "invalid_group_member", "Each remove_object_ids entry must be a non-empty string.", "Check remove_object_ids.");
                            }
                        }
                    }
                    return null;
                }

                case "remove_group":
                {
                    var groupId = GetString(opItem, "group_id") ?? GetString(opItem, "object_id");
                    if (string.IsNullOrWhiteSpace(groupId))
                    {
                        return fail(400, "missing_group_id", "remove_group requires 'group_id'.", "Supply a GroupObject GUID or temp_id.");
                    }
                    if (!TryCheckObjectRef(groupId, "group_id", out var grpType, out var grpErr))
                    {
                        return grpErr!;
                    }
                    if (grpType != null && !typeof(GroupObject).IsAssignableFrom(grpType))
                    {
                        return fail(400, "invalid_group_target", $"target '{groupId}' is {grpType.Name}, not a GroupObject.", "Target a group from gh2_snapshot.groups.");
                    }
                    if (opItem.TryGetProperty("delete_members", out var dmEl) && dmEl.ValueKind != JsonValueKind.Null &&
                        dmEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return fail(400, "invalid_delete_members", "'delete_members' must be a boolean.", "Pass delete_members: true or false.");
                    }
                    var deleteMembers = GetBool(opItem, "delete_members") ?? false;
                    overlay.RecordRemoveObject(
                        tempIds.Contains(groupId) ? groupId : BatchWireOverlay.ExistingObjectKey(ParseGuidOrEmpty(groupId)),
                        Array.Empty<string>());
                    if (deleteMembers && !tempIds.Contains(groupId) && doc.Objects.Find(ParseGuidOrEmpty(groupId)) is GroupObject existingGrp)
                    {
                        foreach (var cid in existingGrp.ContentIds)
                        {
                            overlay.RecordRemoveObject(BatchWireOverlay.ExistingObjectKey(cid), Array.Empty<string>());
                        }
                    }
                    return null;
                }

                default:
                    return null;
            }
        }

        private static void ExecuteGroupEditOp(
            Document doc,
            JsonElement opItem,
            string kind,
            Dictionary<string, IDocumentObject> createdByTemp,
            Dictionary<string, string> createdIds,
            List<SysAction> rollbacks,
            ActionList al)
        {
            switch (kind)
            {
                case "create_group":
                {
                    var members = new List<IDocumentObject>();
                    var seenIds = new HashSet<Guid>();
                    foreach (var el in opItem.GetProperty("object_ids").EnumerateArray())
                    {
                        var refStr = el.GetString()!;
                        var memberObj = ResolveObject(doc, refStr, createdByTemp)
                            ?? throw new KeyNotFoundException($"Object '{refStr}' not found for create_group.");
                        if (seenIds.Add(memberObj.InstanceId))
                        {
                            members.Add(memberObj);
                        }
                    }
                    if (members.Count == 0)
                    {
                        throw new InvalidOperationException("create_group requires at least one valid member object.");
                    }

                    var name = GetString(opItem, "name") ?? "";
                    OpenColorFamily? family = null;
                    if (opItem.TryGetProperty("colour", out var colEl) && colEl.ValueKind != JsonValueKind.Null)
                    {
                        if (!Gh2EditValueParsers.TryParseGroupColourFamily(colEl, out var famName, out var colErr))
                        {
                            throw new ArgumentException(colErr);
                        }
                        family = Enum.Parse<OpenColorFamily>(famName, ignoreCase: true);
                    }

                    var grp = doc.Methods.GroupObjects(members.ToArray(), name, family, al)
                        ?? throw new InvalidOperationException("DocumentMethods.GroupObjects returned null.");
                    rollbacks.Add(() => doc.Objects.Remove(grp));

                    var tempId = GetString(opItem, "temp_id");
                    if (!string.IsNullOrWhiteSpace(tempId))
                    {
                        createdByTemp[tempId] = grp;
                        createdIds[tempId] = grp.InstanceId.ToString("D");
                    }
                    break;
                }

                case "update_group":
                {
                    var groupId = GetString(opItem, "group_id") ?? GetString(opItem, "object_id")!;
                    var grp = ResolveObject(doc, groupId, createdByTemp) as GroupObject
                        ?? throw new InvalidOperationException($"Target '{groupId}' is not a GroupObject.");

                    var beforeName = grp.UserName ?? "";
                    var beforeColour = grp.GroupColour;
                    var beforeIds = grp.ContentIds.ToList();

                    rollbacks.Add(() => ApplyGroupState(grp, beforeName, beforeColour, beforeIds));

                    if (opItem.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                    {
                        grp.UserName = nameEl.GetString() ?? "";
                    }
                    if (opItem.TryGetProperty("colour", out var colEl) && colEl.ValueKind != JsonValueKind.Null)
                    {
                        if (!Gh2EditValueParsers.TryParseGroupColourFamily(colEl, out var famName, out var colErr))
                        {
                            throw new ArgumentException(colErr);
                        }
                        grp.GroupColour = Enum.Parse<OpenColorFamily>(famName, ignoreCase: true);
                    }
                    if (opItem.TryGetProperty("remove_object_ids", out var remEl) && remEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in remEl.EnumerateArray())
                        {
                            var refStr = el.GetString()!;
                            var remGuid = ResolveObject(doc, refStr, createdByTemp)?.InstanceId ?? ParseGuidOrEmpty(refStr);
                            if (remGuid != Guid.Empty && grp.IsContent(remGuid))
                            {
                                grp.RemoveContent(remGuid);
                            }
                        }
                    }
                    if (opItem.TryGetProperty("add_object_ids", out var addEl) && addEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in addEl.EnumerateArray())
                        {
                            var refStr = el.GetString()!;
                            var addObj = ResolveObject(doc, refStr, createdByTemp)
                                ?? throw new KeyNotFoundException($"Object '{refStr}' not found for update_group add_object_ids.");
                            if (addObj.InstanceId == grp.InstanceId)
                            {
                                throw new InvalidOperationException("Group cannot contain itself.");
                            }
                            if (!grp.IsContent(addObj.InstanceId))
                            {
                                grp.AddContent(addObj.InstanceId);
                            }
                        }
                    }

                    grp.Expire();
                    al.Add(new GroupStateUndoAction(
                        grp,
                        beforeName, grp.UserName ?? "",
                        beforeColour, grp.GroupColour,
                        beforeIds, grp.ContentIds.ToList()));
                    break;
                }

                case "remove_group":
                {
                    var groupId = GetString(opItem, "group_id") ?? GetString(opItem, "object_id")!;
                    var grp = ResolveObject(doc, groupId, createdByTemp) as GroupObject
                        ?? throw new InvalidOperationException($"Target '{groupId}' is not a GroupObject.");
                    var deleteMembers = GetBool(opItem, "delete_members") ?? false;

                    var targets = new List<IDocumentObject> { grp };
                    if (deleteMembers)
                    {
                        var seenIds = new HashSet<Guid> { grp.InstanceId };
                        foreach (var cid in grp.ContentIds)
                        {
                            if (!seenIds.Add(cid))
                            {
                                continue;
                            }
                            var member = doc.Objects.Find(cid);
                            if (member != null)
                            {
                                targets.Add(member);
                            }
                        }
                    }

                    var targetStates = targets
                        .Select(t => (Obj: t, Pivot: t.Attributes.Pivot, CanvasIndex: GetCanvasObjectIndex(doc, t)))
                        .ToList();
                    var incidentWires = CaptureIncidentWiresForSet(doc, targets, out var priorOutputs, out var priorInputs);

                    rollbacks.Add(() =>
                    {
                        foreach (var state in targetStates.OrderBy(s => s.CanvasIndex))
                        {
                            if (doc.Objects.Find(state.Obj.InstanceId) == null)
                            {
                                InsertObjectAtCanvasIndex(doc, state.Obj, state.CanvasIndex);
                                state.Obj.Attributes.Pivot = state.Pivot;
                            }
                        }
                        RestoreCapturedWires(incidentWires, priorOutputs, priorInputs);
                    });
                    doc.Methods.DeleteObjects(targets.ToArray(), Array.Empty<WireEnds>(), al);
                    break;
                }
            }
        }

        private static void ApplyGroupState(
            GroupObject grp,
            string name,
            OpenColorFamily colour,
            IReadOnlyList<Guid> memberIds)
        {
            grp.UserName = name;
            grp.GroupColour = colour;

            var targetSet = new HashSet<Guid>(memberIds);
            foreach (var curId in grp.ContentIds.ToList())
            {
                if (!targetSet.Contains(curId))
                {
                    grp.RemoveContent(curId);
                }
            }
            foreach (var targetId in memberIds)
            {
                if (!grp.IsContent(targetId))
                {
                    grp.AddContent(targetId);
                }
            }
            grp.Expire();
        }

        private sealed class GroupStateUndoAction : Grasshopper2.Undo.Action
        {
            private readonly GroupObject _grp;
            private readonly Guid _grpId;
            private readonly string _beforeName;
            private readonly string _afterName;
            private readonly OpenColorFamily _beforeColour;
            private readonly OpenColorFamily _afterColour;
            private readonly IReadOnlyList<Guid> _beforeMembers;
            private readonly IReadOnlyList<Guid> _afterMembers;

            public GroupStateUndoAction(
                GroupObject grp,
                string beforeName,
                string afterName,
                OpenColorFamily beforeColour,
                OpenColorFamily afterColour,
                IReadOnlyList<Guid> beforeMembers,
                IReadOnlyList<Guid> afterMembers)
                : base(Effects.ExpireLayout | Effects.ExpireDisplay)
            {
                _grp = grp;
                _grpId = grp.InstanceId;
                _beforeName = beforeName;
                _afterName = afterName;
                _beforeColour = beforeColour;
                _afterColour = afterColour;
                _beforeMembers = beforeMembers;
                _afterMembers = afterMembers;
            }

            public override void Store(IWriter writer)
            {
            }

            protected override void PerformUndoInternal(Document doc)
            {
                var target = (doc.Objects.Find(_grpId) as GroupObject) ?? _grp;
                ApplyGroupState(target, _beforeName, _beforeColour, _beforeMembers);
            }

            protected override void PerformRedoInternal(Document doc)
            {
                var target = (doc.Objects.Find(_grpId) as GroupObject) ?? _grp;
                ApplyGroupState(target, _afterName, _afterColour, _afterMembers);
            }
        }
    }
}
