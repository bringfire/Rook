using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rook.Gh2
{
    public sealed record ParsedXyz(double X, double Y, double Z);

    public sealed record ParsedInterval(double T0, double T1);

    public sealed record ParsedPlaneSpec(
        string Preset,
        ParsedXyz? Origin,
        ParsedXyz? XAxis,
        ParsedXyz? YAxis,
        ParsedXyz? Normal);

    public sealed record ParsedColourRgba(byte R, byte G, byte B, byte A);

    public sealed record ModifierPatchSpec(
        bool? Graft,
        bool? Flatten,
        bool? Simplify,
        bool? Reverse,
        bool? RemoveNulls,
        bool? RemoveEmptyTwigs,
        bool? RemoveInvalidItems,
        bool? Sort,
        bool HasExpression,
        string? Expression,
        string? Access);

    public sealed record InspectTwigEntry(
        object FullTwig,
        object StrippedTwig,
        bool HasMeta);

    /// <summary>
    /// Tracks intra-batch temporary object types and simulated incoming wires across Phase 1 edit pre-validation.
    /// </summary>
    public sealed class BatchWireOverlay
    {
        private readonly Dictionary<string, (Guid IoId, Type? ClrType)> _temps = new(StringComparer.Ordinal);
        private readonly HashSet<string> _removedKeys = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _incomingByTargetParam = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, HashSet<string>> _targetsByObject = new(StringComparer.OrdinalIgnoreCase);

        public static string ExistingObjectKey(Guid instanceId) => instanceId.ToString("D");
        public static string ExistingParamKey(Guid paramId) => paramId.ToString("D");
        public static string TempParamKey(string tempId, string selector) => $"temp:{tempId}:{selector}";

        public void RegisterTemp(string tempId, Guid ioId, Type? clrType)
        {
            _temps[tempId] = (ioId, clrType);
        }

        public bool TryGetTemp(string tempId, out Guid ioId, out Type? clrType)
        {
            if (_temps.TryGetValue(tempId, out var info))
            {
                ioId = info.IoId;
                clrType = info.ClrType;
                return true;
            }
            ioId = Guid.Empty;
            clrType = null;
            return false;
        }

        public bool IsTemp(string? idOrTemp) => !string.IsNullOrWhiteSpace(idOrTemp) && _temps.ContainsKey(idOrTemp);

        public bool IsRemoved(string? idOrTemp) => !string.IsNullOrWhiteSpace(idOrTemp) && _removedKeys.Contains(idOrTemp);

        public void SeedExistingIncomingWires(string objectKey, string paramKey, IEnumerable<string> liveSourceParamKeys)
        {
            if (_incomingByTargetParam.ContainsKey(paramKey))
            {
                return;
            }

            _incomingByTargetParam[paramKey] = new HashSet<string>(liveSourceParamKeys, StringComparer.OrdinalIgnoreCase);
            if (!_targetsByObject.TryGetValue(objectKey, out var paramKeys))
            {
                paramKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _targetsByObject[objectKey] = paramKeys;
            }
            paramKeys.Add(paramKey);
        }

        public void RecordConnect(string srcParamKey, string dstObjectKey, string dstParamKey)
        {
            if (!_incomingByTargetParam.TryGetValue(dstParamKey, out var sources))
            {
                sources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _incomingByTargetParam[dstParamKey] = sources;
            }
            sources.Add(srcParamKey);

            if (!_targetsByObject.TryGetValue(dstObjectKey, out var paramKeys))
            {
                paramKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _targetsByObject[dstObjectKey] = paramKeys;
            }
            paramKeys.Add(dstParamKey);
        }

        public void RecordDisconnect(string srcParamKey, string dstParamKey)
        {
            if (_incomingByTargetParam.TryGetValue(dstParamKey, out var sources))
            {
                sources.Remove(srcParamKey);
            }
        }

        public void ClearIncomingWires(string dstParamKey)
        {
            if (_incomingByTargetParam.TryGetValue(dstParamKey, out var sources))
            {
                sources.Clear();
            }
        }

        public void RecordRemoveObject(string objectKey, IEnumerable<string> ownedParamKeys)
        {
            _removedKeys.Add(objectKey);
            var ownedSet = new HashSet<string>(ownedParamKeys, StringComparer.OrdinalIgnoreCase);
            if (_targetsByObject.TryGetValue(objectKey, out var tracked))
            {
                foreach (var pk in tracked)
                {
                    ownedSet.Add(pk);
                }
            }

            foreach (var pk in ownedSet)
            {
                _incomingByTargetParam.Remove(pk);
            }

            foreach (var entry in _incomingByTargetParam.Values)
            {
                entry.RemoveWhere(src => ownedSet.Contains(src));
            }

            _targetsByObject.Remove(objectKey);
        }

        public bool HasIncomingWires(string dstParamKey)
            => _incomingByTargetParam.TryGetValue(dstParamKey, out var sources) && sources.Count > 0;
    }

    /// <summary>
    /// Pure parsing, validation, color/path conversion, and metadata budget helpers for Slice 2 GH2 operations.
    /// </summary>
    public static class Gh2EditValueParsers
    {
        private static readonly HashSet<string> SupportedTypeHints = new(StringComparer.OrdinalIgnoreCase)
        {
            "auto",
            "number",
            "integer",
            "text",
            "bool",
            "point3d",
            "vector3d",
            "plane",
            "interval",
            "colour",
        };

        public static bool IsSupportedTypeHint(string? typeHint)
            => string.IsNullOrWhiteSpace(typeHint) || SupportedTypeHints.Contains(typeHint.Trim());

        public static bool TryParseColourRgba(
            JsonElement opItem,
            out byte r,
            out byte g,
            out byte b,
            out byte a,
            out string errorCode,
            out string errorMsg)
        {
            r = g = b = 0;
            a = 255;
            errorCode = "";
            errorMsg = "";

            var hasRgba = opItem.TryGetProperty("rgba", out var rgbaEl) && rgbaEl.ValueKind != JsonValueKind.Null;
            var hasHex = opItem.TryGetProperty("hex", out var hexEl) && hexEl.ValueKind != JsonValueKind.Null;
            if (hasRgba && hasHex)
            {
                errorCode = "conflicting_colour_fields";
                errorMsg = "Specify either 'rgba' or 'hex', not both.";
                return false;
            }
            if (!hasRgba && !hasHex)
            {
                errorCode = "missing_colour_value";
                errorMsg = "set_colour requires 'rgba' ([r,g,b] or [r,g,b,a]) or 'hex' (#RRGGBB or #RRGGBBAA).";
                return false;
            }

            if (TryParseColourElement(hasRgba ? rgbaEl : hexEl, out r, out g, out b, out a, out errorMsg))
            {
                return true;
            }

            errorCode = "invalid_colour_value";
            return false;
        }

        public static bool TryParseColourElement(
            JsonElement el,
            out byte r,
            out byte g,
            out byte b,
            out byte a,
            out string errorMsg)
        {
            r = g = b = 0;
            a = 255;
            errorMsg = "";

            if (el.ValueKind == JsonValueKind.Array)
            {
                var arr = el.EnumerateArray().ToList();
                if (arr.Count != 3 && arr.Count != 4)
                {
                    errorMsg = "Colour array must contain 3 or 4 integers in [0..255].";
                    return false;
                }

                var vals = new byte[4] { 0, 0, 0, 255 };
                for (var i = 0; i < arr.Count; i++)
                {
                    if (arr[i].ValueKind != JsonValueKind.Number || !arr[i].TryGetInt32(out var ch) || ch < 0 || ch > 255)
                    {
                        errorMsg = $"Colour channel[{i}] must be an integer in [0..255].";
                        return false;
                    }
                    vals[i] = (byte)ch;
                }
                r = vals[0];
                g = vals[1];
                b = vals[2];
                a = vals[3];
                return true;
            }

            if (el.ValueKind == JsonValueKind.String)
            {
                var raw = (el.GetString() ?? "").Trim();
                if (!raw.StartsWith('#'))
                {
                    errorMsg = $"Invalid hex colour '{raw}'; expected #RRGGBB or #RRGGBBAA.";
                    return false;
                }
                var digits = raw[1..];
                if (digits.Length != 6 && digits.Length != 8)
                {
                    errorMsg = $"Invalid hex colour '{raw}'; expected #RRGGBB or #RRGGBBAA.";
                    return false;
                }

                if (!byte.TryParse(digits[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) ||
                    !byte.TryParse(digits[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) ||
                    !byte.TryParse(digits[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                {
                    errorMsg = $"Invalid hex digits in colour '{raw}'.";
                    return false;
                }
                if (digits.Length == 8 &&
                    !byte.TryParse(digits[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out a))
                {
                    errorMsg = $"Invalid alpha hex digits in colour '{raw}'.";
                    return false;
                }
                return true;
            }

            errorMsg = "Colour value must be an [r,g,b(,a)] integer array or #RRGGBB(AA) hex string.";
            return false;
        }

        public static bool TryParseGhPath(string? raw, out int[] indices, out string errorMsg)
        {
            indices = Array.Empty<int>();
            errorMsg = "";
            if (string.IsNullOrWhiteSpace(raw))
            {
                errorMsg = "Path string cannot be empty.";
                return false;
            }

            var trimmed = raw.Trim();
            if (trimmed.StartsWith('{') || trimmed.EndsWith('}'))
            {
                if (!trimmed.StartsWith('{') || !trimmed.EndsWith('}'))
                {
                    errorMsg = $"Malformed path '{raw}': unmatched braces.";
                    return false;
                }
                trimmed = trimmed[1..^1].Trim();
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                errorMsg = $"Malformed path '{raw}': empty branch indices.";
                return false;
            }

            var parts = trimmed.Split(';');
            var parsed = new int[parts.Length];
            for (var i = 0; i < parts.Length; i++)
            {
                var seg = parts[i].Trim();
                if (string.IsNullOrEmpty(seg) ||
                    !int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ||
                    val < 0)
                {
                    errorMsg = $"Invalid path segment '{parts[i]}' in '{raw}'; indices must be integers >= 0.";
                    return false;
                }
                parsed[i] = val;
            }

            indices = parsed;
            return true;
        }

        public static bool ValidateModifierPatch(
            bool currentGraft,
            bool currentFlatten,
            JsonElement opItem,
            out ModifierPatchSpec patch,
            out string errorCode,
            out string errorMsg)
        {
            patch = new ModifierPatchSpec(null, null, null, null, null, null, null, null, false, null, null);
            errorCode = "";
            errorMsg = "";

            if (opItem.TryGetProperty("invert", out var invertEl) && invertEl.ValueKind != JsonValueKind.Null)
            {
                errorCode = "unsupported_modifier";
                errorMsg = "Grasshopper 2 Modifiers do not include an 'invert' boolean flag; use an expression or logic component instead.";
                return false;
            }

            bool TryReadOptionalBool(string key, out bool? val, out string badMsg)
            {
                val = null;
                badMsg = "";
                if (!opItem.TryGetProperty(key, out var prop) || prop.ValueKind == JsonValueKind.Null)
                {
                    return true;
                }
                if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    val = prop.GetBoolean();
                    return true;
                }
                badMsg = $"Modifier '{key}' must be a boolean.";
                return false;
            }

            if (!TryReadOptionalBool("graft", out var graft, out var err) ||
                !TryReadOptionalBool("flatten", out var flatten, out err) ||
                !TryReadOptionalBool("simplify", out var simplify, out err) ||
                !TryReadOptionalBool("reverse", out var reverse, out err) ||
                !TryReadOptionalBool("remove_nulls", out var removeNulls, out err) ||
                !TryReadOptionalBool("remove_empty_twigs", out var removeEmptyTwigs, out err) ||
                !TryReadOptionalBool("remove_invalid_items", out var removeInvalidItems, out err) ||
                !TryReadOptionalBool("sort", out var sort, out err))
            {
                errorCode = "invalid_modifier_value";
                errorMsg = err;
                return false;
            }

            var hasExpr = opItem.TryGetProperty("expression", out var exprEl);
            string? exprText = null;
            if (hasExpr && exprEl.ValueKind != JsonValueKind.Null)
            {
                if (exprEl.ValueKind != JsonValueKind.String)
                {
                    errorCode = "invalid_modifier_value";
                    errorMsg = "Modifier 'expression' must be a string or null to clear.";
                    return false;
                }
                exprText = exprEl.GetString();
            }

            string? accessStr = null;
            if (opItem.TryGetProperty("access", out var accEl) && accEl.ValueKind != JsonValueKind.Null)
            {
                if (accEl.ValueKind != JsonValueKind.String)
                {
                    errorCode = "invalid_modifier_value";
                    errorMsg = "Modifier 'access' must be one of: item, list, twig, tree.";
                    return false;
                }
                accessStr = (accEl.GetString() ?? "").Trim().ToLowerInvariant();
                if (accessStr is not ("item" or "list" or "twig" or "tree"))
                {
                    errorCode = "invalid_modifier_value";
                    errorMsg = $"Invalid access '{accessStr}'; expected item, list, twig, or tree.";
                    return false;
                }
            }

            var anyField = graft.HasValue || flatten.HasValue || simplify.HasValue || reverse.HasValue ||
                removeNulls.HasValue || removeEmptyTwigs.HasValue || removeInvalidItems.HasValue || sort.HasValue ||
                hasExpr || accessStr != null;
            if (!anyField)
            {
                errorCode = "empty_modifier_patch";
                errorMsg = "set_modifiers requires at least one modifier field (graft, flatten, simplify, reverse, remove_nulls, remove_empty_twigs, remove_invalid_items, sort, expression, or access).";
                return false;
            }

            var effectiveGraft = graft ?? currentGraft;
            var effectiveFlatten = flatten ?? currentFlatten;
            if (effectiveGraft && effectiveFlatten)
            {
                errorCode = "conflicting_modifiers";
                errorMsg = "Graft and Flatten cannot both be enabled simultaneously on a parameter.";
                return false;
            }

            patch = new ModifierPatchSpec(
                graft,
                flatten,
                simplify,
                reverse,
                removeNulls,
                removeEmptyTwigs,
                removeInvalidItems,
                sort,
                hasExpr,
                exprText,
                accessStr);
            return true;
        }

        public static string InferHintFromClrTypeFullName(string? targetClrTypeFullName)
        {
            return targetClrTypeFullName switch
            {
                "System.Double" or "System.Single" or "System.Decimal" => "number",
                "System.Int32" or "System.Int64" => "integer",
                "System.String" => "text",
                "System.Boolean" => "bool",
                "Rhino.Geometry.Point3d" => "point3d",
                "Rhino.Geometry.Vector3d" => "vector3d",
                "Rhino.Geometry.Plane" => "plane",
                "Rhino.Geometry.Interval" => "interval",
                "Grasshopper2.Types.Colour.Colour" => "colour",
                _ => "auto",
            };
        }

        public static bool TryParseStructuredPersistentValue(
            JsonElement el,
            string? requestedHint,
            string? targetClrTypeFullName,
            out string resolvedHint,
            out object? value,
            out string errorMsg)
        {
            resolvedHint = "auto";
            value = null;
            errorMsg = "";

            if (el.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            var hint = string.IsNullOrWhiteSpace(requestedHint) ? "auto" : requestedHint.Trim().ToLowerInvariant();
            if (!SupportedTypeHints.Contains(hint))
            {
                errorMsg = $"Unsupported type_hint '{requestedHint}'.";
                return false;
            }

            if (hint == "auto")
            {
                hint = InferHintFromClrTypeFullName(targetClrTypeFullName);
                if (hint == "auto")
                {
                    hint = el.ValueKind switch
                    {
                        JsonValueKind.True or JsonValueKind.False => "bool",
                        JsonValueKind.Number => "number",
                        JsonValueKind.String => "text",
                        _ => "auto",
                    };
                }
            }

            resolvedHint = hint;
            switch (hint)
            {
                case "number":
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var d) && !double.IsNaN(d) && !double.IsInfinity(d))
                    {
                        value = d;
                        return true;
                    }
                    errorMsg = $"Value '{el}' cannot be converted to finite number.";
                    return false;
                }
                case "integer":
                {
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var iv))
                    {
                        value = iv;
                        return true;
                    }
                    errorMsg = $"Value '{el}' cannot be converted to 32-bit integer.";
                    return false;
                }
                case "bool":
                {
                    if (el.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        value = el.GetBoolean();
                        return true;
                    }
                    errorMsg = $"Value '{el}' is not a boolean.";
                    return false;
                }
                case "text":
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        value = el.GetString() ?? "";
                        return true;
                    }
                    if (el.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                    {
                        value = el.ToString();
                        return true;
                    }
                    errorMsg = $"Value '{el}' cannot be converted to text.";
                    return false;
                }
                case "point3d":
                case "vector3d":
                {
                    if (TryParseXyz(el, out var x, out var y, out var z, out errorMsg))
                    {
                        value = new ParsedXyz(x, y, z);
                        return true;
                    }
                    return false;
                }
                case "interval":
                {
                    if (TryParseInterval(el, out var interval, out errorMsg))
                    {
                        value = interval;
                        return true;
                    }
                    return false;
                }
                case "plane":
                {
                    if (TryParsePlane(el, out var plane, out errorMsg))
                    {
                        value = plane;
                        return true;
                    }
                    return false;
                }
                case "colour":
                {
                    if (TryParseColourElement(el, out var r, out var g, out var b, out var a, out errorMsg))
                    {
                        value = new ParsedColourRgba(r, g, b, a);
                        return true;
                    }
                    return false;
                }
                default:
                    errorMsg = $"Cannot infer concrete GH2 type for structured value '{el}'; specify 'type_hint'.";
                    return false;
            }
        }

        private static bool TryParseXyz(JsonElement el, out double x, out double y, out double z, out string errorMsg)
        {
            x = y = z = 0;
            errorMsg = "";
            if (el.ValueKind == JsonValueKind.Array)
            {
                var arr = el.EnumerateArray().ToList();
                if (arr.Count != 3 ||
                    !TryFiniteDouble(arr[0], out x) ||
                    !TryFiniteDouble(arr[1], out y) ||
                    !TryFiniteDouble(arr[2], out z))
                {
                    errorMsg = "Point3d/Vector3d array must be [x, y, z] finite numbers.";
                    return false;
                }
                return true;
            }

            if (el.ValueKind == JsonValueKind.Object &&
                TryReadNumProp(el, "x", out x) &&
                TryReadNumProp(el, "y", out y) &&
                TryReadNumProp(el, "z", out z))
            {
                return true;
            }

            errorMsg = "Point3d/Vector3d must be [x, y, z] or { x, y, z }.";
            return false;
        }

        private static bool TryParseInterval(JsonElement el, out ParsedInterval interval, out string errorMsg)
        {
            interval = new ParsedInterval(0, 0);
            errorMsg = "";
            if (el.ValueKind == JsonValueKind.Array)
            {
                var arr = el.EnumerateArray().ToList();
                if (arr.Count == 2 && TryFiniteDouble(arr[0], out var a) && TryFiniteDouble(arr[1], out var b))
                {
                    interval = new ParsedInterval(a, b);
                    return true;
                }
            }
            else if (el.ValueKind == JsonValueKind.Object)
            {
                if ((TryReadNumProp(el, "min", out var t0) || TryReadNumProp(el, "t0", out t0)) &&
                    (TryReadNumProp(el, "max", out var t1) || TryReadNumProp(el, "t1", out t1)))
                {
                    interval = new ParsedInterval(t0, t1);
                    return true;
                }
            }

            errorMsg = "Interval must be [t0, t1], { min, max }, or { t0, t1 }.";
            return false;
        }

        private static bool TryParsePlane(JsonElement el, out ParsedPlaneSpec plane, out string errorMsg)
        {
            plane = new ParsedPlaneSpec("", null, null, null, null);
            errorMsg = "";

            if (el.ValueKind == JsonValueKind.String)
            {
                switch ((el.GetString() ?? "").Trim().ToLowerInvariant())
                {
                    case "xy":
                    case "worldxy":
                        plane = new ParsedPlaneSpec("xy", null, null, null, null);
                        return true;
                    case "xz":
                    case "worldxz":
                        plane = new ParsedPlaneSpec("xz", null, null, null, null);
                        return true;
                    case "yz":
                    case "worldyz":
                        plane = new ParsedPlaneSpec("yz", null, null, null, null);
                        return true;
                }
            }

            if (el.ValueKind == JsonValueKind.Object)
            {
                if (!el.TryGetProperty("origin", out var origEl) || !TryParseXyz(origEl, out var ox, out var oy, out var oz, out errorMsg))
                {
                    if (string.IsNullOrEmpty(errorMsg)) errorMsg = "Plane object requires valid 'origin'.";
                    return false;
                }
                var origin = new ParsedXyz(ox, oy, oz);

                if (el.TryGetProperty("x_axis", out var xEl) && el.TryGetProperty("y_axis", out var yEl))
                {
                    if (!TryParseXyz(xEl, out var xx, out var xy, out var xz, out errorMsg) ||
                        !TryParseXyz(yEl, out var yx, out var yy, out var yz, out errorMsg))
                    {
                        return false;
                    }
                    if ((Math.Abs(xx) + Math.Abs(xy) + Math.Abs(xz)) < 1e-12 ||
                        (Math.Abs(yx) + Math.Abs(yy) + Math.Abs(yz)) < 1e-12)
                    {
                        errorMsg = "Plane x_axis and y_axis must be non-zero.";
                        return false;
                    }
                    plane = new ParsedPlaneSpec("axes", origin, new ParsedXyz(xx, xy, xz), new ParsedXyz(yx, yy, yz), null);
                    return true;
                }

                if (el.TryGetProperty("normal", out var nEl))
                {
                    if (!TryParseXyz(nEl, out var nx, out var ny, out var nz, out errorMsg))
                    {
                        return false;
                    }
                    if ((Math.Abs(nx) + Math.Abs(ny) + Math.Abs(nz)) < 1e-12)
                    {
                        errorMsg = "Plane normal must be non-zero.";
                        return false;
                    }
                    plane = new ParsedPlaneSpec("normal", origin, null, null, new ParsedXyz(nx, ny, nz));
                    return true;
                }
            }

            errorMsg = "Plane must be 'xy'|'xz'|'yz', { origin, normal }, or { origin, x_axis, y_axis }.";
            return false;
        }

        private static bool TryFiniteDouble(JsonElement el, out double val)
        {
            val = 0;
            return el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out val) && !double.IsNaN(val) && !double.IsInfinity(val);
        }

        private static bool TryReadNumProp(JsonElement obj, string name, out double val)
        {
            val = 0;
            return obj.TryGetProperty(name, out var prop) && TryFiniteDouble(prop, out val);
        }

        /// <summary>
        /// Pages twigs within maxBytes, falling back cleanly to metadata-free serialization at startOffset
        /// before emitting 413 response_item_exceeds_byte_budget on an indivisible twig.
        /// </summary>
        public static Gh2Result BuildPagedInspectWithMetaFallback(
            int maxBytes,
            IReadOnlyList<InspectTwigEntry> twigEntries,
            int startOffset,
            string hostGenerationId,
            string versionKey,
            string filterHash,
            Func<IReadOnlyList<object>, int, int, string?, int, Dictionary<string, object?>> buildData,
            int? totalItemCount = null,
            int sliceBaseOffset = 0)
        {
            var resolvedTotalCount = totalItemCount ?? twigEntries.Count;
            var fullList = twigEntries.Select(t => t.FullTwig).ToList();
            var firstAttempt = Gh2Responses.BuildPagedEnvelopeWindow(
                maxBytes,
                fullList,
                sliceBaseOffset,
                resolvedTotalCount,
                startOffset,
                hostGenerationId,
                "inspect_output",
                versionKey,
                filterHash,
                buildData);

            var localStart = startOffset - sliceBaseOffset;
            if (firstAttempt.StatusCode == 413 &&
                localStart >= 0 &&
                localStart < twigEntries.Count &&
                twigEntries[localStart].HasMeta)
            {
                var fallbackList = new List<object>(twigEntries.Count);
                for (var i = 0; i < twigEntries.Count; i++)
                {
                    fallbackList.Add(i == localStart ? twigEntries[i].StrippedTwig : twigEntries[i].FullTwig);
                }

                return Gh2Responses.BuildPagedEnvelopeWindow(
                    maxBytes,
                    fallbackList,
                    sliceBaseOffset,
                    resolvedTotalCount,
                    startOffset,
                    hostGenerationId,
                    "inspect_output",
                    versionKey,
                    filterHash,
                    buildData);
            }

            return firstAttempt;
        }

        private static readonly char[] IllegalRhinoLayerChars = { '<', '>', '"', '|', '?', '*' };

        public static bool ValidateRhinoLayerPath(string? layer, out string errorMsg)
        {
            errorMsg = "";
            if (layer == null)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(layer))
            {
                errorMsg = "Layer path cannot be empty or whitespace.";
                return false;
            }

            if (layer.Any(c => char.IsControl(c) || IllegalRhinoLayerChars.Contains(c)))
            {
                errorMsg = $"Layer path '{layer}' contains illegal Rhino layer characters.";
                return false;
            }

            var parts = layer.Split("::", StringSplitOptions.None);
            foreach (var part in parts)
            {
                if (string.IsNullOrWhiteSpace(part))
                {
                    errorMsg = $"Layer path '{layer}' contains an empty hierarchy segment.";
                    return false;
                }
            }

            return true;
        }

        public static Guid DeriveDeterministicBakeProcessGuid(Guid sourceParamId, string bakeKey)
        {
            var canonical = $"gh2-port|{sourceParamId:D}|{bakeKey}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            Span<byte> guidBytes = stackalloc byte[16];
            hash.AsSpan(0, 16).CopyTo(guidBytes);
            return new Guid(guidBytes);
        }

        public static Guid DeriveLegacyDocScopedBakeProcessGuid(Guid gh2DocIdentity, Guid sourceParamId, string bakeKey)
        {
            var canonical = $"{gh2DocIdentity:D}|{sourceParamId:D}|{bakeKey}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
            Span<byte> guidBytes = stackalloc byte[16];
            hash.AsSpan(0, 16).CopyTo(guidBytes);
            return new Guid(guidBytes);
        }

        public const int MaxClusterTraversalDepth = 8;

        private static readonly (string Name, byte R, byte G, byte B, bool ExcludeFromNearest)[] OpenColorFamilyPalette =
        {
            ("Gray",   173, 181, 189, false),
            ("Red",    255, 107, 107, false),
            ("Pink",   240, 101, 149, false),
            ("Grape",  204,  93, 232, false),
            ("Violet", 132,  94, 247, false),
            ("Indigo",  92, 124, 250, false),
            ("Blue",    51, 154, 240, false),
            ("Cyan",    34, 184, 207, false),
            ("Teal",    32, 201, 151, false),
            ("Green",   81, 207, 102, false),
            ("Lime",   148, 216,  45, false),
            ("Yellow", 252, 196,  25, false),
            ("Orange", 255, 146,  43, false),
            ("Flat",   189, 189, 189, true),
        };

        private static readonly Dictionary<string, string> CanonicalOpenColorFamilies =
            BuildOpenColorFamilyMap();

        private static Dictionary<string, string> BuildOpenColorFamilyMap()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in OpenColorFamilyPalette)
            {
                dict[entry.Name] = entry.Name;
            }
            dict["grey"] = "Gray";
            return dict;
        }

        public static bool TryParseGroupColourFamily(JsonElement el, out string familyName, out string? errorMsg)
        {
            familyName = "Gray";
            errorMsg = null;

            if (el.ValueKind == JsonValueKind.String)
            {
                var raw = (el.GetString() ?? "").Trim();
                if (CanonicalOpenColorFamilies.TryGetValue(raw, out var canonical))
                {
                    familyName = canonical;
                    return true;
                }
            }

            if (TryParseColourElement(el, out var r, out var g, out var b, out _, out var colErr))
            {
                var bestName = "Gray";
                var bestDistSq = long.MaxValue;
                foreach (var entry in OpenColorFamilyPalette)
                {
                    if (entry.ExcludeFromNearest) continue;
                    var dr = (long)r - entry.R;
                    var dg = (long)g - entry.G;
                    var db = (long)b - entry.B;
                    var distSq = dr * dr + dg * dg + db * db;
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        bestName = entry.Name;
                    }
                }
                familyName = bestName;
                return true;
            }

            errorMsg = $"Invalid group colour '{el}'. Use an OpenColor.Family name (e.g. Blue, Green, Orange, Gray) or RGBA/hex colour ({colErr}).";
            return false;
        }

        public static bool TryParseClusterPath(
            JsonElement req,
            out IReadOnlyList<Guid> clusterPath,
            out string? errorCode,
            out string? errorMessage)
        {
            clusterPath = Array.Empty<Guid>();
            errorCode = null;
            errorMessage = null;

            JsonElement singleEl = default;
            JsonElement pathEl = default;
            var hasSingle = req.ValueKind == JsonValueKind.Object &&
                req.TryGetProperty("cluster_id", out singleEl) &&
                singleEl.ValueKind != JsonValueKind.Null;
            var hasPath = req.ValueKind == JsonValueKind.Object &&
                req.TryGetProperty("cluster_path", out pathEl) &&
                pathEl.ValueKind != JsonValueKind.Null;

            if (hasSingle && hasPath)
            {
                errorCode = "conflicting_cluster_selector";
                errorMessage = "Specify either 'cluster_id' OR 'cluster_path', never both.";
                return false;
            }

            if (!hasSingle && !hasPath)
            {
                return true;
            }

            var parsed = new List<Guid>();
            if (hasSingle)
            {
                if (singleEl.ValueKind != JsonValueKind.String || !Guid.TryParse(singleEl.GetString(), out var singleGuid) || singleGuid == Guid.Empty)
                {
                    errorCode = "invalid_cluster_id";
                    errorMessage = $"Invalid cluster_id GUID '{singleEl}'.";
                    return false;
                }
                parsed.Add(singleGuid);
            }
            else
            {
                if (pathEl.ValueKind != JsonValueKind.Array)
                {
                    errorCode = "invalid_cluster_path";
                    errorMessage = "'cluster_path' must be an array of cluster GUID strings.";
                    return false;
                }

                var seen = new HashSet<Guid>();
                foreach (var item in pathEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var gid) || gid == Guid.Empty)
                    {
                        errorCode = "invalid_cluster_id";
                        errorMessage = $"Every entry in 'cluster_path' must be a valid non-empty cluster GUID; got '{item}'.";
                        return false;
                    }

                    if (parsed.Count >= MaxClusterTraversalDepth)
                    {
                        errorCode = "cluster_depth_exceeded";
                        errorMessage = $"cluster_path depth exceeds maximum allowed depth of {MaxClusterTraversalDepth}.";
                        return false;
                    }

                    if (!seen.Add(gid))
                    {
                        errorCode = "cluster_cycle_detected";
                        errorMessage = $"Duplicate cluster GUID '{gid:D}' detected in cluster_path.";
                        return false;
                    }

                    parsed.Add(gid);
                }
            }

            clusterPath = parsed;
            return true;
        }

        public static string FormatClusterPathKey(IReadOnlyList<Guid> clusterPath)
            => clusterPath.Count == 0
                ? ""
                : string.Join("/", clusterPath.Select(g => g.ToString("D")));
    }

    /// <summary>
    /// Thread-safe replacement ledger tracking baked Rhino object GUIDs per (RhinoDoc, Param, BakeKey).
    /// Enables deterministic cleanup of surplus objects when a GH2 output tree shrinks under update_mode="replace".
    /// </summary>
    public sealed class Gh2BakeLedger
    {
        private readonly object _sync = new();
        private readonly Dictionary<(uint RhinoDocSerial, Guid SourceParamId, string BakeKey), (Guid LastGh2DocIdentity, List<Guid> Guids)> _entries = new();

        public IReadOnlyList<Guid> GetOwnedGuids(uint rhinoDocSerial, Guid gh2DocIdentity, Guid sourceParamId, string bakeKey)
        {
            _ = gh2DocIdentity;
            lock (_sync)
            {
                return _entries.TryGetValue((rhinoDocSerial, sourceParamId, bakeKey), out var entry)
                    ? entry.Guids.ToArray()
                    : Array.Empty<Guid>();
            }
        }

        public void UpdateOwnedGuids(uint rhinoDocSerial, Guid gh2DocIdentity, Guid sourceParamId, string bakeKey, IReadOnlyList<Guid> newGuids)
        {
            lock (_sync)
            {
                var key = (rhinoDocSerial, sourceParamId, bakeKey);
                if (newGuids.Count == 0)
                {
                    _entries.Remove(key);
                }
                else
                {
                    _entries[key] = (gh2DocIdentity, newGuids.Where(g => g != Guid.Empty).Distinct().ToList());
                }
            }
        }

        public void ClearForGh2Doc(Guid gh2DocIdentity)
        {
            lock (_sync)
            {
                var keys = _entries
                    .Where(kv => kv.Value.LastGh2DocIdentity == gh2DocIdentity)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in keys)
                {
                    _entries.Remove(k);
                }
            }
        }

        public static IReadOnlyList<Guid> ComputeSurplusIds(IEnumerable<Guid> priorIds, IEnumerable<Guid> newlyBakedIds)
        {
            var newSet = new HashSet<Guid>(newlyBakedIds.Where(g => g != Guid.Empty));
            return priorIds
                .Where(g => g != Guid.Empty && !newSet.Contains(g))
                .Distinct()
                .ToList();
        }
    }

    public sealed record SliderDomainState(
        decimal Lower,
        bool HasLower,
        decimal Upper,
        bool HasUpper,
        int Decimals,
        decimal Value);

    public sealed record SliderDomainPlan(
        bool ChangeLimits,
        decimal EffectiveLower,
        decimal EffectiveUpper,
        int EffectiveDecimals,
        bool ChangeValue,
        decimal EffectiveValue,
        bool ValueExplicit);

    public static class Gh2SliderPlanner
    {
        public const int MinDecimals = 0;
        public const int MaxDecimals = 6;

        public static bool TryValidateOpShape(
            JsonElement opItem,
            out string errorCode,
            out string errorMessage)
        {
            errorCode = "";
            errorMessage = "";

            var hasVal = TryReadDecimalProp(opItem, "value", out _, out var valErrCode, out var valErrMsg);
            if (!string.IsNullOrEmpty(valErrCode))
            {
                errorCode = valErrCode;
                errorMessage = valErrMsg;
                return false;
            }
            var hasMin = TryReadDecimalProp(opItem, "min", out _, out var minErrCode, out var minErrMsg);
            if (!string.IsNullOrEmpty(minErrCode))
            {
                errorCode = minErrCode;
                errorMessage = minErrMsg;
                return false;
            }
            var hasMax = TryReadDecimalProp(opItem, "max", out _, out var maxErrCode, out var maxErrMsg);
            if (!string.IsNullOrEmpty(maxErrCode))
            {
                errorCode = maxErrCode;
                errorMessage = maxErrMsg;
                return false;
            }
            var hasDec = TryReadDecimalsProp(opItem, out _, out var decErrCode, out var decErrMsg);
            if (!string.IsNullOrEmpty(decErrCode))
            {
                errorCode = decErrCode;
                errorMessage = decErrMsg;
                return false;
            }

            if (!hasVal && !hasMin && !hasMax && !hasDec)
            {
                errorCode = "missing_slider_value";
                errorMessage = "set_slider requires at least one of 'value', 'min', 'max', or 'decimals'.";
                return false;
            }
            return true;
        }

        public static bool TryPlanSliderUpdate(
            JsonElement opItem,
            SliderDomainState current,
            out SliderDomainPlan? plan,
            out string errorCode,
            out string errorMessage)
        {
            plan = null;
            errorCode = "";
            errorMessage = "";

            var hasVal = TryReadDecimalProp(opItem, "value", out var explicitVal, out var valErrCode, out var valErrMsg);
            if (!string.IsNullOrEmpty(valErrCode))
            {
                errorCode = valErrCode;
                errorMessage = valErrMsg;
                return false;
            }
            var hasMin = TryReadDecimalProp(opItem, "min", out var newMin, out var minErrCode, out var minErrMsg);
            if (!string.IsNullOrEmpty(minErrCode))
            {
                errorCode = minErrCode;
                errorMessage = minErrMsg;
                return false;
            }
            var hasMax = TryReadDecimalProp(opItem, "max", out var newMax, out var maxErrCode, out var maxErrMsg);
            if (!string.IsNullOrEmpty(maxErrCode))
            {
                errorCode = maxErrCode;
                errorMessage = maxErrMsg;
                return false;
            }
            var hasDec = TryReadDecimalsProp(opItem, out var newDec, out var decErrCode, out var decErrMsg);
            if (!string.IsNullOrEmpty(decErrCode))
            {
                errorCode = decErrCode;
                errorMessage = decErrMsg;
                return false;
            }

            if (!hasVal && !hasMin && !hasMax && !hasDec)
            {
                errorCode = "missing_slider_value";
                errorMessage = "set_slider requires at least one of 'value', 'min', 'max', or 'decimals'.";
                return false;
            }

            var effLower = hasMin ? newMin : current.Lower;
            var effUpper = hasMax ? newMax : current.Upper;
            var effDecimals = hasDec ? newDec : current.Decimals;

            if (hasMin || hasMax || hasDec)
            {
                if (hasMin || current.HasLower)
                    effLower = Math.Round(effLower, effDecimals, MidpointRounding.ToEven);
                if (hasMax || current.HasUpper)
                    effUpper = Math.Round(effUpper, effDecimals, MidpointRounding.ToEven);
            }

            if ((hasMin || hasMax || (current.HasLower && current.HasUpper)) && effLower >= effUpper)
            {
                errorCode = "invalid_slider_limits";
                errorMessage = $"Slider lower limit ({effLower}) must be strictly less than upper limit ({effUpper}).";
                return false;
            }

            decimal rawTarget;
            if (hasVal)
            {
                if (((hasMin || current.HasLower) && explicitVal < effLower) ||
                    ((hasMax || current.HasUpper) && explicitVal > effUpper))
                {
                    errorCode = "slider_value_out_of_range";
                    errorMessage = $"Slider value {explicitVal} is outside [{effLower}, {effUpper}].";
                    return false;
                }
                rawTarget = explicitVal;
            }
            else
            {
                rawTarget = current.Value;
                if ((hasMin || current.HasLower) && rawTarget < effLower)
                    rawTarget = effLower;
                if ((hasMax || current.HasUpper) && rawTarget > effUpper)
                    rawTarget = effUpper;
            }

            var roundedTarget = Math.Round(rawTarget, effDecimals, MidpointRounding.ToEven);
            if ((hasMin || current.HasLower) && roundedTarget < effLower)
                roundedTarget = effLower;
            if ((hasMax || current.HasUpper) && roundedTarget > effUpper)
                roundedTarget = effUpper;

            var changeLimits = (hasMin || hasMax || hasDec) &&
                (!current.HasLower ||
                 !current.HasUpper ||
                 effLower != current.Lower ||
                 effUpper != current.Upper ||
                 effDecimals != current.Decimals);
            var changeValue = hasVal || roundedTarget != current.Value;

            plan = new SliderDomainPlan(
                ChangeLimits: changeLimits,
                EffectiveLower: effLower,
                EffectiveUpper: effUpper,
                EffectiveDecimals: effDecimals,
                ChangeValue: changeValue,
                EffectiveValue: roundedTarget,
                ValueExplicit: hasVal);
            return true;
        }

        private static bool TryReadDecimalProp(
            JsonElement opItem,
            string propName,
            out decimal result,
            out string errorCode,
            out string errorMessage)
        {
            result = 0m;
            errorCode = "";
            errorMessage = "";

            if (!opItem.TryGetProperty(propName, out var el) || el.ValueKind == JsonValueKind.Null)
                return false;

            if (el.ValueKind != JsonValueKind.Number)
            {
                errorCode = "invalid_slider_limits";
                errorMessage = $"set_slider '{propName}' must be a finite number.";
                return false;
            }

            if (el.TryGetDecimal(out var decVal))
            {
                result = decVal;
                return true;
            }

            if (!el.TryGetDouble(out var dblVal) || double.IsNaN(dblVal) || double.IsInfinity(dblVal))
            {
                errorCode = "invalid_slider_limits";
                errorMessage = $"set_slider '{propName}' must be a finite number within decimal range.";
                return false;
            }

            try
            {
                result = Convert.ToDecimal(dblVal);
                return true;
            }
            catch (OverflowException)
            {
                errorCode = "invalid_slider_limits";
                errorMessage = $"set_slider '{propName}' overflows decimal range.";
                return false;
            }
        }

        private static bool TryReadDecimalsProp(
            JsonElement opItem,
            out int result,
            out string errorCode,
            out string errorMessage)
        {
            result = 0;
            errorCode = "";
            errorMessage = "";

            if (!opItem.TryGetProperty("decimals", out var el) || el.ValueKind == JsonValueKind.Null)
                return false;

            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out var intVal))
            {
                errorCode = "invalid_slider_decimals";
                errorMessage = $"set_slider 'decimals' must be an integer between {MinDecimals} and {MaxDecimals}.";
                return false;
            }

            if (intVal < MinDecimals || intVal > MaxDecimals)
            {
                errorCode = "invalid_slider_decimals";
                errorMessage = $"set_slider 'decimals' ({intVal}) must be between {MinDecimals} and {MaxDecimals}.";
                return false;
            }

            result = intVal;
            return true;
        }
    }
}
