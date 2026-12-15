using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Reconstruction;

public sealed class ReconstructionPackageMaterializerTests : IDisposable
{
    private readonly List<string> _roots = new();

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Budgets_AllowLargeTexturedMeshConversionsWithinPackageCeiling()
    {
        Assert.Equal(300_000_000L, ReconstructionPackageMaterializer.MaxModelRoleBytes);
        Assert.Equal(400_000_000L, ReconstructionPackageMaterializer.AggregatePackageBudgetBytes);
        Assert.Equal(25_000_000L, ReconstructionPackageMaterializer.MaxNonModelRoleBytes);
    }

    [Fact]
    public async Task MaterializeAsync_NoModelAsset_FailsAndCreatesNoPackage()
    {
        var store = new ArtifactStore(NewTempRoot());
        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.Thumbnail, "https://example.test/thumb.png") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, new FakeDownloader())
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Package);
        Assert.Equal(GenerationErrorCode.ExecutionFailed, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_HunyuanEnvelope_WritesRoleBlobsAndSidecars()
    {
        var store = new ArtifactStore(NewTempRoot());
        var source = store.Create(
            "generated_image",
            new[] { new BlobInput("image", new byte[] { 1, 2, 3 }, "png") });
        var downloader = new FakeDownloader
        {
            Files =
            {
                ["https://example.test/model.glb"] = MinimalValidGlbBytes,
                ["https://example.test/model.obj"] = new byte[] { 11 },
                ["https://example.test/material.mtl"] = new byte[] { 12 },
                ["https://example.test/texture.png"] = new byte[] { 13 },
                ["https://example.test/thumb.png"] = new byte[] { 14 },
            },
        };
        var envelope = FalReconstructionResultMapper.ToEnvelope(JsonNode.Parse("""
        {
          "model_urls": {
            "glb": {"url": "https://example.test/model.glb"},
            "obj": {"url": "https://example.test/model.obj"},
            "mtl": {"url": "https://example.test/material.mtl"}
          },
          "texture": {"url": "https://example.test/texture.png"},
          "thumbnail": {"url": "https://example.test/thumb.png"}
        }
        """)!);

        var jobId = Guid.NewGuid();
        var intendedId = Guid.NewGuid();
        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(jobId, intendedId, new[] { source.Id }, "fal", "m", envelope, CancellationToken.None);

        Assert.True(result.Success);
        var package = result.Package!;
        Assert.Equal(intendedId, package.Id);
        Assert.False(Directory.Exists(Path.Combine(store.StagingRoot, $"rook-recon-stage-{jobId:D}")));
        Assert.Equal(ReconstructionArtifactKinds.Package, package.Kind);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.ModelObj);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.MaterialMtl);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.Texture);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.Thumbnail);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.ProviderResultJson);
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.ImportManifest);
        Assert.Contains(source.Id, package.ParentIds);

        // role blob extension parity with the pre-convergence materializer
        Assert.Contains(package.Files, f => f.Role == ReconstructionFileRoles.ModelGlb && f.Path.EndsWith(".glb", StringComparison.Ordinal));

        var manifest = JsonNode.Parse(File.ReadAllText(
            store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ImportManifest)))!;
        Assert.Equal("model_glb", manifest["preferred_asset"]!.GetValue<string>());
        Assert.Equal("provider_default", manifest["placement"]!["units_policy"]!.GetValue<string>());

        // provider_result_json sidecar preserves the raw fal body (import route depends on this)
        var providerJson = JsonNode.Parse(File.ReadAllText(
            store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.ProviderResultJson)))!;
        Assert.Equal(
            "https://example.test/model.glb",
            providerJson["model_urls"]!["glb"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaterializeAsync_DownloadFailure_ReturnsTypedErrorNoPackage()
    {
        var store = new ArtifactStore(NewTempRoot());
        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/missing.glb") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, new FakeDownloader())
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.Package);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_RemainingBudgetExhaustedBeforeMetadata_FailsCleanly()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/m.glb"] = MinimalValidGlbBytes },
        };
        // Large inline thumbnail pushes total > remaining 25 MB role cap / package budget
        var oversizedInline = new byte[26_000_000];
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/m.glb"),
                new ResultArtifact(ReconstructionFileRoles.Thumbnail, new InlineArtifactBody(oversizedInline), "image/png", new Dictionary<string, JsonNode>()),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_OversizedProviderResultJsonSidecar_EnforcesPerRoleCapWithinPackageBudget()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/m.glb"] = MinimalValidGlbBytes },
        };
        var oversizedMetadata = new JsonObject
        {
            ["blob"] = new string('x', 26_000_000),
        };
        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/m.glb") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = oversizedMetadata });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_FbxOnlyPackage_SetsPreferredAssetFbx()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/quad.fbx"] = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\x1A\0") },
        };
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                new ResultArtifact(
                    ReconstructionFileRoles.ModelFbx,
                    new RemoteArtifactBody(new Uri("https://example.test/quad.fbx")),
                    null,
                    new Dictionary<string, JsonNode>
                    {
                        ["file_extension"] = "fbx",
                        ["file_name"] = "quad.fbx",
                    }),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Array.Empty<Guid>(),
                "tripo",
                "tripo/p2/quad-image-to-model",
                envelope,
                CancellationToken.None,
                providerJobId: "tripo-task-1",
                operation: ReconstructionOperationKind.ImageToModel,
                topology: "quad");

        Assert.True(result.Success, result.Error?.Message);
        Assert.Contains(result.Package!.Files, f => f.Role == ReconstructionFileRoles.ModelFbx);
        var manifest = JsonNode.Parse(File.ReadAllText(store.GetBlobAbsolutePath(result.Package.Id, ReconstructionFileRoles.ImportManifest)))!.AsObject();
        Assert.Equal("model_fbx", manifest["preferred_asset"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaterializeAsync_TripoObjZipBundle_UnpacksSafeEntriesAndRecordsFilenames()
    {
        var store = new ArtifactStore(NewTempRoot());
        var zipBytes = BuildZip(
            ("mesh.obj", Encoding.UTF8.GetBytes("mtllib mesh.mtl\nv 0 0 0\n")),
            ("mesh.mtl", Encoding.UTF8.GetBytes("newmtl m\nmap_Kd albedo.jpg\n")),
            ("albedo.jpg", new byte[] { 1, 2, 3, 4 }));
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/obj_bundle.zip"] = zipBytes },
        };
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                new ResultArtifact(
                    ReconstructionFileRoles.ModelObj,
                    new RemoteArtifactBody(new Uri("https://example.test/obj_bundle.zip")),
                    null,
                    new Dictionary<string, JsonNode>
                    {
                        ["file_extension"] = "zip",
                        ["container"] = "zip",
                        ["file_name"] = "obj_bundle.zip",
                    }),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Array.Empty<Guid>(),
                "tripo",
                "tripo/convert",
                envelope,
                CancellationToken.None,
                operation: ReconstructionOperationKind.Convert);

        Assert.True(result.Success, result.Error?.Message);
        Assert.Contains(result.Package!.Files, f => f.Role == ReconstructionFileRoles.ModelObj);
        Assert.Contains(result.Package.Files, f => f.Role == ReconstructionFileRoles.MaterialMtl);
        Assert.Contains(result.Package.Files, f => f.Role == "texture_base_color");
        var fileNames = result.Package.Metadata["provider_file_names"]!.AsObject();
        Assert.Equal("albedo.jpg", fileNames["texture_base_color"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaterializeAsync_ZipTraversalEntry_FailsUnsupportedMediaWithoutCommit()
    {
        var store = new ArtifactStore(NewTempRoot());
        var zipBytes = BuildZip(("../evil.obj", new byte[] { 1, 2, 3 }));
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/evil.zip"] = zipBytes },
        };
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                new ResultArtifact(
                    ReconstructionFileRoles.ModelObj,
                    new RemoteArtifactBody(new Uri("https://example.test/evil.zip")),
                    null,
                    new Dictionary<string, JsonNode> { ["file_extension"] = "zip", ["container"] = "zip" }),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "tripo", "tripo/convert", envelope, CancellationToken.None, operation: ReconstructionOperationKind.Convert);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_ConvertExportOnlyStl_SucceedsWithNullPreferredAsset()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/out.stl"] = new byte[] { 0, 1, 2, 3 } },
        };
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                new ResultArtifact(
                    ReconstructionFileRoles.ModelStl,
                    new RemoteArtifactBody(new Uri("https://example.test/out.stl")),
                    null,
                    new Dictionary<string, JsonNode> { ["file_extension"] = "stl", ["file_name"] = "out.stl" }),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(
                Guid.NewGuid(),
                Guid.NewGuid(),
                Array.Empty<Guid>(),
                "tripo",
                "tripo/convert",
                envelope,
                CancellationToken.None,
                operation: ReconstructionOperationKind.Convert);

        Assert.True(result.Success, result.Error?.Message);
        Assert.Contains(result.Package!.Files, f => f.Role == ReconstructionFileRoles.ModelStl);
        var manifest = JsonNode.Parse(File.ReadAllText(store.GetBlobAbsolutePath(result.Package.Id, ReconstructionFileRoles.ImportManifest)))!.AsObject();
        Assert.Null(manifest["preferred_asset"]);
        Assert.Empty(manifest["fallback_order"]!.AsArray());
    }

    [Fact]
    public async Task MaterializeAsync_GlbRoleCarryingZipBytes_RejectsContainerMismatch()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/m.glb"] = BuildZip(("mesh.obj", new byte[] { 1 })) },
        };
        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/m.glb") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "tripo", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_GlbRoleCarryingHtmlBytes_RejectsNonGlbContainer()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/m.glb"] = System.Text.Encoding.UTF8.GetBytes("<html>502 Bad Gateway</html>") },
        };
        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/m.glb") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "tripo", "m", envelope, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_ZipExceedingEntryCap_RejectsArchive()
    {
        var store = new ArtifactStore(NewTempRoot());
        var entries = Enumerable.Range(0, 65)
            .Select(i => (Name: $"tex_{i}.png", Bytes: new byte[] { 1 }))
            .Prepend((Name: "mesh.obj", Bytes: new byte[] { 1 }))
            .ToArray();
        var downloader = new FakeDownloader
        {
            Files = { ["https://example.test/many.zip"] = BuildZip(entries) },
        };
        var envelope = new ProviderResultEnvelope(
            new[]
            {
                new ResultArtifact(
                    ReconstructionFileRoles.ModelObj,
                    new RemoteArtifactBody(new Uri("https://example.test/many.zip")),
                    null,
                    new Dictionary<string, JsonNode> { ["file_extension"] = "zip", ["container"] = "zip" }),
            },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });

        var result = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "tripo", "tripo/convert", envelope, CancellationToken.None, operation: ReconstructionOperationKind.Convert);

        Assert.False(result.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, result.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_TruncatedFourByteGlb_RejectedAsUnsupportedMedia()
    {
        var store = new ArtifactStore(NewTempRoot());
        var truncatedGlb = new byte[] { 0x67, 0x6C, 0x54, 0x46 }; // "glTF" only
        var downloader = new FakeDownloader { Files = { ["https://example.test/trunc.glb"] = truncatedGlb } };

        var envelope = new ProviderResultEnvelope(
            new[] { Remote(ReconstructionFileRoles.ModelGlb, "https://example.test/trunc.glb") },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });
        var remoteResult = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", envelope, CancellationToken.None);
        Assert.False(remoteResult.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, remoteResult.Error!.Code);

        var inlineEnvelope = new ProviderResultEnvelope(
            new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(truncatedGlb), "model/gltf-binary", new Dictionary<string, JsonNode>()) },
            new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() });
        var inlineResult = await new ReconstructionPackageMaterializer(store, downloader)
            .MaterializeAsync(Guid.NewGuid(), Guid.NewGuid(), Array.Empty<Guid>(), "fal", "m", inlineEnvelope, CancellationToken.None);
        Assert.False(inlineResult.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, inlineResult.Error!.Code);
        Assert.Empty(store.List());
    }

    [Fact]
    public async Task MaterializeAsync_PopulatesMeshStats_ForGlbObjAndFbx()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);

        // 1. OBJ with 4 vertices and 1 quad
        var objBytes = System.Text.Encoding.UTF8.GetBytes("v 0 0 0\nv 1 0 0\nv 1 1 0\nv 0 1 0\nf 1 2 3 4\n");
        var objPkg = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "fal",
            "m",
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelObj, new InlineArtifactBody(objBytes), "text/plain", new Dictionary<string, JsonNode>()) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None);
        Assert.True(objPkg.Success);
        var objStats = objPkg.Package!.Metadata["mesh_stats"]!.AsObject();
        Assert.Equal(4L, objStats["vertices"]!.GetValue<long>());
        Assert.Equal(1L, objStats["faces"]!.GetValue<long>());
        Assert.Equal(1L, objStats["quads"]!.GetValue<long>());

        // 2. GLB with accessor counts + bounds
        var glbJson = """
        {
          "asset": { "version": "2.0" },
          "accessors": [
            { "count": 24, "min": [-1.0, -2.0, 0.0], "max": [1.0, 2.0, 3.0] },
            { "count": 36 }
          ],
          "meshes": [
            { "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "mode": 4 }] }
          ]
        }
        """;
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(glbJson);
        var pad = (4 - (jsonBytes.Length % 4)) % 4;
        var padded = new byte[jsonBytes.Length + pad];
        Buffer.BlockCopy(jsonBytes, 0, padded, 0, jsonBytes.Length);
        for (var i = jsonBytes.Length; i < padded.Length; i++) padded[i] = 0x20;
        byte[] glbBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(0x46546C67u); bw.Write(2u); bw.Write((uint)(20 + padded.Length));
            bw.Write((uint)padded.Length); bw.Write(0x4E4F534Au); bw.Write(padded);
            glbBytes = ms.ToArray();
        }
        var glbPkg = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "m",
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(glbBytes), "model/gltf-binary", new Dictionary<string, JsonNode>()) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None);
        Assert.True(glbPkg.Success);
        var glbStats = glbPkg.Package!.Metadata["mesh_stats"]!.AsObject();
        Assert.Equal(24L, glbStats["vertices"]!.GetValue<long>());
        Assert.Equal(12L, glbStats["triangles"]!.GetValue<long>());
        Assert.Equal(3.0, glbStats["bounds_max"]!.AsArray()[2]!.GetValue<double>());

        // 3. Binary FBX with Geometry Vertices + PolygonVertexIndex (1 quad)
        byte[] fbxBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(System.Text.Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0"));
            bw.Write(new byte[] { 0x1A, 0x00 });
            bw.Write(7400u);
            void WriteNode(string nodeName, Action<BinaryWriter>? writeProp, Action<Action<string, Action<BinaryWriter>?, Action?>>? children)
            {
                var start = ms.Position;
                var nb = System.Text.Encoding.ASCII.GetBytes(nodeName);
                using var pm = new MemoryStream();
                using var pb = new BinaryWriter(pm);
                writeProp?.Invoke(pb);
                bw.Write(0u);
                bw.Write(writeProp is null ? 0u : 1u);
                bw.Write((uint)pm.Length);
                bw.Write((byte)nb.Length);
                bw.Write(nb);
                bw.Write(pm.ToArray());
                if (children is not null) { children((c, wp, a) => WriteNode(c, wp, a is null ? null : _ => a())); bw.Write(new byte[13]); }
                var end = ms.Position;
                ms.Position = start;
                bw.Write((uint)end);
                ms.Position = end;
            }
            WriteNode("Objects", null, addObj =>
            {
                addObj("Geometry", null, () =>
                {
                    WriteNode("Vertices", pb =>
                    {
                        pb.Write((byte)'d'); pb.Write(12u); pb.Write(0u); pb.Write(12u * 8u);
                        pb.Write(new byte[12 * 8]);
                    }, null);
                    WriteNode("PolygonVertexIndex", pb =>
                    {
                        pb.Write((byte)'i'); pb.Write(4u); pb.Write(0u); pb.Write(16u);
                        pb.Write(0); pb.Write(1); pb.Write(2); pb.Write(-4); // 1 quad
                    }, null);
                });
            });
            bw.Write(new byte[13]);
            fbxBytes = ms.ToArray();
        }
        var fbxPkg = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "m",
            new ProviderResultEnvelope(
                new[] { new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(fbxBytes), "application/octet-stream", new Dictionary<string, JsonNode>()) },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None);
        Assert.True(fbxPkg.Success);
        var fbxStats = fbxPkg.Package!.Metadata["mesh_stats"]!.AsObject();
        Assert.Equal(4L, fbxStats["vertices"]!.GetValue<long>());
        Assert.Equal(1L, fbxStats["faces"]!.GetValue<long>());
        Assert.Equal(1L, fbxStats["quads"]!.GetValue<long>());
    }

    [Fact]
    public async Task MaterializeAsync_DynamicTopologyWithQuadInput_ResolvesToQuadAndPrefersFbx()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);

        var providerJson = JsonNode.Parse("""{"data":{"input":{"quad":true}}}""")!;
        var res = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "tripo/v3.1/image-to-model",
            new ProviderResultEnvelope(
                new[]
                {
                    new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode>()),
                    new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(new byte[] { 0x4B, 0x61, 0x79, 0x64 }), "application/octet-stream", new Dictionary<string, JsonNode>()),
                },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = providerJson }),
            CancellationToken.None,
            topology: "dynamic");

        Assert.True(res.Success);
        Assert.Equal("quad", res.Package!.Metadata["topology"]!.GetValue<string>());
        var manifest = JsonNode.Parse(File.ReadAllText(store.GetBlobAbsolutePath(res.Package.Id, ReconstructionFileRoles.ImportManifest)!))!.AsObject();
        Assert.Equal(ReconstructionFileRoles.ModelFbx, manifest["preferred_asset"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaterializeAsync_DynamicTopologyWithQuadFalse_ResolvesToTriangleAndPrefersGlb()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);

        var providerJson = JsonNode.Parse("""{"data":{"input":{"quad":false}}}""")!;
        var res = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "tripo/v3.0/retopology",
            new ProviderResultEnvelope(
                new[]
                {
                    new ResultArtifact(ReconstructionFileRoles.ModelGlb, new InlineArtifactBody(MinimalValidGlbBytes), "model/gltf-binary", new Dictionary<string, JsonNode>()),
                    new ResultArtifact(ReconstructionFileRoles.ModelFbx, new InlineArtifactBody(new byte[] { 0x4B, 0x61, 0x79, 0x64 }), "application/octet-stream", new Dictionary<string, JsonNode>()),
                },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = providerJson }),
            CancellationToken.None,
            topology: "dynamic");

        Assert.True(res.Success);
        Assert.Equal("triangle", res.Package!.Metadata["topology"]!.GetValue<string>());
        var manifest = JsonNode.Parse(File.ReadAllText(store.GetBlobAbsolutePath(res.Package.Id, ReconstructionFileRoles.ImportManifest)!))!.AsObject();
        Assert.Equal(ReconstructionFileRoles.ModelGlb, manifest["preferred_asset"]!.GetValue<string>());
    }

    [Fact]
    public async Task MaterializeAsync_UsdzWithEmbeddedTextureImage_SetsHasEmbeddedTexturesMetadata()
    {
        var store = new ArtifactStore(NewTempRoot());
        var downloader = new FakeDownloader();
        var materializer = new ReconstructionPackageMaterializer(store, downloader);

        var usdzBytes = BuildZip(
            ("model.usda", System.Text.Encoding.UTF8.GetBytes("#usda 1.0")),
            ("textures/albedo.jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }));
        downloader.Files["https://example.test/textured.usdz"] = usdzBytes;

        var res = await materializer.MaterializeAsync(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Array.Empty<Guid>(),
            "tripo",
            "tripo/convert",
            new ProviderResultEnvelope(
                new[] { Remote(ReconstructionFileRoles.ModelUsdz, "https://example.test/textured.usdz") },
                new Dictionary<string, JsonNode> { ["provider_result_json"] = new JsonObject() }),
            CancellationToken.None,
            operation: ReconstructionOperationKind.Convert);

        Assert.True(res.Success);
        Assert.True(res.Package!.Metadata["has_embedded_textures"]!.GetValue<bool>());
    }

    private static readonly byte[] MinimalValidGlbBytes = BuildMinimalGlbBytes();

    private static byte[] BuildMinimalGlbBytes()
    {
        var json = System.Text.Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\"}}");
        var pad = (4 - (json.Length % 4)) % 4;
        var padded = new byte[json.Length + pad];
        Buffer.BlockCopy(json, 0, padded, 0, json.Length);
        for (var i = json.Length; i < padded.Length; i++) padded[i] = 0x20;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(0x46546C67u);
        bw.Write(2u);
        bw.Write((uint)(20 + padded.Length));
        bw.Write((uint)padded.Length);
        bw.Write(0x4E4F534Au);
        bw.Write(padded);
        return ms.ToArray();
    }

    private static byte[] BuildZip(params (string Name, byte[] Bytes)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var s = entry.Open();
                s.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private static ResultArtifact Remote(string role, string url)
        => new(role, new RemoteArtifactBody(new Uri(url)), null, new Dictionary<string, JsonNode>());

    private string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rook-reconstruction-package-{Guid.NewGuid():N}");
        _roots.Add(root);
        return root;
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
                if (bytes.Length > remainingPackageBudgetBytes)
                    return Task.FromResult(new ReconstructionFileDownloadResult(false, null, 0, null,
                        new GenerationError(GenerationErrorCode.UnsupportedMedia, "budget exceeded", Retryable: false)));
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
}
