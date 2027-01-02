using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Rook.Handlers
{
    /// <summary>
    /// Optional checks a caller can put on /gh/edit. They run before the first change,
    /// and anything that can't be read counts as a failed check.
    /// </summary>
    public partial class GrasshopperHandler
    {
        /// <summary>
        /// The optional gh_edit fields this companion understands. A caller reads them from
        /// gh_snapshot, because an older companion ignores unknown fields without a word.
        /// </summary>
        private static readonly string[] GhEditOptions = { "require", "expression", "variables", "decimals", "whole" };

        private const string EmptyDocumentRequirement = "empty_document";
        private const string RhinoSerialRequirement = "rhino_document_serial";
        private const string RhinoUnitsRequirement = "rhino_units";

        private static void ValidateEditRequirements(
            Dictionary<string, JsonElement> args,
            Action<string, string, object?> addIssue)
        {
            // A misspelled field would skip the checks without a word.
            foreach (var field in args.Keys.Where(field =>
                field != "require" && field.StartsWith("require", StringComparison.OrdinalIgnoreCase)))
                addIssue($"/{field}", "unknown_field_use_require", args[field].Clone());

            if (!args.TryGetValue("require", out var require))
                return;
            // An empty object would check nothing, and so would "empty_document": false.
            if (require.ValueKind != JsonValueKind.Object || !require.EnumerateObject().Any())
            {
                addIssue("/require", "invalid_requirement", require.Clone());
                return;
            }

            foreach (var item in require.EnumerateObject())
            {
                bool valid;
                switch (item.Name)
                {
                    case EmptyDocumentRequirement:
                        valid = item.Value.ValueKind == JsonValueKind.True;
                        break;
                    case RhinoSerialRequirement:
                        valid = item.Value.ValueKind == JsonValueKind.Number &&
                            item.Value.TryGetUInt32(out var serial) && serial > 0;
                        break;
                    case RhinoUnitsRequirement:
                        // Not Enum.TryParse: it also accepts numbers.
                        valid = item.Value.ValueKind == JsonValueKind.String &&
                            Enum.GetNames(typeof(Rhino.UnitSystem)).Contains(item.Value.GetString(), StringComparer.Ordinal);
                        break;
                    default:
                        addIssue($"/require/{item.Name}", "unknown_requirement", item.Value.Clone());
                        continue;
                }
                if (!valid)
                    addIssue($"/require/{item.Name}", "invalid_requirement", item.Value.Clone());
            }
        }

        /// <summary>Compares "require" with the live documents. Null means every check passed.</summary>
        private ApiResponse? CheckEditRequirements(GrasshopperContext gh, Dictionary<string, JsonElement> args)
        {
            if (!args.TryGetValue("require", out var require))
                return null;

            var failed = new List<object>();
            void Compare(string requirement, object expected, object? actual)
            {
                if (!Equals(expected, actual))
                    failed.Add(new { requirement, expected, actual });
            }

            if (require.TryGetProperty(EmptyDocumentRequirement, out _))
                Compare(EmptyDocumentRequirement, 0, TryCountObjects(gh.Document!, out var count) ? count : (object?)null);

            var checksSerial = require.TryGetProperty(RhinoSerialRequirement, out var serial);
            var checksUnits = require.TryGetProperty(RhinoUnitsRequirement, out var units);
            if (checksSerial || checksUnits)
            {
                // Outside the try: a request that names a closed Rhino document is refused as such.
                _ = _namedRhinoDocument();

                (uint Serial, string Units)? active;
                try { active = _activeRhinoDocument(); }
                catch { active = null; }

                if (checksSerial)
                    Compare(RhinoSerialRequirement, serial.GetUInt32(), active?.Serial);
                if (checksUnits)
                    Compare(RhinoUnitsRequirement, units.GetString()!, active?.Units);
            }

            if (failed.Count == 0)
                return null;
            return new ApiResponse
            {
                Success = false,
                Data = new
                {
                    error = "gh_edit_requirement_failed",
                    failed,
                    message = "The open documents are not as 'require' asks. 'actual' is null where the state could not be read. Nothing was changed.",
                },
            };
        }

        /// <summary>
        /// Counts everything on the canvas, groups included. Returns false if the list can't be read,
        /// so that an unreadable document never looks empty.
        /// </summary>
        internal static bool TryCountObjects(object document, out int count)
        {
            count = 0;
            try
            {
                if (document.GetType().GetProperty("Objects")?.GetValue(document) is not IEnumerable objects)
                    return false;
                count = objects.Cast<object?>().Count();
                return true;
            }
            catch
            {
                count = 0;
                return false;
            }
        }

        // The active document on purpose, not DocumentContext: a pinned document can be another one.
        private static (uint Serial, string Units)? ReadActiveRhinoDocument()
        {
            var document = Rhino.RhinoDoc.ActiveDoc;
            return document == null ? null : (document.RuntimeSerialNumber, document.ModelUnitSystem.ToString());
        }
    }
}
