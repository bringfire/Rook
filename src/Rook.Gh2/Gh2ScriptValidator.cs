using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Rook.Gh2
{
    public sealed record ScriptPinSpec(string Name, string Access = "item");

    public static class Gh2ScriptValidator
    {
        private static readonly Regex IdentifierPattern = new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

        private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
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

        public static (bool Valid, string? ErrorCode, string? Message) ValidatePinsAndBody(
            string title,
            string body,
            IReadOnlyList<ScriptPinSpec> inputs,
            IReadOnlyList<ScriptPinSpec> outputs,
            int maxBodyBytes = 262_144)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return (false, "invalid_script_title", "Script 'title' must be a non-empty string.");
            }

            if (string.IsNullOrEmpty(body))
            {
                return (false, "invalid_script_body", "Script 'body' must contain statements to execute inside RunScript(...).");
            }

            if (Gh2Json.Utf8ByteCount(body) > maxBodyBytes)
            {
                return (false, "script_body_too_large", $"Script body exceeds {maxBodyBytes} UTF-8 bytes.");
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pin in inputs)
            {
                var err = ValidatePin(pin, "input", seen);
                if (err != null) return err.Value;
            }

            foreach (var pin in outputs)
            {
                var err = ValidatePin(pin, "output", seen);
                if (err != null) return err.Value;
            }

            return (true, null, null);
        }

        private static (bool Valid, string? ErrorCode, string? Message)? ValidatePin(
            ScriptPinSpec pin,
            string side,
            HashSet<string> seen)
        {
            if (string.IsNullOrWhiteSpace(pin.Name) || !IdentifierPattern.IsMatch(pin.Name))
            {
                return (false, "invalid_pin_identifier", $"Invalid {side} pin identifier '{pin.Name}'. Must match [A-Za-z_][A-Za-z0-9_]*.");
            }

            if (ReservedNames.Contains(pin.Name))
            {
                return (false, "reserved_pin_identifier", $"{side} pin name '{pin.Name}' is a reserved name or C# keyword.");
            }

            if (!seen.Add(pin.Name))
            {
                return (false, "duplicate_pin_identifier", $"Duplicate pin identifier '{pin.Name}' across inputs/outputs.");
            }

            var access = string.IsNullOrWhiteSpace(pin.Access) ? "item" : pin.Access.Trim().ToLowerInvariant();
            if (access != "item")
            {
                return (false, "unsupported_pin_access", $"Slice 1 gh2_create_script supports access='item'; requested '{pin.Access}' on {side} '{pin.Name}'.");
            }

            return null;
        }
    }
}
