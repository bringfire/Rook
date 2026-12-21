using System.Text.Json;
using Xunit;

namespace Rook.Gh2.Tests;

public sealed class Gh2Wave8ATests
{
    private static JsonElement ParseJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static SliderDomainState DefaultSlider(decimal val = 0.25m)
        => new(Lower: 0m, HasLower: true, Upper: 1m, HasUpper: true, Decimals: 3, Value: val);

    [Fact]
    public void SetSlider_DomainAndValue_Valid()
    {
        var op = ParseJson("""{"op":"set_slider","min":1,"max":10,"decimals":0,"value":4}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out var plan, out var code, out var msg);
        Assert.True(ok, $"{code}: {msg}");
        Assert.NotNull(plan);
        Assert.True(plan!.ChangeLimits);
        Assert.True(plan.ChangeValue);
        Assert.Equal(1m, plan.EffectiveLower);
        Assert.Equal(10m, plan.EffectiveUpper);
        Assert.Equal(0, plan.EffectiveDecimals);
        Assert.Equal(4m, plan.EffectiveValue);
    }

    [Fact]
    public void SetSlider_ExplicitValue_RoundsToEffectiveDecimals()
    {
        var op = ParseJson("""{"op":"set_slider","min":0,"max":10,"decimals":0,"value":4.7}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out var plan, out _, out _);
        Assert.True(ok);
        Assert.Equal(5m, plan!.EffectiveValue);
    }

    [Fact]
    public void SetSlider_LimitsOnly_ClampsOutOfRangeCurrentValue()
    {
        var op = ParseJson("""{"op":"set_slider","min":2,"max":8}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(0.5m), out var plan, out _, out _);
        Assert.True(ok);
        Assert.True(plan!.ChangeLimits);
        Assert.True(plan.ChangeValue);
        Assert.Equal(2m, plan.EffectiveValue);
    }

    [Fact]
    public void SetSlider_LimitsOnly_PreservesInRangeCurrentValue()
    {
        var op = ParseJson("""{"op":"set_slider","min":0,"max":10}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(0.5m), out var plan, out _, out _);
        Assert.True(ok);
        Assert.True(plan!.ChangeLimits);
        Assert.False(plan.ChangeValue);
        Assert.Equal(0.5m, plan.EffectiveValue);
    }

    [Fact]
    public void SetSlider_DecimalsOnly_RoundsExistingValue()
    {
        var op = ParseJson("""{"op":"set_slider","decimals":1}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(0.26m), out var plan, out _, out _);
        Assert.True(ok);
        Assert.True(plan!.ChangeLimits);
        Assert.True(plan.ChangeValue);
        Assert.Equal(0.3m, plan.EffectiveValue);
    }

    [Fact]
    public void SetSlider_EmptyOp_Rejected()
    {
        var op = ParseJson("""{"op":"set_slider","object_id":"abc"}""");
        Assert.False(Gh2SliderPlanner.TryValidateOpShape(op, out var code, out _));
        Assert.Equal("missing_slider_value", code);
    }

    [Theory]
    [InlineData("""{"op":"set_slider","min":5,"max":5}""")]
    [InlineData("""{"op":"set_slider","min":10,"max":2}""")]
    public void SetSlider_InvalidLimitsOrder_Rejected(string json)
    {
        var op = ParseJson(json);
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out _, out var code, out _);
        Assert.False(ok);
        Assert.Equal("invalid_slider_limits", code);
    }

    [Theory]
    [InlineData("""{"op":"set_slider","decimals":-1}""")]
    [InlineData("""{"op":"set_slider","decimals":7}""")]
    [InlineData("""{"op":"set_slider","decimals":1.5}""")]
    [InlineData("""{"op":"set_slider","decimals":1.0}""")]
    [InlineData("""{"op":"set_slider","decimals":"2"}""")]
    [InlineData("""{"op":"set_slider","decimals":true}""")]
    public void SetSlider_InvalidDecimals_Rejected(string json)
    {
        var op = ParseJson(json);
        Assert.False(Gh2SliderPlanner.TryValidateOpShape(op, out var code, out _));
        Assert.Equal("invalid_slider_decimals", code);
    }

    [Theory]
    [InlineData("""{"op":"set_slider","min":"abc"}""")]
    [InlineData("""{"op":"set_slider","max":true}""")]
    [InlineData("""{"op":"set_slider","value":1e50}""")]
    public void SetSlider_NonNumericOrOverflow_Rejected(string json)
    {
        var op = ParseJson(json);
        Assert.False(Gh2SliderPlanner.TryValidateOpShape(op, out var code, out _));
        Assert.Equal("invalid_slider_limits", code);
    }

    [Fact]
    public void SetSlider_ExplicitValueOutOfNewRange_Rejected()
    {
        var op = ParseJson("""{"op":"set_slider","min":1,"max":5,"value":9}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out _, out var code, out _);
        Assert.False(ok);
        Assert.Equal("slider_value_out_of_range", code);
    }

    [Theory]
    [InlineData(4.5, 4)]
    [InlineData(5.5, 6)]
    public void SetSlider_MidpointRounding_MatchesGh2ToEven(double rawValue, double expectedValue)
    {
        var op = ParseJson($$"""{"op":"set_slider","min":0,"max":10,"decimals":0,"value":{{rawValue}}}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out var plan, out _, out _);
        Assert.True(ok);
        Assert.Equal((decimal)expectedValue, plan!.EffectiveValue);
    }

    [Fact]
    public void SetSlider_CollapsingRoundedBounds_Rejected()
    {
        var op = ParseJson("""{"op":"set_slider","min":0.2,"max":0.4,"decimals":0}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(), out _, out var code, out _);
        Assert.False(ok);
        Assert.Equal("invalid_slider_limits", code);
    }

    [Fact]
    public void SetSlider_NoOpLimits_DoesNotSetChangeLimits()
    {
        var op = ParseJson("""{"op":"set_slider","min":0,"max":1,"decimals":3}""");
        var ok = Gh2SliderPlanner.TryPlanSliderUpdate(op, DefaultSlider(0.25m), out var plan, out _, out _);
        Assert.True(ok);
        Assert.False(plan!.ChangeLimits);
        Assert.False(plan.ChangeValue);
    }

    [Fact]
    public void TrackedDocumentSnapshot_DefaultsCanvasFlagsFalse()
    {
        var snap = new TrackedDocumentSnapshot(
            DocIdentity: "00000000-0000-0000-0000-000000000001",
            Epoch: 1,
            Modifications: 0,
            Hash: "00000000-0000-0000-0000-000000000002",
            Modified: false,
            FilePath: null,
            CustodyMode: "untrusted",
            RookCreatedUnsaved: false,
            LastSolveState: "unsolved",
            UndoDepth: 0,
            RedoDepth: 0,
            FirstUndoName: null,
            FirstRedoName: null);
        Assert.False(snap.IsActiveCanvas);
        Assert.False(snap.IsInEditor);
    }
}
