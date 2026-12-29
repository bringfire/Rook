using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Rook.Handlers;
using Xunit;

namespace Rook.Tests.Handlers
{
    public sealed class GhEditCreateSettingsTests
    {
        private const string Expression = "\"temp_id\":\"T1\",\"guid\":\"9df5e896-552d-4c8c-b9ca-4fc147ffa022\"";
        private const string Slider = "\"temp_id\":\"T1\",\"type\":\"slider\"";
        private const string Range = "\"min\":0,\"max\":10,\"value\":5";

        [Theory]
        [InlineData("\"temp_id\":\"T1\",\"guid\":\"11111111-2222-3333-4444-555555555555\",\"expression\":\"x\",\"variables\":[\"x\"]", "expression", "field_not_supported")]
        [InlineData("\"temp_id\":\"T1\",\"name\":\"Expression\",\"expression\":\"x\",\"variables\":[\"x\"]", "expression", "field_not_supported")]
        [InlineData(Expression + ",\"type\":\"slider\",\"expression\":\"x\",\"variables\":[\"x\"]", "expression", "field_not_supported")]
        [InlineData(Expression + ",\"variables\":[\"x\"]", "variables", "field_not_supported")]
        [InlineData("\"temp_id\":\"T1\",\"type\":\"panel\",\"decimals\":2", "decimals", "field_not_supported")]
        [InlineData("\"temp_id\":\"T1\",\"type\":\"toggle\",\"whole\":true", "whole", "field_not_supported")]
        [InlineData(Expression + ",\"decimals\":2", "decimals", "field_not_supported")]
        [InlineData(Expression + ",\"expression\":\"\",\"variables\":[\"x\"]", "expression", "invalid_expression")]
        [InlineData(Expression + ",\"expression\":\"  \",\"variables\":[\"x\"]", "expression", "invalid_expression")]
        [InlineData(Expression + ",\"expression\":3,\"variables\":[\"x\"]", "expression", "invalid_expression")]
        [InlineData(Expression + ",\"expression\":\"x\"", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":\"x\"", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[1]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"a\",\"variables\":[\"a\",\"b\",\"c\",\"d\"]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[\"my-size\"]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[\"1a\"]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[\"x\\n\"]", "variables", "invalid_variables")]
        [InlineData(Expression + ",\"expression\":\"x\",\"variables\":[\"x\",\"X\"]", "variables", "invalid_variables")]
        [InlineData(Slider + "," + Range + ",\"decimals\":-1", "decimals", "invalid_decimals")]
        [InlineData(Slider + "," + Range + ",\"decimals\":7", "decimals", "invalid_decimals")]
        [InlineData(Slider + "," + Range + ",\"decimals\":2.5", "decimals", "invalid_decimals")]
        [InlineData(Slider + "," + Range + ",\"decimals\":\"3\"", "decimals", "invalid_decimals")]
        [InlineData(Slider + "," + Range + ",\"whole\":\"yes\"", "whole", "invalid_whole")]
        [InlineData(Slider + "," + Range + ",\"whole\":true,\"decimals\":2", "whole", "invalid_whole")]
        [InlineData(Slider + ",\"max\":10,\"value\":5,\"decimals\":3", "min", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":0,\"value\":5,\"decimals\":3", "max", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":0,\"max\":10,\"whole\":true", "value", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":0,\"max\":\"10\",\"value\":5,\"decimals\":3", "max", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":10,\"max\":10,\"value\":10,\"decimals\":3", "min", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":0,\"max\":10,\"value\":11,\"decimals\":3", "value", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":0,\"max\":200,\"value\":100.0004,\"decimals\":3", "value", "value_not_exact")]
        [InlineData(Slider + ",\"min\":0,\"max\":9.5,\"value\":5,\"whole\":true", "max", "value_not_exact")]
        [InlineData(Slider + ",\"min\":0,\"max\":1,\"value\":1e-30,\"decimals\":6", "value", "value_not_exact")]
        [InlineData(Slider + ",\"min\":0,\"max\":1,\"value\":1e-99999999999,\"decimals\":6", "value", "invalid_slider_range")]
        [InlineData(Slider + ",\"min\":1e-30,\"max\":1,\"value\":0.5,\"decimals\":6", "min", "value_not_exact")]
        [InlineData(Slider + ",\"min\":0,\"max\":10,\"value\":5.00000000000000000000000000000000001,\"decimals\":6", "value", "value_not_exact")]
        [InlineData(Slider + ",\"min\":0,\"max\":7e28,\"value\":1234567890123456789012345678.55,\"decimals\":2", "value", "value_not_exact")]
        public void ValidateCreateSettings_NamesTheWrongField(string entry, string field, string code)
        {
            foreach (var (create, index) in new[] { ($"[{{{entry}}}]", 0), ($"[{{{Slider}}},{{{entry}}}]", 1) })
            {
                var issue = Assert.Single(GrasshopperHandler.ValidateCreateSettings(Json(create)));
                Assert.Equal($"/create/{index}/{field}", issue.Path);
                Assert.Equal(code, issue.Code);
            }
        }

        [Theory]
        [InlineData(Expression + ",\"expression\":\"x-y-z\",\"variables\":[\"x\",\"y\",\"z\"]")]
        [InlineData(Expression + ",\"expression\":\"d/2\",\"variables\":[\"d\"]")]
        [InlineData(Expression + ",\"expression\":\"2*pi+e\",\"variables\":[\"pi\",\"e\"]")]
        [InlineData(Expression)]
        [InlineData(Slider + ",\"min\":10,\"max\":120.5,\"value\":80.000125,\"decimals\":6")]
        [InlineData(Slider + ",\"min\":-10,\"max\":-5,\"value\":-7,\"whole\":true")]
        [InlineData(Slider + "," + Range + ",\"whole\":true,\"decimals\":0")]
        [InlineData(Slider + "," + Range + ",\"whole\":false,\"decimals\":3")]
        [InlineData(Slider + ",\"value\":5")]
        [InlineData(Slider + ",\"min\":-0.0,\"max\":1e2,\"value\":80125E-3,\"decimals\":3")]
        [InlineData(Slider + ",\"min\":0e-50,\"max\":10,\"value\":5.0000000000000000000000000000000000,\"decimals\":0")]
        [InlineData(Slider + ",\"min\":0,\"max\":100000,\"value\":0.00125e2,\"decimals\":3")]
        [InlineData(Slider + "," + Range + ",\"nick\":\"\",\"pos\":[-1.5,2e2,3],\"decimals\":3")]
        public void ValidateCreateSettings_Accepts(string entry)
        {
            Assert.Empty(GrasshopperHandler.ValidateCreateSettings(Json($"[{{{entry}}}]")));
        }

        [Theory]
        [InlineData("d/2", "d")]
        [InlineData("a+r", "a,r")]
        [InlineData("w-a-r", "w,a,r")]
        public void ConfigureExpression_GivesExactlyTheseInputsInOrder(string formula, string names)
        {
            var component = new FakeExpression();

            Assert.Null(GrasshopperHandler.ConfigureExpression(component, formula, names.Split(',')));

            Assert.Equal(formula, component.Expression);
            Assert.Equal(names.Split(','), component.Params.Input.Select(p => p.NickName));
            Assert.Equal(names.Split(','), component.Params.Input.Select(p => p.Name));
            // The descriptions quote the formula only if it was set before the maintenance.
            Assert.All(component.Params.Input, p => Assert.Contains($"'{formula}'", p.Description));
            Assert.True(component.Params.ChangedCount > 0);
        }

        [Fact]
        public void ConfigureExpression_ReportsAnInputThatWasRenamed()
        {
            var component = new FakeExpression { RenameTo = "other" };

            var problem = GrasshopperHandler.ConfigureExpression(component, "d/2", new[] { "d" });

            Assert.Contains("'d'", problem);
            Assert.Contains("'other'", problem);
        }

        [Fact]
        public void ConfigureExpression_ReportsAFormulaThatWasNotKept()
        {
            var component = new FakeExpression { IgnoreFormula = true };

            var problem = GrasshopperHandler.ConfigureExpression(component, "d/2", new[] { "d" });

            Assert.Contains("d/2", problem);
        }

        [Fact]
        public void ConfigureExpression_ReportsAComponentItCannotSetUp()
        {
            var throwing = new FakeExpression { ThrowOnCreateParameter = true };

            Assert.NotNull(GrasshopperHandler.ConfigureExpression(new object(), "d/2", new[] { "d" }));
            Assert.Contains("no parameter", GrasshopperHandler.ConfigureExpression(throwing, "w-a-r", new[] { "w", "a", "r" }));
        }

        [Fact]
        public void ApplySliderSettings_SetsTypeAndDecimalsBeforeValues()
        {
            var slider = new RoundingSlider();
            Assert.Null(GrasshopperHandler.ApplySliderSettings(
                slider, Json("{\"min\":10,\"max\":120.5,\"value\":80.000125,\"decimals\":6}")));
            Assert.Equal(
                (10m, 120.5m, 80.000125m, 6, SliderKind.Float),
                (slider.Minimum, slider.Maximum, slider.Value, slider.DecimalPlaces, slider.Type));

            var whole = new RoundingSlider();
            Assert.Null(GrasshopperHandler.ApplySliderSettings(
                whole, Json("{\"min\":-10,\"max\":-5,\"value\":-7,\"whole\":true}")));
            Assert.Equal(
                (-10m, -5m, -7m, 0, SliderKind.Integer),
                (whole.Minimum, whole.Maximum, whole.Value, whole.DecimalPlaces, whole.Type));
        }

        [Fact]
        public void ApplySliderSettings_ReportsAValueThatWasNotKept()
        {
            var problem = GrasshopperHandler.ApplySliderSettings(
                new RoundingSlider { AlwaysThreeDecimals = true },
                Json("{\"min\":10,\"max\":120.5,\"value\":80.000125,\"decimals\":6}"));

            Assert.Contains("80.000125", problem);
            Assert.Contains("80.000", problem!.Replace("80.000125", ""));
        }

        [Fact]
        public void ApplySliderSettings_ReportsAnObjectThatIsNoSlider()
        {
            Assert.NotNull(GrasshopperHandler.ApplySliderSettings(
                new object(), Json("{\"min\":0,\"max\":10,\"value\":5,\"decimals\":2}")));
        }

        private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

        /// <summary>What the "Slider" of a made-up Grasshopper GH_NumberSlider returns. Null outside a test that sets it.</summary>
        public static object? SliderOfNewObjects;

        internal static void DefineSliderProperty(TypeBuilder type)
        {
            var property = type.DefineProperty("Slider", PropertyAttributes.None, typeof(object), Type.EmptyTypes);
            var getter = type.DefineMethod(
                "get_Slider",
                MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(object),
                Type.EmptyTypes);
            var il = getter.GetILGenerator();
            il.Emit(OpCodes.Ldsfld, typeof(GhEditCreateSettingsTests).GetField(nameof(SliderOfNewObjects))!);
            il.Emit(OpCodes.Ret);
            property.SetGetMethod(getter);
        }

        public enum SliderKind { Float, Integer, Even, Odd }

        /// <summary>Rounds and clamps at once, like GH_SliderBase, so the order of the settings matters.</summary>
        public sealed class RoundingSlider
        {
            private decimal _value = 0.25m;
            private int _decimalPlaces = 3;
            private decimal _minimum;
            private decimal _maximum = 1m;

            public bool AlwaysThreeDecimals { get; set; }
            public SliderKind Type { get; set; }
            public int DecimalPlaces { get => _decimalPlaces; set { _decimalPlaces = value; Value = _value; } }
            public decimal Minimum { get => _minimum; set { _minimum = value; Value = _value; } }
            public decimal Maximum { get => _maximum; set { _maximum = value; Value = _value; } }
            public decimal Value
            {
                get => _value;
                set => _value = Math.Round(
                    Math.Max(_minimum, Math.Min(_maximum, value)),
                    AlwaysThreeDecimals ? 3 : _decimalPlaces);
            }
        }

        public sealed class FakeExpressionInput
        {
            public string Name { get; set; } = "";
            public string NickName { get; set; } = "";
            public string Description { get; set; } = "";
        }

        public sealed class FakeExpressionParams
        {
            public List<FakeExpressionInput> Input { get; } = new();
            public List<FakeExpressionInput> Output { get; } = new();
            public int ChangedCount { get; private set; }
            public bool RegisterInputParam(FakeExpressionInput input) { Input.Add(input); return true; }
            public bool UnregisterInputParameter(FakeExpressionInput input) => Input.Remove(input);
            public void OnParametersChanged() => ChangedCount++;
        }

        public sealed class FakeAttributes
        {
            public System.Drawing.PointF Pivot { get; set; }
        }

        /// <summary>Starts with inputs x and y, and its maintenance rewrites them, like the real component.</summary>
        public sealed class FakeExpression
        {
            private string _expression = "";

            public FakeExpression()
            {
                foreach (var name in new[] { "x", "y" })
                    Params.Input.Add(new FakeExpressionInput { Name = name, NickName = name });
            }

            public Guid ComponentGuid { get; set; } = new("9df5e896-552d-4c8c-b9ca-4fc147ffa022");
            public Guid InstanceGuid { get; } = Guid.NewGuid();
            public string NickName { get; set; } = "Expression";
            public FakeAttributes? Attributes { get; private set; }
            public FakeExpressionParams Params { get; } = new();
            public bool IgnoreFormula { get; set; }
            public bool ThrowOnCreateParameter { get; set; }
            public bool ThrowOnCreateAttributes { get; set; }
            public string? RenameTo { get; set; }
            public string Expression
            {
                get => _expression;
                set { if (!IgnoreFormula) _expression = value; }
            }

            public void CreateAttributes() => Attributes =
                ThrowOnCreateAttributes ? throw new InvalidOperationException("no attributes") : new FakeAttributes();
            public void ExpireSolution(bool recompute) { }

            public FakeExpressionInput CreateParameter(ParameterSide side, int index)
            {
                if (ThrowOnCreateParameter)
                    throw new InvalidOperationException("no parameter");
                return new FakeExpressionInput { Name = $"new{index}", NickName = $"new{index}" };
            }

            public void VariableParameterMaintenance()
            {
                foreach (var input in Params.Input)
                {
                    input.Name = RenameTo ?? input.NickName;
                    input.Description = $"Variable in '{Expression}'";
                }
            }
        }

        public enum ParameterSide { Input, Output }
    }
}
