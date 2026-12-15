using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Handlers;

public sealed class ReconstructionOpHandlerTests : IDisposable
{
    private const string HunyuanModelId = "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d";

    private readonly List<string> _roots = new();
    private readonly List<ReconstructionJobManager> _managers = new();

    public static IEnumerable<object[]> StatusForMappings() => new[]
    {
        // typed failures map to specific non-500 statuses
        new object[] { ReconstructionErrorMapping.MissingCredentialFailure(), 400 },
        new object[] { MappedFailure(GenerationErrorCode.QuotaExceeded), 429 },
        new object[] { MappedFailure(GenerationErrorCode.DependencyUnavailable), 503 },
        new object[] { MappedFailure(GenerationErrorCode.ContentPolicy), 422 },
        // guards: an existing 400 arm stays 400; the default arm stays 500
        new object[] { MappedFailure(GenerationErrorCode.InvalidRequest), 400 },
        new object[] { MappedFailure(GenerationErrorCode.ExecutionFailed), 500 }, // -> provider_failed
    };

    private static ReconstructionFailure MappedFailure(GenerationErrorCode code)
        => ReconstructionErrorMapping.ToFailure(new GenerationError(code, "x", Retryable: false));

    [Theory]
    [MemberData(nameof(StatusForMappings))]
    public void StatusFor_MapsTypedFailureToHttpStatus(ReconstructionFailure failure, int expected)
    {
        Assert.Equal(expected, ReconstructionOpHandler.StatusFor(failure));
    }

    public void Dispose()
    {
        // Drain background loops BEFORE deleting the temp dirs they write into.
        foreach (var manager in _managers)
        {
            try { manager.Dispose(); }
            catch { /* idempotent best-effort teardown */ }
        }

        foreach (var root in _roots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DispatchAsync_Models_ReturnsDefaultStableCatalog()
    {
        var fixture = CreateFixture();

        var response = await fixture.Handler.DispatchAsync(
            @"{""op"":""models""}",
            CancellationToken.None);

        Assert.True(response.Success);
        var json = JsonSerializer.Serialize(response.Data);
        Assert.Contains(HunyuanModelId, json);
        Assert.DoesNotContain("fal-ai/meshy/v6/image-to-3d", json);
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.False(Assert.IsType<bool>(data["include_experimental"]));
        Assert.False(Assert.IsType<bool>(data["include_hidden"]));
        Assert.Empty(Assert.IsAssignableFrom<object[]>(data["warnings"]));
    }

    [Fact]
    public async Task Models_ExposesOptionsAndCapabilityFlags_ForPro()
    {
        var fixture = CreateFixture();
        var response = await fixture.Handler.DispatchAsync(
            @"{""op"":""models"",""include_experimental"":true}", CancellationToken.None);

        Assert.True(response.Success);
        var json = JsonSerializer.Serialize(response.Data);
        Assert.Contains("fal-ai/hunyuan-3d/v3.1/pro/image-to-3d", json);
        Assert.Contains("\"supports_multi_view\":true", json);
        Assert.Contains("\"supports_single_image\":true", json);
        Assert.Contains("\"generate_type\"", json);
        Assert.Contains("\"allowed_values\"", json);
        Assert.Contains("\"face_count\"", json);
    }

    [Fact]
    public async Task Models_BirefnetExcluded_ByCapabilityFilter()
    {
        var fixture = CreateFixture();
        var response = await fixture.Handler.DispatchAsync(
            @"{""op"":""models"",""include_experimental"":true,""include_hidden"":true}", CancellationToken.None);

        var json = JsonSerializer.Serialize(response.Data);
        Assert.DoesNotContain("fal-ai/birefnet/v2", json);   // no model_glb/model_obj role
    }

    [Fact]
    public async Task DispatchAsync_SubmitMissingSource_ReturnsStructuredFailure()
    {
        var fixture = CreateFixture();

        var response = await fixture.Handler.DispatchAsync(
            @"{""op"":""submit_job"",""model_id"":""fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d""}",
            CancellationToken.None);

        Assert.False(response.Success);
        Assert.Equal(400, response.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("invalid_request", data["code"]);
        Assert.Equal("source_artifact_id", data["field"]);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_ResolvesPreferredAssetPath()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_glb", data["asset_role"]);
        Assert.EndsWith("model_glb.glb", Assert.IsType<string>(data["path"]));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_GlbWithTextureCarriesMaterialRepair()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          },
          "texture": {"url": "https://example.test/texture.png", "file_name": "texture_20250901.png"}
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_glb", data["asset_role"]);
        var repair = Assert.IsType<Dictionary<string, object?>>(data["material_repair"]);
        Assert.Equal("Rook Reconstruction cccccccc", repair["material_name"]);
        var maps = Assert.IsAssignableFrom<IReadOnlyList<object?>>(repair["maps"]);
        var baseMap = Assert.IsType<Dictionary<string, object?>>(Assert.Single(maps));
        Assert.Equal("base_color", baseMap["channel"]);
        Assert.Equal("texture", baseMap["role"]);
        Assert.Equal("texture_20250901.png", baseMap["file_name"]);
        Assert.EndsWith("texture.png", Assert.IsType<string>(baseMap["path"]));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_AppendsNormalMapWhenPresent()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        fixture.Downloader.Files["https://example.test/base.png"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/normal.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/m.glb"},
          "texture_urls": [
            {
              "base_color": {"url": "https://example.test/base.png", "file_name": "texture_0.png"},
              "normal":     {"url": "https://example.test/normal.png", "file_name": "texture_0_normal.png"},
              "metallic":   null,
              "roughness":  null
            }
          ]
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var repair = Assert.IsType<Dictionary<string, object?>>(data["material_repair"]);
        var maps = Assert.IsAssignableFrom<IReadOnlyList<object?>>(repair["maps"]);
        Assert.Equal(2, maps.Count);

        var baseMap = Assert.IsType<Dictionary<string, object?>>(maps[0]);
        Assert.Equal("base_color", baseMap["channel"]);
        Assert.Equal("texture_base_color", baseMap["role"]);

        var normalMap = Assert.IsType<Dictionary<string, object?>>(maps[1]);
        Assert.Equal("normal", normalMap["channel"]);
        Assert.Equal("texture_normal", normalMap["role"]);
        Assert.Equal("texture_0_normal.png", normalMap["file_name"]);
        Assert.EndsWith("texture_normal.png", Assert.IsType<string>(normalMap["path"]));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_AppendsAllPbrMapsWhenPresent()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        fixture.Downloader.Files["https://example.test/base.png"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/normal.png"] = new byte[] { 7, 8, 9 };
        fixture.Downloader.Files["https://example.test/rough.png"] = new byte[] { 10, 11, 12 };
        fixture.Downloader.Files["https://example.test/metal.png"] = new byte[] { 13, 14, 15 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/m.glb"},
          "texture_urls": [
            {
              "base_color": {"url": "https://example.test/base.png",   "file_name": "texture_0.png"},
              "normal":     {"url": "https://example.test/normal.png", "file_name": "texture_0_normal.png"},
              "roughness":  {"url": "https://example.test/rough.png",  "file_name": "texture_0_roughness.png"},
              "metallic":   {"url": "https://example.test/metal.png",  "file_name": "texture_0_metallic.png"}
            }
          ]
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var repair = Assert.IsType<Dictionary<string, object?>>(data["material_repair"]);
        var maps = Assert.IsAssignableFrom<IReadOnlyList<object?>>(repair["maps"]);
        Assert.Equal(4, maps.Count);

        var expected = new[]
        {
            ("base_color", "texture_base_color"),
            ("normal",     "texture_normal"),
            ("roughness",  "texture_roughness"),
            ("metallic",   "texture_metallic"),
        };
        for (var i = 0; i < expected.Length; i++)
        {
            var entry = Assert.IsType<Dictionary<string, object?>>(maps[i]);
            Assert.Equal(expected[i].Item1, entry["channel"]);
            Assert.Equal(expected[i].Item2, entry["role"]);
        }
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_NoBaseColorYieldsNoMaterialRepair()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        { "model_glb": {"url": "https://example.test/m.glb"} }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.False(data.ContainsKey("material_repair"));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_DefaultFallsBackToObjWithCompanions()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cccccccc-cccc-cccc-cccc-cccccccccccc\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_obj", data["asset_role"]);
        Assert.Equal("model.obj", data["file_name"]);
        var importPath = Assert.IsType<string>(data["path"]);
        Assert.EndsWith(
            Path.Combine("import_bundle_cccccccccccccccccccccccccccccccc", "model.obj"),
            importPath);
        Assert.EndsWith("model_obj.obj", Assert.IsType<string>(data["source_path"]));
        var companions = Assert.IsAssignableFrom<object[]>(data["companion_files"]);
        Assert.Equal(2, companions.Length);
        var material = Assert.Single(
            companions.Select(item => Assert.IsType<Dictionary<string, object?>>(item)),
            item => item["role"]?.Equals("material_mtl") == true);
        var texture = Assert.Single(
            companions.Select(item => Assert.IsType<Dictionary<string, object?>>(item)),
            item => item["role"]?.Equals("texture") == true);
        Assert.Equal("material.mtl", material["file_name"]);
        Assert.Equal("texture.png", texture["file_name"]);
        Assert.True(File.Exists(importPath));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(importPath)!, "material.mtl")));
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(importPath)!, "texture.png")));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_StagesDetailedTextureRolesForObj()
    {
        // PBR packages carry detailed texture roles (texture_base_color, texture_normal, …) but no
        // generic `texture` blob. The OBJ companion set must still include those images, or the model
        // imports without its maps.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/base_color.png"] = new byte[] { 7, 8, 9 };
        fixture.Downloader.Files["https://example.test/normal.png"] = new byte[] { 10, 11, 12 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture_urls": {
            "base_color": {"url": "https://example.test/base_color.png"},
            "normal": {"url": "https://example.test/normal.png"}
          }
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"ffffffff-ffff-ffff-ffff-ffffffffffff\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_obj", data["asset_role"]);
        var companions = Assert.IsAssignableFrom<object[]>(data["companion_files"])
            .Select(item => Assert.IsType<Dictionary<string, object?>>(item))
            .ToList();
        Assert.Contains(companions, c => c["role"]?.Equals("material_mtl") == true);
        Assert.Contains(companions, c => c["role"]?.Equals("texture_base_color") == true);
        Assert.Contains(companions, c => c["role"]?.Equals("texture_normal") == true);

        // every companion is physically staged next to the OBJ under its returned file name
        var importPath = Assert.IsType<string>(data["path"]);
        var bundleDir = Path.GetDirectoryName(importPath)!;
        foreach (var companion in companions)
            Assert.True(File.Exists(Path.Combine(bundleDir, Assert.IsType<string>(companion["file_name"]))));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_PreservesDetailedTextureProviderFilename()
    {
        // The .mtl references the provider's texture filename (e.g. albedo.png). The staged companion
        // for a detailed texture role must carry that provider filename, not the blob role name
        // (texture_base_color.png), or the OBJ imports with the image present but unresolved.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://cdn.example.test/download?id=base"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture_urls": {
            "base_color": {"url": "https://cdn.example.test/download?id=base", "file_name": "albedo.png"}
          }
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"ffffffff-ffff-ffff-ffff-ffffffffffff\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var companions = Assert.IsAssignableFrom<object[]>(data["companion_files"])
            .Select(item => Assert.IsType<Dictionary<string, object?>>(item))
            .ToList();
        var baseColor = Assert.Single(companions, c => c["role"]?.Equals("texture_base_color") == true);
        Assert.Equal("albedo.png", baseColor["file_name"]);   // provider filename, not the blob role name

        var importPath = Assert.IsType<string>(data["path"]);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(importPath)!, "albedo.png")));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_RootModelGlbObjDoesNotMasqueradeAsGlb()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/hunyuan.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/hunyuan.obj"},
          "model_urls": {
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_obj", data["asset_role"]);
        var companions = Assert.IsAssignableFrom<object[]>(data["companion_files"]);
        Assert.Equal(2, companions.Length);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_ObjFilenameCollisionFailsAndCleansBundle()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl", "file_name": "shared-name.dat"}
          },
          "texture": {"url": "https://example.test/texture.png", "file_name": "shared-name.dat"}
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"dddddddd-dddd-dddd-dddd-dddddddddddd\"" +
            "}");

        Assert.False(response.Success);
        Assert.Equal(400, response.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("filename_collision", data["code"]);
        Assert.False(Assert.IsType<bool>(data["retryable"]));
        var bundleDir = Path.Combine(
            Path.GetDirectoryName(fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ModelObj))!,
            "import_bundle_dddddddddddddddddddddddddddddddd");
        Assert.False(Directory.Exists(bundleDir));
    }

    [Fact]
    public async Task DispatchOffUi_CleanupPreparedImport_RemovesPreparedObjBundle()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!);
        const string importId = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
        var prepare = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            $"\"import_id\":\"{importId}\"" +
            "}");
        Assert.True(prepare.Success, JsonSerializer.Serialize(prepare.Data));
        var prepareData = Assert.IsType<Dictionary<string, object?>>(prepare.Data);
        var importPath = Assert.IsType<string>(prepareData["path"]);
        var bundleDir = Path.GetDirectoryName(importPath)!;
        Assert.True(Directory.Exists(bundleDir));

        var cleanup = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"cleanup_prepared_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            $"\"import_id\":\"{importId}\"," +
            $"\"path\":{JsonSerializer.Serialize(importPath)}" +
            "}");

        Assert.True(cleanup.Success, JsonSerializer.Serialize(cleanup.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(cleanup.Data);
        Assert.Equal(package.Id.ToString("D"), data["package_id"]);
        Assert.Equal(importId, data["import_id"]);
        Assert.True(Assert.IsType<bool>(data["removed"]));
        Assert.False(Directory.Exists(bundleDir));
    }

    [Fact]
    public async Task DispatchOffUi_CleanupPreparedImport_RejectsPathOutsideExpectedBundle()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"}
          }
        }
        """)!);
        var modelPath = fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ModelObj);

        var cleanup = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"cleanup_prepared_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee\"," +
            $"\"path\":{JsonSerializer.Serialize(modelPath)}" +
            "}");

        Assert.False(cleanup.Success);
        Assert.Equal(400, cleanup.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(cleanup.Data);
        Assert.Equal("invalid_request", data["code"]);
        Assert.False(Assert.IsType<bool>(data["retryable"]));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_AllowsExplicitObjDebugOverride()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"assetRole\":\"model_obj\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("model_obj", data["asset_role"]);
        Assert.Equal(2, Assert.IsAssignableFrom<object[]>(data["companion_files"]).Length);
    }

    [Fact]
    public async Task DispatchAsync_Status_PollsAndReturnsWrappedJob()
    {
        var fixture = CreateFixture();
        fixture.Provider.StatusComplete.Enqueue(true);
        fixture.Provider.ResultJson = JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!;
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var submit = await fixture.Handler.DispatchAsync(
            "{" +
            $"\"op\":\"submit_job\",\"source_artifact_id\":\"{source.Id}\"," +
            $"\"model_id\":\"{HunyuanModelId}\"" +
            "}",
            CancellationToken.None);
        var submitData = Assert.IsType<Dictionary<string, object?>>(submit.Data);

        var response = await fixture.Handler.DispatchAsync(
            "{" +
            "\"op\":\"job_status\"," +
            $"\"job_id\":\"{submitData["job_id"]}\"" +
            "}",
            CancellationToken.None);

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var job = Assert.IsType<Dictionary<string, object?>>(data["job"]);
        Assert.Equal("complete", job["state"]);
        Assert.True(Assert.IsType<bool>(data["result_available"]));
        Assert.Empty(Assert.IsAssignableFrom<object[]>(data["warnings"]));
        Assert.Equal(new[] { "req-123" }, fixture.Provider.ResultCalls);
    }

    [Fact]
    public async Task DispatchOffUi_Result_ReturnsCompactPackageSummary()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!, jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id));

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"job_result\"," +
            $"\"job_id\":\"{jobId}\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.True(Assert.IsType<bool>(data["result_available"]));
        Assert.Equal("reconstruction_package", data["result_kind"]);   // 3D job: typed kind present, package unchanged
        var summary = Assert.IsType<Dictionary<string, object?>>(data["package"]);
        Assert.Equal(package.Id.ToString("D"), summary["artifact_id"]);
        Assert.Contains("model_glb", Assert.IsAssignableFrom<object[]>(summary["asset_roles"]));
        Assert.Equal("model_glb", summary["preferred_asset_role"]);
        Assert.Equal("model_glb", summary["resolved_import_role"]);
    }

    [Fact]
    public void Result_RemoveBackgroundJob_ResultKindPreprocessedImage_PackageNull()
    {
        // bg-removal result must NOT masquerade as a 3D package: result_kind=preprocessed_image,
        // image-role metadata present, package null.
        var fixture = CreateFixture();
        var preprocessed = fixture.Store.Create(
            ReconstructionArtifactKinds.PreprocessedImage,
            new[]
            {
                new BlobInput("image", new byte[] { 1, 2, 3 }, "png"),
                new BlobInput("mask", new byte[] { 4, 5, 6 }, "png"),
            });
        var jobId = Guid.NewGuid();
        fixture.Ledger.Append(
            ReconstructionJobLedgerRecord.Complete(jobId, preprocessed.Id, "remove_background"));

        var response = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"job_result\",\"job_id\":\"{jobId}\"}}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        Assert.Equal("preprocessed_image", data["result_kind"]);
        Assert.Null(data["package"]);
        var roles = Assert.IsAssignableFrom<object[]>(data["asset_roles"]);
        Assert.Contains("image", roles);
        Assert.Contains("mask", roles);
    }

    [Fact]
    public async Task Result_ResolvedImportRole_PreferredPresent_EqualsPreferred()
    {
        // glb delivered → manifest preferred_asset (model_glb) is present → resolver returns preferred.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        { "model_urls": { "glb": {"url": "https://example.test/model.glb"} } }
        """)!, jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id));

        var response = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"job_result\",\"job_id\":\"{jobId}\"}}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var summary = Assert.IsType<Dictionary<string, object?>>(data["package"]);
        Assert.Equal("model_glb", summary["preferred_asset_role"]);
        Assert.Equal("model_glb", summary["resolved_import_role"]);
    }

    [Fact]
    public async Task Result_ResolvedImportRole_PreferredMissing_FallbackPresent_EqualsFallback()
    {
        // obj+mtl+texture delivered, NO glb → preferred (model_glb) absent → fallback resolves to model_obj.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!, jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id));

        var response = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"job_result\",\"job_id\":\"{jobId}\"}}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var summary = Assert.IsType<Dictionary<string, object?>>(data["package"]);
        Assert.Equal("model_glb", summary["preferred_asset_role"]);          // catalog preference, absent here
        Assert.Equal("model_obj", summary["resolved_import_role"]);          // what import will actually use
        Assert.NotEqual(summary["preferred_asset_role"], summary["resolved_import_role"]);
    }

    [Fact]
    public async Task Result_ResolvedImportRole_DegenerateManifest_IsNull_AndDoesNotThrow()
    {
        // DEFENSIVE case — NOT a normal package. The materializer guarantees glb|obj, and the static
        // manifest's fallback_order lists both, so a naturally materialized package can never resolve to
        // null. We force a malformed/degenerate manifest (preferred names an absent role, fallback empty)
        // to prove the resolver returns null without throwing and the op still succeeds.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        { "model_urls": { "obj": {"url": "https://example.test/model.obj"} } }
        """)!, jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id));

        var manifestPath = fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ImportManifest);
        File.WriteAllText(manifestPath, "{\"schema_version\":1,\"preferred_asset\":\"model_glb\",\"fallback_order\":[]}");

        var response = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"job_result\",\"job_id\":\"{jobId}\"}}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var summary = Assert.IsType<Dictionary<string, object?>>(data["package"]);
        Assert.Null(summary["resolved_import_role"]);
    }

    [Fact]
    public async Task DispatchOffUi_Result_TextureExpectedBarePackage_SerializesMissingTextureWarning()
    {
        // Pins the UI-facing contract: the result op must serialize the degraded-texture warning so the
        // UI reads result.warnings[] rather than inferring degradation from raw asset_roles.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!, jobId);   // bare package: model_glb only, no texture/material
        // Complete() blanks model_id (which would null the catalog lookup and suppress the warning), so
        // build the terminal record from Queued with a real model id and TextureExpected = true.
        fixture.Ledger.Append(
            ReconstructionJobLedgerRecord.Queued(jobId, HunyuanModelId, Guid.NewGuid(), "image", textureExpected: true)
                with
                {
                    State = ReconstructionJobState.Complete,
                    Stage = ReconstructionJobStage.Complete,
                    ResultArtifactId = package.Id,
                    ResultAvailable = true,
                });

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"job_result\"," +
            $"\"job_id\":\"{jobId}\"" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var warnings = Assert.IsAssignableFrom<object[]>(data["warnings"]);
        var warning = Assert.IsType<Dictionary<string, object?>>(Assert.Single(warnings));
        Assert.Equal("result_missing_texture", warning["code"]);
        var details = Assert.IsType<Dictionary<string, object?>>(warning["details"]);
        Assert.Equal(HunyuanModelId, details["model_id"]);
        Assert.Contains("model_glb", Assert.IsAssignableFrom<object[]>(details["delivered_roles"]));
    }

    [Fact]
    public async Task DispatchOffUi_RecordImport_AppendsImportManifestHistory()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!);

        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"record_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"asset_role\":\"model_glb\"," +
            "\"path\":\"C:/Rook/import_bundle_123/model.obj\"," +
            "\"source_path\":\"C:/Rook/model_obj.obj\"," +
            "\"imported_ids\":[\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\"]," +
            "\"associated\":true" +
            "}");

        Assert.True(response.Success);
        var manifest = JsonNode.Parse(File.ReadAllText(
            fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ImportManifest)))!;
        Assert.Equal(
            "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            manifest["imports"]![0]!["imported_ids"]![0]!.GetValue<string>());
        Assert.True(manifest["imports"]![0]!["associated"]!.GetValue<bool>());
        Assert.Equal("C:/Rook/import_bundle_123/model.obj", manifest["imports"]![0]!["path"]!.GetValue<string>());
        Assert.Equal("C:/Rook/model_obj.obj", manifest["imports"]![0]!["source_path"]!.GetValue<string>());
    }

    [Fact]
    public async Task DispatchOffUi_RecordImport_ReplacesExistingImportId()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"}
          }
        }
        """)!);
        const string importId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

        fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"record_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            $"\"import_id\":\"{importId}\"," +
            "\"asset_role\":\"model_glb\"," +
            "\"imported_ids\":[\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\"]," +
            "\"associated\":false" +
            "}");
        var response = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"record_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            $"\"import_id\":\"{importId}\"," +
            "\"asset_role\":\"model_glb\"," +
            "\"imported_ids\":[\"cccccccc-cccc-cccc-cccc-cccccccccccc\"]," +
            "\"associated\":true" +
            "}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var manifest = JsonNode.Parse(File.ReadAllText(
            fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ImportManifest)))!;
        var imports = manifest["imports"]!.AsArray();
        Assert.Single(imports);
        Assert.Equal(
            "cccccccc-cccc-cccc-cccc-cccccccccccc",
            imports[0]!["imported_ids"]![0]!.GetValue<string>());
        Assert.True(imports[0]!["associated"]!.GetValue<bool>());
    }

    private static async Task<Artifact> BuildPackageAsync(Fixture fixture, JsonNode resultJson, Guid? jobId = null)
    {
        var result = await fixture.Materializer.MaterializeAsync(
            jobId ?? Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "fal",
            HunyuanModelId,
            FalReconstructionResultMapper.ToEnvelope(resultJson),
            CancellationToken.None);
        Assert.True(result.Success, JsonSerializer.Serialize(result.Error));
        return result.Package!;
    }

    [Fact]
    public async Task ResolvedImportRole_MatchesPrepareImportAssetRole_ForSamePackage()
    {
        // The load-bearing promise: the panel's "Import will use" role equals the role the import plan
        // will use. Same package, no requested assetRole — preferred (model_glb) missing, fallback
        // (model_obj) present, i.e. the live textured-Hunyuan shape.
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.obj"] = new byte[] { 1, 2, 3 };
        fixture.Downloader.Files["https://example.test/material.mtl"] = new byte[] { 4, 5, 6 };
        fixture.Downloader.Files["https://example.test/texture.png"] = new byte[] { 7, 8, 9 };
        var jobId = Guid.NewGuid();
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_urls": {
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"}
        }
        """)!, jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, package.Id));

        // Panel-side prediction (job_result → package summary).
        var resultResponse = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"job_result\",\"job_id\":\"{jobId}\"}}");
        Assert.True(resultResponse.Success, JsonSerializer.Serialize(resultResponse.Data));
        var resultData = Assert.IsType<Dictionary<string, object?>>(resultResponse.Data);
        var summary = Assert.IsType<Dictionary<string, object?>>(resultData["package"]);
        var predicted = Assert.IsType<string>(summary["resolved_import_role"]);
        Assert.Equal("model_obj", predicted);

        // Import-plan role for the SAME package, no assetRole override.
        var prepareResponse = fixture.Handler.DispatchOffUi(
            "{" +
            "\"op\":\"prepare_import\"," +
            $"\"package_id\":\"{package.Id}\"," +
            "\"import_id\":\"cafe1234-cafe-cafe-cafe-cafecafecafe\"" +
            "}");
        Assert.True(prepareResponse.Success, JsonSerializer.Serialize(prepareResponse.Data));
        var prepareData = Assert.IsType<Dictionary<string, object?>>(prepareResponse.Data);

        // The promise: prediction == plan role.
        Assert.Equal(predicted, prepareData["asset_role"]);
    }

    [Fact]
    public async Task ImportPackage_Async_RoutesToClient_AndReturnsData()
    {
        var fixture = CreateFixture();
        var pkg = Guid.NewGuid();
        var body = $"{{\"op\":\"import_package\",\"package_id\":\"{pkg:D}\"}}";

        var resp = await fixture.Handler.DispatchAsync(body);

        Assert.True(resp.Success);
        Assert.Equal(pkg, fixture.ImportClient.LastPackageId);
        // Adapter must relay the client's data shape unchanged — no double-wrap, no dropped fields.
        var data = Assert.IsType<JsonObject>(resp.Data);
        Assert.Equal("model_obj", (string?)data["asset_role"]);
        Assert.NotNull(data["imported_ids"]);
        Assert.Equal(1, data["imported_ids"]!.AsArray().Count);
    }

    [Fact]
    public void ImportPackage_OffUi_IsRejected_WithoutInvokingClient()
    {
        var fixture = CreateFixture();
        var body = $"{{\"op\":\"import_package\",\"package_id\":\"{Guid.NewGuid():D}\"}}";

        var resp = fixture.Handler.DispatchOffUi(body);

        Assert.False(resp.Success);
        Assert.Equal(400, resp.HttpStatus);
        // Structured invalid-op failure (must route through async dispatcher) — NOT an accidental client run.
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        Assert.Equal("invalid_request", data["code"]);
        Assert.Null(fixture.ImportClient.LastPackageId);   // client must NOT be invoked off-UI
    }

    [Fact]
    public void RemoveBackground_OffUi_IsRejected()
    {
        // remove_background is an async op; the off-UI dispatcher must reject it (400 invalid_request),
        // mirroring import_package — it must never run off the UI dispatch path.
        var fixture = CreateFixture();
        var body = $"{{\"op\":\"remove_background\",\"source_artifact_id\":\"{Guid.NewGuid():D}\"}}";

        var resp = fixture.Handler.DispatchOffUi(body);

        Assert.False(resp.Success);
        Assert.Equal(400, resp.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        Assert.Equal("invalid_request", data["code"]);
    }

    [Fact]
    public void ModelsOp_Excludes_RemoveBackgroundTasks()
    {
        // The reconstruct picker must list only 3D-producing models. With experimental+hidden included,
        // the remove_background (birefnet) entry is present in the raw catalog but must be filtered out,
        // while 3D models (hunyuan) remain and now carry the new input/prompt descriptors.
        var fixture = CreateFixture();

        var response = fixture.Handler.DispatchOffUi(
            @"{""op"":""models"",""include_experimental"":true,""include_hidden"":true}");

        Assert.True(response.Success, JsonSerializer.Serialize(response.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(response.Data);
        var models = Assert.IsAssignableFrom<object[]>(data["models"])
            .Select(m => Assert.IsType<Dictionary<string, object?>>(m))
            .ToArray();

        Assert.All(models, m =>
        {
            Assert.DoesNotContain("birefnet", Assert.IsType<string>(m["model_id"]));
            Assert.NotEqual("remove_background", Assert.IsType<string>(m["task"]));
        });

        var hunyuan = Assert.Single(
            models, m => Assert.IsType<string>(m["model_id"]) == HunyuanModelId);
        // 3D entries now expose the descriptive capability metadata.
        Assert.True(hunyuan.ContainsKey("input"));
        Assert.True(hunyuan.ContainsKey("prompt"));
    }

    [Fact]
    public void DispatchOffUi_AssembleViewSet_ReachesAssembler()
    {
        var spy = new RecordingViewSetAssembler();
        var handler = BuildHandler(assembler: spy);
        var body = """{"op":"assemble_view_set","views":[{"slot":"front","artifact_id":"00000000-0000-0000-0000-000000000001"}]}""";

        var resp = handler.DispatchOffUi(body);

        Assert.True(spy.Called);
        Assert.Equal(200, resp.HttpStatus);   // spy returns success
    }

    [Fact]
    public async Task DispatchAsync_AssembleViewSet_IsRejectedAsUnknown_NotAsync()
    {
        var spy = new RecordingViewSetAssembler();
        var handler = BuildHandler(assembler: spy);
        var body = """{"op":"assemble_view_set","views":[]}""";

        var resp = await handler.DispatchAsync(body);

        // assemble_view_set is off-UI only; it must NOT be handled by the async dispatcher.
        Assert.False(spy.Called);
        Assert.Equal(400, resp.HttpStatus);
    }

    // ─── Task 3: handler envelope tests ──────────────────────────────────────

    [Fact]
    public void AssembleViewSet_Success_ReturnsSpecEnvelope()
    {
        var store = NewStore();
        var a = SeedImageArtifact(store, "generated_image");
        var handler = BuildHandler(store: store, assembler: new ReconstructionViewSetAssembler(store));
        var body = $$"""{"op":"assemble_view_set","views":[{"slot":"front","artifact_id":"{{a.Id:D}}"}]}""";

        var resp = handler.DispatchOffUi(body);

        Assert.Equal(200, resp.HttpStatus);
        var data = (IDictionary<string, object?>)resp.Data!;
        Assert.NotNull(data["view_set_artifact_id"]);
        Assert.Equal("reconstruction_view_set", data["kind"]);
        Assert.Equal(new[] { "front", "left", "right", "back" }, ((IEnumerable<string>)data["slots_expected"]!).ToArray());
        Assert.Equal(new[] { "front" }, ((IEnumerable<string>)data["slots_present"]!).ToArray());
        Assert.Equal(false, data["complete"]);
        Assert.NotNull(data["views"]);
        Assert.Equal(new[] { a.Id.ToString("D") }, ((IEnumerable<string>)data["parent_ids"]!).ToArray());
        Assert.Empty((IEnumerable<object?>)data["warnings"]!);
    }

    [Fact]
    public void AssembleViewSet_UnknownSlot_Returns400WithReason()   // assembler-side reject
    {
        var store = NewStore();
        var a = SeedImageArtifact(store, "generated_image");
        var handler = BuildHandler(store: store, assembler: new ReconstructionViewSetAssembler(store));
        var body = $$"""{"op":"assemble_view_set","views":[{"slot":"frnot","artifact_id":"{{a.Id:D}}"}]}""";

        var resp = handler.DispatchOffUi(body);

        Assert.Equal(400, resp.HttpStatus);
        var data = (IDictionary<string, object?>)resp.Data!;
        Assert.Equal("invalid_view_set", data["code"]);
        var details = (IReadOnlyDictionary<string, object?>)data["details"]!;
        Assert.Equal("unknown_slot", details["reason"]);
    }

    [Fact]
    public void AssembleViewSet_ParseFailure_SerializesEnvelope()   // parser-side reject
    {
        var store = NewStore();
        var a = SeedImageArtifact(store, "generated_image");
        var handler = BuildHandler(store: store, assembler: new ReconstructionViewSetAssembler(store));
        // provenance as an array is a parser-level structural reject.
        var body = $$"""{"op":"assemble_view_set","views":[{"slot":"front","artifact_id":"{{a.Id:D}}","provenance":[]}]}""";

        var resp = handler.DispatchOffUi(body);

        Assert.Equal(400, resp.HttpStatus);
        var data = (IDictionary<string, object?>)resp.Data!;
        Assert.Equal("invalid_provenance", data["code"]);
        var details = (IReadOnlyDictionary<string, object?>)data["details"]!;
        Assert.Equal("provenance_not_object", details["reason"]);
    }

    [Fact]
    public void AssembleViewSet_ViewsEchoProvenanceIntact()   // provenance round-trip / serialization hazard
    {
        var store = NewStore();
        var a = SeedImageArtifact(store, "generated_image");
        var handler = BuildHandler(store: store, assembler: new ReconstructionViewSetAssembler(store));
        // provenance is a JSON object with a known key/value.
        var body = "{\"op\":\"assemble_view_set\",\"views\":[{\"slot\":\"front\",\"artifact_id\":\"" + a.Id.ToString("D") + "\",\"provenance\":{\"camera\":\"orbit\",\"distance\":10}}]}";

        var resp = handler.DispatchOffUi(body);

        Assert.Equal(200, resp.HttpStatus);
        var data = (IDictionary<string, object?>)resp.Data!;
        var views = (IEnumerable<IReadOnlyDictionary<string, object?>>)data["views"]!;
        var row = views.Single();
        // provenance key must be present and be a JsonObject (not a type name, not null)
        Assert.True(row.ContainsKey("provenance"), "views[0] must contain 'provenance' key");
        var prov = Assert.IsType<JsonObject>(row["provenance"]);
        // content survives the handler round-trip intact
        Assert.Equal("orbit", prov["camera"]?.GetValue<string>());
        Assert.Equal(10, prov["distance"]?.GetValue<int>());
        // Verify it also round-trips through JsonSerializer (the HTTP boundary path)
        var json = JsonSerializer.Serialize(new { data = resp.Data });
        Assert.Contains("\"camera\"", json);
        Assert.Contains("\"orbit\"", json);
    }

    [Fact]
    public void AssembleViewSet_DoesNotWriteLedger()
    {
        var store = NewStore();
        var a = SeedImageArtifact(store, "generated_image");
        var root = NewTempRoot();
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var handler = BuildHandler(store: store, assembler: new ReconstructionViewSetAssembler(store), ledger: ledger);

        handler.DispatchOffUi($$"""{"op":"assemble_view_set","views":[{"slot":"front","artifact_id":"{{a.Id:D}}"}]}""");

        // The assemble_view_set op writes a view_set artifact but must NOT write any
        // job-ledger record (the reconstruction job ledger is a separate JSONL file).
        Assert.Equal(0, ledger.List(10).Jobs.Count);
        // Confirm exactly one new artifact (the view_set) was created as a sanity check.
        Assert.Equal(2, store.List().Count);   // 1 seeded image + 1 view_set
    }

    [Theory]
    [InlineData("invalid_view_set")]
    [InlineData("invalid_provenance")]
    public void StatusFor_NewViewSetCodes_Return400(string code)
    {
        var failure = new ReconstructionFailure(code, "test", false, null, new Dictionary<string, object?>());
        Assert.Equal(400, ReconstructionOpHandler.StatusFor(failure));
    }

    // Seed helpers for view-set handler tests.
    private ArtifactStore NewStore()
    {
        var root = NewTempRoot();
        return new ArtifactStore(Path.Combine(root, "artifacts"));
    }

    private static Artifact SeedImageArtifact(ArtifactStore store, string kind, string role = "image")
        => store.Create(
            kind,
            new[] { new BlobInput(role, new byte[] { 0xFF, 0xD8, 0xFF }, "png") });

    private ReconstructionOpHandler BuildHandler(
        IReconstructionViewSetAssembler? assembler = null,
        ArtifactStore? store = null,
        JsonlReconstructionJobLedger? ledger = null)
    {
        var root = NewTempRoot();
        store ??= new ArtifactStore(Path.Combine(root, "artifacts"));
        ledger ??= new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var catalog = ReconstructionModelCatalog.FromJson(CatalogJson);
        var provider = new FakeReconstructionProvider();
        var downloader = new FakeDownloader();
        var publisher = new FakeSourceImagePublisher();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);
        var preprocessMaterializer = new ReconstructionPreprocessMaterializer(store, downloader);
        var registry = new ReconstructionProviderRegistry(new[]
        {
            new ReconstructionProviderRegistration(
                "fal",
                provider,
                publisher,
                _ => true,
                FalReconstructionProvider.SupportedExtensions),
        });
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            registry,
            materializer,
            preprocessMaterializer);
        _managers.Add(manager);
        assembler ??= new ReconstructionViewSetAssembler(store);
        return new ReconstructionOpHandler(catalog, manager, store, assembler);
    }

    [Fact]
    public async Task DispatchAsync_TextToModel_Submit_RequiresPromptAndRejectsSourceImage()
    {
        var fixture = CreateProductionFixture();
        var missingPrompt = await fixture.Handler.DispatchAsync(
            """{"op":"submit_job","model_id":"tripo/v3.1/text-to-model"}""");
        Assert.False(missingPrompt.Success);
        Assert.Equal(400, missingPrompt.HttpStatus);

        var img = fixture.Store.Create("generated_image", new[] { new BlobInput("image", new byte[] { 1 }, "png") });
        var unexpectedSource = await fixture.Handler.DispatchAsync(
            $"{{\"op\":\"submit_job\",\"model_id\":\"tripo/v3.1/text-to-model\",\"prompt\":\"bench\",\"source_artifact_id\":\"{img.Id:D}\"}}");
        Assert.False(unexpectedSource.Success);
        Assert.Equal(400, unexpectedSource.HttpStatus);

        var valid = await fixture.Handler.DispatchAsync(
            """{"op":"submit_job","model_id":"tripo/v3.1/text-to-model","prompt":"a wooden bench"}""");
        Assert.True(valid.Success, JsonSerializer.Serialize(valid.Data));
        Assert.Equal("a wooden bench", fixture.TripoProvider.LastSubmitRequest!.Prompt);
    }

    [Fact]
    public async Task DispatchAsync_PostprocessJob_And_ProviderBalance_And_ModelsMetadata_WorkEndToEnd()
    {
        var fixture = CreateProductionFixture();
        var parentPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[]
                {
                    new ResultArtifact(
                        ReconstructionFileRoles.ModelGlb,
                        new InlineArtifactBody(MinimalValidGlbBytes),
                        "model/gltf-binary",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "glb", ["file_name"] = "draft.glb" }),
                },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model",
            providerJobId: "tripo-parent-1",
            operation: ReconstructionOperationKind.ImageToModel);

        var postResp = await fixture.Handler.DispatchAsync(
            $"{{\"op\":\"postprocess_job\",\"source_package_id\":\"{parentPkg.Id:D}\",\"operation\":\"retopology\",\"options\":{{\"quad\":true,\"face_limit\":4000}}}}");
        Assert.True(postResp.Success, JsonSerializer.Serialize(postResp.Data));
        Assert.Equal(ReconstructionOperationKind.Retopology, fixture.TripoProvider.LastSubmitRequest!.OperationKind);
        Assert.Equal("tripo-parent-1", fixture.TripoProvider.LastSubmitRequest.ParentProviderTaskId);

        var balResp = await fixture.Handler.DispatchAsync("""{"op":"provider_balance","provider":"tripo"}""");
        Assert.True(balResp.Success, JsonSerializer.Serialize(balResp.Data));
        var balData = Assert.IsType<Dictionary<string, object?>>(balResp.Data);
        Assert.Equal(1234.5, balData["balance"]);

        var modelsResp = fixture.Handler.DispatchOffUi("""{"op":"models"}""");
        Assert.True(modelsResp.Success);
        var modelsData = Assert.IsType<Dictionary<string, object?>>(modelsResp.Data);
        Assert.NotEmpty(Assert.IsAssignableFrom<object[]>(modelsData["models"]));
        Assert.NotEmpty(Assert.IsAssignableFrom<object[]>(modelsData["postprocess_models"]));
        Assert.Empty(Assert.IsAssignableFrom<object[]>(modelsData["catalog_warnings"]));
    }

    [Fact]
    public async Task Result_ObjWithMetadataProviderFileNames_ResolvesZeroMaterialMapsMissingWarning()
    {
        var fixture = CreateProductionFixture();
        var jobId = Guid.NewGuid();
        var pkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[]
                {
                    new ResultArtifact(ReconstructionFileRoles.ModelObj, new InlineArtifactBody(new byte[] { 1, 2 }), "model/obj",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "obj", ["file_name"] = "tripo.obj" }),
                    new ResultArtifact(ReconstructionFileRoles.MaterialMtl, new InlineArtifactBody(System.Text.Encoding.UTF8.GetBytes("newmtl m\nmap_Kd albedo.png\n")), "text/plain",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "mtl", ["file_name"] = "tripo.mtl" }),
                    new ResultArtifact("texture_base_color", new InlineArtifactBody(new byte[] { 9, 8 }), "image/png",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "png", ["file_name"] = "albedo.png" }),
                },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/convert",
            jobId: jobId);
        fixture.Ledger.Append(ReconstructionJobLedgerRecord.Complete(jobId, pkg.Id));

        var resultResp = fixture.Handler.DispatchOffUi($"{{\"op\":\"job_result\",\"job_id\":\"{jobId:D}\"}}");
        Assert.True(resultResp.Success, JsonSerializer.Serialize(resultResp.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(resultResp.Data);
        var warnings = Assert.IsAssignableFrom<object[]>(data["warnings"]);
        Assert.DoesNotContain(warnings, w => Assert.IsType<Dictionary<string, object?>>(w)["code"]?.Equals("material_maps_missing") == true);

        var summary = Assert.IsType<Dictionary<string, object?>>(data["package"]);
        var fileNames = Assert.IsType<Dictionary<string, string>>(summary["provider_file_names"]);
        Assert.Equal("albedo.png", fileNames["texture_base_color"]);

        var prep = fixture.Handler.DispatchOffUi($"{{\"op\":\"prepare_import\",\"package_id\":\"{pkg.Id:D}\"}}");
        Assert.True(prep.Success, JsonSerializer.Serialize(prep.Data));
    }

    [Fact]
    public async Task DispatchOffUi_RecordImport_FreshStoreParallelSafe_AndPreservesSmartImportFields()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/model.glb"] = MinimalValidGlbBytes;
        var package = await BuildPackageAsync(fixture, JsonNode.Parse("""{"model_urls":{"glb":{"url":"https://example.test/model.glb"}}}""")!);
        var import1 = Guid.NewGuid();
        var import2 = Guid.NewGuid();

        var tasks = new[]
        {
            Task.Run(() => fixture.Handler.DispatchOffUi(
                $"{{\"op\":\"record_import\",\"package_id\":\"{package.Id:D}\",\"import_id\":\"{import1:D}\",\"imported_ids\":[\"id-1\"],\"associated\":true,\"import_mode_applied\":\"subd\",\"applied_transform\":{{\"scale\":2.0}}}}")),
            Task.Run(() => fixture.Handler.DispatchOffUi(
                $"{{\"op\":\"record_import\",\"package_id\":\"{package.Id:D}\",\"import_id\":\"{import2:D}\",\"imported_ids\":[\"id-2\"],\"associated\":true,\"import_mode_applied\":\"mesh\"}}")),
        };
        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.True(r.Success, JsonSerializer.Serialize(r.Data)));

        var manifest = JsonNode.Parse(File.ReadAllText(
            fixture.Store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ImportManifest)))!.AsObject();
        var imports = manifest["imports"]!.AsArray();
        Assert.Equal(2, imports.Count);
        Assert.Contains(imports, item => item!["import_mode_applied"]?.GetValue<string>() == "subd");
    }

    [Theory]
    [InlineData("mtllib ../escape.mtl\n", "map_Kd a.png\n")]
    [InlineData("mtllib mesh.mtl\n", "bump ../secret.png\n")]
    [InlineData("mtllib mesh.mtl\n", "norm C:\\evil.png\n")]
    public async Task DispatchOffUi_PrepareImport_RejectsEscapingObjAndMtlReferences(string objText, string mtlText)
    {
        var fixture = CreateProductionFixture();
        var pkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[]
                {
                    new ResultArtifact(ReconstructionFileRoles.ModelObj, new InlineArtifactBody(System.Text.Encoding.UTF8.GetBytes(objText)), "model/obj",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "obj", ["file_name"] = "mesh.obj" }),
                    new ResultArtifact(ReconstructionFileRoles.MaterialMtl, new InlineArtifactBody(System.Text.Encoding.UTF8.GetBytes(mtlText)), "text/plain",
                        new Dictionary<string, JsonNode> { ["file_extension"] = "mtl", ["file_name"] = "mesh.mtl" }),
                },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/convert");

        var prep = fixture.Handler.DispatchOffUi($"{{\"op\":\"prepare_import\",\"package_id\":\"{pkg.Id:D}\"}}");
        Assert.False(prep.Success);
        Assert.Equal(400, prep.HttpStatus);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_RejectsGlbExternalUri_AndEnforcesFbxConfinement()
    {
        var fixture = CreateProductionFixture();
        var glbBytes = BuildGlbWithJson("""{"asset":{"version":"2.0"},"buffers":[{"uri":"https://evil.example/buf.bin"}]}""");
        var matRejected = await fixture.Materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "tripo/v3.1/image-to-model",
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(glbBytes), "model/gltf-binary", new Dictionary<string, JsonNode> { ["file_extension"] = "glb" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None);
        Assert.False(matRejected.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, matRejected.Error!.Code);

        // Defense-in-depth: even if an on-disk GLB package is tampered with post-materialization,
        // prepare_import must still reject it.
        var badGlbPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode> { ["file_extension"] = "glb" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");
        File.WriteAllBytes(fixture.Store.GetBlobAbsolutePath(badGlbPkg.Id, ReconstructionFileRoles.ModelGlb), glbBytes);

        var badGlbPrep = fixture.Handler.DispatchOffUi($"{{\"op\":\"prepare_import\",\"package_id\":\"{badGlbPkg.Id:D}\"}}");
        Assert.False(badGlbPrep.Success);
        Assert.Equal(400, badGlbPrep.HttpStatus);

        // Embedded Tripo FBX referencing /mnt/pfs/.../*.fbm/tex.jpg when Video Content blob IS embedded must PASS;
        // unembedded external Texture path must FAIL; ASCII FBX must FAIL.
        var embeddedFbx = BuildBinaryFbx(includeEmbeddedContent: true, pathValue: "/mnt/pfs/server/acct/a.fbm/tex.jpg");
        var okFbxPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(embeddedFbx), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "quad.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/p2/quad-image-to-model");
        var okFbxPrep = fixture.Handler.DispatchOffUi($"{{\"op\":\"prepare_import\",\"package_id\":\"{okFbxPkg.Id:D}\"}}");
        Assert.True(okFbxPrep.Success, JsonSerializer.Serialize(okFbxPrep.Data));

        var unembeddedFbx = BuildBinaryFbx(includeEmbeddedContent: false, pathValue: "../outside.png");
        var badFbxPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(unembeddedFbx), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "bad.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/p2/quad-image-to-model");
        var badFbxPrep = fixture.Handler.DispatchOffUi($"{{\"op\":\"prepare_import\",\"package_id\":\"{badFbxPkg.Id:D}\"}}");
        Assert.False(badFbxPrep.Success);
        Assert.Equal(400, badFbxPrep.HttpStatus);
    }

    private ProductionFixture CreateProductionFixture()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var catalog = ReconstructionModelCatalog.LoadMerged(
            ReconstructionModelCatalog.ReadEmbeddedCatalogJsons(),
            registeredProviders: new[] { "fal", "tripo" });
        var falProvider = new FakeReconstructionProvider();
        var tripoProvider = new FakeTripoHandlerProvider();
        var downloader = new FakeDownloader();
        var publisher = new FakeSourceImagePublisher();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);
        var preprocessMaterializer = new ReconstructionPreprocessMaterializer(store, downloader);
        var registry = new ReconstructionProviderRegistry(new[]
        {
            new ReconstructionProviderRegistration("fal", falProvider, publisher, _ => true, FalReconstructionProvider.SupportedExtensions),
            new ReconstructionProviderRegistration("tripo", tripoProvider, publisher, _ => true, Rook.Services.Reconstruction.Tripo.TripoReconstructionProvider.SupportedExtensions, tripoProvider, tripoProvider),
        });
        var manager = new ReconstructionJobManager(store, catalog, ledger, registry, materializer, preprocessMaterializer);
        _managers.Add(manager);
        var importClient = new FakeImportClient();
        return new ProductionFixture(
            store, ledger, tripoProvider, downloader, materializer,
            new ReconstructionOpHandler(catalog, manager, store, new ReconstructionViewSetAssembler(store), importClient));
    }

    private sealed record ProductionFixture(
        ArtifactStore Store,
        JsonlReconstructionJobLedger Ledger,
        FakeTripoHandlerProvider TripoProvider,
        FakeDownloader Downloader,
        ReconstructionPackageMaterializer Materializer,
        ReconstructionOpHandler Handler);

    private static async Task<Artifact> BuildPackageAsync(
        ProductionFixture fixture,
        ProviderResultEnvelope envelope,
        string provider,
        string modelId,
        string? providerJobId = null,
        string? operation = null,
        Guid? jobId = null)
    {
        var id = jobId ?? Guid.NewGuid();
        var result = await fixture.Materializer.MaterializeAsync(
            id,
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            provider,
            modelId,
            envelope,
            CancellationToken.None,
            providerJobId: providerJobId,
            operation: operation);
        Assert.True(result.Success, result.Error?.Message);
        return result.Package!;
    }

    private static readonly byte[] MinimalValidGlbBytes = BuildGlbWithJson("{\"asset\":{\"version\":\"2.0\"}}");

    private static byte[] BuildGlbWithJson(string jsonText)
    {
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(jsonText);
        var pad = (4 - (jsonBytes.Length % 4)) % 4;
        var padded = new byte[jsonBytes.Length + pad];
        Buffer.BlockCopy(jsonBytes, 0, padded, 0, jsonBytes.Length);
        for (var i = jsonBytes.Length; i < padded.Length; i++) padded[i] = 0x20;

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x46546C67u); // "glTF"
        bw.Write(2u);
        bw.Write((uint)(20 + padded.Length));
        bw.Write((uint)padded.Length);
        bw.Write(0x4E4F534Au); // "JSON"
        bw.Write(padded);
        return ms.ToArray();
    }

    private static byte[] BuildBinaryFbx(bool includeEmbeddedContent, string pathValue)
    {
        // Write cleanly top-down with known offsets
        using var outMs = new MemoryStream();
        using var outBw = new BinaryWriter(outMs);
        outBw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
        outBw.Write((byte)0x1A);
        outBw.Write((byte)0x00);
        outBw.Write(7400u);

        void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? writeChildren)
        {
            var startPos = outMs.Position;
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(nodeName);
            using var propMs = new MemoryStream();
            using var propBw = new BinaryWriter(propMs);
            if (props is not null)
            {
                foreach (var (t, d) in props)
                {
                    propBw.Write((byte)t);
                    propBw.Write((uint)d.Length);
                    propBw.Write(d);
                }
            }
            var propArr = propMs.ToArray();

            outBw.Write(0u); // endOffset placeholder
            outBw.Write((uint)(props?.Length ?? 0));
            outBw.Write((uint)propArr.Length);
            outBw.Write((byte)nameBytes.Length);
            outBw.Write(nameBytes);
            outBw.Write(propArr);

            if (writeChildren is not null)
            {
                writeChildren((childName, childProps, subAction) =>
                    WriteNode(childName, childProps, subAction is null ? null : add => subAction()));
                outBw.Write(new byte[13]);
            }

            var endPos = outMs.Position;
            outMs.Position = startPos;
            outBw.Write((uint)endPos);
            outMs.Position = endPos;
        }

        var pathBytes = System.Text.Encoding.UTF8.GetBytes(pathValue);
        WriteNode("Objects", null, addObj =>
        {
            if (includeEmbeddedContent)
            {
                addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("vid0\0\x01Video")) }, () =>
                {
                    WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("a.fbm/tex.jpg")) }, null);
                    WriteNode("Content", new[] { ('R', new byte[] { 1, 2, 3, 4 }) }, null);
                });
            }
            addObj("Texture", null, () =>
            {
                if (includeEmbeddedContent)
                    WriteNode("Media", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("vid0\0\x01Video")) }, null);
                WriteNode("FileName", new[] { ('S', pathBytes) }, null);
            });
        });
        outBw.Write(new byte[13]); // root null sentinel
        return outMs.ToArray();
    }

    private static byte[] BuildSyntheticPbrBinaryFbx()
    {
        using var outMs = new MemoryStream();
        using var outBw = new BinaryWriter(outMs);
        outBw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
        outBw.Write(new byte[] { 0x1A, 0x00 });
        outBw.Write((uint)7400);

        void WriteNode(string name, (char Type, byte[] Data)[]? props, Action<Action<string, (char Type, byte[] Data)[]?, Action?>>? children)
        {
            var startPos = outMs.Position;
            outBw.Write((uint)0);
            outBw.Write((uint)(props?.Length ?? 0));
            var propStart = outMs.Position;
            outBw.Write((uint)0);
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(name);
            outBw.Write((byte)nameBytes.Length);
            outBw.Write(nameBytes);

            var propsBegin = outMs.Position;
            if (props != null)
            {
                foreach (var (type, data) in props)
                {
                    outBw.Write((byte)type);
                    outBw.Write((uint)data.Length);
                    outBw.Write(data);
                }
            }
            var propLen = (uint)(outMs.Position - propsBegin);
            var save = outMs.Position;
            outMs.Position = propStart;
            outBw.Write(propLen);
            outMs.Position = save;

            if (children != null)
            {
                void WriteChild(string cn, (char Type, byte[] Data)[]? cp, Action? grand)
                    => WriteNode(cn, cp, grand == null ? null : _ => grand());
                children(WriteChild);
                outBw.Write(new byte[13]);
            }

            var endPos = outMs.Position;
            outMs.Position = startPos;
            outBw.Write((uint)endPos);
            outMs.Position = endPos;
        }

        byte[] jpegHeader = { 0xFF, 0xD8, 0xFF, 0xE0, 0x01, 0x02 };
        byte[] pngHeader = { 0x89, 0x50, 0x4E, 0x47, 0x03, 0x04 };
        WriteNode("Objects", null, addObj =>
        {
            void AddClip(string videoName, string texName, string fileName, byte[] content)
            {
                addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes(videoName + "\0\x01Video")) }, () =>
                {
                    WriteNode("FileName", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("/mnt/pfs/build/" + fileName)) }, null);
                    WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("m.fbm/" + fileName)) }, null);
                    WriteNode("Content", new[] { ('R', content) }, null);
                });
                addObj("Texture", new[] { ('S', System.Text.Encoding.UTF8.GetBytes(texName + "\0\x01Texture")) }, () =>
                {
                    WriteNode("Media", new[] { ('S', System.Text.Encoding.UTF8.GetBytes(videoName + "\0\x01Video")) }, null);
                    WriteNode("FileName", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("/mnt/pfs/build/" + fileName)) }, null);
                    WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("m.fbm/" + fileName)) }, null);
                });
            }

            AddClip("clip_0", "base_color_texture", "node_BaseColor.jpg", jpegHeader);
            AddClip("clip_1", "normalmap_texture", "node_Normal_Bake.png", pngHeader);
            AddClip("clip_2", "roughness_texture", "tripo_model_roughness.jpg", jpegHeader);
            AddClip("clip_3", "metallic_texture", "tripo_model_metallic.jpg", jpegHeader);
        });
        outBw.Write(new byte[13]);
        return outMs.ToArray();
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_AssignsUniqueTextureFilenamesAcrossPackages()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m1.glb"] = MinimalValidGlbBytes;
        fixture.Downloader.Files["https://example.test/t1.png"] = new byte[] { 4, 5, 6 };
        var pkg1 = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/m1.glb"},
          "texture_urls": [{"base_color": {"url": "https://example.test/t1.png", "file_name": "texture_base_color.png"}}]
        }
        """)!);
        var pkg2 = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/m1.glb"},
          "texture_urls": [{"base_color": {"url": "https://example.test/t1.png", "file_name": "texture_base_color.png"}}]
        }
        """)!);

        var r1 = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg1.Id + "\",\"import_id\":\"11111111-1111-1111-1111-111111111111\"}");
        var r2 = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg2.Id + "\",\"import_id\":\"22222222-2222-2222-2222-222222222222\"}");

        Assert.True(r1.Success);
        Assert.True(r2.Success);
        var d1 = Assert.IsType<Dictionary<string, object?>>(r1.Data);
        var d2 = Assert.IsType<Dictionary<string, object?>>(r2.Data);
        var p1 = Assert.IsType<string>(Assert.IsType<Dictionary<string, object?>>(Assert.Single(
            Assert.IsAssignableFrom<IReadOnlyList<object?>>(Assert.IsType<Dictionary<string, object?>>(d1["material_repair"])["maps"])))["path"]);
        var p2 = Assert.IsType<string>(Assert.IsType<Dictionary<string, object?>>(Assert.Single(
            Assert.IsAssignableFrom<IReadOnlyList<object?>>(Assert.IsType<Dictionary<string, object?>>(d2["material_repair"])["maps"])))["path"]);

        Assert.True(File.Exists(p1));
        Assert.True(File.Exists(p2));
        Assert.NotEqual(Path.GetFileName(p1), Path.GetFileName(p2));
        Assert.StartsWith("rook_", Path.GetFileName(p1));
        Assert.True(d1.ContainsKey("bundle_path"));

        var cleanup = fixture.Handler.DispatchOffUi(
            "{\"op\":\"cleanup_prepared_import\",\"package_id\":\"" + pkg1.Id + "\",\"import_id\":\"11111111-1111-1111-1111-111111111111\",\"path\":" + JsonSerializer.Serialize(p1) + "}");
        Assert.True(cleanup.Success);
        Assert.False(File.Exists(p1));
    }

    [Fact]
    public void DispatchOffUi_PrepareImport_ExtractsAllFourEmbeddedFbxPbrTextures()
    {
        var fixture = CreateFixture();
        var fbxBytes = BuildSyntheticPbrBinaryFbx();
        var package = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelFbx, fbxBytes, "fbx"),
                new BlobInput(ReconstructionFileRoles.ImportManifest, System.Text.Encoding.UTF8.GetBytes("{\"preferred_asset\":\"model_fbx\"}"), "json"),
            });

        var res = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + package.Id + "\",\"import_id\":\"33333333-3333-3333-3333-333333333333\",\"up_axis_fix\":\"y_to_z\",\"import_mode\":\"subd\",\"grounding\":\"cplane\"}");
        Assert.True(res.Success, JsonSerializer.Serialize(res.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(res.Data);
        var repair = Assert.IsType<Dictionary<string, object?>>(data["material_repair"]);
        var maps = Assert.IsAssignableFrom<IReadOnlyList<object?>>(repair["maps"]);
        Assert.Equal(4, maps.Count);

        var channels = maps.Select(m => Assert.IsType<Dictionary<string, object?>>(m)).ToArray();
        Assert.Equal(new[] { "base_color", "normal", "roughness", "metallic" }, channels.Select(c => (string)c["channel"]!).ToArray());
        Assert.All(channels, c =>
        {
            var texPath = Assert.IsType<string>(c["path"]);
            Assert.True(File.Exists(texPath));
            Assert.StartsWith("rook_", Path.GetFileName(texPath));
        });
        Assert.EndsWith(".png", Assert.IsType<string>(channels[1]["path"]));
    }

    [Theory]
    [InlineData("\"import_mode\":\"nurbs\"", "import_mode")]
    [InlineData("\"target_size\":-5", "target_size")]
    [InlineData("\"size_axis\":\"width\"", "size_axis")]
    [InlineData("\"up_axis_fix\":\"z_to_y\"", "up_axis_fix")]
    [InlineData("\"grounding\":\"sky\"", "grounding")]
    public void DispatchOffUi_PrepareImport_RejectsInvalidSmartImportOption(string fragment, string expectedField)
    {
        var fixture = CreateFixture();
        var res = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + Guid.NewGuid() + "\"," + fragment + "}");
        Assert.False(res.Success);
        Assert.Equal(400, res.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(res.Data);
        Assert.Equal("invalid_request", data["code"]);
        Assert.Equal(expectedField, data["field"]);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_ReusingImportId_ReturnsConflictWithoutDeletingExistingBundle()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        fixture.Downloader.Files["https://example.test/t.png"] = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_glb": {"url": "https://example.test/m.glb"},
          "texture_urls": [{"base_color": {"url": "https://example.test/t.png", "file_name": "tex.png"}}]
        }
        """)!);

        var importId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var first = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"}");
        Assert.True(first.Success, JsonSerializer.Serialize(first.Data));
        var stagedPath = (string)Assert.IsType<Dictionary<string, object?>>(first.Data)["path"]!;
        Assert.True(File.Exists(stagedPath));

        var reuse = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"}");
        Assert.False(reuse.Success);
        Assert.Equal(409, reuse.HttpStatus);
        var err = Assert.IsType<Dictionary<string, object?>>(reuse.Data);
        Assert.Equal("import_id_conflict", err["code"]);
        Assert.Equal("import_id", err["field"]);
        Assert.True(File.Exists(stagedPath));
    }

    [Fact]
    public async Task DispatchAsync_ImportPackage_ForwardsRepairImportedIdsAndContextToNativeClient()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""{"model_glb": {"url": "https://example.test/m.glb"}}""")!);

        var importId = Guid.NewGuid();
        var repairId = Guid.NewGuid().ToString("D");
        var resp = await fixture.Handler.DispatchAsync(
            "{\"op\":\"import_package\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"," +
            "\"repair_imported_ids\":[\"" + repairId + "\"],\"import_mode_applied\":\"subd\",\"job_id\":\"job-1\"}",
            CancellationToken.None);

        Assert.True(resp.Success, JsonSerializer.Serialize(resp.Data));
        Assert.NotNull(fixture.ImportClient.LastRequest);
        Assert.Equal(importId, fixture.ImportClient.LastRequest!.ImportId);
        Assert.Equal(new[] { repairId }, fixture.ImportClient.LastRequest.RepairImportedIds);
        Assert.Equal("subd", fixture.ImportClient.LastRequest.ImportModeApplied);
        Assert.Equal("job-1", fixture.ImportClient.LastRequest.JobId);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_EmitsDefaultUpAxisFix_ByProviderAndRole()
    {
        var fixture = CreateProductionFixture();
        var tripoFbx = BuildBinaryFbx(true, "/mnt/pfs/a.fbm/tex.jpg");

        var falPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode> { ["file_extension"] = "glb", ["file_name"] = "fal.glb" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "fal",
            modelId: "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d");

        var tripoPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(tripoFbx), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "tripo.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");

        var tripoObjPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelObj, new InlineArtifactBody(System.Text.Encoding.ASCII.GetBytes("v 0 0 0\n")), "text/plain", new Dictionary<string, JsonNode> { ["file_extension"] = "obj", ["file_name"] = "tripo.obj" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/convert");

        var falObjPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelObj, new InlineArtifactBody(System.Text.Encoding.ASCII.GetBytes("v 0 0 0\n")), "text/plain", new Dictionary<string, JsonNode> { ["file_extension"] = "obj", ["file_name"] = "fal.obj" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "fal",
            modelId: "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d");

        var falPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + falPkg.Id + "\"}");
        Assert.True(falPrep.Success, JsonSerializer.Serialize(falPrep.Data));
        var falData = Assert.IsType<Dictionary<string, object?>>(falPrep.Data);
        Assert.Equal("none", falData["default_up_axis_fix"]);

        var tripoPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + tripoPkg.Id + "\"}");
        Assert.True(tripoPrep.Success, JsonSerializer.Serialize(tripoPrep.Data));
        var tripoData = Assert.IsType<Dictionary<string, object?>>(tripoPrep.Data);
        Assert.Equal("y_to_z", tripoData["default_up_axis_fix"]);

        var tripoObjPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + tripoObjPkg.Id + "\"}");
        Assert.True(tripoObjPrep.Success, JsonSerializer.Serialize(tripoObjPrep.Data));
        var tripoObjData = Assert.IsType<Dictionary<string, object?>>(tripoObjPrep.Data);
        Assert.Equal("y_to_z", tripoObjData["default_up_axis_fix"]);

        var falObjPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + falObjPkg.Id + "\"}");
        Assert.True(falObjPrep.Success, JsonSerializer.Serialize(falObjPrep.Data));
        var falObjData = Assert.IsType<Dictionary<string, object?>>(falObjPrep.Data);
        Assert.Equal("none", falObjData["default_up_axis_fix"]);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_Glb_StagesUniqueBundleFilenamePerImport()
    {
        var fixture = CreateProductionFixture();
        var package = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode> { ["file_extension"] = "glb", ["file_name"] = "tripo.glb" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");

        var firstPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + package.Id + "\",\"import_id\":\"11111111-1111-1111-1111-111111111111\"}");
        var secondPrep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + package.Id + "\",\"import_id\":\"22222222-2222-2222-2222-222222222222\"}");
        Assert.True(firstPrep.Success, JsonSerializer.Serialize(firstPrep.Data));
        Assert.True(secondPrep.Success, JsonSerializer.Serialize(secondPrep.Data));

        var firstData = Assert.IsType<Dictionary<string, object?>>(firstPrep.Data);
        var secondData = Assert.IsType<Dictionary<string, object?>>(secondPrep.Data);
        var firstPath = Assert.IsType<string>(firstData["path"]);
        var secondPath = Assert.IsType<string>(secondData["path"]);
        var pkg8 = package.Id.ToString("N").Substring(0, 8);

        Assert.NotEqual(firstPath, secondPath);
        Assert.EndsWith($"import_bundle_11111111111111111111111111111111{Path.DirectorySeparatorChar}rook_{pkg8}_11111111_model_glb.glb", firstPath);
        Assert.EndsWith($"import_bundle_22222222222222222222222222222222{Path.DirectorySeparatorChar}rook_{pkg8}_22222222_model_glb.glb", secondPath);
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));
        Assert.EndsWith("model_glb.glb", Assert.IsType<string>(firstData["source_path"]));
        Assert.Equal(MinimalValidGlbBytes, File.ReadAllBytes(firstPath));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_MultiMaterialBinaryFbx_SkipsMaterialRepair()
    {
        var fixture = CreateProductionFixture();
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
        bw.Write(new byte[] { 0x1A, 0x00 });
        bw.Write(7400u);

        void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
        {
            var startPos = ms.Position;
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(nodeName);
            using var propMs = new MemoryStream();
            using var propBw = new BinaryWriter(propMs);
            if (props is not null)
            {
                foreach (var (t, d) in props)
                {
                    propBw.Write((byte)t);
                    propBw.Write((uint)d.Length);
                    propBw.Write(d);
                }
            }
            bw.Write(0u);
            bw.Write((uint)(props?.Length ?? 0));
            bw.Write((uint)propMs.Length);
            bw.Write((byte)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(propMs.ToArray());
            if (children is not null)
            {
                children((cName, cProps, cAction) => WriteNode(cName, cProps, cAction is null ? null : _ => cAction()));
                bw.Write(new byte[13]);
            }
            var endPos = ms.Position;
            ms.Position = startPos;
            bw.Write((uint)endPos);
            ms.Position = endPos;
        }

        WriteNode("Objects", null, addObj =>
        {
            addObj("Material", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("mat_a\0\x01Material")) }, null);
            addObj("Material", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("mat_b\0\x01Material")) }, null);
            addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("clip0\0\x01Video")) }, () =>
            {
                WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("m.fbm/node_BaseColor.jpg")) }, null);
                WriteNode("Content", new[] { ('R', new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }) }, null);
            });
            addObj("Texture", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("base_color_texture\0\x01Texture")) }, () =>
            {
                WriteNode("Media", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("clip0\0\x01Video")) }, null);
                WriteNode("FileName", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("m.fbm/node_BaseColor.jpg")) }, null);
            });
        });
        bw.Write(new byte[13]);

        var pkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(ms.ToArray()), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "multi.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");

        var prep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\"}");
        Assert.True(prep.Success, JsonSerializer.Serialize(prep.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(prep.Data);
        Assert.False(data.ContainsKey("material_repair") && data["material_repair"] is not null);
    }

    [Fact]
    public async Task DispatchAsync_Cancel_TripoJob_ExposesLocalStopOnlyFlag()
    {
        var fixture = CreateProductionFixture();
        var source = fixture.Store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 0x89, 0x50, 0x4E, 0x47 }, "png") });

        var submit = await fixture.Handler.DispatchAsync(
            "{\"op\":\"submit_job\",\"model_id\":\"tripo/v3.1/image-to-model\",\"source_artifact_id\":\"" + source.Id + "\"}",
            CancellationToken.None);
        Assert.True(submit.Success, JsonSerializer.Serialize(submit.Data));
        var submitData = Assert.IsType<Dictionary<string, object?>>(submit.Data);
        var jobId = (string)submitData["job_id"]!;

        var cancel = await fixture.Handler.DispatchAsync(
            "{\"op\":\"cancel_job\",\"job_id\":\"" + jobId + "\"}",
            CancellationToken.None);
        Assert.True(cancel.Success, JsonSerializer.Serialize(cancel.Data));
        var cancelData = Assert.IsType<Dictionary<string, object?>>(cancel.Data);
        Assert.Equal("cancelled", cancelData["state"]);
        Assert.Equal(true, cancelData["local_stop_only"]);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_FbxUnlinkedTextureSharingBasenameWithVideo_RejectedAsInvalidPackage()
    {
        var fixture = CreateProductionFixture();
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
        bw.Write(new byte[] { 0x1A, 0x00 });
        bw.Write(7400u);

        void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
        {
            var startPos = ms.Position;
            var nameBytes = System.Text.Encoding.ASCII.GetBytes(nodeName);
            using var propMs = new MemoryStream();
            using var propBw = new BinaryWriter(propMs);
            if (props is not null)
            {
                foreach (var (t, d) in props)
                {
                    propBw.Write((byte)t);
                    propBw.Write((uint)d.Length);
                    propBw.Write(d);
                }
            }
            bw.Write(0u);
            bw.Write((uint)(props?.Length ?? 0));
            bw.Write((uint)propMs.Length);
            bw.Write((byte)nameBytes.Length);
            bw.Write(nameBytes);
            bw.Write(propMs.ToArray());
            if (children is not null)
            {
                children((cName, cProps, cAction) => WriteNode(cName, cProps, cAction is null ? null : _ => cAction()));
                bw.Write(new byte[13]);
            }
            var endPos = ms.Position;
            ms.Position = startPos;
            bw.Write((uint)endPos);
            ms.Position = endPos;
        }

        WriteNode("Objects", null, addObj =>
        {
            addObj("Video", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("clip0\0\x01Video")) }, () =>
            {
                WriteNode("RelativeFilename", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("m.fbm/tex.jpg")) }, null);
                WriteNode("Content", new[] { ('R', new byte[] { 0xFF, 0xD8 }) }, null);
            });
            addObj("Texture", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("ext_tex\0\x01Texture")) }, () =>
            {
                WriteNode("FileName", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("/etc/passwd/tex.jpg")) }, null);
            });
        });
        bw.Write(new byte[13]);

        var pkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(ms.ToArray()), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "unlinked.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");

        var prep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\"}");
        Assert.False(prep.Success);
        Assert.Equal(400, prep.HttpStatus);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_MalformedFbxLengthOverflow_RejectedWithoutLeavingTempStagingDir()
    {
        var fixture = CreateProductionFixture();
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
        bw.Write(new byte[] { 0x1A, 0x00 });
        bw.Write(7500u); // FBX 7500 uses 64-bit offsets
        bw.Write(ulong.MaxValue); // EndOffset overflow
        bw.Write(0UL);
        bw.Write(0UL);
        bw.Write((byte)1);
        bw.Write((byte)'X');

        var pkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(ms.ToArray()), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "overflow.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");

        var prep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\"}");
        Assert.False(prep.Success);
        Assert.Equal(400, prep.HttpStatus);
        Assert.Empty(Directory.GetDirectories(_roots[_roots.Count - 1], ".tmp-*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_ObjMtllibPointingToTextureOrMtlUnknownFlag_RejectedAsInvalidPackage()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/badmtllib.obj"] =
            System.Text.Encoding.UTF8.GetBytes("mtllib tex.png\nv 0 0 0\n");
        fixture.Downloader.Files["https://example.test/tex.png"] = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var badMtllibPkg = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_obj": {"url": "https://example.test/badmtllib.obj"},
          "texture_urls": [{"base_color": {"url": "https://example.test/tex.png", "file_name": "tex.png"}}]
        }
        """)!);

        var r1 = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + badMtllibPkg.Id + "\"}");
        Assert.False(r1.Success);
        Assert.Equal(400, r1.HttpStatus);

        fixture.Downloader.Files["https://example.test/ok.obj"] =
            System.Text.Encoding.UTF8.GetBytes("mtllib material.mtl\nv 0 0 0\n");
        fixture.Downloader.Files["https://example.test/badflag.mtl"] =
            System.Text.Encoding.UTF8.GetBytes("newmtl m0\nmap_Kd -evil tex.png\n");
        var badFlagPkg = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_obj": {"url": "https://example.test/ok.obj"},
          "material_mtl": {"url": "https://example.test/badflag.mtl"},
          "texture_urls": [{"base_color": {"url": "https://example.test/tex.png", "file_name": "tex.png"}}]
        }
        """)!);

        var r2 = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + badFlagPkg.Id + "\"}");
        Assert.False(r2.Success);
        Assert.Equal(400, r2.HttpStatus);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_SelfContainedGlbReusedImportId_ReturnsConflict()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""{"model_glb": {"url": "https://example.test/m.glb"}}""")!);

        var importId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        var first = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"}");
        Assert.True(first.Success, JsonSerializer.Serialize(first.Data));
        var firstData = Assert.IsType<Dictionary<string, object?>>(first.Data);
        Assert.True(firstData.ContainsKey("bundle_path"));

        var reuse = fixture.Handler.DispatchOffUi(
            "{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"}");
        Assert.False(reuse.Success);
        Assert.Equal(409, reuse.HttpStatus);
        var err = Assert.IsType<Dictionary<string, object?>>(reuse.Data);
        Assert.Equal("import_id_conflict", err["code"]);
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_MultiMaterialPackageWithSidecarTexture_SkipsSingleMaterialRepair()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/multi.obj"] =
            System.Text.Encoding.UTF8.GetBytes("mtllib material.mtl\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        fixture.Downloader.Files["https://example.test/material.mtl"] =
            System.Text.Encoding.UTF8.GetBytes("newmtl matA\nmap_Kd tex.png\nnewmtl matB\nmap_Kd tex.png\n");
        fixture.Downloader.Files["https://example.test/tex.png"] = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""
        {
          "model_obj": {"url": "https://example.test/multi.obj"},
          "material_mtl": {"url": "https://example.test/material.mtl"},
          "texture_urls": [{"base_color": {"url": "https://example.test/tex.png", "file_name": "tex.png"}}]
        }
        """)!);

        var prep = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg.Id + "\"}");
        Assert.True(prep.Success, JsonSerializer.Serialize(prep.Data));
        var data = Assert.IsType<Dictionary<string, object?>>(prep.Data);
        Assert.False(data.ContainsKey("material_repair") && data["material_repair"] is not null);
        Assert.True(data.ContainsKey("warnings"));
    }

    [Fact]
    public async Task DispatchOffUi_PrepareImport_FbxNumericConnectionToUnembeddedVideoAndAmbiguousMedia_RejectsExternalPath()
    {
        var fixture = CreateProductionFixture();
        static byte[] BuildCustomFbx(bool includeNumericLink, bool duplicateVideoName)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write(new byte[] { 0x1A, 0x00 });
            bw.Write(7400u);
            void WriteNode(string nodeName, (char Type, byte[] Data)[]? props, Action<Action<string, (char, byte[])[]?, Action?>>? children)
            {
                var start = ms.Position;
                var nb = System.Text.Encoding.ASCII.GetBytes(nodeName);
                using var pm = new MemoryStream();
                using var pb = new BinaryWriter(pm);
                if (props is not null)
                {
                    foreach (var (t, d) in props)
                    {
                        pb.Write((byte)t);
                        if (t is 'S' or 'R') pb.Write((uint)d.Length);
                        pb.Write(d);
                    }
                }
                bw.Write(0u);
                bw.Write((uint)(props?.Length ?? 0));
                bw.Write((uint)pm.Length);
                bw.Write((byte)nb.Length);
                bw.Write(nb);
                bw.Write(pm.ToArray());
                if (children is not null) { children((c, p, a) => WriteNode(c, p, a is null ? null : _ => a())); bw.Write(new byte[13]); }
                var end = ms.Position;
                ms.Position = start;
                bw.Write((uint)end);
                ms.Position = end;
            }

            WriteNode("Objects", null, addObj =>
            {
                addObj("Video", new[] { ('L', BitConverter.GetBytes(100L)), ('S', System.Text.Encoding.UTF8.GetBytes("clip\0\x01Video")) }, () =>
                {
                    WriteNode("Content", new[] { ('R', new byte[] { 0xFF, 0xD8 }) }, null);
                });
                addObj("Video", new[] { ('L', BitConverter.GetBytes(200L)), ('S', System.Text.Encoding.UTF8.GetBytes((duplicateVideoName ? "clip" : "other") + "\0\x01Video")) }, null);
                addObj("Texture", new[] { ('L', BitConverter.GetBytes(300L)), ('S', System.Text.Encoding.UTF8.GetBytes("tex0\0\x01Texture")) }, () =>
                {
                    WriteNode("Media", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("clip\0\x01Video")) }, null);
                    WriteNode("FileName", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("/mnt/pfs/secret/tex.jpg")) }, null);
                });
            });
            if (includeNumericLink)
            {
                WriteNode("Connections", null, addConn =>
                {
                    addConn("C", new[] { ('S', System.Text.Encoding.UTF8.GetBytes("OO")), ('L', BitConverter.GetBytes(200L)), ('L', BitConverter.GetBytes(300L)) }, null);
                });
            }
            bw.Write(new byte[13]);
            return ms.ToArray();
        }

        var pkg1 = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(BuildCustomFbx(includeNumericLink: true, duplicateVideoName: false)), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "numlink.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");
        var r1 = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg1.Id + "\"}");
        Assert.False(r1.Success);
        Assert.Equal(400, r1.HttpStatus);

        var pkg2 = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(BuildCustomFbx(includeNumericLink: false, duplicateVideoName: true)), "application/octet-stream", new Dictionary<string, JsonNode> { ["file_extension"] = "fbx", ["file_name"] = "ambig.fbx" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model");
        var r2 = fixture.Handler.DispatchOffUi("{\"op\":\"prepare_import\",\"package_id\":\"" + pkg2.Id + "\"}");
        Assert.False(r2.Success);
        Assert.Equal(400, r2.HttpStatus);
    }

    [Fact]
    public async Task DispatchOffUi_RecordImport_MinimalRepair_PreservesOriginalProvenanceFields()
    {
        var fixture = CreateFixture();
        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""{"model_glb": {"url": "https://example.test/m.glb"}}""")!);

        var importId = "cccccccc-cccc-cccc-cccc-cccccccccccc";
        var initial = fixture.Handler.DispatchOffUi(
            "{\"op\":\"record_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"," +
            "\"job_id\":\"job-orig\",\"asset_role\":\"model_fbx\",\"path\":\"C:\\\\staged\\\\model.fbx\",\"source_path\":\"C:\\\\staged\\\\orig.fbx\"," +
            "\"import_mode_applied\":\"subd\",\"applied_transform\":{\"scale_factor\":2.0},\"warnings\":[\"orig_warn\"]," +
            "\"imported_ids\":[\"id-1\"],\"associated\":false}");
        Assert.True(initial.Success, JsonSerializer.Serialize(initial.Data));

        var repair = fixture.Handler.DispatchOffUi(
            "{\"op\":\"record_import\",\"package_id\":\"" + pkg.Id + "\",\"import_id\":\"" + importId + "\"," +
            "\"asset_role\":\"model\",\"imported_ids\":[\"id-1\"],\"associated\":true}");
        Assert.True(repair.Success, JsonSerializer.Serialize(repair.Data));

        var manifest = JsonNode.Parse(File.ReadAllText(fixture.Store.GetBlobAbsolutePath(pkg.Id, ReconstructionFileRoles.ImportManifest)))!.AsObject();
        var entry = Assert.Single(manifest["imports"]!.AsArray())!.AsObject();
        Assert.Equal("job-orig", entry["job_id"]!.GetValue<string>());
        Assert.Equal("model_fbx", entry["asset_role"]!.GetValue<string>());
        Assert.Equal("C:\\staged\\model.fbx", entry["path"]!.GetValue<string>());
        Assert.Equal("C:\\staged\\orig.fbx", entry["source_path"]!.GetValue<string>());
        Assert.Equal("subd", entry["import_mode_applied"]!.GetValue<string>());
        Assert.Equal(2.0, entry["applied_transform"]!.AsObject()["scale_factor"]!.GetValue<double>());
        Assert.Equal("orig_warn", entry["warnings"]!.AsArray()[0]!.GetValue<string>());
        Assert.True(entry["associated"]!.GetValue<bool>());
    }

    [Fact]
    public async Task DispatchAsync_PostprocessJob_NonObjectOptions_Returns400WithoutBilling()
    {
        var fixture = CreateProductionFixture();
        var parentPkg = await BuildPackageAsync(
            fixture,
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode> { ["file_extension"] = "glb" }) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            provider: "tripo",
            modelId: "tripo/v3.1/image-to-model",
            providerJobId: "tripo-parent-2",
            operation: ReconstructionOperationKind.ImageToModel);

        var resp = await fixture.Handler.DispatchAsync(
            $"{{\"op\":\"postprocess_job\",\"source_package_id\":\"{parentPkg.Id:D}\",\"operation\":\"convert\",\"options\":[\"bad\"]}}");
        Assert.False(resp.Success);
        Assert.Equal(400, resp.HttpStatus);
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        Assert.Equal("options", data["field"]);
        Assert.Null(fixture.TripoProvider.LastSubmitRequest);
    }

    [Fact]
    public void DispatchAsync_ListJobs_IncludesParentRootAndOperationLineage()
    {
        var fixture = CreateProductionFixture();
        var rootPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["operation"] = JsonValue.Create("image_to_model"),
            });
        var childPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["root_package_id"] = JsonValue.Create(rootPkg.Id.ToString("D")),
                ["parent_package_id"] = JsonValue.Create(rootPkg.Id.ToString("D")),
                ["operation"] = JsonValue.Create("retopology"),
            });

        var rootJobId = Guid.NewGuid();
        var childJobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            rootJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo",
            "tripo/v3.1/image-to-model",
            "single_image_to_3d",
            "tripo-root",
            null, null, null, null,
            Guid.NewGuid(),
            "image",
            Array.Empty<ReconstructionPreprocessingStageRecord>(),
            now, now,
            rootPkg.Id,
            true,
            null,
            false,
            Operation: "image_to_model"));
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            childJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo",
            "tripo/v3.0/retopology",
            "retopology",
            "tripo-child",
            null, null, null, null,
            Guid.Empty,
            "model_glb",
            Array.Empty<ReconstructionPreprocessingStageRecord>(),
            now.AddSeconds(1), now.AddSeconds(1),
            childPkg.Id,
            true,
            null,
            false,
            ParentPackageId: rootPkg.Id,
            Operation: "retopology"));

        var resp = fixture.Handler.DispatchOffUi("""{"op":"list_jobs"}""");
        Assert.True(resp.Success);
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        var jobs = Assert.IsType<Dictionary<string, object?>[]>(data["jobs"]);
        var rootRow = jobs.Single(j => (string?)j["job_id"] == rootJobId.ToString("D"));
        var childRow = jobs.Single(j => (string?)j["job_id"] == childJobId.ToString("D"));
        Assert.Equal(rootPkg.Id.ToString("D"), rootRow["root_package_id"]);
        Assert.Equal("image_to_model", rootRow["operation"]);
        Assert.Null(rootRow["parent_package_id"]);
        Assert.Equal(rootPkg.Id.ToString("D"), childRow["root_package_id"]);
        Assert.Equal(rootPkg.Id.ToString("D"), childRow["parent_package_id"]);
        Assert.Equal("retopology", childRow["operation"]);
    }

    [Fact]
    public void DispatchAsync_ListJobs_ToleratesCorruptManifestPerRow()
    {
        var fixture = CreateProductionFixture();
        var badPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") });
        var goodPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") },
            metadata: new Dictionary<string, JsonNode?> { ["operation"] = JsonValue.Create("image_to_model") });

        // Corrupt badPkg's manifest.json on disk (and add a duplicate-key corrupt manifest case)
        var badBlobPath = fixture.Store.GetBlobAbsolutePath(badPkg.Id, ReconstructionFileRoles.ModelGlb)!;
        var badManifestPath = Path.Combine(Path.GetDirectoryName(badBlobPath)!, "manifest.json");
        File.WriteAllText(badManifestPath, "{corrupt json!!!");

        var dupKeyPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[] { new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb") });
        var dupBlobPath = fixture.Store.GetBlobAbsolutePath(dupKeyPkg.Id, ReconstructionFileRoles.ModelGlb)!;
        var dupManifestPath = Path.Combine(Path.GetDirectoryName(dupBlobPath)!, "manifest.json");
        File.WriteAllText(dupManifestPath, "{\"schema_version\":1,\"schema_version\":2}");

        var badJobId = Guid.NewGuid();
        var dupJobId = Guid.NewGuid();
        var goodJobId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            badJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo", "tripo/v3.1/image-to-model", "single_image_to_3d", "p1",
            null, null, null, null, Guid.NewGuid(), "image",
            Array.Empty<ReconstructionPreprocessingStageRecord>(), now, now,
            badPkg.Id, true, null, false));
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            dupJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo", "tripo/v3.1/image-to-model", "single_image_to_3d", "p2",
            null, null, null, null, Guid.NewGuid(), "image",
            Array.Empty<ReconstructionPreprocessingStageRecord>(), now.AddSeconds(1), now.AddSeconds(1),
            dupKeyPkg.Id, true, null, false));
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            goodJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo", "tripo/v3.1/image-to-model", "single_image_to_3d", "p3",
            null, null, null, null, Guid.NewGuid(), "image",
            Array.Empty<ReconstructionPreprocessingStageRecord>(), now.AddSeconds(2), now.AddSeconds(2),
            goodPkg.Id, true, null, false, Operation: "image_to_model"));

        var resp = fixture.Handler.DispatchOffUi("""{"op":"list_jobs"}""");
        Assert.True(resp.Success);
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        var jobs = Assert.IsType<Dictionary<string, object?>[]>(data["jobs"]);
        Assert.Equal(3, jobs.Length);
        var badRow = jobs.Single(j => (string?)j["job_id"] == badJobId.ToString("D"));
        Assert.Equal(badPkg.Id.ToString("D"), badRow["root_package_id"]);
        var dupRow = jobs.Single(j => (string?)j["job_id"] == dupJobId.ToString("D"));
        Assert.Equal(dupKeyPkg.Id.ToString("D"), dupRow["root_package_id"]);
        var goodRow = jobs.Single(j => (string?)j["job_id"] == goodJobId.ToString("D"));
        Assert.Equal(goodPkg.Id.ToString("D"), goodRow["root_package_id"]);
    }

    [Fact]
    public void DispatchOffUi_ListJobs_PopulatesFormatTopologySizeAndInheritedThumbnail()
    {
        var fixture = CreateProductionFixture();
        var now = DateTimeOffset.UtcNow;

        var rootPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelGlb, MinimalValidGlbBytes, "glb"),
                new BlobInput(ReconstructionFileRoles.Thumbnail, new byte[] { 1, 2, 3, 4 }, "webp"),
            },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["topology"] = "triangle",
            });

        var childConvertObjBytes = new byte[] { 11, 12, 13, 14, 15 };
        var convertPkg = fixture.Store.Create(
            ReconstructionArtifactKinds.Package,
            new[]
            {
                new BlobInput(ReconstructionFileRoles.ModelObj, childConvertObjBytes, "obj"),
            },
            metadata: new Dictionary<string, JsonNode?>
            {
                ["parent_package_id"] = rootPkg.Id.ToString("D"),
                ["root_package_id"] = rootPkg.Id.ToString("D"),
                ["operation"] = "convert",
                ["topology"] = "quad",
                ["asset_sizes"] = new JsonObject
                {
                    [ReconstructionFileRoles.ModelObj] = childConvertObjBytes.Length,
                },
            });

        var rootJobId = Guid.NewGuid();
        var convertJobId = Guid.NewGuid();
        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            rootJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo", "tripo/v3.1/text-to-model", "text_to_model", "p-root",
            null, null, null, null, Guid.Empty, "image",
            Array.Empty<ReconstructionPreprocessingStageRecord>(), now, now,
            rootPkg.Id, true, null, false,
            Operation: "text_to_model"));

        fixture.Ledger.Append(new ReconstructionJobLedgerRecord(
            ReconstructionJobLedgerRecord.CurrentSchemaVersion,
            convertJobId,
            ReconstructionJobState.Complete,
            ReconstructionJobStage.Complete,
            "tripo", "tripo/convert", "postprocess_3d", "p-conv",
            null, null, null, null, rootPkg.Id, "model_glb",
            Array.Empty<ReconstructionPreprocessingStageRecord>(), now.AddSeconds(1), now.AddSeconds(1),
            convertPkg.Id, true, null, false,
            ParentPackageId: rootPkg.Id, Operation: "convert"));

        var resp = fixture.Handler.DispatchOffUi("""{"op":"list_jobs"}""");
        Assert.True(resp.Success);
        var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
        var jobs = Assert.IsType<Dictionary<string, object?>[]>(data["jobs"]);
        var rootRow = jobs.Single(j => (string?)j["job_id"] == rootJobId.ToString("D"));
        Assert.Equal(ReconstructionArtifactKinds.Package, rootRow["result_kind"]);
        Assert.Equal("GLB", rootRow["primary_format"]);
        Assert.Equal("triangle", rootRow["topology"]);
        Assert.Equal((long)MinimalValidGlbBytes.Length, rootRow["primary_asset_bytes"]);
        Assert.Equal(rootPkg.Id.ToString("D"), rootRow["thumbnail_artifact_id"]);

        var convRow = jobs.Single(j => (string?)j["job_id"] == convertJobId.ToString("D"));
        Assert.Equal("OBJ", convRow["primary_format"]);
        Assert.Equal("quad", convRow["topology"]);
        Assert.Equal((long)childConvertObjBytes.Length, convRow["primary_asset_bytes"]);
        Assert.Equal(rootPkg.Id.ToString("D"), convRow["thumbnail_artifact_id"]);
    }

    [Fact]
    public async Task DispatchOffUi_RecordImport_ValidateOnly_ChecksExistenceWithoutMutatingManifest()
    {
        var fixture = CreateFixture();
        var missing = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"record_import\",\"package_id\":\"{Guid.NewGuid():D}\",\"validate_only\":true}}");
        Assert.False(missing.Success);
        Assert.Equal(404, missing.HttpStatus);

        fixture.Downloader.Files["https://example.test/m.glb"] = MinimalValidGlbBytes;
        var pkg = await BuildPackageAsync(fixture, JsonNode.Parse("""{"model_glb": {"url": "https://example.test/m.glb"}}""")!);
        var importId = "dddddddd-dddd-dddd-dddd-dddddddddddd";

        var valid = fixture.Handler.DispatchOffUi(
            $"{{\"op\":\"record_import\",\"package_id\":\"{pkg.Id:D}\",\"import_id\":\"{importId}\",\"validate_only\":true}}");
        Assert.True(valid.Success, JsonSerializer.Serialize(valid.Data));
        Assert.Equal(200, valid.HttpStatus);

        var manifest = JsonNode.Parse(File.ReadAllText(fixture.Store.GetBlobAbsolutePath(pkg.Id, ReconstructionFileRoles.ImportManifest)!))!.AsObject();
        Assert.Empty(manifest["imports"]!.AsArray());
    }

    private sealed class FakeTripoHandlerProvider : IReconstructionProvider, IReconstructionModelAssetPublisher, IReconstructionBalanceProvider
    {
        public ReconstructionProviderSubmitRequest? LastSubmitRequest { get; private set; }

        public Task<ProviderSubmitOutcome> SubmitAsync(ReconstructionProviderSubmitRequest request, CancellationToken cancellationToken)
        {
            LastSubmitRequest = request;
            return Task.FromResult<ProviderSubmitOutcome>(new QueuedSubmitOutcome(new ProviderJobHandle("tripo-job-1")));
        }

        public Task<ProviderStatusOutcome> GetStatusAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderStatusOutcome>(new InFlightStatusOutcome(GenerationLifecycleState.Running, null));

        public Task<ProviderResultOutcome> FetchResultAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderResultOutcome>(new SuccessResultOutcome(new ProviderResultEnvelope(
                Array.Empty<ResultArtifact>(),
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() })));

        public Task<ProviderCancelOutcome> CancelAsync(ProviderJobHandle handle, CancellationToken cancellationToken)
            => Task.FromResult<ProviderCancelOutcome>(new LocalStopOnlyOutcome());

        public Task<PublishedSourceAsset> PublishModelAsync(string localPath, string mimeType, string fileName, CancellationToken ct)
            => Task.FromResult(new PublishedSourceAsset("tripo_file_token", null, "file_mdl_tok", "glb"));

        public Task<ReconstructionProviderBalanceResult> GetBalanceAsync(CancellationToken ct)
            => Task.FromResult(new ReconstructionProviderBalanceResult(
                "tripo", true, true, 1234.5, 0.0, "credits", DateTimeOffset.UtcNow));
    }

    private Fixture CreateFixture()
    {
        var root = NewTempRoot();
        var store = new ArtifactStore(Path.Combine(root, "artifacts"));
        var ledger = new JsonlReconstructionJobLedger(Path.Combine(root, "ledger.jsonl"));
        var catalog = ReconstructionModelCatalog.FromJson(CatalogJson);
        var provider = new FakeReconstructionProvider();
        var downloader = new FakeDownloader();
        var publisher = new FakeSourceImagePublisher();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);
        var preprocessMaterializer = new ReconstructionPreprocessMaterializer(store, downloader);
        var registry = new ReconstructionProviderRegistry(new[]
        {
            new ReconstructionProviderRegistration(
                "fal",
                provider,
                publisher,
                _ => true,
                FalReconstructionProvider.SupportedExtensions),
        });
        var manager = new ReconstructionJobManager(
            store,
            catalog,
            ledger,
            registry,
            materializer,
            preprocessMaterializer);
        _managers.Add(manager);
        var importClient = new FakeImportClient();
        return new Fixture(
            store,
            ledger,
            provider,
            downloader,
            materializer,
            new ReconstructionOpHandler(catalog, manager, store, new ReconstructionViewSetAssembler(store), importClient),
            importClient);
    }

    private string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rook-reconstruction-handler-{Guid.NewGuid():N}");
        _roots.Add(root);
        return root;
    }

    private sealed record Fixture(
        ArtifactStore Store,
        JsonlReconstructionJobLedger Ledger,
        FakeReconstructionProvider Provider,
        FakeDownloader Downloader,
        ReconstructionPackageMaterializer Materializer,
        ReconstructionOpHandler Handler,
        FakeImportClient ImportClient);

    private sealed class FakeImportClient : IReconstructionImportClient
    {
        public Guid? LastPackageId;
        public ReconstructionImportRequest? LastRequest;
        public NativeImportOutcome Outcome = NativeImportOutcome.Ok(new JsonObject
        {
            ["asset_role"] = "model_obj",
            ["imported_ids"] = new JsonArray { "id-1" },
        });

        public Task<NativeImportOutcome> ImportAsync(Guid packageId, CancellationToken ct)
            => ImportAsync(new ReconstructionImportRequest(packageId), ct);

        public Task<NativeImportOutcome> ImportAsync(ReconstructionImportRequest request, CancellationToken ct)
        {
            LastPackageId = request.PackageId;
            LastRequest = request;
            return Task.FromResult(Outcome);
        }
    }

    private sealed class FakeReconstructionProvider : IReconstructionProvider
    {
        public Queue<bool> StatusComplete { get; } = new();
        public List<string> ResultCalls { get; } = new();
        public JsonNode ResultJson { get; set; } =
            JsonNode.Parse(@"{""model_urls"":{""glb"":{""url"":""https://example.test/model.glb""}}}")!;

        public Task<ProviderSubmitOutcome> SubmitAsync(
            ReconstructionProviderSubmitRequest request,
            CancellationToken cancellationToken)
            => Task.FromResult<ProviderSubmitOutcome>(new QueuedSubmitOutcome(new ProviderJobHandle(
                "req-123",
                statusUrl: new Uri("https://queue.fal.run/status/req-123"),
                responseUrl: new Uri("https://queue.fal.run/response/req-123"),
                cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"),
                cancelHttpMethod: "PUT")));

        public Task<ProviderStatusOutcome> GetStatusAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
        {
            var complete = StatusComplete.Count > 0 && StatusComplete.Dequeue();
            return Task.FromResult<ProviderStatusOutcome>(complete
                ? new ProviderCompleteStatusOutcome(handle)
                : new InFlightStatusOutcome(GenerationLifecycleState.Running, null));
        }

        public Task<ProviderResultOutcome> FetchResultAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
        {
            ResultCalls.Add(handle.ProviderJobId);
            return Task.FromResult<ProviderResultOutcome>(
                new SuccessResultOutcome(FalReconstructionResultMapper.ToEnvelope(ResultJson)));
        }

        public Task<ProviderCancelOutcome> CancelAsync(
            ProviderJobHandle handle,
            CancellationToken cancellationToken)
            => Task.FromResult<ProviderCancelOutcome>(new CanceledOutcome());
    }

    private sealed class FakeDownloader : IReconstructionRemoteAssetDownloader
    {
        public Dictionary<string, byte[]> Files { get; } = new();

        public Task<ReconstructionFileDownloadResult> DownloadToFileAsync(
            Uri url,
            string providerId,
            string role,
            string destinationPath,
            long remainingPackageBudgetBytes,
            CancellationToken ct)
        {
            if (Files.TryGetValue(url.ToString(), out var bytes))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
                File.WriteAllBytes(destinationPath, bytes);
                return Task.FromResult(new ReconstructionFileDownloadResult(true, destinationPath, bytes.Length, "application/octet-stream", null));
            }
            return Task.FromResult(new ReconstructionFileDownloadResult(
                false,
                null,
                0,
                null,
                new GenerationError(GenerationErrorCode.DependencyUnavailable, $"missing {url}", Retryable: true)));
        }

        public Task<ReconstructionDownloadResult> DownloadBytesAsync(Uri url, string providerId, string role, CancellationToken ct)
        {
            if (Files.TryGetValue(url.ToString(), out var bytes))
                return Task.FromResult(new ReconstructionDownloadResult(true, bytes, "application/octet-stream", null));
            return Task.FromResult(new ReconstructionDownloadResult(
                false,
                null,
                null,
                new GenerationError(GenerationErrorCode.DependencyUnavailable, $"missing {url}", Retryable: true)));
        }
    }

    private sealed class FakeSourceImagePublisher : IReconstructionSourceImagePublisher
    {
        public Task<PublishedSourceAsset> PublishAsync(
            byte[] bytes,
            string mimeType,
            string fileName,
            CancellationToken ct)
            => Task.FromResult(new PublishedSourceAsset("url", new Uri("https://rook.local/source.png"), null, "png"));
    }

    internal sealed class RecordingViewSetAssembler : IReconstructionViewSetAssembler
    {
        public bool Called { get; private set; }

        public ReconstructionViewSetOutcome Assemble(ReconstructionViewSetRequest request)
        {
            Called = true;
            // Create a real artifact so the handler's full envelope path succeeds.
            var tmpRoot = Path.Combine(Path.GetTempPath(), $"rook-spy-{Guid.NewGuid():N}");
            var store = new ArtifactStore(tmpRoot);
            var artifact = store.Create(
                ReconstructionArtifactKinds.ViewSet,
                new[] { new BlobInput("front", new byte[] { 0xFF }, "png") });
            return new ReconstructionViewSetOutcome(
                true,
                artifact,
                new[] { "front", "left", "right", "back" },
                new[] { "front" },
                false,
                System.Array.Empty<System.Collections.Generic.IReadOnlyDictionary<string, object?>>(),
                null);
        }
    }

    private const string CatalogJson = """
    {
      "schema_version": 1,
      "models": [
        {
          "model_id": "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "stable",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb", "model_obj", "material_mtl", "texture", "thumbnail"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb", "model_obj"],
          "supports_pbr": true,
          "input": {"mode": "single_image", "source_field": "input_image_url"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/hunyuan-3d/v3.1/pro/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "experimental",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb", "model_obj", "material_mtl", "model_fbx", "model_usdz", "texture", "thumbnail"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb", "model_obj"],
          "supports_pbr": true,
          "default_texture_expected": true,
          "input": {
            "mode": "multi_view_labeled",
            "source_field": "input_image_url",
            "view_slots": [
              { "role": "front",       "field": "input_image_url",       "required": true  },
              { "role": "back",        "field": "back_image_url",        "required": false },
              { "role": "left",        "field": "left_image_url",        "required": false },
              { "role": "right",       "field": "right_image_url",       "required": false },
              { "role": "top",         "field": "top_image_url",         "required": false },
              { "role": "bottom",      "field": "bottom_image_url",      "required": false },
              { "role": "left_front",  "field": "left_front_image_url",  "required": false },
              { "role": "right_front", "field": "right_front_image_url", "required": false }
            ]
          },
          "options": [
            { "key": "generate_type", "label": "Generate Type", "kind": "enum",
              "default": "Normal", "allowed_values": ["Normal", "Geometry"] },
            { "key": "enable_pbr", "label": "Enable PBR", "kind": "boolean",
              "default": false, "ignored_when": { "key": "generate_type", "equals": "Geometry" } },
            { "key": "face_count", "label": "Face Count", "kind": "integer",
              "default": 500000, "min": 40000, "max": 1500000, "step": 10000 }
          ],
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/hunyuan-3d/v3.1/pro/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/meshy/v6/image-to-3d",
          "provider": "fal",
          "task": "single_image_to_3d",
          "status": "experimental",
          "enabled": true,
          "pipeline_roles": ["single_image_to_3d"],
          "input_types": ["image_url"],
          "output_roles": ["model_glb"],
          "preferred_asset_role": "model_glb",
          "fallback_order": ["model_glb"],
          "supports_pbr": true,
          "input": {"mode": "single_image", "source_field": "input_image_url"},
          "prompt": {"supported": true, "required": false, "kind": "texture"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/meshy/v6/image-to-3d/api"
        },
        {
          "model_id": "fal-ai/birefnet/v2",
          "provider": "fal",
          "task": "remove_background",
          "status": "experimental",
          "enabled": true,
          "pipeline_roles": ["preprocess_remove_background"],
          "input_types": ["image_url"],
          "output_roles": ["image", "mask"],
          "preferred_asset_role": "image",
          "fallback_order": ["image"],
          "supports_pbr": false,
          "input": {"mode": "single_image", "source_field": "image_url"},
          "preprocessing": {"recommended": false, "required": false},
          "docs_url": "https://fal.ai/models/fal-ai/birefnet/v2/api"
        }
      ]
    }
    """;
}
