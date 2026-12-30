using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rook.Handlers
{
    /// <summary>
    /// Expressions with their inputs, and sliders with exact decimals, for /gh/edit "create".
    /// The objects are made, set up and read back before the first change to the canvas.
    /// </summary>
    public partial class GrasshopperHandler
    {
        internal const string ExpressionComponentGuid = "9df5e896-552d-4c8c-b9ca-4fc147ffa022";
        private const int MaxExpressionVariables = 3;
        private const int MaxSliderDecimals = 6;

        // Stricter than Grasshopper may need. Another name can always be chosen.
        private static readonly Regex ExpressionVariableRegex = new(
            @"\A[A-Za-z][A-Za-z0-9]*\z",
            RegexOptions.CultureInvariant);

        internal enum EditObjectKind { Slider, Expression }

        private static bool HasSliderSettings(JsonElement item) =>
            item.TryGetProperty("decimals", out _) ||
            (item.TryGetProperty("whole", out var whole) && whole.ValueKind != JsonValueKind.False);

        /// <summary>Checks the new create fields. Takes the whole array; paths look like /create/0/variables.</summary>
        internal static List<(string Path, string Code, object? Value)> ValidateCreateSettings(JsonElement create)
        {
            var issues = new List<(string Path, string Code, object? Value)>();
            if (create.ValueKind != JsonValueKind.Array)
                return issues;

            var index = -1;
            foreach (var item in create.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                    continue;

                void Add(string field, string code) => issues.Add((
                    $"/create/{index}/{field}",
                    code,
                    item.TryGetProperty(field, out var value) ? value.Clone() : (object?)null));

                ValidateExpressionFields(item, Add);
                ValidateSliderFields(item, Add);
                // Entries without the new fields keep their loose reading of these two.
                if (item.TryGetProperty("expression", out _) || HasSliderSettings(item))
                {
                    if (item.TryGetProperty("nick", out var nick) && nick.ValueKind != JsonValueKind.String)
                        Add("nick", "invalid_nick");
                    if (item.TryGetProperty("pos", out _) && !TryReadPosition(item, out _))
                        Add("pos", "invalid_pos");
                }
            }
            return issues;
        }

        private static bool TryReadPosition(JsonElement item, out PointF position)
        {
            position = new PointF(100, 100);
            if (!item.TryGetProperty("pos", out var pos))
                return true;
            if (pos.ValueKind != JsonValueKind.Array)
                return false;

            var numbers = new List<float>();
            foreach (var element in pos.EnumerateArray().Take(2))
            {
                if (element.ValueKind != JsonValueKind.Number ||
                    !element.TryGetSingle(out var number) || float.IsInfinity(number))
                    return false;
                numbers.Add(number);
            }
            if (numbers.Count < 2)
                return false;
            position = new PointF(numbers[0], numbers[1]);
            return true;
        }

        /// <summary>
        /// Whether a JSON number fits these decimals as written. Goes by the text, because reading it
        /// as a decimal already rounds: 1e-30 becomes 0. A decimal holds 28 digits for certain.
        /// </summary>
        private static bool IsExact(JsonElement number, int places)
        {
            var parts = number.GetRawText().TrimStart('-').Split('e', 'E');
            var point = parts[0].IndexOf('.');
            var fraction = point < 0 ? 0 : parts[0].Length - point - 1;
            var digits = parts[0].Replace(".", "");
            var kept = digits.TrimEnd('0');
            if (kept.Length == 0)
                return true;

            var exponent = 0;
            if (parts.Length > 1 &&
                !int.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                return false;
            return kept.TrimStart('0').Length <= 28 &&
                (long)fraction - (digits.Length - kept.Length) - exponent <= places;
        }

        private static void ValidateExpressionFields(JsonElement item, Action<string, string> add)
        {
            var hasVariables = item.TryGetProperty("variables", out var variables);
            if (!item.TryGetProperty("expression", out var expression))
            {
                if (hasVariables)
                    add("variables", "field_not_supported");
                return;
            }

            var isExpression = !item.TryGetProperty("type", out _) &&
                item.TryGetProperty("guid", out var guid) &&
                guid.ValueKind == JsonValueKind.String &&
                Guid.TryParse(guid.GetString(), out var parsed) &&
                parsed == new Guid(ExpressionComponentGuid);
            if (!isExpression)
            {
                add("expression", "field_not_supported");
                return;
            }

            if (expression.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(expression.GetString()))
                add("expression", "invalid_expression");

            var names = hasVariables && variables.ValueKind == JsonValueKind.Array
                ? variables.EnumerateArray()
                    .Select(name => name.ValueKind == JsonValueKind.String ? name.GetString()! : "")
                    .ToList()
                : new List<string>();
            if (names.Count < 1 ||
                names.Count > MaxExpressionVariables ||
                names.Any(name => !ExpressionVariableRegex.IsMatch(name)) ||
                names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            {
                add("variables", "invalid_variables");
            }
        }

        private static void ValidateSliderFields(JsonElement item, Action<string, string> add)
        {
            var hasDecimals = item.TryGetProperty("decimals", out var decimals);
            var hasWhole = item.TryGetProperty("whole", out var whole);
            if (!hasDecimals && !hasWhole)
                return;

            if (!item.TryGetProperty("type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                type.GetString() != "slider")
            {
                add(hasDecimals ? "decimals" : "whole", "field_not_supported");
                return;
            }

            var places = 0;
            if (hasDecimals &&
                (decimals.ValueKind != JsonValueKind.Number ||
                 !decimals.TryGetInt32(out places) ||
                 places < 0 ||
                 places > MaxSliderDecimals))
            {
                add("decimals", "invalid_decimals");
                return;
            }
            if (hasWhole &&
                ((whole.ValueKind != JsonValueKind.True && whole.ValueKind != JsonValueKind.False) ||
                 (whole.ValueKind == JsonValueKind.True && places != 0)))
            {
                add("whole", "invalid_whole");
                return;
            }
            if (!HasSliderSettings(item))
                return;

            var numbers = new Dictionary<string, decimal>();
            foreach (var field in new[] { "min", "max", "value" })
            {
                if (!item.TryGetProperty(field, out var element) ||
                    element.ValueKind != JsonValueKind.Number ||
                    !element.TryGetDecimal(out var number))
                {
                    add(field, "invalid_slider_range");
                    return;
                }
                numbers[field] = number;
            }
            if (numbers["min"] >= numbers["max"])
            {
                add("min", "invalid_slider_range");
                return;
            }
            if (numbers["value"] < numbers["min"] || numbers["value"] > numbers["max"])
            {
                add("value", "invalid_slider_range");
                return;
            }
            // Grasshopper would round such a number without a word.
            foreach (var field in numbers.Keys.Where(field => !IsExact(item.GetProperty(field), places)))
                add(field, "value_not_exact");
        }

        /// <summary>
        /// Makes and sets up every entry with the new fields, off the canvas, ready to be added as it is.
        /// Entries without them are left to EditCreateComponent, as before.
        /// </summary>
        private ApiResponse? PrepareEditObjects(
            GrasshopperContext gh,
            Dictionary<string, JsonElement> args,
            Dictionary<int, object> prepared)
        {
            if (!args.TryGetValue("create", out var create) || create.ValueKind != JsonValueKind.Array)
                return null;

            var issues = new List<Dictionary<string, object?>>();
            var index = -1;
            foreach (var item in create.EnumerateArray())
            {
                index++;
                var isExpression = item.TryGetProperty("expression", out var expression);
                if (!isExpression && !HasSliderSettings(item))
                    continue;

                string? problem;
                try
                {
                    var made = _editObjectFactory(
                        isExpression ? EditObjectKind.Expression : EditObjectKind.Slider, gh.Assembly!);
                    if (made == null)
                        problem = "Grasshopper did not make the object.";
                    else if (isExpression)
                        problem = ConfigureExpression(
                            made,
                            expression.GetString()!,
                            item.GetProperty("variables").EnumerateArray().Select(name => name.GetString()!).ToList());
                    else
                        problem = made.GetType().GetProperty("Slider")?.GetValue(made) is { } slider
                            ? ApplySliderSettings(slider, item)
                            : "The slider object has no slider settings.";
                    if (problem == null)
                    {
                        var nick = item.TryGetProperty("nick", out var nickElement)
                            ? nickElement.GetString()
                            : isExpression ? null : "Slider";
                        if (nick != null)
                            made!.GetType().GetProperty("NickName")?.SetValue(made, nick);
                        TryReadPosition(item, out var position);
                        PlaceEditObject(made!, position);
                        prepared[index] = made!;
                    }
                }
                catch (Exception ex)
                {
                    problem = InnerMessage(ex);
                }

                if (problem != null)
                {
                    var field = isExpression ? "expression" : item.TryGetProperty("decimals", out _) ? "decimals" : "whole";
                    issues.Add(new Dictionary<string, object?>
                    {
                        ["path"] = $"/create/{index}/{field}",
                        ["code"] = isExpression ? "expression_setup_failed" : "slider_setup_failed",
                        ["value"] = problem,
                    });
                }
            }
            return issues.Count == 0 ? null : EditAdmissionFailure(issues);
        }

        private static void PlaceEditObject(object component, PointF position)
        {
            component.GetType().GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance)
                ?.Invoke(component, null);
            var attributes = component.GetType().GetProperty("Attributes")?.GetValue(component);
            attributes?.GetType().GetProperty("Pivot")?.SetValue(attributes, position);
        }

        private object? MakeEditObject(EditObjectKind kind, Assembly grasshopper)
        {
            if (kind == EditObjectKind.Slider)
            {
                var sliderType = grasshopper.GetType("Grasshopper.Kernel.Special.GH_NumberSlider");
                return sliderType == null ? null : Activator.CreateInstance(sliderType);
            }

            var server = grasshopper.GetType("Grasshopper.Instances")
                ?.GetProperty("ComponentServer", BindingFlags.Public | BindingFlags.Static)
                ?.GetValue(null);
            // No name: with one, another component of that name could be returned.
            return server == null ? null : CreateComponentFromGuid(server, new Guid(ExpressionComponentGuid), null);
        }

        /// <summary>Gives an Expression its formula and exactly these inputs. Null means done, otherwise what went wrong.</summary>
        internal static string? ConfigureExpression(object component, string formula, IReadOnlyList<string> variables)
        {
            try
            {
                var type = component.GetType();
                if (type.GetProperty("ComponentGuid")?.GetValue(component) is not Guid guid ||
                    guid != new Guid(ExpressionComponentGuid))
                    return "The object is not Grasshopper's Expression component.";

                var formulaProperty = type.GetProperty("Expression");
                var createParameter = type.GetMethod("CreateParameter");
                var maintenance = type.GetMethod("VariableParameterMaintenance", Type.EmptyTypes);
                var parameters = type.GetProperty("Params")?.GetValue(component);
                var inputProperty = parameters?.GetType().GetProperty("Input");
                if (formulaProperty == null || createParameter == null || maintenance == null ||
                    inputProperty?.GetValue(parameters) is not IList inputs)
                    return "This Expression component has no settable formula and inputs.";

                var inputType = new[] { inputProperty.PropertyType.GetGenericArguments()[0] };
                var register = parameters!.GetType().GetMethod("RegisterInputParam", inputType);
                var unregister = parameters.GetType().GetMethod("UnregisterInputParameter", inputType);
                var changed = parameters.GetType().GetMethod("OnParametersChanged", Type.EmptyTypes);
                if (register == null || unregister == null || changed == null)
                    return "The inputs of this Expression component can't be added or removed.";

                while (inputs.Count > variables.Count)
                {
                    var before = inputs.Count;
                    unregister.Invoke(parameters, new[] { inputs[before - 1] });
                    if (inputs.Count >= before)
                        return "An input could not be removed.";
                }
                var inputSide = Enum.ToObject(createParameter.GetParameters()[0].ParameterType, 0);
                while (inputs.Count < variables.Count)
                {
                    var before = inputs.Count;
                    register.Invoke(parameters, new[] { createParameter.Invoke(component, new[] { inputSide, before }) });
                    if (inputs.Count <= before)
                        return "An input could not be added.";
                }

                for (var i = 0; i < variables.Count; i++)
                    inputs[i]!.GetType().GetProperty("NickName")!.SetValue(inputs[i], variables[i]);
                // Before the maintenance, which writes the formula into the inputs' descriptions.
                formulaProperty.SetValue(component, formula);
                maintenance.Invoke(component, null);
                changed.Invoke(parameters, null);

                var kept = formulaProperty.GetValue(component) as string;
                if (kept != formula)
                    return $"The formula '{formula}' was not kept. It is now '{kept}'.";
                if (inputs.Count != variables.Count)
                    return $"The component has {inputs.Count} inputs instead of {variables.Count}.";
                for (var i = 0; i < variables.Count; i++)
                {
                    foreach (var field in new[] { "Name", "NickName" })
                    {
                        var actual = inputs[i]!.GetType().GetProperty(field)?.GetValue(inputs[i]) as string;
                        if (actual != variables[i])
                            return $"The {field} of input {i} is '{actual}' instead of '{variables[i]}'.";
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                return InnerMessage(ex);
            }
        }

        /// <summary>
        /// Sets type, decimals, range and value, in this order: a value set before its decimals is rounded.
        /// Null means done, otherwise what went wrong.
        /// </summary>
        internal static string? ApplySliderSettings(object sliderBase, JsonElement item)
        {
            try
            {
                var type = sliderBase.GetType();
                var accuracy = type.GetProperty("Type");
                if (accuracy == null || !accuracy.PropertyType.IsEnum)
                    return "The object has no slider settings.";

                var whole = item.TryGetProperty("whole", out var wholeElement) && wholeElement.ValueKind == JsonValueKind.True;
                var settings = new (string Field, object Expected)[]
                {
                    ("Type", Enum.Parse(accuracy.PropertyType, whole ? "Integer" : "Float")),
                    ("DecimalPlaces", whole ? 0 : item.GetProperty("decimals").GetInt32()),
                    ("Maximum", item.GetProperty("max").GetDecimal()),
                    ("Minimum", item.GetProperty("min").GetDecimal()),
                    ("Value", item.GetProperty("value").GetDecimal()),
                };
                foreach (var (field, expected) in settings)
                    type.GetProperty(field)!.SetValue(sliderBase, expected);
                foreach (var (field, expected) in settings)
                {
                    var actual = type.GetProperty(field)!.GetValue(sliderBase);
                    if (!Equals(expected, actual))
                        return string.Format(
                            CultureInfo.InvariantCulture,
                            "The slider's {0} is {1} instead of {2}.", field, actual, expected);
                }
                return null;
            }
            catch (Exception ex)
            {
                return InnerMessage(ex);
            }
        }

        private static string InnerMessage(Exception ex)
        {
            while (ex is TargetInvocationException { InnerException: { } inner })
                ex = inner;
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }
}
