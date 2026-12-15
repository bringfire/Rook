using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rhino.Geometry;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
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
            Assert.Equal(artFallback, snapFallback.FrozenPairs[0]!.Value.Image!.ArtifactId);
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
                legacyFrozenPairs: new (MediaToken? Image, MediaToken? Depth)?[]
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
            Assert.Equal(art0, slots[0]!.Image!.ArtifactId);
            Assert.Null(slots[1]);
            Assert.Equal(art2, slots[2]!.Image!.ArtifactId);
        }

        [Fact]
        public void RealUpgradeMethod_PreservesExpressionPrincipalIndexAndExactSparseTreeInDocument()
        {
            var sparsePath = new GH_Path(1, 2);

            // 1) Test ViewportCaptureUpgrader.UpgradeWithAdapter + doc replacement + wire migration + Write/Read reopen
            var legacyView = new ViewportCaptureComponent();
            legacyView.CreateAttributes();
            legacyView.PrincipalParameterIndex = 2; // Width
            var legacyWidth = (Param_Integer)legacyView.Params.Input[2];
            legacyWidth.DataMapping = GH_DataMapping.Flatten;
            legacyWidth.Reverse = true;
            legacyWidth.Simplify = true;
            legacyWidth.WireDisplay = GH_ParamWireDisplay.faint;
            legacyView.IsPreviewCollapsed = true;
            ((IGH_ExpressionParameter)legacyWidth).Expression = "x*2";
            legacyWidth.PersistentData.Clear();
            legacyWidth.PersistentData.EnsurePath(sparsePath);
            legacyWidth.PersistentData.Append(new GH_Integer(768), sparsePath);
            legacyWidth.PersistentData.Append(null!, sparsePath);
            legacyWidth.PersistentData.Append(new GH_Integer(512), sparsePath);

            var sourceHeight = new Param_Integer();
            sourceHeight.CreateAttributes();
            legacyView.Params.Input[3].AddSource(sourceHeight);
            var recipientOut = new Param_GenericObject();
            recipientOut.CreateAttributes();
            recipientOut.AddSource(legacyView.Params.Output[0]);

            var viewGroupId = Guid.NewGuid();
            var viewDoc = new FakeUpgradeDocumentAdapter(
                new IGH_DocumentObject[] { new Param_Integer(), legacyView },
                new Dictionary<Guid, HashSet<Guid>> { [viewGroupId] = new() { legacyView.InstanceGuid } });
            var v2View = Assert.IsType<ViewportCaptureComponentV2>(
                ViewportCaptureUpgrader.UpgradeWithAdapter(legacyView, viewDoc));
            Assert.DoesNotContain(legacyView, viewDoc.Objects);
            Assert.Equal(1, viewDoc.IndexOf(v2View));
            Assert.Equal(2, v2View.PrincipalParameterIndex);
            Assert.DoesNotContain(legacyView.InstanceGuid, viewDoc.Groups[viewGroupId]);
            Assert.Contains(v2View.InstanceGuid, viewDoc.Groups[viewGroupId]);

            var v2Width = Assert.IsType<Param_Integer>(v2View.Params.Input[2]);
            Assert.Equal("x*2", ((IGH_ExpressionParameter)v2Width).Expression);
            Assert.Equal(GH_DataMapping.Flatten, v2Width.DataMapping);
            Assert.True(v2Width.Reverse);
            Assert.True(v2Width.Simplify);
            Assert.Equal(GH_ParamWireDisplay.faint, v2Width.WireDisplay);
            Assert.True(v2View.IsPreviewCollapsed);
            Assert.Empty(v2View.Params.Output[4].Recipients);
            Assert.Contains(sourceHeight, v2View.Params.Input[3].Sources);
            Assert.Contains(v2View.Params.Output[0], recipientOut.Sources);

            // Exact topology: only {1;2}, no stale default {0} branch, and null item preserved at index 1.
            Assert.Single(v2Width.PersistentData.Paths);
            Assert.Equal(sparsePath, v2Width.PersistentData.Paths[0]);
            var v2Branch = v2Width.PersistentData.get_Branch(sparsePath);
            Assert.Equal(3, v2Branch.Count);
            Assert.Equal(768, ((GH_Integer)v2Branch[0]!).Value);
            Assert.Null(v2Branch[1]);
            Assert.Equal(512, ((GH_Integer)v2Branch[2]!).Value);

            var viewArchive = new GH_LooseChunk("V2Archive");
            Assert.True(v2View.Write(viewArchive));
            var reopenedView = new ViewportCaptureComponentV2();
            reopenedView.CreateAttributes();
            Assert.True(reopenedView.Read(viewArchive));
            var reopenedWidth = Assert.IsType<Param_Integer>(reopenedView.Params.Input[2]);
            Assert.Equal("x*2", ((IGH_ExpressionParameter)reopenedWidth).Expression);
            Assert.Equal(2, reopenedView.PrincipalParameterIndex);
            Assert.True(reopenedView.IsPreviewCollapsed);
            Assert.Single(reopenedWidth.PersistentData.Paths);
            Assert.Null(reopenedWidth.PersistentData.get_Branch(sparsePath)[1]);

            // 2) Test GeometricMaskUpgrader.UpgradeWithAdapter + doc replacement + wire migration + Write/Read reopen
            var legacyMask = new GeometricMaskComponent();
            legacyMask.CreateAttributes();
            legacyMask.PrincipalParameterIndex = 5; // Height
            var legacyMaskHeight = (Param_Integer)legacyMask.Params.Input[5];
            legacyMaskHeight.WireDisplay = GH_ParamWireDisplay.hidden;
            legacyMask.IsPreviewCollapsed = true;
            ((IGH_ExpressionParameter)legacyMaskHeight).Expression = "x+64";
            legacyMaskHeight.PersistentData.Clear();
            legacyMaskHeight.PersistentData.Append(new GH_Integer(512), sparsePath);

            var maskSource = new Param_Integer();
            maskSource.CreateAttributes();
            legacyMask.Params.Input[4].AddSource(maskSource);
            var maskRecipient = new Param_GenericObject();
            maskRecipient.CreateAttributes();
            maskRecipient.AddSource(legacyMask.Params.Output[0]);

            var maskGroupId = Guid.NewGuid();
            var maskDoc = new FakeUpgradeDocumentAdapter(
                new IGH_DocumentObject[] { legacyMask, new Param_Integer() },
                new Dictionary<Guid, HashSet<Guid>> { [maskGroupId] = new() { legacyMask.InstanceGuid } });
            var v2Mask = Assert.IsType<GeometricMaskComponentV2>(
                GeometricMaskUpgrader.UpgradeWithAdapter(legacyMask, maskDoc));
            Assert.DoesNotContain(legacyMask, maskDoc.Objects);
            Assert.Equal(0, maskDoc.IndexOf(v2Mask));
            Assert.Equal(5, v2Mask.PrincipalParameterIndex);
            Assert.DoesNotContain(legacyMask.InstanceGuid, maskDoc.Groups[maskGroupId]);
            Assert.Contains(v2Mask.InstanceGuid, maskDoc.Groups[maskGroupId]);
            Assert.Contains(maskSource, v2Mask.Params.Input[4].Sources);
            Assert.Contains(v2Mask.Params.Output[0], maskRecipient.Sources);

            var v2MaskHeight = Assert.IsType<Param_Integer>(v2Mask.Params.Input[5]);
            Assert.Equal("x+64", ((IGH_ExpressionParameter)v2MaskHeight).Expression);
            Assert.Single(v2MaskHeight.PersistentData.Paths);
            Assert.Equal(sparsePath, v2MaskHeight.PersistentData.Paths[0]);

            var maskArchive = new GH_LooseChunk("MaskV2Archive");
            Assert.True(v2Mask.Write(maskArchive));
            var reopenedMask = new GeometricMaskComponentV2();
            reopenedMask.CreateAttributes();
            Assert.True(reopenedMask.Read(maskArchive));
            Assert.Equal(5, reopenedMask.PrincipalParameterIndex);
            var reopenedMaskHeight = Assert.IsType<Param_Integer>(reopenedMask.Params.Input[5]);
            Assert.Equal("x+64", ((IGH_ExpressionParameter)reopenedMaskHeight).Expression);

            // 3) Binary GH_Archive serialization verification covering wired Source GUIDs across full chunks
            var fullArchive = new GH_IO.Serialization.GH_Archive();
            fullArchive.CreateNewRoot(true);
            var root = fullArchive.GetRootNode;
            Assert.NotNull(root);
            var srcChunk = root!.CreateChunk("SourceHeight");
            var viewChunk = root.CreateChunk("UpgradedView");
            var recChunk = root.CreateChunk("RecipientOut");
            var maskSrcChunk = root.CreateChunk("MaskSource");
            var maskCompChunk = root.CreateChunk("UpgradedMask");
            var maskRecChunk = root.CreateChunk("MaskRecipient");
            Assert.True(sourceHeight.Write(srcChunk));
            Assert.True(v2View.Write(viewChunk));
            Assert.True(recipientOut.Write(recChunk));
            Assert.True(maskSource.Write(maskSrcChunk));
            Assert.True(v2Mask.Write(maskCompChunk));
            Assert.True(maskRecipient.Write(maskRecChunk));

            byte[] ghBinary = fullArchive.Serialize_Binary();
            var reopenedArchive = new GH_IO.Serialization.GH_Archive();
            Assert.True(reopenedArchive.Deserialize_Binary(ghBinary));
            var rRoot = reopenedArchive.GetRootNode!;

            var reSource = new Param_Integer();
            reSource.CreateAttributes();
            Assert.True(reSource.Read(rRoot.FindChunk("SourceHeight")));

            var reView = new ViewportCaptureComponentV2();
            reView.CreateAttributes();
            Assert.True(reView.Read(rRoot.FindChunk("UpgradedView")));

            var reRec = new Param_GenericObject();
            reRec.CreateAttributes();
            Assert.True(reRec.Read(rRoot.FindChunk("RecipientOut")));

            var reMask = new GeometricMaskComponentV2();
            reMask.CreateAttributes();
            Assert.True(reMask.Read(rRoot.FindChunk("UpgradedMask")));
            Assert.Equal(GH_ParamWireDisplay.hidden, reMask.Params.Input[5].WireDisplay);
            Assert.True(reMask.IsPreviewCollapsed);

            var rRecChunk = rRoot.FindChunk("RecipientOut");
            Assert.NotNull(rRecChunk);
            Assert.Equal(1, rRecChunk!.GetInt32("SourceCount"));
            Assert.Equal(v2View.Params.Output[0].InstanceGuid, rRecChunk.GetGuid("Source", 0));

            var rMaskRecChunk = rRoot.FindChunk("MaskRecipient");
            Assert.NotNull(rMaskRecChunk);
            Assert.Equal(1, rMaskRecChunk!.GetInt32("SourceCount"));
            Assert.Equal(v2Mask.Params.Output[0].InstanceGuid, rMaskRecChunk.GetGuid("Source", 0));

            var viewIn3 = rRoot.FindChunk("UpgradedView").FindChunk("param_input", 3)
                ?? rRoot.FindChunk("UpgradedView").FindChunk("ParameterData")?.FindChunk("InputParam", 3);
            Assert.NotNull(viewIn3);
            Assert.Equal(1, viewIn3!.GetInt32("SourceCount"));
            Assert.Equal(sourceHeight.InstanceGuid, viewIn3.GetGuid("Source", 0));

            var maskIn4 = rRoot.FindChunk("UpgradedMask").FindChunk("param_input", 4)
                ?? rRoot.FindChunk("UpgradedMask").FindChunk("ParameterData")?.FindChunk("InputParam", 4);
            Assert.NotNull(maskIn4);
            Assert.Equal(1, maskIn4!.GetInt32("SourceCount"));
            Assert.Equal(maskSource.InstanceGuid, maskIn4.GetGuid("Source", 0));

            Assert.Equal("x*2", ((IGH_ExpressionParameter)reView.Params.Input[2]).Expression);
            Assert.Equal(2, reView.PrincipalParameterIndex);
            Assert.Single(((Param_Integer)reView.Params.Input[2]).PersistentData.Paths);
            Assert.Null(((Param_Integer)reView.Params.Input[2]).PersistentData.get_Branch(sparsePath)[1]);

            Assert.Equal("x+64", ((IGH_ExpressionParameter)reMask.Params.Input[5]).Expression);
            Assert.Equal(5, reMask.PrincipalParameterIndex);
            Assert.Single(((Param_Integer)reMask.Params.Input[5]).PersistentData.Paths);
        }

        [Fact]
        public void LiveDriveLockCompatibility_AllowsConsecutiveTwoPointAndRejectsAsymmetricSymmetryLock()
        {
            var loc1 = new Vec3(10, -20, 5);
            var loc2 = new Vec3(18, -25, 6);
            var target = new Vec3(10, 0, 5);
            var upZ = new Vec3(0, 0, 1);

            var cam1 = CameraMath.AuthorCamera(
                loc1, target, CameraProjection.TwoPoint, lensMm: 50.0,
                explicitUp: upZ, rollDegrees: 0.0, name: "TwoPt1");
            var cam2 = CameraMath.AuthorCamera(
                loc2, target, CameraProjection.TwoPoint, lensMm: 50.0,
                explicitUp: upZ, rollDegrees: 0.0, name: "TwoPt2");

            Assert.True(CameraMath.IsLiveDriveCompatibleWithLocks(
                cam1, false, false, default, false, default, true, upZ, true, false, out _));
            Assert.True(CameraMath.IsLiveDriveCompatibleWithLocks(
                cam2, false, false, default, false, default, true, upZ, true, false, out _));

            // Changing up vector rejects when upLocked
            var tiltedUp = new Vec3(0.2, 0.0, 0.98);
            tiltedUp.TryUnitize(out var tiltedUnit);
            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                cam2, false, false, default, false, default, true, tiltedUnit, true, false, out _));

            // Asymmetric LR frustum rejects when lrSymLocked is true
            var asymLrCam = cam1 with { FrustumLeft = -0.2, FrustumRight = 0.6 };
            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                asymLrCam, false, false, default, false, default, true, upZ, true, false, out _));

            // Locked projection detail rejects
            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                cam1, true, false, default, false, default, false, default, false, false, out _));
        }

        [Fact]
        public void LiveDriveLockCompatibility_RejectsTwoPointWhenTopBottomSymmetryLocked()
        {
            var loc = new Vec3(10, -20, 5);
            var target = new Vec3(10, 0, 5);
            var upZ = new Vec3(0, 0, 1);

            var centeredTwoPoint = CameraMath.AuthorCamera(
                loc, target, CameraProjection.TwoPoint, lensMm: 50.0,
                explicitUp: upZ, rollDegrees: 0.0, name: "LevelTwoPt");
            var centeredPersp = CameraMath.AuthorCamera(
                loc, target, CameraProjection.Perspective, lensMm: 50.0,
                explicitUp: upZ, rollDegrees: 0.0, name: "LevelPersp");

            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                centeredTwoPoint,
                lockedProjection: false,
                locLocked: false, currentLoc: default,
                dirLocked: false, currentDir: default,
                upLocked: false, currentUp: default,
                lrSymLocked: false,
                tbSymLocked: true,
                out _));

            Assert.True(CameraMath.IsLiveDriveCompatibleWithLocks(
                centeredPersp,
                lockedProjection: false,
                locLocked: false, currentLoc: default,
                dirLocked: false, currentDir: default,
                upLocked: false, currentUp: default,
                lrSymLocked: false,
                tbSymLocked: true,
                out _));

            // Reverse direction: driving a TwoPoint viewport (upLocked + lrSymLocked, tbSymLocked=false)
            // with regular Perspective would silently reapply TwoPoint locks and must be rejected.
            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                centeredPersp,
                lockedProjection: false,
                locLocked: false, currentLoc: default,
                dirLocked: false, currentDir: default,
                upLocked: true, currentUp: upZ,
                lrSymLocked: true,
                tbSymLocked: false,
                out _));
        }

        [Fact]
        public void BuildViewScopeKey_IsolatesCameraLessActiveDetailIds()
        {
            var detailA = Guid.NewGuid().ToString("D");
            var detailB = Guid.NewGuid().ToString("D");

            var keyA = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, null, detailA);
            var keyB = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, null, detailB);
            var namedA = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, "Front", detailA);
            var namedB = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, "Front", detailB);

            Assert.NotEqual(keyA, keyB);
            Assert.NotEqual(namedA, namedB);
        }

        [Fact]
        public void ViewportCaptureV2_FailedFirstSlot_PreservesPositionalHoleUnderFreeze()
        {
            var tempCacheFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook-slot-cache-{Guid.NewGuid():N}.json");
            try
            {
                var isolatedCache = new RecipeCacheStore(tempCacheFile);
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = isolatedCache,
                    TestUiDispatcherOverride = a => a(),
                };
                var validViewKey = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, null, null);
                var validHash = comp.ComputeCaptureRecipeHash("capture_viewport", "no-doc", validViewKey, null, 1024, 1024, 1L);
                var secondArtifactId = Guid.NewGuid();
                isolatedCache.Put(validHash, new MediaToken(MediaKind.Image, validHash, secondArtifactId, Role: "image"));

                comp.CreateAttributes();

                // Pass 1: slot 0 has invalid "current" display mode (fails validation without RhinoDoc);
                // slot 1 has empty display mode (resolves cleanly & matches cached secondArtifactId).
                var da0 = new FakeDataAccess(iteration: 0, new Dictionary<int, object?>
                {
                    [1] = "current",
                    [2] = 1024,
                    [3] = 1024,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                });
                var da1 = new FakeDataAccess(iteration: 1, new Dictionary<int, object?>
                {
                    [1] = string.Empty,
                    [2] = 1024,
                    [3] = 1024,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                });

                comp.RunTestSolvePass(new[] { da0, da1 });
                Assert.True(comp.HasValidationError);

                // Pass 2: Freeze=true replay. Slot 0 must remain null; slot 1 must emit secondArtifactId (not shifted to 0).
                var frozenDa0 = new FakeDataAccess(iteration: 0, new Dictionary<int, object?>
                {
                    [1] = "current",
                    [2] = 1024,
                    [3] = 1024,
                    [4] = false,
                    [5] = false,
                    [6] = true,
                });
                var frozenDa1 = new FakeDataAccess(iteration: 1, new Dictionary<int, object?>
                {
                    [1] = string.Empty,
                    [2] = 1024,
                    [3] = 1024,
                    [4] = false,
                    [5] = false,
                    [6] = true,
                });

                comp.RunTestSolvePass(new[] { frozenDa0, frozenDa1 });

                Assert.Null(frozenDa0.Outputs[0]);
                Assert.Equal(string.Empty, frozenDa0.Outputs[2]);
                Assert.Equal("Frozen (no cached item for slot)", frozenDa0.Outputs[3]);

                var replayedToken = Assert.IsType<ImageTokenGoo>(frozenDa1.Outputs[0]).Value;
                Assert.NotNull(replayedToken);
                Assert.Equal(secondArtifactId, replayedToken!.ArtifactId);
                Assert.Equal(secondArtifactId.ToString("D"), frozenDa1.Outputs[2]);
                Assert.Equal("Frozen", frozenDa1.Outputs[3]);
            }
            finally
            {
                try { if (System.IO.File.Exists(tempCacheFile)) System.IO.File.Delete(tempCacheFile); } catch { }
            }
        }

        [Fact]
        public void ViewportCaptureV2_FreezePreservesCachedDepthAndExtraPassesWhenPrimaryImageUncached()
        {
            var tempCacheFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook-depth-freeze-{Guid.NewGuid():N}.json");
            try
            {
                var isolatedCache = new RecipeCacheStore(tempCacheFile);
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = isolatedCache,
                    TestUiDispatcherOverride = a => a(),
                };
                var viewKey = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, null, null);

                // Cache ONLY Depth while primary Image (with null display mode) remains uncached.
                var depthHash = comp.ComputeCaptureRecipeHash("capture_depth", "no-doc", viewKey, "zbuffer_metric", 1024, 1024, 1L);
                var depthArtifactId = Guid.NewGuid();
                isolatedCache.Put(depthHash, new MediaToken(MediaKind.Image, depthHash, depthArtifactId, Role: "image"));

                comp.CreateAttributes();

                var liveDa = new FakeDataAccess(iteration: 0, new Dictionary<int, object?>
                {
                    [1] = string.Empty,
                    [2] = 1024,
                    [3] = 1024,
                    [4] = true, // IncludeDepth
                    [5] = false,
                    [6] = false,
                });
                comp.RunTestSolvePass(new[] { liveDa });

                // Now toggle Freeze: primary Image stays null, but cached Depth must still replay!
                var frozenDa = new FakeDataAccess(iteration: 0, new Dictionary<int, object?>
                {
                    [1] = string.Empty,
                    [2] = 1024,
                    [3] = 1024,
                    [4] = true,
                    [5] = false,
                    [6] = true,
                });
                comp.RunTestSolvePass(new[] { frozenDa });

                Assert.Null(frozenDa.Outputs[0]);
                Assert.Equal(string.Empty, frozenDa.Outputs[2]);
                Assert.Equal("Frozen", frozenDa.Outputs[3]);
                var replayedDepth = Assert.IsType<ImageTokenGoo>(frozenDa.Outputs[1]).Value;
                Assert.NotNull(replayedDepth);
                Assert.Equal(depthArtifactId, replayedDepth!.ArtifactId);
            }
            finally
            {
                try { if (System.IO.File.Exists(tempCacheFile)) System.IO.File.Delete(tempCacheFile); } catch { }
            }
        }

        [Theory]
        [InlineData(CameraProjection.Perspective)]
        [InlineData(CameraProjection.TwoPoint)]
        public void CameraToken_Create_NearPlaneChangesPreserveCamV2Hash(CameraProjection projection)
        {
            double near1 = 0.01;
            double near2 = 0.012345684;
            double rightOverNear = 0.24;
            double bottomOverNear = projection == CameraProjection.TwoPoint ? -0.10 : -0.135;
            double topOverNear = projection == CameraProjection.TwoPoint ? 0.17 : 0.135;

            var loc = new Vec3(0.0, 123456.789, 2.4e-5);
            var dir = new Vec3(0.0, 1.0, projection == CameraProjection.TwoPoint ? 0.0 : -0.25);
            var up = projection == CameraProjection.TwoPoint ? new Vec3(0.0, 0.0, 1.0) : new Vec3(0.0, 0.25, 1.0);

            var tok1 = CameraToken.Create(
                projection,
                loc,
                dir,
                up,
                -rightOverNear * near1,
                rightOverNear * near1,
                bottomOverNear * near1,
                topOverNear * near1,
                near1,
                500.0,
                100.0,
                35.0);

            var tok2 = CameraToken.Create(
                projection,
                loc,
                dir,
                up,
                -rightOverNear * near2,
                rightOverNear * near2,
                bottomOverNear * near2,
                topOverNear * near2,
                near2,
                800.0,
                100.0,
                35.0);

            Assert.Equal(tok1.Hash, tok2.Hash);
        }

        [Fact]
        public void CameraMath_LiveDrive_GeographicCoordinatesRejectOutOfToleranceLocationMove()
        {
            var curLoc = new Vec3(5_000_000.0, 0.0, 0.0);
            var curDir = new Vec3(0.0, 1.0, 0.0);
            var curUp = new Vec3(0.0, 0.0, 1.0);

            var movedToken = CameraToken.Create(
                CameraProjection.Perspective,
                new Vec3(5_000_004.0, 0.0, 0.0),
                curDir,
                curUp,
                -0.1, 0.1, -0.1, 0.1, 0.1, 100.0,
                10.0, 35.0);

            Assert.False(CameraMath.IsLiveDriveCompatibleWithLocks(
                movedToken,
                lockedProjection: false,
                locLocked: true, curLoc,
                dirLocked: false, curDir,
                upLocked: false, curUp,
                lrSymLocked: false,
                tbSymLocked: false,
                out var reason));
            Assert.Contains("location", reason!, StringComparison.OrdinalIgnoreCase);

            // 7-sig-fig quantized value at the same coordinate (~2.0 max rounding on 5e6 -> wait 5_000_000 is exact!)
            var sameToken = CameraToken.Create(
                CameraProjection.Perspective,
                new Vec3(5_000_000.0, 0.0, 0.0),
                curDir,
                curUp,
                -0.1, 0.1, -0.1, 0.1, 0.1, 100.0,
                10.0, 35.0);

            Assert.True(CameraMath.IsLiveDriveCompatibleWithLocks(
                sameToken,
                lockedProjection: false,
                locLocked: true, curLoc,
                dirLocked: false, curDir,
                upLocked: false, curUp,
                lrSymLocked: false,
                tbSymLocked: false,
                out _));
        }

        [Fact]
        public async Task ViewportCaptureV2_ForcedRecapture_CountsAllCachedSlotsInBatchGuard()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_batch_{Guid.NewGuid():N}.json");
            var dummyPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_img_{Guid.NewGuid():N}.png");
            try
            {
                System.IO.File.WriteAllBytes(dummyPng, new byte[] { 137, 80, 78, 71 });
                var store = new RecipeCacheStore(cachePath);
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = store,
                    TestUiDispatcherOverride = a => a(),
                };
                comp.CreateAttributes();

                var viewNames = Enumerable.Range(0, 21).Select(i => $"SmokeView_{i}").ToList();

                // Populate cache for all 21 slots at initial revision (1L).
                foreach (var viewName in viewNames)
                {
                    var viewKey = ViewportCaptureComponentV2.BuildViewScopeKey(null, null, viewName, null);
                    var imgHash = comp.ComputeCaptureRecipeHash("capture_viewport", "no-doc", viewKey, null, 256, 256, 1L);
                    store.Put(imgHash, new MediaToken(MediaKind.Image, imgHash, ArtifactId: Guid.NewGuid(), Role: "image", FilePath: dummyPng));
                }

                var iters = viewNames.Select((viewName, idx) => (IGH_DataAccess)new FakeDataAccess(idx, new Dictionary<int, object?>
                {
                    [0] = viewName,
                    [2] = 256,
                    [3] = 256,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                })).ToList();

                comp.RunTestSolvePass(iters);
                Assert.False(comp.HasStaleOrUncachedWork);

                // Trigger forced recapture (OnDirectRunRequested) on all 21 cached slots.
                var onDirect = typeof(ViewportCaptureComponentV2).GetMethod(
                    "OnDirectRunRequested",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                onDirect.Invoke(comp, null);

                var plan = UpstreamCascadePlanner.BuildPlan(comp);
                Assert.Equal(21, plan.TotalUncachedItems);
                Assert.True(plan.RequiresBatchConfirmation());
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: _ => false));
            }
            finally
            {
                try { System.IO.File.Delete(cachePath); } catch { }
                try { System.IO.File.Delete(dummyPng); } catch { }
            }
        }

        [Fact]
        public async Task ViewportCaptureV2_CameralessDepth_RequiresMetricZBufferAndRejectsArcticFallback()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_zbuf_{Guid.NewGuid():N}.json");
            var dummyPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_zimg_{Guid.NewGuid():N}.png");
            try
            {
                System.IO.File.WriteAllBytes(dummyPng, new byte[] { 137, 80, 78, 71 });
                var store = new RecipeCacheStore(cachePath);
                var client = new DepthArcticFallbackStubClient(dummyPng);
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = store,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                comp.CreateAttributes();

                var da = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = true, // IncludeDepth
                    [5] = false,
                    [6] = false,
                });
                comp.RunTestSolvePass(new[] { da });

                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    comp.ExecuteNodeAsync(CancellationToken.None));
                Assert.True(client.LastRequireZBuffer);
                Assert.Contains("zbuffer_metric", ex.Message, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { System.IO.File.Delete(cachePath); } catch { }
                try { System.IO.File.Delete(dummyPng); } catch { }
            }
        }

        [Fact]
        public void ViewportCaptureV2_BuildViewScopeKey_CameraOverrideIncludesViewportId()
        {
            var cam = CameraToken.Create(
                CameraProjection.Perspective,
                new Vec3(10, -20, 5),
                new Vec3(0, 1, 0),
                new Vec3(0, 0, 1),
                -0.1, 0.1, -0.1, 0.1, 0.1, 100.0,
                20.0, 35.0);

            var keyA = ViewportCaptureComponentV2.BuildViewScopeKey(cam, cam.Hash, null, "detail-guid-A");
            var keyB = ViewportCaptureComponentV2.BuildViewScopeKey(cam, cam.Hash, null, "detail-guid-B");
            var keyMissing = ViewportCaptureComponentV2.BuildViewScopeKey(cam, cam.Hash, null, null);

            Assert.NotEqual(keyA, keyB);
            Assert.Contains("detail-guid-A", keyA, StringComparison.Ordinal);
            Assert.Contains("detail-guid-B", keyB, StringComparison.Ordinal);
            Assert.Contains("<active>", keyMissing, StringComparison.Ordinal);
        }

        [Fact]
        public void ViewportCaptureV2_FormatActiveViewId_FallsBackFromEmptyGuidToViewSerial()
        {
            var id = Guid.Parse("6e6fb909-a03d-4d02-a338-1286986fc7d2");
            Assert.Equal("6e6fb909-a03d-4d02-a338-1286986fc7d2", ViewportCaptureComponentV2.FormatActiveViewId(id, 42u));
            Assert.Equal("42", ViewportCaptureComponentV2.FormatActiveViewId(Guid.Empty, 42u));
            Assert.Null(ViewportCaptureComponentV2.FormatActiveViewId(Guid.Empty, 0u));
        }

        [Fact]
        public async Task ViewportCaptureV2_DirectRunFailure_TransitionsCardToErrorPhase()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_err_{Guid.NewGuid():N}.json");
            try
            {
                var store = new RecipeCacheStore(cachePath);
                var client = new FailingViewportStubClient("Simulated viewport failure");
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = store,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                    TestActiveDocAndViewSnapshotOverride = () => ("1:test.3dm", 1u, "6e6fb909-a03d-4d02-a338-1286986fc7d2", "Arctic"),
                };
                comp.CreateAttributes();

                var settledTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int expireCount = 0;
                comp.TestExpireSolutionHook = () =>
                {
                    if (Interlocked.Increment(ref expireCount) >= 2)
                        settledTcs.TrySetResult(true);
                };

                FakeDataAccess BuildIteration() => new(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                });

                comp.RunTestSolvePass(new[] { BuildIteration() });
                Assert.Equal(MediaNodePhase.Stale, comp.RuntimeState.Phase);

                comp.OnRunOrCancelClicked();
                var completed = await Task.WhenAny(settledTcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(settledTcs.Task, completed);

                var verifyDa = BuildIteration();
                comp.RunTestSolvePass(new[] { verifyDa });

                Assert.Equal(MediaNodePhase.Error, comp.RuntimeState.Phase);
                Assert.Contains("Simulated viewport failure", comp.RuntimeState.StatusText, StringComparison.Ordinal);
                Assert.NotEmpty(comp.RuntimeMessages(GH_RuntimeMessageLevel.Error));
                var statusOut = Assert.IsType<string>(verifyDa.Outputs[3]);
                Assert.Contains("Error: Simulated viewport failure", statusOut, StringComparison.Ordinal);
            }
            finally
            {
                try { System.IO.File.Delete(cachePath); } catch { }
            }
        }

        [Fact]
        public async Task ViewportCaptureV1_DepthOnlyDemand_SkipsPrimaryRgbCapture()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v1_depth_{Guid.NewGuid():N}.json");
            var dummyPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v1_img_{Guid.NewGuid():N}.png");
            try
            {
                System.IO.File.WriteAllBytes(dummyPng, new byte[] { 137, 80, 78, 71 });
                var store = new RecipeCacheStore(cachePath);
                var client = new DepthArcticFallbackStubClient(dummyPng);
                var v1 = new ViewportCaptureComponent
                {
                    TestCacheStoreOverride = store,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                v1.CreateAttributes();

                var da = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = true, // IncludeDepth
                    [5] = false,
                    [6] = false,
                });
                v1.RunTestSolvePass(new[] { da });
                var depthToken = Assert.IsType<ImageTokenGoo>(da.Outputs[1]).Value!;

                var scoped = v1.CaptureScopedExecutionPlan(new HashSet<string>(new[] { depthToken.RecipeHash }, StringComparer.Ordinal));
                Assert.Equal(1, scoped.UncachedItems);
                await scoped.ExecuteSnapshotAsync(CancellationToken.None);

                Assert.Equal(0, client.ViewportCaptureCalls);
                Assert.Equal(1, client.DepthCaptureCalls);

                // Re-solve V1 so cached depth token populates frozen pair despite unmaterialized Image, then Freeze.
                var daAfter = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = true,
                    [5] = false,
                    [6] = false,
                });
                v1.RunTestSolvePass(new[] { daAfter });

                var daFrozen = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = true,
                    [5] = false,
                    [6] = true, // Freeze = true
                });
                v1.RunTestSolvePass(new[] { daFrozen });

                Assert.Null(daFrozen.Outputs[0]);
                var replayedDepth = Assert.IsType<ImageTokenGoo>(daFrozen.Outputs[1]).Value;
                Assert.NotNull(replayedDepth);
                Assert.True(replayedDepth!.IsMaterialized);
                Assert.Equal("Frozen", daFrozen.Outputs[3]);

                // Upgrade V1 -> V2 must preserve depth-only frozen slot too.
                var upgraded = ViewportCaptureUpgrader.UpgradeCore(v1);
                var daV2Frozen = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [2] = 256,
                    [3] = 256,
                    [4] = true,
                    [5] = false,
                    [6] = true,
                });
                upgraded.RunTestSolvePass(new[] { daV2Frozen });
                Assert.Null(daV2Frozen.Outputs[0]);
                var v2Depth = Assert.IsType<ImageTokenGoo>(daV2Frozen.Outputs[1]).Value;
                Assert.NotNull(v2Depth);
                Assert.Equal(replayedDepth.ArtifactId, v2Depth!.ArtifactId);
                Assert.Equal("Frozen", daV2Frozen.Outputs[3]);
            }
            finally
            {
                try { System.IO.File.Delete(cachePath); } catch { }
                try { System.IO.File.Delete(dummyPng); } catch { }
            }
        }

        [Fact]
        public async Task ViewportCaptureV2_DirectRunAfterViewportSwitch_RefreshesTargetViewportAndHitsCacheOnResolve()
        {
            var cachePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_switch_{Guid.NewGuid():N}.json");
            var dummyPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook_v2_switch_{Guid.NewGuid():N}.png");
            try
            {
                System.IO.File.WriteAllBytes(dummyPng, new byte[] { 137, 80, 78, 71 });
                var store = new RecipeCacheStore(cachePath);
                var client = new DepthArcticFallbackStubClient(dummyPng);
                (string DocKey, uint? DocSerial, string? ViewId, string? HostDisplayMode) activeSnapshot =
                    ("doc:1", 1u, "vp-detail-A", "Shaded");

                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = store,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                    TestActiveDocAndViewSnapshotOverride = () => activeSnapshot,
                };
                comp.CreateAttributes();

                FakeDataAccess SolveOnce()
                {
                    var da = new FakeDataAccess(0, new Dictionary<int, object?>
                    {
                        [2] = 256,
                        [3] = 256,
                        [4] = false,
                        [5] = false,
                        [6] = false,
                    });
                    comp.RunTestSolvePass(new[] { da });
                    return da;
                }

                // Initial solve with Detail A active, then switch to Detail B without a new GH solve.
                SolveOnce();
                activeSnapshot = ("doc:1", 1u, "vp-detail-B", "Rendered");

                comp.TriggerDirectRunRefreshForTest();
                var plan = comp.CaptureScopedExecutionPlan(null);
                Assert.Equal(1, plan.UncachedItems);
                await plan.ExecuteSnapshotAsync(CancellationToken.None);

                Assert.NotNull(client.LastViewportRequest);
                Assert.Equal("vp-detail-B", client.LastViewportRequest!.ViewId);
                Assert.Equal("Rendered", client.LastViewportRequest.DisplayMode);

                // Subsequent solve with Detail B active must hit cache immediately.
                var daAfter = SolveOnce();
                Assert.False(comp.HasStaleOrUncachedWork);
                Assert.Equal("Captured", daAfter.Outputs[3]);
            }
            finally
            {
                try { System.IO.File.Delete(cachePath); } catch { }
                try { System.IO.File.Delete(dummyPng); } catch { }
            }
        }

        [Fact]
        public void ConnectedEmptyCameraWire_RefusesViewportFallback_InRookViewV2AndRookMaskV2()
        {
            var camSource = new CameraTokenParam();
            camSource.CreateAttributes();

            var viewV2 = new ViewportCaptureComponentV2 { TestUiDispatcherOverride = a => a() };
            viewV2.CreateAttributes();
            viewV2.Params.Input[7].AddSource(camSource);

            var viewDa = new FakeDataAccess(0, new Dictionary<int, object?>
            {
                [2] = 256,
                [3] = 256,
                [4] = false,
                [5] = false,
                [6] = false,
            });
            viewV2.RunTestSolvePass(new[] { viewDa });
            Assert.True(viewV2.HasValidationError);
            Assert.Empty(viewV2.PendingOutputRecipeHashes);
            Assert.Null(viewDa.Outputs[0]);
            Assert.Equal("Missing Camera", viewDa.Outputs[3]);

            var maskV2 = new GeometricMaskComponentV2 { TestUiDispatcherOverride = a => a() };
            maskV2.CreateAttributes();
            maskV2.Params.Input[11].AddSource(camSource);

            var maskDa = new FakeDataAccess(0, new Dictionary<int, object?>
            {
                [4] = 256,
                [5] = 256,
                [6] = 0,
                [7] = 0,
                [8] = false,
                [9] = false,
                [10] = false,
            });
            maskV2.RunTestSolvePass(new[] { maskDa });
            Assert.True(maskV2.HasValidationError);
            Assert.Empty(maskV2.PendingOutputRecipeHashes);
            Assert.Null(maskDa.Outputs[0]);
            Assert.Equal("Missing Camera", maskDa.Outputs[2]);
        }

        private sealed class DepthArcticFallbackStubClient : Client.IRookMediaClient
        {
            private readonly string _pngPath;
            public bool LastRequireZBuffer { get; private set; }
            public int ViewportCaptureCalls { get; private set; }
            public int DepthCaptureCalls { get; private set; }
            public Client.ViewportCaptureRequestDto? LastViewportRequest { get; private set; }

            public DepthArcticFallbackStubClient(string pngPath) => _pngPath = pngPath;

            public Task<Client.ArtifactEnvelopeDto> CaptureViewportAsync(Client.ViewportCaptureRequestDto request, CancellationToken ct = default)
            {
                ViewportCaptureCalls++;
                LastViewportRequest = request;
                return Task.FromResult(new Client.ArtifactEnvelopeDto(
                    Guid.NewGuid(),
                    "viewport_capture",
                    _pngPath,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = _pngPath },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>
                    {
                        ["resolved_display_mode"] = request.DisplayMode ?? "Shaded",
                    }));
            }

            public Task<Client.ArtifactEnvelopeDto> CaptureDepthAsync(Client.DepthCaptureRequestDto request, CancellationToken ct = default)
            {
                DepthCaptureCalls++;
                LastRequireZBuffer = request.RequireZBuffer;
                return Task.FromResult(new Client.ArtifactEnvelopeDto(
                    Guid.NewGuid(),
                    "depth_map",
                    _pngPath,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = _pngPath },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?> { ["depth_source"] = "arctic_fallback" }));
            }

            public Task<Client.ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.MediaEstimateDto> EstimateImageAsync(Client.ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobSubmitDto> StartImageJobAsync(Client.ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.MediaEstimateDto> EstimateVideoAsync(Client.VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobSubmitDto> StartVideoJobAsync(Client.VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class FailingViewportStubClient : Client.IRookMediaClient
        {
            private readonly string _errorMessage;

            public FailingViewportStubClient(string errorMessage) => _errorMessage = errorMessage;

            public Task<Client.ArtifactEnvelopeDto> CaptureViewportAsync(Client.ViewportCaptureRequestDto request, CancellationToken ct = default)
                => Task.FromException<Client.ArtifactEnvelopeDto>(new Client.RookMediaClientException(_errorMessage, 400));

            public Task<Client.ArtifactEnvelopeDto> CaptureDepthAsync(Client.DepthCaptureRequestDto request, CancellationToken ct = default)
                => Task.FromException<Client.ArtifactEnvelopeDto>(new Client.RookMediaClientException(_errorMessage, 400));

            public Task<Client.ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.MediaEstimateDto> EstimateImageAsync(Client.ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobSubmitDto> StartImageJobAsync(Client.ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.MediaEstimateDto> EstimateVideoAsync(Client.VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobSubmitDto> StartVideoJobAsync(Client.VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<Client.JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class FakeUpgradeDocumentAdapter : IUpgradeDocumentAdapter
        {
            public List<IGH_DocumentObject> Objects { get; }
            public Dictionary<Guid, HashSet<Guid>> Groups { get; }

            public FakeUpgradeDocumentAdapter(
                IEnumerable<IGH_DocumentObject> initial,
                Dictionary<Guid, HashSet<Guid>>? groups = null)
            {
                Objects = new List<IGH_DocumentObject>(initial);
                Groups = groups ?? new Dictionary<Guid, HashSet<Guid>>();
            }

            public int ObjectCount => Objects.Count;
            public int IndexOf(IGH_DocumentObject obj) => Objects.IndexOf(obj);
            public bool RemoveObject(IGH_DocumentObject obj, bool update) => Objects.Remove(obj);
            public bool AddObject(IGH_DocumentObject obj, bool update, int index)
            {
                Objects.Insert(Math.Clamp(index, 0, Objects.Count), obj);
                return true;
            }

            public IReadOnlyList<Guid> FindGroupIdsContaining(Guid objectId)
            {
                var found = new List<Guid>();
                foreach (var kv in Groups)
                {
                    if (kv.Value.Contains(objectId))
                        found.Add(kv.Key);
                }
                return found;
            }

            public void ReplaceGroupMembership(IReadOnlyList<Guid> groupIds, Guid oldObjectId, Guid newObjectId)
            {
                foreach (var gid in groupIds)
                {
                    if (Groups.TryGetValue(gid, out var members))
                    {
                        members.Remove(oldObjectId);
                        members.Add(newObjectId);
                    }
                }
            }
        }

        [Fact]
        public void ViewportCaptureV2_ExtraModes_PassesTreePreservesBranchOrderAndFrozenNullHoles()
        {
            var tempCacheFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"rook-v2-passes-{Guid.NewGuid():N}.json");
            try
            {
                var isolatedCache = new RecipeCacheStore(tempCacheFile);
                var comp = new ViewportCaptureComponentV2
                {
                    TestCacheStoreOverride = isolatedCache,
                    TestUiDispatcherOverride = a => a(),
                    TestActiveDocAndViewSnapshotOverride = () => ("doc-1", 1U, "vp-1", "Shaded"),
                    TestDisplayModeResolverOverride = name => name.ToLowerInvariant() switch
                    {
                        "shaded" => (true, "Shaded"),
                        "rendered" => (true, "Rendered"),
                        "arctic" => (true, "Arctic"),
                        "pen" => (true, "Pen"),
                        _ => (false, null),
                    },
                    TestAppliedCameraHashResolverOverride = (cam, w, h) => $"cam_{cam.Name}_{w}x{h}",
                };
                comp.CreateAttributes();

                var camA = CameraMath.AuthorCamera(new Vec3(0, -10, 5), new Vec3(0, 0, 0), CameraProjection.Perspective, 35.0, name: "CamA");
                var camB = CameraMath.AuthorCamera(new Vec3(10, -10, 5), new Vec3(0, 0, 0), CameraProjection.Perspective, 50.0, name: "CamB");
                var path0 = new GH_Path(0);
                var path1 = new GH_Path(1, 2);

                string ScopeFor(CameraToken c) => ViewportCaptureComponentV2.BuildViewScopeKey(c, $"cam_{c.Name}_512x512", null, "vp-1");
                string PutCached(string op, CameraToken c, string mode, out Guid id)
                {
                    id = Guid.NewGuid();
                    var h = comp.ComputeCaptureRecipeHash(op, "doc-1", ScopeFor(c), mode, 512, 512, 1L);
                    isolatedCache.Put(h, new MediaToken(MediaKind.Image, h, id, Role: "image"));
                    return h;
                }

                // Cache slot 0 {0} cam0 (Shaded, Rendered, Arctic) and slot 2 {1;2} cam0, leaving slot 1 {0} validation hole uncached.
                PutCached("capture_viewport", camA, "Shaded", out _);
                PutCached("capture_viewport", camA, "Rendered", out var r0);
                PutCached("capture_viewport", camA, "Arctic", out var a0);

                PutCached("capture_viewport", camB, "Shaded", out _);
                PutCached("capture_viewport", camB, "Rendered", out var r2);
                PutCached("capture_viewport", camB, "Pen", out var p2);

                var da0 = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [1] = "Shaded",
                    [2] = 512,
                    [3] = 512,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                    [7] = new CameraTokenGoo(camA),
                    [8] = new[] { "Rendered", "Arctic" },
                }, targetPath: path0);

                var da1ValidationHole = new FakeDataAccess(1, new Dictionary<int, object?>
                {
                    [1] = "MissingMode",
                    [2] = 512,
                    [3] = 512,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                    [7] = new CameraTokenGoo(camA),
                    [8] = new[] { "Rendered" },
                }, targetPath: path0);

                var da2 = new FakeDataAccess(0, new Dictionary<int, object?>
                {
                    [1] = "Shaded",
                    [2] = 512,
                    [3] = 512,
                    [4] = false,
                    [5] = false,
                    [6] = false,
                    [7] = new CameraTokenGoo(camB),
                    [8] = new[] { "Rendered", "Pen" },
                }, targetPath: path1);

                comp.RunTestSolvePass(new[] { da0, da1ValidationHole, da2 });

                var passes0 = Assert.IsType<GH_Structure<ImageTokenGoo>>(da0.Outputs[4]);
                var b0 = passes0.get_Branch(new GH_Path(0, 0));
                Assert.NotNull(b0);
                Assert.Equal(2, b0.Count);
                Assert.Equal(r0, Assert.IsType<ImageTokenGoo>(b0[0]).Value!.ArtifactId);
                Assert.Equal(a0, Assert.IsType<ImageTokenGoo>(b0[1]).Value!.ArtifactId);

                var passes2 = Assert.IsType<GH_Structure<ImageTokenGoo>>(da2.Outputs[4]);
                var b2 = passes2.get_Branch(new GH_Path(1, 2, 0));
                Assert.NotNull(b2);
                Assert.Equal(2, b2.Count);
                Assert.Equal(r2, Assert.IsType<ImageTokenGoo>(b2[0]).Value!.ArtifactId);
                Assert.Equal(p2, Assert.IsType<ImageTokenGoo>(b2[1]).Value!.ArtifactId);

                // Replay frozen: slot 1 null hole does NOT shift slot 2 indices!
                var daF0 = new FakeDataAccess(0, new Dictionary<int, object?> { [6] = true }, targetPath: path0);
                var daF1 = new FakeDataAccess(1, new Dictionary<int, object?> { [6] = true }, targetPath: path0);
                var daF2 = new FakeDataAccess(0, new Dictionary<int, object?> { [6] = true }, targetPath: path1);
                comp.RunTestSolvePass(new[] { daF0, daF1, daF2 });

                Assert.Null(daF1.Outputs[0]);
                var frozenPasses1 = Assert.IsType<GH_Structure<ImageTokenGoo>>(daF1.Outputs[4]);
                Assert.True(frozenPasses1.IsEmpty);
                var frozenPasses2 = Assert.IsType<GH_Structure<ImageTokenGoo>>(daF2.Outputs[4]);
                var fb2 = frozenPasses2.get_Branch(new GH_Path(1, 2, 0));
                Assert.Equal(2, fb2.Count);
                Assert.Equal(r2, Assert.IsType<ImageTokenGoo>(fb2[0]).Value!.ArtifactId);
                Assert.Equal(p2, Assert.IsType<ImageTokenGoo>(fb2[1]).Value!.ArtifactId);
            }
            finally
            {
                try { if (System.IO.File.Exists(tempCacheFile)) System.IO.File.Delete(tempCacheFile); } catch { }
            }
        }

        private sealed class FakeDataAccess : IGH_DataAccess
        {
            private readonly Dictionary<int, object?> _inputs;
            private readonly GH_Path _targetPath;
            public Dictionary<int, object?> Outputs { get; } = new();
            public int Iteration { get; }

            public FakeDataAccess(int iteration, Dictionary<int, object?> inputs, GH_Path? targetPath = null)
            {
                Iteration = iteration;
                _inputs = inputs;
                _targetPath = targetPath ?? new GH_Path(0);
            }

            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => _targetPath;
            public int ParameterTargetIndex(int paramIndex) => Iteration;

            public bool GetData<T>(int index, ref T destination)
            {
                if (_inputs.TryGetValue(index, out var val) && val is T typed)
                {
                    destination = typed;
                    return true;
                }
                return false;
            }

            public bool GetData<T>(string name, ref T destination) => false;

            public bool GetDataList<T>(int index, List<T> list)
            {
                if (!_inputs.TryGetValue(index, out var val) || val == null)
                    return false;

                if (val is IEnumerable<T> typedSeq)
                {
                    list.AddRange(typedSeq);
                    return list.Count > 0;
                }

                if (val is System.Collections.IEnumerable rawSeq)
                {
                    int added = 0;
                    foreach (var item in rawSeq)
                    {
                        if (item is T tItem)
                        {
                            list.Add(tItem);
                            added++;
                        }
                    }
                    return added > 0;
                }

                return false;
            }

            public bool GetDataList<T>(string name, List<T> list) => false;

            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo
            {
                tree = new GH_Structure<T>();
                return false;
            }

            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo
            {
                tree = new GH_Structure<T>();
                return false;
            }

            public bool SetData(int paramIndex, object? data)
            {
                Outputs[paramIndex] = data;
                return true;
            }

            public bool SetData(int paramIndex, object? data, int itemIndexOverride)
            {
                Outputs[paramIndex] = data;
                return true;
            }

            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) => true;
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;

            public bool SetDataTree(int paramIndex, Grasshopper.Kernel.Data.IGH_DataTree tree)
            {
                Outputs[paramIndex] = tree;
                return true;
            }

            public bool SetDataTree(int paramIndex, IGH_Structure tree)
            {
                Outputs[paramIndex] = tree;
                return true;
            }

            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
        }
    }
}
