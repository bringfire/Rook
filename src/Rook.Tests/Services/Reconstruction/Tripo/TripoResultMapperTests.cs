using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Tripo;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Reconstruction.Tripo;

public sealed class TripoResultMapperTests
{
    [Fact]
    public void ToEnvelope_TextToModelFixture_MapsModelGlbThumbnailAndSourceImage()
    {
        var json = LoadFixture("task-text-to-model-complete.json");

        var envelope = TripoResultMapper.ToEnvelope(json);

        var glb = envelope.Artifacts.Single(a => a.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Equal("glb", glb.ProviderMetadata["file_extension"].GetValue<string>());
        Assert.StartsWith("tripo_pbr_model_", glb.ProviderMetadata["file_name"].GetValue<string>(), StringComparison.Ordinal);

        Assert.Contains(envelope.Artifacts, a => a.Role == ReconstructionFileRoles.Thumbnail);
        Assert.Contains(envelope.Artifacts, a => a.Role == ReconstructionFileRoles.SourceImage);
        Assert.True(envelope.EnvelopeMetadata.ContainsKey("provider_result_json"));
    }

    [Theory]
    [InlineData("task-image-to-model-complete.json", ReconstructionFileRoles.ModelFbx, "fbx")]
    [InlineData("task-multiview-complete.json", ReconstructionFileRoles.ModelGlb, "glb")]
    [InlineData("task-retopology-from-task-complete.json", ReconstructionFileRoles.ModelFbx, "fbx")]
    [InlineData("task-retopology-from-token-complete.json", ReconstructionFileRoles.ModelFbx, "fbx")]
    [InlineData("task-convert-fbx-complete.json", ReconstructionFileRoles.ModelFbx, "fbx")]
    [InlineData("task-convert-obj-complete.json", ReconstructionFileRoles.ModelObj, "zip")]
    [InlineData("task-convert-glb-complete.json", ReconstructionFileRoles.ModelGlb, "glb")]
    [InlineData("task-convert-stl-complete.json", ReconstructionFileRoles.ModelStl, "stl")]
    [InlineData("task-convert-usdz-complete.json", ReconstructionFileRoles.ModelUsdz, "usdz")]
    public void MapArtifacts_AllSlice0CompletedFixtures_MapExpectedRoleExtensionAndSanitizedFilename(
        string fixtureName, string expectedRole, string expectedExtension)
    {
        var json = LoadFixture(fixtureName);

        var artifacts = TripoResultMapper.MapArtifacts(json);

        var primary = Assert.Single(artifacts, a => a.Role == expectedRole);
        Assert.Equal(expectedExtension, primary.ProviderMetadata["file_extension"].GetValue<string>());
        var fileName = primary.ProviderMetadata["file_name"].GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(fileName));
        Assert.DoesNotContain("/", fileName);
        Assert.DoesNotContain("\\", fileName);
    }

    [Fact]
    public void MapArtifacts_RetopologyFromToken_IgnoresNonStringNormalizationFields()
    {
        var json = LoadFixture("task-retopology-from-token-complete.json");

        var envelope = TripoResultMapper.ToEnvelope(json);

        Assert.Contains(envelope.Artifacts, a => a.Role == ReconstructionFileRoles.ModelFbx);
        Assert.Contains(envelope.Artifacts, a => a.Role == ReconstructionFileRoles.Thumbnail);
        Assert.Equal(2, envelope.Artifacts.Count);
    }

    private static JsonNode LoadFixture(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, "src", "Rook.Tests", "Services", "Reconstruction", "Tripo", "Fixtures", fileName);
            if (File.Exists(candidate))
                return JsonNode.Parse(File.ReadAllText(candidate))!;

            candidate = Path.Combine(dir, "Services", "Reconstruction", "Tripo", "Fixtures", fileName);
            if (File.Exists(candidate))
                return JsonNode.Parse(File.ReadAllText(candidate))!;

            dir = Path.GetDirectoryName(dir);
        }

        throw new FileNotFoundException($"Could not locate Tripo fixture '{fileName}'.");
    }
}
