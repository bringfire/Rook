using System;
using System.Collections.Generic;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Masking;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.Upgraders;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class Phase2CameraAndUpgradeTests
    {
        [Fact]
        public void ClipPolygonAgainstNearFarPlanes_ClipsBothNearAndFarInAllProjections()
        {
            var camLoc = new Point3d(0, 0, 0);
            var camDir = new Vector3d(0, 1, 0);
            var tri = new[]
            {
                new Point3d(-5, 0.5, 0),  // behind near (1.0)
                new Point3d(5, 0.5, 0),   // behind near (1.0)
                new Point3d(0, 15.0, 0),  // beyond far (10.0)
            };

            var clipped = RhinoCameraProjector.ClipPolygonAgainstNearFarPlanes(tri, camLoc, camDir, nearDist: 1.0, farDist: 10.0);
            Assert.True(clipped.Count >= 4);
            foreach (var p in clipped)
            {
                double depth = (p - camLoc) * camDir;
                Assert.InRange(depth, 1.0 - 1e-9, 10.0 + 1e-9);
            }

            // Entirely beyond far plane -> culled completely.
            var farTri = new[]
            {
                new Point3d(-1, 11, 0),
                new Point3d(1, 11, 0),
                new Point3d(0, 15, 0),
            };
            Assert.Empty(RhinoCameraProjector.ClipPolygonAgainstNearFarPlanes(farTri, camLoc, camDir, 1.0, 10.0));
        }

        [Fact]
        public void CameraPreviewSuppressor_HandlesNestingAndIdempotentDispose()
        {
            Assert.False(CameraPreviewSuppressor.IsSuppressed);
            var s1 = CameraPreviewSuppressor.Enter();
            var s2 = CameraPreviewSuppressor.Enter();
            Assert.True(CameraPreviewSuppressor.IsSuppressed);

            s2.Dispose();
            s2.Dispose(); // idempotent
            Assert.True(CameraPreviewSuppressor.IsSuppressed);

            s1.Dispose();
            Assert.False(CameraPreviewSuppressor.IsSuppressed);
        }

        [Fact]
        public void ResolvePassPath_PreservesNestedAndSparsePaths()
        {
            var sparseBranch = new GH_Path(2, 5, 19);
            var pass0 = ViewportCaptureV2Helpers.ResolvePassPath(sparseBranch, 0);
            var pass1 = ViewportCaptureV2Helpers.ResolvePassPath(sparseBranch, 1);

            Assert.Equal(new GH_Path(2, 5, 19, 0), pass0);
            Assert.Equal(new GH_Path(2, 5, 19, 1), pass1);
        }

        [Fact]
        public void ValidateAndVerifyCaptureResponse_EnforcesStrictAppliedCameraHashAndDisplayMode()
        {
            var validEnv = new ArtifactEnvelopeDto(
                ArtifactId: Guid.NewGuid(),
                Kind: "captured_viewport",
                FilePath: @"C:\tmp\img.png",
                RolePaths: new Dictionary<string, string> { ["image"] = @"C:\tmp\img.png" },
                ParentIds: Array.Empty<Guid>(),
                Metadata: new Dictionary<string, string?>
                {
                    ["applied_camera_hash"] = new string('a', 64),
                    ["resolved_display_mode"] = "Arctic",
                    ["depth_source"] = "zbuffer_metric",
                });

            // Exact match succeeds.
            ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                new string('a', 64),
                "Arctic",
                validEnv,
                requireCameraVerification: true,
                requireDisplayModeVerification: true,
                requireZBufferMetricSource: true);

            // Missing hash fails with diagnostic.
            var missingHashEnv = validEnv with
            {
                Metadata = new Dictionary<string, string?> { ["resolved_display_mode"] = "Arctic" },
            };
            Assert.Throws<InvalidOperationException>(() =>
                ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                    new string('a', 64), "Arctic", missingHashEnv, true, true));

            // Mismatched hash fails.
            var wrongHashEnv = validEnv with
            {
                Metadata = new Dictionary<string, string?>
                {
                    ["applied_camera_hash"] = new string('b', 64),
                    ["resolved_display_mode"] = "Arctic",
                },
            };
            Assert.Throws<InvalidOperationException>(() =>
                ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                    new string('a', 64), "Arctic", wrongHashEnv, true, true));

            // Wrong display mode fails.
            Assert.Throws<InvalidOperationException>(() =>
                ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                    new string('a', 64), "Technical", validEnv, true, true));

            // Arctic fallback rejected when zbuffer_metric required.
            var fallbackDepthEnv = validEnv with
            {
                Metadata = new Dictionary<string, string?>
                {
                    ["applied_camera_hash"] = new string('a', 64),
                    ["depth_source"] = "arctic_fallback",
                },
            };
            Assert.Throws<InvalidOperationException>(() =>
                ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                    new string('a', 64), null, fallbackDepthEnv, true, false, requireZBufferMetricSource: true));
        }

        [Fact]
        public void MediaTokenGooWrite_StripsLocalPathsOnSerialize_WhilePreservingRoleKeys()
        {
            var token = new MediaToken(
                MediaKind.Image,
                RecipeHash: "hash123",
                ArtifactId: Guid.NewGuid(),
                Role: "image",
                FilePath: @"C:\Users\secret\render.png",
                PreviewImagePath: @"C:\Users\secret\preview.png",
                RolePaths: new Dictionary<string, string>
                {
                    ["image"] = @"C:\Users\secret\render.png",
                    ["depth"] = @"C:\Users\secret\depth.png",
                });

            var goo = new ImageTokenGoo(token);
            var chunk = new GH_LooseChunk("MediaTokenTest");
            Assert.True(goo.Write(chunk));

            var roundTrip = new ImageTokenGoo();
            Assert.True(roundTrip.Read(chunk));
            Assert.NotNull(roundTrip.Value);
            Assert.Null(roundTrip.Value!.FilePath);
            Assert.Null(roundTrip.Value.PreviewImagePath);
            Assert.True(roundTrip.Value.HasRole("image"));
            Assert.True(roundTrip.Value.HasRole("depth"));
            Assert.Null(roundTrip.Value.GetPathForRole("image"));
        }

        [Fact]
        public void V1ToV2UpgradeCopier_PreservesNonDefaultPersistentDataBranchesAndFrozenSlotHoles()
        {
            var oldParam = new Param_Integer();
            oldParam.PersistentData.ClearData();
            oldParam.PersistentData.Append(new GH_Integer(2048), new GH_Path(0));
            oldParam.PersistentData.Append(new GH_Integer(768), new GH_Path(1, 2));

            var newParam = new Param_Integer();
            newParam.SetPersistentData(1024);

            UpgradePersistentDataCopier.CopyParameterSettings(oldParam, newParam);
            UpgradePersistentDataCopier.CopyPersistentData(oldParam, newParam);

            Assert.Equal(2, newParam.PersistentData.PathCount);
            Assert.Equal(2048, ((GH_Integer)newParam.PersistentData.get_Branch(new GH_Path(0))[0]!).Value);
            Assert.Equal(768, ((GH_Integer)newParam.PersistentData.get_Branch(new GH_Path(1, 2))[0]!).Value);

            var oldFlagged = new Param_Integer
            {
                DataMapping = GH_DataMapping.Flatten,
                Reverse = true,
                Simplify = true,
            };
            var newFlagged = new Param_Integer();
            UpgradePersistentDataCopier.CopyParameterSettings(oldFlagged, newFlagged);
            Assert.Equal(GH_DataMapping.Flatten, newFlagged.DataMapping);
            Assert.True(newFlagged.Reverse);
            Assert.True(newFlagged.Simplify);

            // Verify legacy ViewportCaptureComponent fallback to base FrozenTokens when FrozenPairs is absent
            var legacyBaseOnly = new ViewportCaptureComponent();
            var artFallback = Guid.NewGuid();
            var baseOnlyChunk = new GH_LooseChunk("LegacyBase");
            baseOnlyChunk.SetBoolean("RookMedia_IsFrozenButton", true);
            baseOnlyChunk.SetString("RookMedia_FrozenTokensJson", System.Text.Json.JsonSerializer.Serialize(new MediaToken?[]
            {
                new MediaToken(MediaKind.Image, "base-h0", artFallback),
                null,
            }));
            Assert.True(legacyBaseOnly.Read(baseOnlyChunk));
            var snapFallback = legacyBaseOnly.GetUpgradeSnapshot();
            Assert.Equal(2, snapFallback.FrozenPairs.Count);
            Assert.Equal(artFallback, snapFallback.FrozenPairs[0]!.Value.Image.ArtifactId);
            Assert.Null(snapFallback.FrozenPairs[1]);

            // Verify ViewportCaptureComponentV2 & GeometricMaskComponentV2 pin counts (9/5 and 12/3),
            // captureRevision, IsFrozenButton, and ordered frozen slot holes across Write/Read
            // without requiring a live GH_Document (full GH_Document upgrade reopen runs in live Rhino).
            var v2View = new ViewportCaptureComponentV2();
            Assert.Equal(9, v2View.Params.Input.Count);
            Assert.Equal(5, v2View.Params.Output.Count);

            var v2Mask = new GeometricMaskComponentV2();
            Assert.Equal(12, v2Mask.Params.Input.Count);
            Assert.Equal(3, v2Mask.Params.Output.Count);

            var art0 = Guid.NewGuid();
            var art2 = Guid.NewGuid();
            v2View.ApplyUpgradedState(
                captureRevision: 42L,
                isFrozenButton: true,
                legacyFrozenPairs: new (MediaToken Image, MediaToken? Depth)?[]
                {
                    (new MediaToken(MediaKind.Image, "h0", art0), null),
                    null,
                    (new MediaToken(MediaKind.Image, "h2", art2), null),
                },
                cardW: null,
                cardH: null);

            var saveChunk = new GH_LooseChunk("V2View");
            Assert.True(v2View.Write(saveChunk));
            Assert.Equal(42L, saveChunk.GetInt64("RookMedia_CaptureRevision"));
            Assert.True(saveChunk.GetBoolean("RookMedia_IsFrozenButton"));

            var reopened = new ViewportCaptureComponentV2();
            Assert.True(reopened.Read(saveChunk));
            Assert.True(reopened.IsFrozenByButton);

            var slotsJson = saveChunk.GetString("RookMedia_FrozenSlotsV2Json");
            var slots = System.Text.Json.JsonSerializer.Deserialize<List<ViewportCaptureComponentV2.FrozenCaptureSlotV2?>>(slotsJson);
            Assert.NotNull(slots);
            Assert.Equal(3, slots!.Count);
            Assert.Equal(art0, slots[0]!.Image.ArtifactId);
            Assert.Null(slots[1]);
            Assert.Equal(art2, slots[2]!.Image.ArtifactId);
        }
    }
}
