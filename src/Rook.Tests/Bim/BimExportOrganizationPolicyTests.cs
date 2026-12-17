using Rook.Bim;
using Xunit;

namespace Rook.Tests.Bim
{
    public class BimExportOrganizationPolicyTests
    {
        [Fact]
        public void Legacy_IsFlatNoNameMinimal()
        {
            var p = BimExportOrganizationPolicy.Legacy;
            Assert.Equal(BimLayerScheme.Flat, p.LayerScheme);
            Assert.Equal(BimNameScheme.None, p.NameScheme);
            Assert.Equal(BimMetadataProfile.Minimal, p.MetadataProfile);
        }

        [Theory]
        [InlineData("by_category", BimLayerScheme.ByCategory)]
        [InlineData("by_level_then_category", BimLayerScheme.ByLevelThenCategory)]
        [InlineData("flat", BimLayerScheme.Flat)]
        public void TryParseLayer_ParsesKnownSchemes(string raw, BimLayerScheme expected)
        {
            Assert.True(BimExportOrganizationPolicy.TryParseLayer(raw, out var scheme));
            Assert.Equal(expected, scheme);
        }

        [Fact]
        public void TryParseLayer_RejectsUnknown()
        {
            Assert.False(BimExportOrganizationPolicy.TryParseLayer("spiral", out _));
        }

        [Theory]
        [InlineData("readable_with_id", BimNameScheme.ReadableWithId)]
        [InlineData("type_only", BimNameScheme.TypeOnly)]
        [InlineData("revit_name", BimNameScheme.RevitName)]
        [InlineData("none", BimNameScheme.None)]
        public void TryParseName_ParsesKnownSchemes(string raw, BimNameScheme expected)
        {
            Assert.True(BimExportOrganizationPolicy.TryParseName(raw, out var scheme));
            Assert.Equal(expected, scheme);
        }

        [Theory]
        [InlineData("minimal", BimMetadataProfile.Minimal)]
        [InlineData("standard", BimMetadataProfile.Standard)]
        [InlineData("full", BimMetadataProfile.Full)]
        public void TryParseProfile_ParsesKnownProfiles(string raw, BimMetadataProfile expected)
        {
            Assert.True(BimExportOrganizationPolicy.TryParseProfile(raw, out var profile));
            Assert.Equal(expected, profile);
        }

        [Fact]
        public void WireHelpers_EmitWireFormatNotEnumNames()
        {
            Assert.Equal("flat", BimExportOrganizationPolicy.LayerToWire(BimLayerScheme.Flat));
            Assert.Equal("by_category", BimExportOrganizationPolicy.LayerToWire(BimLayerScheme.ByCategory));
            Assert.Equal("by_level_then_category", BimExportOrganizationPolicy.LayerToWire(BimLayerScheme.ByLevelThenCategory));
            Assert.Equal("readable_with_id", BimExportOrganizationPolicy.NameToWire(BimNameScheme.ReadableWithId));
            Assert.Equal("type_only", BimExportOrganizationPolicy.NameToWire(BimNameScheme.TypeOnly));
            Assert.Equal("none", BimExportOrganizationPolicy.NameToWire(BimNameScheme.None));
            Assert.Equal("standard", BimExportOrganizationPolicy.ProfileToWire(BimMetadataProfile.Standard));
            Assert.Equal("full", BimExportOrganizationPolicy.ProfileToWire(BimMetadataProfile.Full));
            Assert.Equal("both", BimExportOrganizationPolicy.RoomsToWire(BimRoomsMode.Both));
            Assert.Equal("labels_only", BimExportOrganizationPolicy.RoomsToWire(BimRoomsMode.LabelsOnly));
            Assert.Equal("exclude", BimExportOrganizationPolicy.RoomsToWire(BimRoomsMode.Exclude));
        }

        [Fact]
        public void Resolve_UsesPresetDefaultsWhenNoOverrides()
        {
            var def = new BimPresetDefinition
            {
                DefaultLayerScheme = BimLayerScheme.ByLevelThenCategory,
                DefaultNameScheme = BimNameScheme.ReadableWithId,
                DefaultMetadataProfile = BimMetadataProfile.Full,
            };
            var result = BimExportOrganizationPolicy.Resolve(def, null, null, null, out var policy);
            Assert.True(result.Success);
            Assert.Equal(BimLayerScheme.ByLevelThenCategory, policy.LayerScheme);
            Assert.Equal(BimNameScheme.ReadableWithId, policy.NameScheme);
            Assert.Equal(BimMetadataProfile.Full, policy.MetadataProfile);
        }

        [Fact]
        public void Resolve_AppliesOverrides()
        {
            var def = new BimPresetDefinition
            {
                DefaultLayerScheme = BimLayerScheme.ByLevelThenCategory,
                DefaultNameScheme = BimNameScheme.ReadableWithId,
                DefaultMetadataProfile = BimMetadataProfile.Standard,
            };
            var result = BimExportOrganizationPolicy.Resolve(def, "by_category", "type_only", "minimal", out var policy);
            Assert.True(result.Success);
            Assert.Equal(BimLayerScheme.ByCategory, policy.LayerScheme);
            Assert.Equal(BimNameScheme.TypeOnly, policy.NameScheme);
            Assert.Equal(BimMetadataProfile.Minimal, policy.MetadataProfile);
        }

        [Fact]
        public void Resolve_RejectsBadOverrideWithInvalidScope()
        {
            var def = new BimPresetDefinition();
            var result = BimExportOrganizationPolicy.Resolve(def, "spiral", null, null, out _);
            Assert.False(result.Success);
            Assert.Equal(BimErrorCode.InvalidScope, result.ErrorCode);
        }

        [Fact]
        public void ColorPolicy_ParsesSerializesAndResolves()
        {
            Assert.True(BimExportOrganizationPolicy.TryParseColor("none", out var none));
            Assert.Equal(BimColorPolicy.None, none);
            Assert.True(BimExportOrganizationPolicy.TryParseColor("by_category", out var byCat));
            Assert.Equal(BimColorPolicy.ByCategory, byCat);
            Assert.False(BimExportOrganizationPolicy.TryParseColor("rainbow", out _));
            Assert.Equal("none", BimExportOrganizationPolicy.ColorToWire(BimColorPolicy.None));
            Assert.Equal("by_category", BimExportOrganizationPolicy.ColorToWire(BimColorPolicy.ByCategory));
            Assert.Equal(BimColorPolicy.None, BimExportOrganizationPolicy.Legacy.ColorPolicy);

            var def = new BimPresetDefinition();
            var ok = BimExportOrganizationPolicy.Resolve(def, null, null, null, "none", out var policy);
            Assert.True(ok.Success);
            Assert.Equal(BimColorPolicy.None, policy.ColorPolicy);

            var bad = BimExportOrganizationPolicy.Resolve(def, null, null, null, "rainbow", out _);
            Assert.False(bad.Success);
            Assert.Equal(BimErrorCode.InvalidScope, bad.ErrorCode);

            var flatDefault = BimExportOrganizationPolicy.Resolve(def, "flat", null, null, null, out var flatPolicy);
            Assert.True(flatDefault.Success);
            Assert.Equal(BimColorPolicy.None, flatPolicy.ColorPolicy);

            var flatByCat = BimExportOrganizationPolicy.Resolve(def, "flat", null, null, "by_category", out _);
            Assert.False(flatByCat.Success);
            Assert.Equal(BimErrorCode.InvalidScope, flatByCat.ErrorCode);
        }

        [Fact]
        public void LayerColorPalette_ProvidesArchitecturalStructuralColors()
        {
            Assert.Equal((59, 110, 156), BimExportLayerColorPalette.CategoryRgb("Structural Columns"));
            Assert.Equal((92, 141, 137), BimExportLayerColorPalette.CategoryRgb("Structural Framing"));
            Assert.Equal((107, 101, 96), BimExportLayerColorPalette.CategoryRgb("Structural Foundations"));
            Assert.Equal((74, 82, 90), BimExportLayerColorPalette.ParentLayerRgb);
        }
    }
}
