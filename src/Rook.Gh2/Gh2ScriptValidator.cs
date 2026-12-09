using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Rook.Gh2
{
    public sealed record ScriptPinSpec(
        string Name,
        string? Access = null,
        string? TypeHint = null,
        string? ParamId = null);

    public sealed record ScriptPinOpSpec(
        string Action,
        string Side,
        string? ParamId = null,
        string? Name = null,
        string? NewName = null,
        string? Access = null,
        string? TypeHint = null,
        int? Index = null);

    public sealed record ExistingScriptPin(
        Guid ParamId,
        string Name,
        string Access,
        string TypeHint,
        bool HasWires);

    public sealed record PlannedScriptPin(
        Guid? ExistingParamId,
        string Name,
        string Access,
        string TypeHint,
        int? OriginalIndex);

    public sealed record BlockedWiredPin(
        Guid ParamId,
        string Side,
        string Name);

    public sealed record ScriptPinUpdatePlan(
        bool Valid,
        int StatusCode,
        string? ErrorCode,
        string? Message,
        IReadOnlyList<PlannedScriptPin> FinalInputs,
        IReadOnlyList<PlannedScriptPin> FinalOutputs,
        IReadOnlyList<Guid> RemovedInputIds,
        IReadOnlyList<Guid> RemovedOutputIds,
        IReadOnlyList<BlockedWiredPin> BlockedWiredPins);

    public static class Gh2ScriptValidator
    {
        private static readonly Regex IdentifierPattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        public static readonly IReadOnlyList<string> AllowedTypeHints = new[]
        {
            "auto",
            "object",
            "double",
            "int",
            "bool",
            "string",
            "Point3d",
            "Vector3d",
            "Plane",
            "Interval",
            "Line",
            "Circle",
            "Curve",
            "Surface",
            "Brep",
            "Mesh",
            "Box",
            "GeometryBase",
            "Color",
        };

        private static readonly Dictionary<string, string> CanonicalTypeHints =
            AllowedTypeHints.ToDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> CSharpReservedNames = new(StringComparer.Ordinal)
        {
            "Console", "RunScript", "Component", "GrasshopperDocument", "RhinoDocument", "Iteration",
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while", "var", "dynamic", "async", "await", "nameof", "when"
        };

        private static readonly HashSet<string> Python3ReservedNames = new(StringComparer.Ordinal)
        {
            "Console", "RunScript", "Component", "GrasshopperDocument", "RhinoDocument",
            "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class",
            "continue", "def", "del", "elif", "else", "except", "finally", "for", "from",
            "global", "if", "import", "in", "is", "lambda", "nonlocal", "not", "or", "pass",
            "raise", "return", "try", "while", "with", "yield"
        };

        public static bool TryNormalizeLanguage(string? raw, out string normalized)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                normalized = "csharp";
                return true;
            }

            switch (raw.Trim().ToLowerInvariant())
            {
                case "csharp":
                    normalized = "csharp";
                    return true;
                case "python3":
                    normalized = "python3";
                    return true;
                default:
                    normalized = "";
                    return false;
            }
        }

        public static bool TryNormalizeAccess(string? raw, out string normalized)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                normalized = "item";
                return true;
            }

            switch (raw.Trim().ToLowerInvariant())
            {
                case "item":
                    normalized = "item";
                    return true;
                case "list":
                case "twig":
                    normalized = "list";
                    return true;
                case "tree":
                    normalized = "tree";
                    return true;
                default:
                    normalized = "";
                    return false;
            }
        }

        public static bool TryNormalizeTypeHint(string? raw, out string normalized)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                normalized = "auto";
                return true;
            }

            if (CanonicalTypeHints.TryGetValue(raw.Trim(), out var canonical))
            {
                normalized = canonical;
                return true;
            }

            normalized = "";
            return false;
        }

        public static (bool Valid, string? ErrorCode, string? Message) ValidatePinsAndBody(
            string title,
            string body,
            IReadOnlyList<ScriptPinSpec> inputs,
            IReadOnlyList<ScriptPinSpec> outputs,
            int maxBodyBytes = 262_144)
            => ValidatePinsAndBody(title, body, inputs, outputs, "csharp", maxBodyBytes);

        public static (bool Valid, string? ErrorCode, string? Message) ValidatePinsAndBody(
            string title,
            string body,
            IReadOnlyList<ScriptPinSpec> inputs,
            IReadOnlyList<ScriptPinSpec> outputs,
            string language,
            int maxBodyBytes = 262_144)
        {
            if (!TryNormalizeLanguage(language, out var normLang))
            {
                return (false, "unsupported_script_language",
                    $"Unsupported script language '{language}'. Use 'csharp' or 'python3'.");
            }

            if (string.IsNullOrWhiteSpace(title))
            {
                return (false, "invalid_script_title", "Script 'title' must be a non-empty string.");
            }

            if (string.IsNullOrEmpty(body))
            {
                return (false, "invalid_script_body",
                    normLang == "python3"
                        ? "Script 'body' must be a non-empty Python 3 script."
                        : "Script 'body' must contain statements to execute inside RunScript(...).");
            }

            if (Gh2Json.Utf8ByteCount(body) > maxBodyBytes)
            {
                return (false, "script_body_too_large", $"Script body exceeds {maxBodyBytes} UTF-8 bytes.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pin in inputs)
            {
                var err = ValidatePinSpec(pin, "input", normLang, seen);
                if (err != null) return err.Value;
            }

            foreach (var pin in outputs)
            {
                var err = ValidatePinSpec(pin, "output", normLang, seen);
                if (err != null) return err.Value;
            }

            return (true, null, null);
        }

        public static (bool Valid, string? ErrorCode, string? Message) ValidatePinIdentifier(
            string name,
            string side,
            string language)
        {
            if (string.IsNullOrWhiteSpace(name) || !IdentifierPattern.IsMatch(name))
            {
                return (false, "invalid_pin_identifier",
                    $"Invalid {side} pin identifier '{name}'. Must match [A-Za-z_][A-Za-z0-9_]*.");
            }

            var reserved = language == "python3" ? Python3ReservedNames : CSharpReservedNames;
            if (reserved.Contains(name))
            {
                return (false, "reserved_pin_identifier",
                    $"{side} pin name '{name}' is a reserved name or {(language == "python3" ? "Python 3" : "C#")} keyword.");
            }

            return (true, null, null);
        }

        private static (bool Valid, string? ErrorCode, string? Message)? ValidatePinSpec(
            ScriptPinSpec pin,
            string side,
            string language,
            HashSet<string> seen)
        {
            var idCheck = ValidatePinIdentifier(pin.Name, side, language);
            if (!idCheck.Valid)
            {
                return idCheck;
            }

            if (!seen.Add(pin.Name))
            {
                return (false, "duplicate_pin_identifier", $"Duplicate pin identifier '{pin.Name}' across inputs/outputs.");
            }

            if (!TryNormalizeAccess(pin.Access, out _))
            {
                return (false, "unsupported_pin_access",
                    $"Unsupported pin access '{pin.Access}' on {side} '{pin.Name}'. Use 'item', 'list', or 'tree'.");
            }

            if (!TryNormalizeTypeHint(pin.TypeHint, out _))
            {
                return (false, "unsupported_type_hint",
                    $"Unsupported type_hint '{pin.TypeHint}' on {side} '{pin.Name}'. Allowed values: {string.Join(", ", AllowedTypeHints)}.");
            }

            return null;
        }

        private sealed class MutablePinState
        {
            public MutablePinState(Guid? existingParamId, string name, string access, string typeHint, bool hasWires, int? originalIndex)
            {
                ExistingParamId = existingParamId;
                Name = name;
                Access = access;
                TypeHint = typeHint;
                HasWires = hasWires;
                OriginalIndex = originalIndex;
            }

            public Guid? ExistingParamId { get; }
            public string Name { get; set; }
            public string Access { get; set; }
            public string TypeHint { get; set; }
            public bool HasWires { get; }
            public int? OriginalIndex { get; }
        }

        public static ScriptPinUpdatePlan PlanScriptPinUpdate(
            string language,
            IReadOnlyList<ExistingScriptPin> existingInputs,
            IReadOnlyList<ExistingScriptPin> existingOutputs,
            IReadOnlyList<ScriptPinSpec>? declarativeInputs,
            IReadOnlyList<ScriptPinSpec>? declarativeOutputs,
            IReadOnlyList<ScriptPinOpSpec>? pinOps,
            bool disconnectRemovedPins)
        {
            static ScriptPinUpdatePlan Fail(int status, string code, string message, IReadOnlyList<BlockedWiredPin>? blocked = null)
                => new(
                    Valid: false,
                    StatusCode: status,
                    ErrorCode: code,
                    Message: message,
                    FinalInputs: Array.Empty<PlannedScriptPin>(),
                    FinalOutputs: Array.Empty<PlannedScriptPin>(),
                    RemovedInputIds: Array.Empty<Guid>(),
                    RemovedOutputIds: Array.Empty<Guid>(),
                    BlockedWiredPins: blocked ?? Array.Empty<BlockedWiredPin>());

            if (!TryNormalizeLanguage(language, out var normLang))
            {
                return Fail(400, "unsupported_script_language", $"Unsupported script language '{language}'.");
            }

            if ((declarativeInputs != null || declarativeOutputs != null) && pinOps != null)
            {
                return Fail(400, "ambiguous_pin_update_mode",
                    "Cannot pass both declarative 'inputs'/'outputs' and imperative 'pin_ops' in the same gh2_update_script call.");
            }

            var removedInputs = new List<Guid>();
            var removedOutputs = new List<Guid>();
            var blockedWires = new List<BlockedWiredPin>();
            List<PlannedScriptPin> finalInputs;
            List<PlannedScriptPin> finalOutputs;

            if (pinOps != null)
            {
                var workInputs = existingInputs
                    .Select((p, idx) => new MutablePinState(p.ParamId, p.Name, NormalizeExistingAccess(p.Access), string.IsNullOrWhiteSpace(p.TypeHint) ? "auto" : p.TypeHint, p.HasWires, idx))
                    .ToList();
                var workOutputs = existingOutputs
                    .Select((p, idx) => new MutablePinState(p.ParamId, p.Name, NormalizeExistingAccess(p.Access), string.IsNullOrWhiteSpace(p.TypeHint) ? "auto" : p.TypeHint, p.HasWires, idx))
                    .ToList();

                for (var oi = 0; oi < pinOps.Count; oi++)
                {
                    var op = pinOps[oi];
                    var action = (op.Action ?? "").Trim().ToLowerInvariant();
                    var side = (op.Side ?? "").Trim().ToLowerInvariant();
                    if (side is not ("input" or "output"))
                    {
                        return Fail(400, "invalid_pin_op_side", $"pin_ops[{oi}].side '{op.Side}' must be 'input' or 'output'.");
                    }
                    if (action is not ("add" or "remove" or "rename" or "update"))
                    {
                        return Fail(400, "invalid_pin_op_action", $"pin_ops[{oi}].action '{op.Action}' must be 'add', 'remove', 'rename', or 'update'.");
                    }

                    var workList = side == "input" ? workInputs : workOutputs;
                    var removedList = side == "input" ? removedInputs : removedOutputs;

                    if (action == "add")
                    {
                        var addName = op.Name ?? "";
                        var idCheck = ValidatePinIdentifier(addName, side, normLang);
                        if (!idCheck.Valid)
                        {
                            return Fail(400, idCheck.ErrorCode!, idCheck.Message!);
                        }
                        if (!TryNormalizeAccess(op.Access, out var addAccess))
                        {
                            return Fail(400, "unsupported_pin_access",
                                $"Unsupported pin access '{op.Access}' on {side} '{addName}'. Use 'item', 'list', or 'tree'.");
                        }
                        if (!TryNormalizeTypeHint(op.TypeHint, out var addHint))
                        {
                            return Fail(400, "unsupported_type_hint",
                                $"Unsupported type_hint '{op.TypeHint}' on {side} '{addName}'. Allowed values: {string.Join(", ", AllowedTypeHints)}.");
                        }

                        var insertIdx = op.Index ?? workList.Count;
                        if (insertIdx < 0 || insertIdx > workList.Count)
                        {
                            return Fail(400, "pin_index_out_of_range",
                                $"pin_ops[{oi}].index {insertIdx} out of range [0..{workList.Count}] for {side} add.");
                        }

                        workList.Insert(insertIdx, new MutablePinState(null, addName, addAccess, addHint, false, null));
                        continue;
                    }

                    if (string.Equals(op.Name, "Console", StringComparison.Ordinal) ||
                        string.Equals(op.NewName, "Console", StringComparison.Ordinal))
                    {
                        return Fail(400, "reserved_pin_identifier", "Console output pin at physical index 0 cannot be removed or renamed.");
                    }

                    int targetIdx;
                    if (!string.IsNullOrWhiteSpace(op.ParamId))
                    {
                        if (!Guid.TryParse(op.ParamId, out var targetGuid))
                        {
                            return Fail(400, "invalid_pin_id", $"pin_ops[{oi}].param_id '{op.ParamId}' is not a valid GUID.");
                        }
                        targetIdx = workList.FindIndex(p => p.ExistingParamId == targetGuid);
                        if (targetIdx < 0)
                        {
                            return Fail(404, "pin_not_found", $"{side} pin with param_id '{targetGuid:D}' was not found.");
                        }
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(op.Name))
                        {
                            return Fail(400, "pin_selector_required", $"pin_ops[{oi}] ({action}) requires either 'param_id' or 'name'.");
                        }
                        var matches = workList
                            .Select((p, idx) => (Pin: p, Index: idx))
                            .Where(x => string.Equals(x.Pin.Name, op.Name, StringComparison.Ordinal))
                            .ToList();
                        if (matches.Count == 0)
                        {
                            return Fail(404, "pin_not_found", $"{side} pin '{op.Name}' was not found.");
                        }
                        if (matches.Count > 1)
                        {
                            return Fail(400, "ambiguous_pin_target", $"Multiple {side} pins named '{op.Name}' exist; specify 'param_id'.");
                        }
                        targetIdx = matches[0].Index;
                    }

                    var targetPin = workList[targetIdx];
                    if (action == "remove")
                    {
                        if (targetPin.HasWires && !disconnectRemovedPins && targetPin.ExistingParamId.HasValue)
                        {
                            blockedWires.Add(new BlockedWiredPin(targetPin.ExistingParamId.Value, side, targetPin.Name));
                            return Fail(409, "pin_has_active_wires",
                                $"Cannot remove wired {side} pin '{targetPin.Name}' without disconnect_removed_pins=true.",
                                blockedWires);
                        }
                        workList.RemoveAt(targetIdx);
                        if (targetPin.ExistingParamId.HasValue)
                        {
                            removedList.Add(targetPin.ExistingParamId.Value);
                        }
                        continue;
                    }

                    if (action == "rename")
                    {
                        var newName = op.NewName ?? "";
                        var idCheck = ValidatePinIdentifier(newName, side, normLang);
                        if (!idCheck.Valid)
                        {
                            return Fail(400, idCheck.ErrorCode!, idCheck.Message!);
                        }
                        targetPin.Name = newName;
                    }

                    if (op.Access != null)
                    {
                        if (!TryNormalizeAccess(op.Access, out var updatedAccess))
                        {
                            return Fail(400, "unsupported_pin_access",
                                $"Unsupported pin access '{op.Access}' on {side} '{targetPin.Name}'. Use 'item', 'list', or 'tree'.");
                        }
                        targetPin.Access = updatedAccess;
                    }

                    if (op.TypeHint != null)
                    {
                        if (!TryNormalizeTypeHint(op.TypeHint, out var updatedHint))
                        {
                            return Fail(400, "unsupported_type_hint",
                                $"Unsupported type_hint '{op.TypeHint}' on {side} '{targetPin.Name}'. Allowed values: {string.Join(", ", AllowedTypeHints)}.");
                        }
                        targetPin.TypeHint = updatedHint;
                    }

                    if (action == "update" && op.Index.HasValue)
                    {
                        var destIdx = op.Index.Value;
                        if (destIdx < 0 || destIdx >= workList.Count)
                        {
                            return Fail(400, "pin_index_out_of_range",
                                $"pin_ops[{oi}].index {destIdx} out of range [0..{workList.Count - 1}] for {side} reorder.");
                        }
                        if (destIdx != targetIdx)
                        {
                            workList.RemoveAt(targetIdx);
                            workList.Insert(destIdx, targetPin);
                        }
                    }
                }

                finalInputs = workInputs
                    .Select(p => new PlannedScriptPin(p.ExistingParamId, p.Name, p.Access, p.TypeHint, p.OriginalIndex))
                    .ToList();
                finalOutputs = workOutputs
                    .Select(p => new PlannedScriptPin(p.ExistingParamId, p.Name, p.Access, p.TypeHint, p.OriginalIndex))
                    .ToList();
            }
            else
            {
                var inSideErr = PlanDeclarativeSide(
                    "input", normLang, existingInputs, declarativeInputs, disconnectRemovedPins,
                    out finalInputs, removedInputs, blockedWires);
                if (inSideErr != null)
                {
                    return Fail(inSideErr.Value.Status, inSideErr.Value.Code, inSideErr.Value.Message);
                }

                var outSideErr = PlanDeclarativeSide(
                    "output", normLang, existingOutputs, declarativeOutputs, disconnectRemovedPins,
                    out finalOutputs, removedOutputs, blockedWires);
                if (outSideErr != null)
                {
                    return Fail(outSideErr.Value.Status, outSideErr.Value.Code, outSideErr.Value.Message);
                }

                if (blockedWires.Count > 0)
                {
                    var desc = string.Join(", ", blockedWires.Select(b => $"{b.Side} '{b.Name}' ({b.ParamId:D})"));
                    return Fail(409, "pin_has_active_wires",
                        $"Cannot remove wired pin(s) without disconnect_removed_pins=true: {desc}.",
                        blockedWires);
                }
            }

            // Final cross-side identifier & uniqueness validation
            var seenFinal = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (pin, side) in finalInputs.Select(p => (p, "input")).Concat(finalOutputs.Select(p => (p, "output"))))
            {
                var idCheck = ValidatePinIdentifier(pin.Name, side, normLang);
                if (!idCheck.Valid)
                {
                    return Fail(400, idCheck.ErrorCode!, idCheck.Message!);
                }
                if (!seenFinal.Add(pin.Name))
                {
                    return Fail(400, "duplicate_pin_identifier",
                        $"Duplicate resulting pin identifier '{pin.Name}' across inputs/outputs.");
                }
            }

            return new ScriptPinUpdatePlan(
                Valid: true,
                StatusCode: 200,
                ErrorCode: null,
                Message: null,
                FinalInputs: finalInputs,
                FinalOutputs: finalOutputs,
                RemovedInputIds: removedInputs,
                RemovedOutputIds: removedOutputs,
                BlockedWiredPins: Array.Empty<BlockedWiredPin>());
        }

        private static string NormalizeExistingAccess(string? access)
            => TryNormalizeAccess(access, out var norm) ? norm : "item";

        private static (int Status, string Code, string Message)? PlanDeclarativeSide(
            string side,
            string language,
            IReadOnlyList<ExistingScriptPin> existing,
            IReadOnlyList<ScriptPinSpec>? desired,
            bool disconnectRemovedPins,
            out List<PlannedScriptPin> planned,
            List<Guid> removedIds,
            List<BlockedWiredPin> blockedWires)
        {
            planned = new List<PlannedScriptPin>();
            if (desired == null)
            {
                for (var i = 0; i < existing.Count; i++)
                {
                    var e = existing[i];
                    planned.Add(new PlannedScriptPin(e.ParamId, e.Name, NormalizeExistingAccess(e.Access), string.IsNullOrWhiteSpace(e.TypeHint) ? "auto" : e.TypeHint, i));
                }
                return null;
            }

            var byId = new Dictionary<Guid, (ExistingScriptPin Pin, int Index)>();
            var byName = new Dictionary<string, List<(ExistingScriptPin Pin, int Index)>>(StringComparer.Ordinal);
            for (var i = 0; i < existing.Count; i++)
            {
                var e = existing[i];
                byId[e.ParamId] = (e, i);
                if (!byName.TryGetValue(e.Name, out var list))
                {
                    list = new List<(ExistingScriptPin, int)>();
                    byName[e.Name] = list;
                }
                list.Add((e, i));
            }

            var matchedIds = new HashSet<Guid>();
            foreach (var spec in desired)
            {
                (ExistingScriptPin Pin, int Index)? matched = null;
                if (!string.IsNullOrWhiteSpace(spec.ParamId))
                {
                    if (!Guid.TryParse(spec.ParamId, out var pid) || !byId.TryGetValue(pid, out var foundById))
                    {
                        return (404, "pin_not_found", $"Declarative {side} param_id '{spec.ParamId}' was not found on script component.");
                    }

                    if (!string.IsNullOrEmpty(spec.Name) && !string.Equals(spec.Name, foundById.Pin.Name, StringComparison.Ordinal))
                    {
                        return (400, "rename_requires_pin_ops",
                            $"Declarative {side} entry matched param_id '{pid:D}' ('{foundById.Pin.Name}') with different name '{spec.Name}'. Use pin_ops with action='rename' to rename existing pins.");
                    }

                    matched = foundById;
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(spec.Name))
                    {
                        return (400, "invalid_pin_identifier", $"Declarative {side} entry must specify a non-empty 'name' or 'param_id'.");
                    }

                    if (byName.TryGetValue(spec.Name, out var nameMatches))
                    {
                        if (nameMatches.Count > 1)
                        {
                            return (400, "ambiguous_pin_target",
                                $"Multiple existing {side} pins share name '{spec.Name}'; specify 'param_id' to identify the target explicitly.");
                        }
                        matched = nameMatches[0];
                    }
                }

                if (matched.HasValue)
                {
                    var m = matched.Value;
                    if (!matchedIds.Add(m.Pin.ParamId))
                    {
                        return (400, "duplicate_pin_target",
                            $"Declarative {side} list references existing pin '{m.Pin.Name}' ({m.Pin.ParamId:D}) more than once.");
                    }

                    var finalAccess = spec.Access != null
                        ? (TryNormalizeAccess(spec.Access, out var aNorm) ? aNorm : "")
                        : NormalizeExistingAccess(m.Pin.Access);
                    if (string.IsNullOrEmpty(finalAccess))
                    {
                        return (400, "unsupported_pin_access",
                            $"Unsupported pin access '{spec.Access}' on {side} '{m.Pin.Name}'. Use 'item', 'list', or 'tree'.");
                    }

                    string finalHint;
                    if (spec.TypeHint != null)
                    {
                        if (!TryNormalizeTypeHint(spec.TypeHint, out var hNorm))
                        {
                            return (400, "unsupported_type_hint",
                                $"Unsupported type_hint '{spec.TypeHint}' on {side} '{m.Pin.Name}'. Allowed values: {string.Join(", ", AllowedTypeHints)}.");
                        }
                        finalHint = hNorm;
                    }
                    else
                    {
                        finalHint = string.IsNullOrWhiteSpace(m.Pin.TypeHint) ? "auto" : m.Pin.TypeHint;
                    }

                    planned.Add(new PlannedScriptPin(m.Pin.ParamId, m.Pin.Name, finalAccess, finalHint, m.Index));
                }
                else
                {
                    var idCheck = ValidatePinIdentifier(spec.Name, side, language);
                    if (!idCheck.Valid)
                    {
                        return (400, idCheck.ErrorCode!, idCheck.Message!);
                    }

                    if (!TryNormalizeAccess(spec.Access, out var newAccess))
                    {
                        return (400, "unsupported_pin_access",
                            $"Unsupported pin access '{spec.Access}' on {side} '{spec.Name}'. Use 'item', 'list', or 'tree'.");
                    }

                    if (!TryNormalizeTypeHint(spec.TypeHint, out var newHint))
                    {
                        return (400, "unsupported_type_hint",
                            $"Unsupported type_hint '{spec.TypeHint}' on {side} '{spec.Name}'. Allowed values: {string.Join(", ", AllowedTypeHints)}.");
                    }

                    planned.Add(new PlannedScriptPin(null, spec.Name, newAccess, newHint, null));
                }
            }

            foreach (var e in existing)
            {
                if (!matchedIds.Contains(e.ParamId))
                {
                    if (string.Equals(e.Name, "Console", StringComparison.Ordinal))
                    {
                        return (400, "reserved_pin_identifier", "Console output pin cannot be removed.");
                    }
                    removedIds.Add(e.ParamId);
                    if (e.HasWires && !disconnectRemovedPins)
                    {
                        blockedWires.Add(new BlockedWiredPin(e.ParamId, side, e.Name));
                    }
                }
            }

            return null;
        }
    }
}
