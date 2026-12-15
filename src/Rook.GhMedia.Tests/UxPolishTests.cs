using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;
using Rook.GhMedia.Video;
using Xunit;

namespace Rook.GhMedia.Tests
{
    [CollectionDefinition("GrasshopperGlobalSettings", DisableParallelization = true)]
    public sealed class GrasshopperGlobalSettingsCollectionDefinition
    {
    }

    [Collection("GrasshopperGlobalSettings")]
    public class UxPolishGlobalSettingsTests
    {
        [Fact]
        public void RookNodeAttributes_CanvasFullNamesToggle_PreservesWidthAndUsesParameterFallbackForCamera()
        {
            bool original = CentralSettings.CanvasFullNames;
            try
            {
                CentralSettings.CanvasFullNames = false;

                var imgComp = new ImageGenerateComponent();
                imgComp.CreateAttributes();
                var imgAttrs = Assert.IsType<MediaComponentAttributes>(imgComp.Attributes);
                float initialW = imgComp.ExpandedCardWidth;
                imgAttrs.PerformLayout();
                Assert.Equal(initialW, imgComp.ExpandedCardWidth);

                CentralSettings.CanvasFullNames = true;
                imgAttrs.ExpireLayout();
                imgAttrs.PerformLayout();
                Assert.Equal(initialW, imgComp.ExpandedCardWidth);

                var legacyParam = new Param_Number { Name = "t", NickName = "t" };
                Assert.Equal("Parameter", RookPinPalette.ResolvePinLabel(RookPinPalette.CameraGuid, legacyParam, isInput: true, registeredIndex: 2, drawFullNames: true));
                Assert.Equal("Param", RookPinPalette.ResolvePinLabel(RookPinPalette.CameraGuid, legacyParam, isInput: true, registeredIndex: 2, drawFullNames: false));

                var customParam = new Param_Number { Name = "CustomParam", NickName = "MyT" };
                Assert.Equal("CustomParam", RookPinPalette.ResolvePinLabel(RookPinPalette.CameraGuid, customParam, isInput: true, registeredIndex: 2, drawFullNames: true));
                Assert.Equal("MyT", RookPinPalette.ResolvePinLabel(RookPinPalette.CameraGuid, customParam, isInput: true, registeredIndex: 2, drawFullNames: false));
            }
            finally
            {
                CentralSettings.CanvasFullNames = original;
            }
        }
    }

    public class UxPolishTests
    {
        private static GH_Component[] CreateAllActiveComponents() =>
            new GH_Component[]
            {
                new ViewportCaptureComponentV2(),
                new GeometricMaskComponentV2(),
                new LoadImageComponent(),
                new LoadVideoComponent(),
                new ImageGenerateComponent(),
                new VideoGenerateComponent(),
                new FrameExtractComponent(),
                new CompositeComponent(),
                new ContactSheetComponent(),
                new MediaPreviewComponent(),
                new CameraComponent(),
                new GetCameraComponent(),
            };

        [Fact]
        public void All12ActiveComponents_HaveExactRegisteredContracts_137Pins_AndAllVisualPermutations()
        {
            var expectedSchema = new Dictionary<Type, ((string Name, string TypeName)[] Inputs, (string Name, string TypeName)[] Outputs)>
            {
                [typeof(ViewportCaptureComponentV2)] = (
                    Inputs: new[]
                    {
                        ("View", "Param_String"),
                        ("DisplayMode", "Param_String"),
                        ("Width", "Param_Integer"),
                        ("Height", "Param_Integer"),
                        ("IncludeDepth", "Param_Boolean"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                        ("Camera", "CameraTokenParam"),
                        ("ExtraModes", "Param_String"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("Depth", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                        ("Passes", "ImageTokenParam"),
                    }),
                [typeof(GeometricMaskComponentV2)] = (
                    Inputs: new[]
                    {
                        ("Geometry", "Param_Geometry"),
                        ("Layers", "Param_String"),
                        ("ObjectIds", "Param_String"),
                        ("View", "Param_String"),
                        ("Width", "Param_Integer"),
                        ("Height", "Param_Integer"),
                        ("Dilate", "Param_Integer"),
                        ("Feather", "Param_Integer"),
                        ("Invert", "Param_Boolean"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                        ("Camera", "CameraTokenParam"),
                    },
                    Outputs: new[]
                    {
                        ("Mask", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(LoadImageComponent)] = (
                    Inputs: new[]
                    {
                        ("Source", "Param_String"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(LoadVideoComponent)] = (
                    Inputs: new[]
                    {
                        ("Source", "Param_String"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Video", "VideoTokenParam"),
                        ("DurationSec", "Param_Number"),
                        ("Fps", "Param_Number"),
                        ("Dimensions", "Param_String"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(ImageGenerateComponent)] = (
                    Inputs: new[]
                    {
                        ("Prompt", "Param_String"),
                        ("Model", "Param_String"),
                        ("Reference", "MediaTokenParam"),
                        ("Mask", "MediaTokenParam"),
                        ("AspectRatio", "Param_String"),
                        ("Resolution", "Param_String"),
                        ("Seed", "Param_Integer"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                        ("Transparent", "Param_Boolean"),
                        ("NumLayers", "Param_Integer"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Cost", "Param_String"),
                        ("Status", "Param_String"),
                        ("Layers", "ImageTokenParam"),
                    }),
                [typeof(VideoGenerateComponent)] = (
                    Inputs: new[]
                    {
                        ("Prompt", "Param_String"),
                        ("Model", "Param_String"),
                        ("StartFrame", "MediaTokenParam"),
                        ("EndFrame", "MediaTokenParam"),
                        ("Reference", "MediaTokenParam"),
                        ("Duration", "Param_Integer"),
                        ("AspectRatio", "Param_String"),
                        ("Resolution", "Param_String"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                        ("Mode", "Param_String"),
                        ("SourceVideo", "VideoTokenParam"),
                        ("VertexPeople", "Param_String"),
                    },
                    Outputs: new[]
                    {
                        ("Video", "VideoTokenParam"),
                        ("Poster", "ImageTokenParam"),
                        ("EndFrame", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(FrameExtractComponent)] = (
                    Inputs: new[]
                    {
                        ("Video", "VideoTokenParam"),
                        ("Position", "Param_Number"),
                        ("Mode", "Param_String"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("TimeSec", "Param_Number"),
                        ("FrameIndex", "Param_Integer"),
                        ("DurationSec", "Param_Number"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(CompositeComponent)] = (
                    Inputs: new[]
                    {
                        ("Base", "ImageTokenParam"),
                        ("Overlay", "ImageTokenParam"),
                        ("Mask", "ImageTokenParam"),
                        ("BlendMode", "Param_String"),
                        ("Opacity", "Param_Number"),
                        ("FitMode", "Param_String"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(ContactSheetComponent)] = (
                    Inputs: new[]
                    {
                        ("Images", "ImageTokenParam"),
                        ("Columns", "Param_Integer"),
                        ("Labels", "Param_String"),
                        ("Padding", "Param_Integer"),
                        ("CellWidth", "Param_Integer"),
                        ("Run", "Param_Boolean"),
                        ("Freeze", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Image", "ImageTokenParam"),
                        ("ArtifactId", "Param_String"),
                        ("Status", "Param_String"),
                    }),
                [typeof(MediaPreviewComponent)] = (
                    Inputs: new[]
                    {
                        ("Media", "MediaTokenParam"),
                    },
                    Outputs: new[]
                    {
                        ("Media", "MediaTokenParam"),
                        ("Path", "Param_String"),
                        ("Info", "Param_String"),
                    }),
                [typeof(CameraComponent)] = (
                    Inputs: new[]
                    {
                        ("Location", "Param_GenericObject"),
                        ("LookAt", "Param_GenericObject"),
                        ("Parameter", "Param_Number"),
                        ("LensMm", "Param_Number"),
                        ("Up", "Param_Vector"),
                        ("Roll", "Param_Number"),
                        ("Projection", "Param_String"),
                        ("ParallelWidth", "Param_Number"),
                        ("LiveDrive", "Param_Boolean"),
                        ("TargetView", "Param_String"),
                    },
                    Outputs: new[]
                    {
                        ("Camera", "CameraTokenParam"),
                        ("Frame", "Param_Plane"),
                        ("Eye", "Param_Point"),
                        ("Target", "Param_Point"),
                    }),
                [typeof(GetCameraComponent)] = (
                    Inputs: new[]
                    {
                        ("View", "Param_String"),
                        ("LiveTrack", "Param_Boolean"),
                    },
                    Outputs: new[]
                    {
                        ("Camera", "CameraTokenParam"),
                        ("Location", "Param_Point"),
                        ("LookAt", "Param_Point"),
                        ("LensMm", "Param_Number"),
                        ("Aspect", "Param_Number"),
                        ("Projection", "Param_String"),
                        ("Status", "Param_String"),
                    }),
            };

            var components = CreateAllActiveComponents();
            Assert.Equal(expectedSchema.Count, components.Length);
            int totalPins = 0;

            foreach (var comp in components)
            {
                comp.CreateAttributes();
                var spec = expectedSchema[comp.GetType()];
                Assert.Equal(spec.Inputs.Length, comp.Params.Input.Count);
                Assert.Equal(spec.Outputs.Length, comp.Params.Output.Count);

                for (int i = 0; i < spec.Inputs.Length; i++)
                {
                    var p = comp.Params.Input[i];
                    Assert.Equal(spec.Inputs[i].Name, p.Name);
                    Assert.Equal(spec.Inputs[i].TypeName, p.GetType().Name);
                    Assert.False(string.IsNullOrWhiteSpace(p.NickName), $"{comp.Name} has blank NickName on {p.Name}");
                    Assert.True(p.NickName.Length >= 2, $"{comp.Name} still has 1-char NickName '{p.NickName}' on {p.Name}");
                }

                for (int i = 0; i < spec.Outputs.Length; i++)
                {
                    var p = comp.Params.Output[i];
                    Assert.Equal(spec.Outputs[i].Name, p.Name);
                    Assert.Equal(spec.Outputs[i].TypeName, p.GetType().Name);
                    Assert.False(string.IsNullOrWhiteSpace(p.NickName), $"{comp.Name} has blank NickName on {p.Name}");
                    Assert.True(p.NickName.Length >= 2, $"{comp.Name} still has 1-char NickName '{p.NickName}' on {p.Name}");
                }

                totalPins += comp.Params.Input.Count + comp.Params.Output.Count;

                var inOrder = RookPinPalette.GetVisualInputOrder(comp.ComponentGuid, comp.Params.Input.Count);
                Assert.Equal(comp.Params.Input.Count, inOrder.Length);
                Assert.Equal(comp.Params.Input.Count, inOrder.Distinct().Count());
                Assert.All(inOrder, idx => Assert.InRange(idx, 0, comp.Params.Input.Count - 1));

                var outOrder = RookPinPalette.GetVisualOutputOrder(comp.ComponentGuid, comp.Params.Output.Count);
                Assert.Equal(comp.Params.Output.Count, outOrder.Length);
                Assert.Equal(comp.Params.Output.Count, outOrder.Distinct().Count());
                Assert.All(outOrder, idx => Assert.InRange(idx, 0, comp.Params.Output.Count - 1));

                bool hasCustomReorder = comp is ViewportCaptureComponentV2 or GeometricMaskComponentV2 or ImageGenerateComponent or VideoGenerateComponent;
                if (!hasCustomReorder)
                {
                    Assert.Equal(Enumerable.Range(0, comp.Params.Input.Count), inOrder);
                    Assert.Equal(Enumerable.Range(0, comp.Params.Output.Count), outOrder);
                }
            }

            Assert.Equal(137, totalPins);

            var cam = components.OfType<CameraComponent>().Single();
            Assert.Equal("Parameter", cam.Params.Input[2].Name);
            Assert.Equal("Param", cam.Params.Input[2].NickName);

            Assert.Equal(new[] { 0, 1, 2, 3, 4, 7, 8, 5, 6 }, RookPinPalette.GetVisualInputOrder(RookPinPalette.ViewportCaptureV2Guid, 9));
            Assert.Equal(new[] { 0, 1, 4, 2, 3 }, RookPinPalette.GetVisualOutputOrder(RookPinPalette.ViewportCaptureV2Guid, 5));
            Assert.Equal(new[] { 0, 1, 2, 3, 11, 4, 5, 6, 7, 8, 9, 10 }, RookPinPalette.GetVisualInputOrder(RookPinPalette.GeometricMaskV2Guid, 12));
            Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 9, 10, 7, 8 }, RookPinPalette.GetVisualInputOrder(RookPinPalette.ImageGenerateGuid, 11));
            Assert.Equal(new[] { 0, 4, 2, 1, 3 }, RookPinPalette.GetVisualOutputOrder(RookPinPalette.ImageGenerateGuid, 5));
            Assert.Equal(new[] { 0, 1, 10, 11, 2, 3, 4, 5, 6, 7, 12, 8, 9 }, RookPinPalette.GetVisualInputOrder(RookPinPalette.VideoGenerateGuid, 13));
        }

        [Fact]
        public void HistoricalAbbreviationFallback_UsesActualComponentInstances_AndHonorsCustomNickNames()
        {
            var byType = CreateAllActiveComponents().ToDictionary(c => c.GetType(), c => c);

            (Type CompType, bool IsInput, int Index, string Legacy, string ExpectedCanonical)[] cases =
            {
                (typeof(ViewportCaptureComponentV2), true, 0, "V", "View"),
                (typeof(ViewportCaptureComponentV2), true, 1, "DM", "Mode"),
                (typeof(ViewportCaptureComponentV2), true, 8, "EM", "Extra"),
                (typeof(GeometricMaskComponentV2), true, 2, "Ids", "ObjIds"),
                (typeof(GeometricMaskComponentV2), true, 6, "Dil", "Dilate"),
                (typeof(GeometricMaskComponentV2), true, 7, "Fth", "Feather"),
                (typeof(GeometricMaskComponentV2), true, 8, "Inv", "Invert"),
                (typeof(ImageGenerateComponent), false, 2, "$", "Cost"),
                (typeof(VideoGenerateComponent), false, 1, "Post", "Poster"),
                (typeof(LoadImageComponent), true, 0, "Src", "Source"),
                (typeof(LoadImageComponent), true, 1, "R", "Run"),
                (typeof(LoadVideoComponent), true, 0, "Src", "Source"),
                (typeof(FrameExtractComponent), false, 2, "Idx", "Frame"),
                (typeof(CompositeComponent), true, 0, "B", "Base"),
                (typeof(CompositeComponent), true, 1, "Ov", "Overlay"),
                (typeof(CompositeComponent), true, 4, "Op", "Opacity"),
                (typeof(ContactSheetComponent), true, 2, "Lbl", "Labels"),
                (typeof(ContactSheetComponent), false, 2, "S", "Status"),
                (typeof(CameraComponent), false, 3, "Tgt", "Target"),
                (typeof(GetCameraComponent), false, 4, "Asp", "Aspect"),
            };

            foreach (var c in cases)
            {
                var comp = byType[c.CompType];
                var realParam = c.IsInput ? comp.Params.Input[c.Index] : comp.Params.Output[c.Index];
                Assert.Equal(c.ExpectedCanonical, realParam.NickName);

                var restoredLegacy = new Param_GenericObject { Name = realParam.Name, NickName = c.Legacy };
                Assert.Equal(c.ExpectedCanonical, RookPinPalette.ResolvePinLabel(comp.ComponentGuid, restoredLegacy, c.IsInput, c.Index, drawFullNames: false));

                var userCustom = new Param_GenericObject { Name = realParam.Name, NickName = "UserAlias" };
                Assert.Equal("UserAlias", RookPinPalette.ResolvePinLabel(comp.ComponentGuid, userCustom, c.IsInput, c.Index, drawFullNames: false));
            }
        }

        [Fact]
        public void HistoricalPreUxArchives_AndUnfrozenTransparentGuard_PreserveSchemaWithZeroSpuriousPaidRuns()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_hist_img_{Guid.NewGuid():N}.json");
            try
            {
                var cache = new RecipeCacheStore(tempCache);
                var client = new RecordingMediaClient();

                // 1) Representative pre-UX serialized parameter+component archives across RookImage, RookVideo, RookView V2, RookMask V2
                GH_LooseChunk BuildLegacyArchiveChunk(
                    GH_Component blueprint,
                    MediaKind frozenKind,
                    Guid frozenId,
                    bool isFrozenButton,
                    string[] legacyInputNickNames,
                    string[] legacyOutputNickNames,
                    int principalInputIndex = -1,
                    string? persistedPrompt = null,
                    bool? persistedRun = null)
                {
                    blueprint.CreateAttributes();
                    for (int i = 0; i < legacyInputNickNames.Length && i < blueprint.Params.Input.Count; i++)
                        blueprint.Params.Input[i].NickName = legacyInputNickNames[i];
                    for (int i = 0; i < legacyOutputNickNames.Length && i < blueprint.Params.Output.Count; i++)
                        blueprint.Params.Output[i].NickName = legacyOutputNickNames[i];
                    if (principalInputIndex >= 0)
                        blueprint.PrincipalParameterIndex = principalInputIndex;
                    if (persistedPrompt != null && blueprint.Params.Input[0] is Param_String pStr)
                        pStr.SetPersistentData(persistedPrompt);
                    if (persistedRun.HasValue)
                    {
                        var runParam = blueprint.Params.Input.FirstOrDefault(p => p.Name == "Run") as Param_Boolean;
                        runParam?.SetPersistentData(persistedRun.Value);
                    }

                    var ch = new GH_LooseChunk("Object");
                    Assert.True(blueprint.Write(ch));
                    ch.RemoveItem("RookMedia_IsFrozenButton");
                    ch.RemoveItem("RookMedia_FrozenTokensJson");
                    ch.RemoveItem("RookMedia_CardW");
                    ch.RemoveItem("RookMedia_CardH");
                    ch.RemoveItem("RookMedia_IsCollapsed");
                    ch.SetBoolean("RookMedia_IsFrozenButton", isFrozenButton);
                    var tokJson = System.Text.Json.JsonSerializer.Serialize(new[]
                    {
                        new MediaToken(frozenKind, "old-hash", frozenId, Role: frozenKind == MediaKind.Video ? "video" : "image"),
                    });
                    ch.SetString("RookMedia_FrozenTokensJson", tokJson);
                    return ch;
                }

                var vidChunk = BuildLegacyArchiveChunk(
                    new VideoGenerateComponent(),
                    MediaKind.Video,
                    Guid.NewGuid(),
                    isFrozenButton: true,
                    new[] { "P", "M", "Start", "End", "Ref", "Dur", "Asp", "Res", "R", "F", "Mode", "Vid", "People" },
                    new[] { "V", "Post", "End", "Id", "S" },
                    principalInputIndex: 0);
                var reopenedVid = new VideoGenerateComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
                reopenedVid.CreateAttributes();
                Assert.True(reopenedVid.Read(vidChunk));
                Assert.True(reopenedVid.IsFrozenByButton);
                var vidReplayDa = new SimpleDataAccess(new Dictionary<int, object?>());
                reopenedVid.RunTestSolvePass(new[] { vidReplayDa });
                Assert.Equal(MediaKind.Video, Assert.IsType<VideoTokenGoo>(vidReplayDa.Outputs[0]).Value!.Kind);
                Assert.Equal(0, reopenedVid.PrincipalParameterIndex);
                Assert.False(reopenedVid.IsPreviewCollapsed);
                Assert.Equal(MediaComponentAttributes.DefaultCardWidth, reopenedVid.ExpandedCardWidth);
                Assert.Equal("Prompt", RookPinPalette.ResolvePinLabel(RookPinPalette.VideoGenerateGuid, reopenedVid.Params.Input[0], true, 0, drawFullNames: false));
                Assert.Equal("Run", RookPinPalette.ResolvePinLabel(RookPinPalette.VideoGenerateGuid, reopenedVid.Params.Input[8], true, 8, drawFullNames: false));
                Assert.Equal("Poster", RookPinPalette.ResolvePinLabel(RookPinPalette.VideoGenerateGuid, reopenedVid.Params.Output[1], false, 1, drawFullNames: false));

                var viewV2 = new ViewportCaptureComponentV2 { TestCacheStoreOverride = cache, TestUiDispatcherOverride = a => a() };
                viewV2.CreateAttributes();
                Assert.True(viewV2.Read(BuildLegacyArchiveChunk(
                    new ViewportCaptureComponentV2(),
                    MediaKind.Image,
                    Guid.NewGuid(),
                    isFrozenButton: false,
                    new[] { "V", "DM", "W", "H", "D", "R", "F", "Cam", "EM" },
                    new[] { "Img", "D", "Id", "S", "Pass" },
                    principalInputIndex: 2)));
                Assert.False(viewV2.IsFrozenByButton);
                Assert.Equal(9, viewV2.Params.Input.Count);
                Assert.Equal(5, viewV2.Params.Output.Count);
                Assert.Equal("View", RookPinPalette.ResolvePinLabel(RookPinPalette.ViewportCaptureV2Guid, viewV2.Params.Input[0], true, 0, drawFullNames: false));
                Assert.Equal("Extra", RookPinPalette.ResolvePinLabel(RookPinPalette.ViewportCaptureV2Guid, viewV2.Params.Input[8], true, 8, drawFullNames: false));

                var maskV2 = new GeometricMaskComponentV2 { TestCacheStoreOverride = cache, TestUiDispatcherOverride = a => a() };
                maskV2.CreateAttributes();
                Assert.True(maskV2.Read(BuildLegacyArchiveChunk(
                    new GeometricMaskComponentV2(),
                    MediaKind.Mask,
                    Guid.NewGuid(),
                    isFrozenButton: true,
                    new[] { "G", "L", "Ids", "V", "W", "H", "Dil", "Fth", "Inv", "R", "F", "Cam" },
                    new[] { "M", "Id", "S" })));
                Assert.True(maskV2.IsFrozenByButton);
                Assert.Equal(12, maskV2.Params.Input.Count);
                Assert.Equal(3, maskV2.Params.Output.Count);
                Assert.Equal("ObjIds", RookPinPalette.ResolvePinLabel(RookPinPalette.GeometricMaskV2Guid, maskV2.Params.Input[2], true, 2, drawFullNames: false));

                // 2) Unfrozen pre-UX ImageGenerateComponent with persisted prompt + legacy nicknames toggling Transparent (index 9) independently of Run (index 7)
                var reopenedImg = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                reopenedImg.CreateAttributes();
                Assert.True(reopenedImg.Read(BuildLegacyArchiveChunk(
                    new ImageGenerateComponent(),
                    MediaKind.Image,
                    Guid.NewGuid(),
                    isFrozenButton: false,
                    new[] { "P", "M", "Ref", "Mask", "Asp", "Res", "Seed", "R", "F", "Alpha", "Layers" },
                    new[] { "Img", "Id", "$", "S", "Layers" },
                    principalInputIndex: 0,
                    persistedPrompt: "legacy desert courtyard",
                    persistedRun: false)));
                Assert.False(reopenedImg.IsFrozen);
                Assert.Equal("Cost", RookPinPalette.ResolvePinLabel(RookPinPalette.ImageGenerateGuid, reopenedImg.Params.Output[2], false, 2, drawFullNames: false));

                reopenedImg.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "sunny courtyard",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                        [9] = false,
                    }),
                });
                Assert.Empty(client.StartedImageJobs);

                reopenedImg.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "sunny courtyard",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                        [9] = true,
                    }),
                });
                Assert.Empty(client.StartedImageJobs);

                // Positive control: explicit Run rising edge (index 7) triggers paid generation
                reopenedImg.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "sunny courtyard",
                        [1] = "nano-banana-3",
                        [7] = true,
                        [8] = false,
                        [9] = true,
                    }),
                });

                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (client.StartedImageJobs.Count == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(20);

                Assert.Single(client.StartedImageJobs);
                Assert.True(client.StartedImageJobs[0].Transparent);
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public void UnlockingComponentAfterRunToggleChangedWhileLocked_DoesNotFirePaidRunOnFirstUnlockedSolve()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_unlock_guard_{Guid.NewGuid():N}.json");
            try
            {
                var cache = new RecipeCacheStore(tempCache);
                var client = new RecordingMediaClient();

                foreach (bool testVideo in new[] { false, true })
                {
                    client.StartedImageJobs.Clear();
                    client.StartedVideoJobs.Clear();

                    MediaComponentBase comp = testVideo
                        ? new VideoGenerateComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() }
                        : new ImageGenerateComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
                    comp.CreateAttributes();

                    int runIdx = testVideo ? 8 : 7;
                    int freezeIdx = testVideo ? 9 : 8;

                    // 1) Initial unlocked solve with Run=false
                    comp.RunTestSolvePass(new[]
                    {
                        new SimpleDataAccess(new Dictionary<int, object?>
                        {
                            [0] = "mountain pavilion",
                            [1] = testVideo ? "fal-ai/veo3.1/fast" : "nano-banana-3",
                            [runIdx] = false,
                            [freezeIdx] = false,
                        }),
                    });

                    // 2) Lock component (Grasshopper skips SolveInstance while Locked)
                    comp.Locked = true;
                    // User flips external Run toggle to true while locked -> no SolveInstance runs!

                    // 3) Unlock component: first unlocked solve sees Run=true, must establish baseline (ZERO paid submissions!)
                    comp.Locked = false;
                    comp.RunTestSolvePass(new[]
                    {
                        new SimpleDataAccess(new Dictionary<int, object?>
                        {
                            [0] = "mountain pavilion",
                            [1] = testVideo ? "fal-ai/veo3.1/fast" : "nano-banana-3",
                            [runIdx] = true,
                            [freezeIdx] = false,
                        }),
                    });
                    Thread.Sleep(40);
                    Assert.Empty(client.StartedImageJobs);
                    Assert.Empty(client.StartedVideoJobs);

                    // 4) Low -> High AFTER unlock is an intentional new edge and DOES fire!
                    comp.RunTestSolvePass(new[]
                    {
                        new SimpleDataAccess(new Dictionary<int, object?>
                        {
                            [0] = "mountain pavilion",
                            [1] = testVideo ? "fal-ai/veo3.1/fast" : "nano-banana-3",
                            [runIdx] = false,
                            [freezeIdx] = false,
                        }),
                    });
                    comp.RunTestSolvePass(new[]
                    {
                        new SimpleDataAccess(new Dictionary<int, object?>
                        {
                            [0] = "mountain pavilion",
                            [1] = testVideo ? "fal-ai/veo3.1/fast" : "nano-banana-3",
                            [runIdx] = true,
                            [freezeIdx] = false,
                        }),
                    });

                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while ((testVideo ? client.StartedVideoJobs.Count : client.StartedImageJobs.Count) == 0 && DateTime.UtcNow < deadline)
                        Thread.Sleep(20);

                    if (testVideo)
                        Assert.Single(client.StartedVideoJobs);
                    else
                        Assert.Single(client.StartedImageJobs);
                }
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public void RookLinkedParamAttributes_StateTagsContent_OutputAndFractionalGrips_AndNegativeYDivider_WorkCleanly()
        {
            void AssertTags(Action<IGH_Param> configure, int expectedCount, string expectedTooltipSubstr)
            {
                var comp = new CompositeComponent();
                comp.CreateAttributes();
                var attrs = Assert.IsAssignableFrom<RookNodeAttributes>(comp.Attributes);
                configure(comp.Params.Input[0]);
                attrs.Pivot = new PointF(-120.4f, -260.6f); // True negative-Y divider + fractional pivot!
                attrs.PerformLayout();

                Assert.True(((MediaComponentAttributes)attrs).HasInputDividerForTest);
                float divY = Assert.IsType<float>(typeof(RookNodeAttributes).GetField("_inputDividerY", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(attrs));
                Assert.True(divY < 0f, $"Expected negative-Y divider, got {divY}");

                var pIn = comp.Params.Input[0];
                var linkedIn = Assert.IsType<RookLinkedParamAttributes>(pIn.Attributes);
                Assert.NotNull(linkedIn.LaidOutTagsForTest);
                Assert.Equal(expectedCount, linkedIn.LaidOutTagsForTest!.Count);

                var tagBox = linkedIn.LaidOutTagsForTest.BoundingBox;
                Assert.True(linkedIn.Bounds.Contains(tagBox), $"Tag box {tagBox} outside param Bounds {linkedIn.Bounds}");

                Assert.Equal((float)Math.Floor((linkedIn.Bounds.Top + linkedIn.Bounds.Bottom) * 0.5), linkedIn.InputGrip.Y);
                Assert.Equal(attrs.Bounds.Left, linkedIn.InputGrip.X);

                var linkedOut = Assert.IsType<RookLinkedParamAttributes>(comp.Params.Output[0].Attributes);
                Assert.Equal((float)Math.Floor((linkedOut.Bounds.Top + linkedOut.Bounds.Bottom) * 0.5), linkedOut.OutputGrip.Y);
                Assert.Equal(attrs.Bounds.Right, linkedOut.OutputGrip.X);

                float maxInputRight = comp.Params.Input.Max(ip => ip.Attributes!.Bounds.Right);
                float minOutputLeft = comp.Params.Output.Min(op => op.Attributes!.Bounds.Left);
                Assert.True(minOutputLeft - maxInputRight >= 28f);

                var tipPt = new PointF(tagBox.Left + tagBox.Width * 0.5f, tagBox.Top + tagBox.Height * 0.5f);
                Assert.True(linkedIn.LaidOutTagsForTest.IsTtipPoint(tipPt));
                var tipArgs = CreateTooltipArgs();
                linkedIn.SetupTooltip(tipPt, tipArgs);
                Assert.Contains(expectedTooltipSubstr, tipArgs.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);

                // Reparent dynamically to zoomed-out RookNodeAttributes (< 0.50f): SetupTooltip must NOT invoke tag tooltip
                var zoomedOutParent = new RookNodeAttributes(comp) { LastRenderedZoom = 0.40f };
                linkedIn.Parent = zoomedOutParent;
                Assert.Same(zoomedOutParent, linkedIn.Parent);
                var zoomedTip = CreateTooltipArgs();
                linkedIn.SetupTooltip(tipPt, zoomedTip);
                Assert.DoesNotContain(expectedTooltipSubstr, zoomedTip.Text ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            AssertTags(p => p.DataMapping = GH_DataMapping.Flatten, 1, "Flatten");
            AssertTags(p =>
            {
                p.DataMapping = GH_DataMapping.Graft;
                p.Reverse = true;
                p.Simplify = true;
            }, 3, "simplified");

            // IsPrincipal state tag test
            var view = new ViewportCaptureComponentV2();
            view.CreateAttributes();
            var vAttrs = Assert.IsAssignableFrom<RookNodeAttributes>(view.Attributes);
            view.PrincipalParameterIndex = 2;
            vAttrs.PerformLayout();
            var pLinked = Assert.IsType<RookLinkedParamAttributes>(view.Params.Input[2].Attributes);
            Assert.NotNull(pLinked.LaidOutTagsForTest);
            Assert.Contains(pLinked.LaidOutTagsForTest!, t => (t.Name ?? "").Contains("Principal", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task LockedUpstreamOrLockedDownstreamTarget_InPlanAndMidEstimate_BlocksPaidSubmissionsPreservingCancel()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_lock_cascade_{Guid.NewGuid():N}.json");
            try
            {
                var cache = new RecipeCacheStore(tempCache);
                var gateClient = new GatedEstimateMediaClient();
                var upstreamImg = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = gateClient,
                    TestUiDispatcherOverride = a => a(),
                };
                upstreamImg.CreateAttributes();
                var imgDa = new SimpleDataAccess(new Dictionary<int, object?>
                {
                    [0] = "brutalist facade",
                    [1] = "nano-banana-3",
                    [7] = false,
                    [8] = false,
                });
                upstreamImg.RunTestSolvePass(new[] { imgDa });
                var plannedImg = Assert.IsType<ImageTokenGoo>(imgDa.Outputs[0]).Value!;

                var downstreamVid = new VideoGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = gateClient,
                    TestUiDispatcherOverride = a => a(),
                };
                downstreamVid.CreateAttributes();
                downstreamVid.Params.Input[2].AddSource(upstreamImg.Params.Output[0]);
                downstreamVid.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "slow push in",
                        [1] = "fal-ai/veo3.1/fast",
                        [2] = new ImageTokenGoo(plannedImg),
                        [8] = false,
                        [9] = false,
                    }),
                });

                // Case A: Lock upstream Image before BuildPlan
                upstreamImg.Locked = true;
                Assert.Throws<InvalidOperationException>(() => UpstreamCascadePlanner.BuildPlan(downstreamVid));
                upstreamImg.Locked = false;

                // Case B: Build plan while unlocked, then lock UPSTREAM Image before ExecutePlanAsync
                var plan = UpstreamCascadePlanner.BuildPlan(downstreamVid);
                Assert.Equal(2, plan.Steps.Count);
                upstreamImg.Locked = true;
                await Assert.ThrowsAsync<OperationCanceledException>(() => UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null));
                Assert.Empty(gateClient.StartedImageJobs);
                upstreamImg.Locked = false;

                // Case C (P0 #2): Lock DOWNSTREAM Video before ExecutePlanAsync -> Image must NOT execute!
                var planC = UpstreamCascadePlanner.BuildPlan(downstreamVid);
                downstreamVid.Locked = true;
                await Assert.ThrowsAsync<OperationCanceledException>(() => UpstreamCascadePlanner.ExecutePlanAsync(planC, confirmBatch: null));
                Assert.Empty(gateClient.StartedImageJobs);
                Assert.Empty(gateClient.StartedVideoJobs);
                downstreamVid.Locked = false;

                // Case D (P0 #2): Lock DOWNSTREAM Video while UPSTREAM Image is mid-EstimateImageAsync -> must throw BEFORE StartImageJobAsync!
                gateClient.HoldEstimate = true;
                var planD = UpstreamCascadePlanner.BuildPlan(downstreamVid);
                var execTask = UpstreamCascadePlanner.ExecutePlanAsync(planD, confirmBatch: null);
                await gateClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));
                downstreamVid.Locked = true;
                gateClient.ReleaseEstimate();
                await Assert.ThrowsAsync<OperationCanceledException>(() => execTask);
                Assert.Empty(gateClient.StartedImageJobs);
                Assert.Empty(gateClient.StartedVideoJobs);
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public void CancelledScrubbingAtNonAlignedPlayhead_ZoomOutDropAndAttributeRecreation_RestorePreDragFrameCleanly()
        {
            var imgPreDrag = Path.Combine(Path.GetTempPath(), $"rook_fe_predrag_{Guid.NewGuid():N}.png");
            try
            {
                using (var bmp = new Bitmap(17, 17)) bmp.Save(imgPreDrag, System.Drawing.Imaging.ImageFormat.Png);

                var comp = new FrameExtractComponent
                {
                    TestUiDispatcherOverride = a => a(),
                };
                comp.CreateAttributes();
                var attrs = Assert.IsType<FrameExtractAttributes>(comp.Attributes);
                attrs.PerformLayout();

                // Seed pre-drag exact preview frame (Width=17) at non-filmstrip-aligned position 0.50!
                comp.RuntimeState.SetImmediatePreviewBitmapForUiThread(new Bitmap(17, 17), "exact_preview_0.50");
                var filmField = typeof(FrameExtractComponent).GetField("_filmstripBitmaps", BindingFlags.Instance | BindingFlags.NonPublic);
                var filmArr = (Bitmap?[])filmField!.GetValue(comp)!;
                filmArr[4] = new Bitmap(8, 8); // 4/7 ~= 0.5714 (must NOT be restored in place of 17px pre-drag bitmap!)
                filmArr[6] = new Bitmap(12, 12);

                typeof(FrameExtractComponent).GetField("_interactivePlayheadT", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(comp, 0.50);

                // Start scrub at 0.50 -> drag to 6/7 (swaps to 12px) -> zoom out below 0.35f during drag OR cancel -> exact 17px bitmap restored at 0.50!
                attrs.StartScrubForTest(6.0 / 7.0);
                Assert.Equal(12, comp.RuntimeState.GetThumbnailForUiThread()!.Width);

                attrs.LastRenderedZoom = 0.25f;
                attrs.RespondToMouseMove(null!, new GH_CanvasMouseEvent(new Point(10, 10), new PointF(10, 10), System.Windows.Forms.MouseButtons.Left));
                Assert.False(attrs.IsScrubbing);
                Assert.Equal(0.50, comp.InteractivePlayheadT, 3);
                Assert.Equal(17, comp.RuntimeState.GetThumbnailForUiThread()!.Width);
                Assert.Equal("exact_preview_0.50", comp.RuntimeState.DisplayedBitmapIdentity);

                // Recreating attributes mid-drag also cancels old capture & restores exact frame cleanly
                attrs.LastRenderedZoom = 1.0f;
                attrs.StartScrubForTest(6.0 / 7.0);
                Assert.Equal(12, comp.RuntimeState.GetThumbnailForUiThread()!.Width);
                comp.CreateAttributes();
                Assert.Equal(0.50, comp.InteractivePlayheadT, 3);
                Assert.Equal(17, comp.RuntimeState.GetThumbnailForUiThread()!.Width);

                // Locked component blocks new Run but allows canceling an active job
                var lockedComp = new ImageGenerateComponent { TestUiDispatcherOverride = a => a() };
                lockedComp.CreateAttributes();
                lockedComp.Locked = true;
                Assert.True(lockedComp.IsLocked);
                lockedComp.RuntimeState.Phase = MediaNodePhase.Idle;
                lockedComp.OnRunOrCancelClicked();
                Assert.Equal(MediaNodePhase.Idle, lockedComp.RuntimeState.Phase);
            }
            finally
            {
                try { File.Delete(imgPreDrag); } catch { }
            }
        }

        [Fact]
        public void MediaCardLayoutUndoAction_FrameExtractPlayhead_SerializationAndCameraAttributes_WorkCleanly()
        {
            var preview = new MediaPreviewComponent();
            preview.CreateAttributes();
            var prevAttrs = Assert.IsType<MediaComponentAttributes>(preview.Attributes);
            prevAttrs.PerformLayout();
            Assert.Equal(280f, preview.ExpandedCardWidth);
            Assert.Equal(240f, preview.ExpandedCardHeight);
            Assert.False(prevAttrs.ResizeGripRect.IsEmpty);

            MediaCardLayoutUndoAction? recorded = null;
            preview.TestOnLayoutUndoRecorded = a => recorded = a;
            preview.CommitLayoutChange("Resize Preview", 280f, 240f, false, 360f, 310f, true);

            Assert.NotNull(recorded);
            Assert.False(recorded!.ExpiresSolution);
            Assert.True(recorded.ExpiresDisplay);

            preview.CreateAttributes();
            Assert.Equal(360f, preview.ExpandedCardWidth);
            Assert.Equal(310f, preview.ExpandedCardHeight);
            Assert.True(preview.IsPreviewCollapsed);

            var undoChunk = new GH_LooseChunk("UndoTest");
            Assert.True(recorded.Write(undoChunk));
            var rehydratedUndo = new MediaCardLayoutUndoAction();
            Assert.True(rehydratedUndo.Read(undoChunk));

            int undoSolveCount = 0;
            preview.TestExpireSolutionHook = () => undoSolveCount++;

            rehydratedUndo.ApplyUndoToComponentForTest(preview);
            Assert.Equal(280f, preview.ExpandedCardWidth);
            Assert.Equal(240f, preview.ExpandedCardHeight);
            Assert.False(preview.IsPreviewCollapsed);
            Assert.Equal(0, undoSolveCount);

            rehydratedUndo.ApplyRedoToComponentForTest(preview);
            Assert.Equal(360f, preview.ExpandedCardWidth);
            Assert.Equal(310f, preview.ExpandedCardHeight);
            Assert.True(preview.IsPreviewCollapsed);
            Assert.Equal(0, undoSolveCount);

            // Interrupted resize + MouseUp at < 0.35f zoom cancels cleanly without mutating card size or recording undo
            preview.ApplyLayoutStateWithoutUndo(280f, 240f, false);
            preview.CreateAttributes();
            var resizeAttrs = Assert.IsType<MediaComponentAttributes>(preview.Attributes);
            resizeAttrs.PerformLayout();
            resizeAttrs.LastRenderedZoom = 1.0f;
            var gripCenter = new PointF(
                resizeAttrs.ResizeGripRect.Left + resizeAttrs.ResizeGripRect.Width * 0.5f,
                resizeAttrs.ResizeGripRect.Top + resizeAttrs.ResizeGripRect.Height * 0.5f);
            Assert.Equal(
                GH_ObjectResponse.Capture,
                resizeAttrs.RespondToMouseDown(null!, new GH_CanvasMouseEvent(Point.Round(gripCenter), gripCenter, System.Windows.Forms.MouseButtons.Left, 0, 1)));
            Assert.True(resizeAttrs.IsResizingForTest);
            resizeAttrs.RespondToMouseMove(null!, new GH_CanvasMouseEvent(
                new Point((int)gripCenter.X + 70, (int)gripCenter.Y + 60),
                new PointF(gripCenter.X + 70f, gripCenter.Y + 60f),
                System.Windows.Forms.MouseButtons.Left, 0, 0));
            Assert.True(preview.ExpandedCardWidth > 280f);

            int undoCountBeforeCancel = 0;
            preview.TestOnLayoutUndoRecorded = _ => undoCountBeforeCancel++;
            resizeAttrs.LastRenderedZoom = 0.25f;
            Assert.Equal(
                GH_ObjectResponse.Release,
                resizeAttrs.RespondToMouseUp(null!, new GH_CanvasMouseEvent(
                    new Point((int)gripCenter.X + 70, (int)gripCenter.Y + 60),
                    new PointF(gripCenter.X + 70f, gripCenter.Y + 60f),
                    System.Windows.Forms.MouseButtons.Left, 0, 1)));
            Assert.False(resizeAttrs.IsResizingForTest);
            Assert.Equal(280f, preview.ExpandedCardWidth);
            Assert.Equal(240f, preview.ExpandedCardHeight);
            Assert.Equal(0, undoCountBeforeCancel);

            // FrameExtract Write/Read preserves InteractivePlayheadT + card dims + collapsed state
            var fe = new FrameExtractComponent();
            fe.CreateAttributes();
            fe.ExpandedCardWidth = 310f;
            fe.ExpandedCardHeight = 225f;
            fe.IsPreviewCollapsed = true;
            typeof(FrameExtractComponent).GetField("_interactivePlayheadT", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fe, 0.375);

            var feChunk = new GH_LooseChunk("FeRoundTrip");
            Assert.True(fe.Write(feChunk));
            var feReopened = new FrameExtractComponent();
            feReopened.CreateAttributes();
            Assert.True(feReopened.Read(feChunk));
            Assert.Equal(310f, feReopened.ExpandedCardWidth);
            Assert.Equal(225f, feReopened.ExpandedCardHeight);
            Assert.True(feReopened.IsPreviewCollapsed);
            Assert.Equal(0.375, feReopened.InteractivePlayheadT, 4);

            // Cameras use RookNodeAttributes and do NOT emit RookMedia_* layout keys
            var cam = new CameraComponent();
            cam.CreateAttributes();
            Assert.IsType<RookNodeAttributes>(cam.Attributes);
            var camChunk = new GH_LooseChunk("CameraChunk");
            Assert.True(cam.Write(camChunk));
            Assert.False(camChunk.ItemExists("RookMedia_CardW"));
            Assert.False(camChunk.ItemExists("RookMedia_IsCollapsed"));
        }

        [Fact]
        public async Task DeterministicThumbnailRaces_AtoBtoA_ErrorClear_EndFrame_MissingLayer_AndSameArtifactRoles_WorkCleanly()
        {
            var imgA = Path.Combine(Path.GetTempPath(), $"rook_pageA_{Guid.NewGuid():N}.png");
            var imgB = Path.Combine(Path.GetTempPath(), $"rook_pageB_{Guid.NewGuid():N}.png");
            var imgEnd = Path.Combine(Path.GetTempPath(), $"rook_pageEnd_{Guid.NewGuid():N}.png");
            var imgLayer0 = Path.Combine(Path.GetTempPath(), $"rook_layer0_{Guid.NewGuid():N}.png");
            var imgLayer1 = Path.Combine(Path.GetTempPath(), $"rook_layer1_{Guid.NewGuid():N}.png");
            try
            {
                using (var bA = new Bitmap(10, 10)) bA.Save(imgA, System.Drawing.Imaging.ImageFormat.Png);
                using (var bB = new Bitmap(22, 22)) bB.Save(imgB, System.Drawing.Imaging.ImageFormat.Png);
                using (var bE = new Bitmap(14, 14)) bE.Save(imgEnd, System.Drawing.Imaging.ImageFormat.Png);
                using (var bL0 = new Bitmap(16, 16)) bL0.Save(imgLayer0, System.Drawing.Imaging.ImageFormat.Png);
                using (var bL1 = new Bitmap(26, 26)) bL1.Save(imgLayer1, System.Drawing.Imaging.ImageFormat.Png);

                var artImage = Guid.NewGuid();
                var artVideo = Guid.NewGuid();
                var artError = Guid.NewGuid();
                var artMissingLayer = Guid.NewGuid();
                var artMultiLayer = Guid.NewGuid();

                var client = new DeterministicRoleArtifactClient(new Dictionary<Guid, ArtifactEnvelopeDto>
                {
                    [artImage] = new ArtifactEnvelopeDto(artImage, "image", imgA, new Dictionary<string, string> { ["image"] = imgA }, Array.Empty<Guid>(), new Dictionary<string, string?>()),
                    [artVideo] = new ArtifactEnvelopeDto(artVideo, "video", imgA, new Dictionary<string, string> { ["poster"] = imgB, ["end_frame"] = imgEnd }, Array.Empty<Guid>(), new Dictionary<string, string?>()),
                    [artMissingLayer] = new ArtifactEnvelopeDto(artMissingLayer, "image", imgA, new Dictionary<string, string> { ["image"] = imgA }, Array.Empty<Guid>(), new Dictionary<string, string?>()),
                    [artMultiLayer] = new ArtifactEnvelopeDto(artMultiLayer, "image", imgA, new Dictionary<string, string> { ["layer_0"] = imgLayer0, ["layer_1"] = imgLayer1 }, Array.Empty<Guid>(), new Dictionary<string, string?>()),
                });
                client.FailingArtifactIds.Add(artError);

                var thumbChannel = Channel.CreateUnbounded<(MediaToken? Token, bool Applied)>();
                Task<(MediaToken? Token, bool Applied)> WaitForNextThumbnailFinishAsync()
                    => thumbChannel.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

                var preview = new MediaPreviewComponent
                {
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                    TestOnThumbnailLoadFinished = (tok, applied) => thumbChannel.Writer.TryWrite((tok, applied)),
                };
                preview.CreateAttributes();

                var tokA = new MediaToken(MediaKind.Image, "hA", artImage, Role: "image", ModelId: "nano", EstimatedCostUsd: 0.04m);
                var tokB = new MediaToken(MediaKind.Video, "hB", artVideo, Role: "poster", ModelId: "veo", EstimatedCostUsd: 0.50m);
                var tokEnd = new MediaToken(MediaKind.Image, "hEnd", artVideo, Role: "end_frame", ModelId: "veo");
                var tokMissingLayer = new MediaToken(MediaKind.Image, "hL1", artMissingLayer, Role: "layer_1", ModelId: "nano");
                var tokErr = new MediaToken(MediaKind.Image, "hErr", artError, Role: "image", ModelId: "nano");
                var tokL0 = new MediaToken(MediaKind.Image, "hLayer0", artMultiLayer, Role: "layer_0", ModelId: "nano");
                var tokL1 = new MediaToken(MediaKind.Image, "hLayer1", artMultiLayer, Role: "layer_1", ModelId: "nano");

                // 1) Reversed out-of-order completion: A starts (seq 1) and holds -> B starts (seq 2) and completes -> release A -> verify A's callback reports applied=false and B stays!
                client.HoldNextCalls(artImage, count: 1);
                preview.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = new IGH_Goo[] { new MediaTokenGoo(tokA), new MediaTokenGoo(tokB), new MediaTokenGoo(tokEnd), new MediaTokenGoo(tokMissingLayer), new MediaTokenGoo(tokErr) },
                    }),
                });
                await client.WaitForCallStartedAsync(artImage, 1);

                preview.RuntimeState.StepPage(1); // page 1 = tokB (poster 22x22)
                preview.OnPageChanged(preview.RuntimeState.CurrentPageIndex);
                var finB = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokB, finB.Token);
                Assert.True(finB.Applied);
                Assert.Equal(22, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                client.ReleaseCall(artImage, 1);
                var finAStale = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokA, finAStale.Token);
                Assert.False(finAStale.Applied);
                Assert.Equal(22, preview.RuntimeState.GetThumbnailForUiThread()!.Width);
                Assert.Equal("veo", preview.RuntimeState.ModelBadge);
                Assert.Equal(0.50m, preview.RuntimeState.EstimatedCostUsd);

                // 2) Switch to end_frame -> exact 14x14 role bitmap loaded
                preview.RuntimeState.StepPage(1); // page 2 = tokEnd
                preview.OnPageChanged(preview.RuntimeState.CurrentPageIndex);
                var finEnd = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokEnd, finEnd.Token);
                Assert.True(finEnd.Applied);
                Assert.Equal(14, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                // 3) Explicitly missing layer_1 role -> callback finishes and bitmap remains NULL (never falls back to env.FilePath imgA!)
                preview.RuntimeState.StepPage(1); // page 3 = tokMissingLayer
                preview.OnPageChanged(preview.RuntimeState.CurrentPageIndex);
                var finMissing = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokMissingLayer, finMissing.Token);
                Assert.True(finMissing.Applied);
                Assert.Null(preview.RuntimeState.GetThumbnailForUiThread());

                // 4) True A -> B -> A race: start ON materialized A (10x10), switch to held B, switch back to A, then release B -> final bitmap MUST be A (10x10)!
                preview.RuntimeState.SetOutputTokens(new[] { tokA, tokB, tokErr }, 0);
                preview.OnPageChanged(0);
                var finAStart = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokA, finAStart.Token);
                Assert.True(finAStart.Applied);
                Assert.Equal(10, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                int heldVideoSeq = client.HoldNextCall(artVideo);
                preview.RuntimeState.SetOutputTokens(new[] { tokA, tokB, tokErr }, 1);
                preview.OnPageChanged(1); // B started and held
                await client.WaitForCallStartedAsync(artVideo, heldVideoSeq);

                preview.RuntimeState.SetOutputTokens(new[] { tokA, tokB, tokErr }, 0);
                preview.OnPageChanged(0); // Switch back to A -> A completes cleanly
                var finABack = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokA, finABack.Token);
                Assert.True(finABack.Applied);
                Assert.Equal(10, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                client.ReleaseCall(artVideo, heldVideoSeq);
                var finBLate = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokB, finBLate.Token);
                Assert.False(finBLate.Applied);
                Assert.Equal(10, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                // 5) Simultaneous overlapping requests for the SAME artifactId with DIFFERENT roles ("layer_0" vs "layer_1")!
                int l0Seq = client.HoldNextCall(artMultiLayer);
                preview.RuntimeState.SetOutputTokens(new[] { tokL0, tokL1 }, 0);
                preview.OnPageChanged(0); // layer_0 (16x16) held at call l0Seq
                await client.WaitForCallStartedAsync(artMultiLayer, l0Seq);

                preview.RuntimeState.SetOutputTokens(new[] { tokL0, tokL1 }, 1);
                preview.OnPageChanged(1); // layer_1 (26x26) unheld -> completes immediately!
                var finL1 = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokL1, finL1.Token);
                Assert.True(finL1.Applied);
                Assert.Equal(26, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                client.ReleaseCall(artMultiLayer, l0Seq); // layer_0 finishes late -> rejected!
                var finL0Late = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokL0, finL0Late.Token);
                Assert.False(finL0Late.Applied);
                Assert.Equal(26, preview.RuntimeState.GetThumbnailForUiThread()!.Width);

                // 6) Lookup error on active selection clears previous bitmap via completion callback
                preview.RuntimeState.SetOutputTokens(new[] { tokA, tokB, tokErr }, 2);
                preview.OnPageChanged(2);
                var finErr = await WaitForNextThumbnailFinishAsync();
                Assert.Same(tokErr, finErr.Token);
                Assert.True(finErr.Applied);
                Assert.Null(preview.RuntimeState.GetThumbnailForUiThread());
            }
            finally
            {
                try { File.Delete(imgA); } catch { }
                try { File.Delete(imgB); } catch { }
                try { File.Delete(imgEnd); } catch { }
                try { File.Delete(imgLayer0); } catch { }
                try { File.Delete(imgLayer1); } catch { }
            }
        }

        [Fact]
        public async Task LateImageEstimate_StatusStripExactFit_AndOffscreenLodRender_WorkCleanly()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_late_est_{Guid.NewGuid():N}.json");
            try
            {
                // 1) P1 #8: Late Image estimate for old prompt A does NOT publish onto edited prompt B's Status/EstimatedCostUsd
                var estClient = new GatedEstimateMediaClient { HoldPrompt = "prompt A" };
                var imgComp = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = new RecipeCacheStore(tempCache),
                    TestMediaClientOverride = estClient,
                    TestUiDispatcherOverride = a => a(),
                };
                imgComp.CreateAttributes();
                imgComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "prompt A",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                    }),
                });
                await estClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

                // User edits prompt to B (whose own estimate is unsupported/unavailable) before A's estimate returns
                estClient.UnsupportedPrompts.Add("prompt B");
                imgComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "prompt B",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                    }),
                });
                Assert.Null(imgComp.RuntimeState.EstimatedCostUsd);
                estClient.ReleaseEstimate();
                await estClient.WaitForHeldEstimateFinishedAsync();
                await Task.Delay(30);
                Assert.Null(imgComp.RuntimeState.EstimatedCostUsd);

                // 2a) P1 #6: Wide 48-char ShortError wraps cleanly on a narrow card without truncation
                var vidComp = new VideoGenerateComponent { TestUiDispatcherOverride = a => a() };
                vidComp.CreateAttributes();
                var attrs = Assert.IsType<MediaComponentAttributes>(vidComp.Attributes);
                vidComp.ExpandedCardWidth = MediaComponentAttributes.MinCardWidth;
                vidComp.RuntimeState.Phase = MediaNodePhase.Stale;
                vidComp.RuntimeState.StatusText = new string('W', 45) + "..."; // Wide 48-char ShortError
                vidComp.RuntimeState.ModelBadge = "veo";
                vidComp.RuntimeState.EstimatedCostUsd = 1.250m;
                attrs.ExpireLayout();
                attrs.PerformLayout();

                Assert.Equal(2, attrs.StatusStripRowCount);
                Assert.True(attrs.StatusStripFirstRowWraps);
                Assert.True(attrs.StatusStripRect.Height >= 46f);

                // 2b) P1 #6: Long real model identifier + price widens minimum card width cleanly so price stays unclipped against measured font metrics
                const string longModel = "google/gemini-omni-flash/v1.2 + AI Studio + Vertex n/a";
                vidComp.RuntimeState.Phase = MediaNodePhase.Cached;
                vidComp.RuntimeState.StatusText = "Complete";
                vidComp.RuntimeState.ModelBadge = longModel;
                vidComp.RuntimeState.EstimatedCostUsd = 1.250m;
                vidComp.NotifyStatusStripStateChanged();
                attrs.PerformLayout();

                using var measureBmp = new Bitmap(16, 16);
                using var measureG = Graphics.FromImage(measureBmp);
                using var statusFont = new Font("Segoe UI", 7.1f, FontStyle.Regular);
                using var typographicFmt = new StringFormat(StringFormat.GenericTypographic);
                string badgeWithPrice = $"{longModel} · Est ~$1.25";
                float measuredBadgeWidth = measureG.MeasureString(badgeWithPrice, statusFont, 2000, typographicFmt).Width;
                float availableStatusTextWidth = attrs.StatusStripRect.Width - 25f;
                Assert.True(
                    availableStatusTextWidth >= measuredBadgeWidth,
                    $"Status strip text width ({availableStatusTextWidth:F1}) must fit measured badge+price width ({measuredBadgeWidth:F1}).");

                // 3a) P2 #10: Reused-list 0 -> 1 -> 2 -> 1 pager invalidation dispatches layout updates cleanly & toggles rendered pager UI
                int pagerUiInvalidations = 0;
                vidComp.TestUiDispatcherOverride = act => { pagerUiInvalidations++; act(); };
                vidComp.ExpandedCardWidth = 300f;
                vidComp.ExpandedCardHeight = 220f;
                attrs.Pivot = new PointF(140f, 140f);

                byte[] SamplePagerArea(float width, float height)
                {
                    attrs.PerformLayout();
                    using var bmp = new Bitmap(700, 700);
                    using var gPager = Graphics.FromImage(bmp);
                    gPager.Clear(Color.FromArgb(255, 240, 240, 240));
                    attrs.RenderForTest(gPager, 1.0f);
                    var pr = attrs.PrevPageRect;
                    var nr = attrs.NextPageRect;
                    var list = new List<byte>();
                    for (int x = (int)pr.Left; x <= (int)nr.Right; x += 3)
                    {
                        for (int y = (int)pr.Top + 2; y < (int)pr.Bottom - 2; y += 2)
                        {
                            var px = bmp.GetPixel(x, y);
                            list.Add(px.R);
                            list.Add(px.G);
                            list.Add(px.B);
                        }
                    }
                    return list.ToArray();
                }

                var reusableTokens = new List<MediaToken>();
                var p0 = new MediaToken(MediaKind.Video, "hP0", Guid.NewGuid(), ModelId: "veo");
                var p1 = new MediaToken(MediaKind.Video, "hP1", Guid.NewGuid(), ModelId: "veo");

                var lastHadPagerField = typeof(MediaComponentBase).GetField("_lastHadPager", BindingFlags.Instance | BindingFlags.NonPublic)!;

                vidComp.RuntimeState.SetOutputTokens(reusableTokens, 0); // 0 items
                vidComp.NotifyStatusStripStateChanged();
                Assert.False((bool)lastHadPagerField.GetValue(vidComp)!);
                var pager0 = SamplePagerArea(vidComp.ExpandedCardWidth, vidComp.ExpandedCardHeight);

                reusableTokens.Add(p0); // 0 -> 1 item
                vidComp.RuntimeState.SetOutputTokens(reusableTokens, 0);
                vidComp.NotifyStatusStripStateChanged();
                Assert.False((bool)lastHadPagerField.GetValue(vidComp)!);
                var pager1 = SamplePagerArea(vidComp.ExpandedCardWidth, vidComp.ExpandedCardHeight);
                Assert.True(pager0.SequenceEqual(pager1));

                int before2 = pagerUiInvalidations;
                reusableTokens.Add(p1); // 1 -> 2 items -> HasPager flips false -> true
                vidComp.RuntimeState.SetOutputTokens(reusableTokens, 0);
                vidComp.NotifyStatusStripStateChanged();
                Assert.True(pagerUiInvalidations > before2, "1 -> 2 transition must invalidate status/footer layout even when selected item index 0 is unchanged.");
                Assert.True((bool)lastHadPagerField.GetValue(vidComp)!);
                var pager2 = SamplePagerArea(vidComp.ExpandedCardWidth, vidComp.ExpandedCardHeight);
                Assert.False(pager1.SequenceEqual(pager2), "2-item card must render pager controls.");

                int before1Again = pagerUiInvalidations;
                reusableTokens.RemoveAt(1); // 2 -> 1 -> HasPager flips true -> false
                vidComp.RuntimeState.SetOutputTokens(reusableTokens, 0);
                vidComp.NotifyStatusStripStateChanged();
                Assert.True(pagerUiInvalidations > before1Again, "2 -> 1 transition must invalidate status/footer layout even when remaining item p0 is identical.");
                Assert.False((bool)lastHadPagerField.GetValue(vidComp)!);
                var pager1After = SamplePagerArea(vidComp.ExpandedCardWidth, vidComp.ExpandedCardHeight);
                Assert.True(pager1.SequenceEqual(pager1After), "1-item card after 2 -> 1 transition must hide pager controls again.");

                // 3a-bis) P2 #5: 3-digit 999/999 pager width fits cleanly in both expanded and collapsed cards without clipping or button overlap
                var page999Tokens = Enumerable.Range(0, 999)
                    .Select(idx => new MediaToken(MediaKind.Video, $"hP{idx}", Guid.NewGuid(), ModelId: "veo"))
                    .ToList();
                vidComp.RuntimeState.SetOutputTokens(page999Tokens, 998);
                vidComp.NotifyStatusStripStateChanged();

                using var pageFont = new Font("Segoe UI", 6.8f, FontStyle.Regular);
                float measured999Width = measureG.MeasureString("999/999", pageFont, 2000, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center }).Width;

                vidComp.ApplyLayoutStateWithoutUndo(MediaComponentAttributes.MinCardWidth, 220f, isCollapsed: false);
                attrs.ExpireLayout();
                attrs.PerformLayout();
                float expandedPagerLabelW = attrs.NextPageRect.Left - attrs.PrevPageRect.Right;
                Assert.True(expandedPagerLabelW >= measured999Width, $"Expanded pager label width ({expandedPagerLabelW:F2}) must fit '999/999' ({measured999Width:F2}).");
                Assert.False(attrs.PrevPageRect.IntersectsWith(attrs.FreezeBtnRect));

                vidComp.ApplyLayoutStateWithoutUndo(MediaComponentAttributes.MinCardWidth, 220f, isCollapsed: true);
                attrs.ExpireLayout();
                attrs.PerformLayout();
                float collapsedPagerLabelW = attrs.NextPageRect.Left - attrs.PrevPageRect.Right;
                Assert.True(collapsedPagerLabelW >= measured999Width, $"Collapsed pager label width ({collapsedPagerLabelW:F2}) must fit '999/999' ({measured999Width:F2}).");
                Assert.False(attrs.PrevPageRect.IntersectsWith(attrs.FreezeBtnRect));
                vidComp.ApplyLayoutStateWithoutUndo(300f, 220f, isCollapsed: false);

                // 3b) P2 #13 & P2 #14: LOD levels render visually distinct pixels + cleanly reset Graphics transform/clip across all 5 states
                vidComp.ExpandedCardWidth = 300f;
                vidComp.ExpandedCardHeight = 220f;
                vidComp.Locked = false;
                vidComp.ClearRuntimeMessages();
                vidComp.RuntimeState.Phase = MediaNodePhase.Cached;
                attrs.Pivot = new PointF(140f, 140f);
                attrs.ExpireLayout();
                attrs.PerformLayout();

                byte[] RenderCardSignature(float zoom)
                {
                    using var bmp = new Bitmap(700, 700);
                    using var gLod = Graphics.FromImage(bmp);
                    gLod.Clear(Color.FromArgb(255, 240, 240, 240));
                    attrs.RenderForTest(gLod, zoom);

                    // Sample across header bar and input pin label strip to distinguish LOD <0.35, 0.35-0.50, >=0.50
                    var bytes = new List<byte>();
                    var hdr = attrs.HeaderRect;
                    for (int x = (int)hdr.X + 35; x < (int)hdr.Right - 30; x += 6)
                    {
                        for (int y = (int)hdr.Y + 4; y < (int)hdr.Bottom - 4; y += 3)
                        {
                            var px = bmp.GetPixel(x, y);
                            bytes.Add(px.R);
                            bytes.Add(px.G);
                            bytes.Add(px.B);
                        }
                    }
                    int pinAreaX = (int)attrs.Bounds.Left + 24;
                    int pinAreaBottom = (int)(attrs.HeaderRect.Bottom + 90f);
                    for (int y = (int)attrs.HeaderRect.Bottom + 8; y < pinAreaBottom; y += 4)
                    {
                        var px = bmp.GetPixel(pinAreaX, y);
                        bytes.Add(px.R);
                        bytes.Add(px.G);
                        bytes.Add(px.B);
                    }
                    return bytes.ToArray();
                }

                var sigLow = RenderCardSignature(0.25f);  // < 0.35 simplified (no title, no chevron, no pins)
                var sigMid = RenderCardSignature(0.40f);  // 0.35..0.50 (header title, no pin labels)
                var sigHigh = RenderCardSignature(0.80f); // >= 0.50 (full detail with pin labels)
                Assert.False(sigLow.SequenceEqual(sigMid), "0.25f simplified LOD must visually differ from 0.40f intermediate LOD.");
                Assert.False(sigMid.SequenceEqual(sigHigh), "0.40f intermediate LOD must visually differ from 0.80f full LOD.");

                float[] zooms = { 0.25f, 0.40f, 0.50f, 1.0f, 2.0f };
                using var canvasBmp = new Bitmap(700, 700);
                using var g = Graphics.FromImage(canvasBmp);
                foreach (float z in zooms)
                {
                    foreach (int stateIdx in Enumerable.Range(0, 5))
                    {
                        vidComp.ClearRuntimeMessages();
                        attrs.Selected = stateIdx == 1;
                        vidComp.Locked = stateIdx == 2;
                        vidComp.RuntimeState.Phase = stateIdx == 3 ? MediaNodePhase.Error : (stateIdx == 4 ? MediaNodePhase.Stale : MediaNodePhase.Cached);
                        if (stateIdx == 4) vidComp.AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Warn");
                        attrs.PerformLayout();

                        g.ResetTransform();
                        g.ResetClip();
                        var clipBefore = g.ClipBounds;
                        attrs.RenderForTest(g, z);
                        Assert.True(g.Transform.IsIdentity, $"Graphics transform leaked at zoom={z}, state={stateIdx}");
                        Assert.Equal(clipBefore, g.ClipBounds);
                    }
                }
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public async Task ConcurrentSharedProducerCascade_LockingOneTargetLeavesOtherEligible()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_shared_cascade_{Guid.NewGuid():N}.json");
            var sidecarImg = Path.Combine(Path.GetTempPath(), $"rook_shared_sidecar_{Guid.NewGuid():N}.png");
            try
            {
                using (var b = new Bitmap(8, 8)) b.Save(sidecarImg, System.Drawing.Imaging.ImageFormat.Png);
                var cache = new RecipeCacheStore(tempCache);
                var client = new SharedProducerCascadeClient(sidecarImg);

                var imgProd = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                imgProd.CreateAttributes();
                var imgDa = new SimpleDataAccess(new Dictionary<int, object?>
                {
                    [0] = "courtyard daylight",
                    [1] = "nano-banana-3",
                    [7] = false,
                    [8] = false,
                });
                imgProd.RunTestSolvePass(new[] { imgDa });
                var plannedImg = Assert.IsType<ImageTokenGoo>(imgDa.Outputs[0]).Value!;

                var vidA = new VideoGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                vidA.CreateAttributes();
                vidA.Params.Input[2].AddSource(imgProd.Params.Output[0]);
                vidA.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "shot A camera push",
                        [1] = "fal-ai/veo3.1/fast",
                        [2] = new ImageTokenGoo(plannedImg),
                        [8] = false,
                        [9] = false,
                    }),
                });

                var vidB = new VideoGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = a => a(),
                };
                vidB.CreateAttributes();
                vidB.Params.Input[2].AddSource(imgProd.Params.Output[0]);
                vidB.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "shot B orbit",
                        [1] = "fal-ai/veo3.1/fast",
                        [2] = new ImageTokenGoo(plannedImg),
                        [8] = false,
                        [9] = false,
                    }),
                });

                // Wait for imgProd's initial background preview estimate to finish BEFORE gating taskA's execution estimate
                var previewDeadline = DateTime.UtcNow.AddSeconds(5);
                while (imgProd.EstimatedPendingCostUsd != 0.04m && DateTime.UtcNow < previewDeadline)
                    await Task.Delay(10);
                Assert.Equal(0.04m, imgProd.EstimatedPendingCostUsd);

                client.HoldNextImageEstimate();
                var planA = UpstreamCascadePlanner.BuildPlan(vidA);
                var planB = UpstreamCascadePlanner.BuildPlan(vidB);
                Assert.Equal(2, planA.Steps.Count);
                Assert.Equal(2, planB.Steps.Count);
                Assert.Same(vidB, planB.Target);
                var handleA = new CascadeCancellationHandle();
                var handleB = new CascadeCancellationHandle();

                var taskA = UpstreamCascadePlanner.ExecutePlanAsync(planA, confirmBatch: null, cascadeHandle: handleA);
                await client.FirstEstimateEntered.WaitAsync(TimeSpan.FromSeconds(5));

                // Cascade B queues behind A on imgProd's execution gate while A is mid-estimate
                var taskB = UpstreamCascadePlanner.ExecutePlanAsync(planB, confirmBatch: null, cascadeHandle: handleB);

                // Locking vidB must ONLY reject B — vidA stays eligible to submit!
                vidB.Locked = true;
                client.ReleaseFirstEstimate();

                await taskA.WaitAsync(TimeSpan.FromSeconds(5));
                await Assert.ThrowsAsync<OperationCanceledException>(() => taskB.WaitAsync(TimeSpan.FromSeconds(5)));

                Assert.Single(client.StartedImageJobs);
                var submittedVideo = Assert.Single(client.StartedVideoJobs);
                Assert.Equal("shot A camera push", submittedVideo.Prompt);
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
                try { File.Delete(sidecarImg); } catch { }
            }
        }

        [Fact]
        public async Task LockedComponentWithActiveExecution_ShowsCancelAndCancelsOnClickDespiteOverwrittenPhase()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_locked_active_cancel_{Guid.NewGuid():N}.json");
            try
            {
                var cache = new RecipeCacheStore(tempCache);
                var gateClient = new GatedEstimateMediaClient { HoldEstimate = true };
                var imgComp = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = gateClient,
                    TestUiDispatcherOverride = a => a(),
                };
                imgComp.CreateAttributes();
                imgComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "pavilion atrium",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                    }),
                });

                var plan = UpstreamCascadePlanner.BuildPlan(imgComp);
                var execTask = UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: null);
                await gateClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(imgComp.HasActiveExecution);

                // Overwrite presentation phase as if another solve ran while execution handle remained active, then lock component
                imgComp.RuntimeState.Phase = MediaNodePhase.Frozen;
                imgComp.RuntimeState.StatusText = "Frozen";
                imgComp.Locked = true;

                var attrs = Assert.IsType<MediaComponentAttributes>(imgComp.Attributes);
                attrs.Pivot = new PointF(120f, 120f);
                attrs.PerformLayout();
                attrs.LastRenderedZoom = 1.0f;

                using (var bmp = new Bitmap(500, 500))
                using (var g = Graphics.FromImage(bmp))
                {
                    attrs.RenderForTest(g, 1.0f);
                }

                // Clicking Run/Cancel button while Locked with HasActiveExecution must cancel the active cascade!
                var clickPt = new PointF(
                    attrs.RunBtnRect.Left + attrs.RunBtnRect.Width * 0.5f,
                    attrs.RunBtnRect.Top + attrs.RunBtnRect.Height * 0.5f);
                var res = attrs.RespondToMouseDown(
                    null!,
                    new GH_CanvasMouseEvent(Point.Round(clickPt), clickPt, System.Windows.Forms.MouseButtons.Left, 0, 1));
                Assert.Equal(GH_ObjectResponse.Handled, res);

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Empty(gateClient.StartedImageJobs);

                // P2.1: Non-cancellable Running state without an active execution handle (e.g. LoadVideo freeze copy)
                // must NOT trigger Run/Cancel click even when unlocked.
                var busyNoHandle = new LoadVideoComponent { TestUiDispatcherOverride = a => a() };
                busyNoHandle.CreateAttributes();
                Assert.False(busyNoHandle.HasActiveExecution);
                busyNoHandle.RuntimeState.Phase = MediaNodePhase.Running;
                busyNoHandle.RuntimeState.StatusText = "Freezing...";
                var busyAttrs = Assert.IsType<MediaComponentAttributes>(busyNoHandle.Attributes);
                busyAttrs.Pivot = new PointF(120f, 120f);
                busyAttrs.PerformLayout();
                busyAttrs.LastRenderedZoom = 1.0f;
                var busyBtnPt = new PointF(
                    busyAttrs.RunBtnRect.Left + busyAttrs.RunBtnRect.Width * 0.5f,
                    busyAttrs.RunBtnRect.Top + busyAttrs.RunBtnRect.Height * 0.5f);
                var busyClickRes = busyAttrs.RespondToMouseDown(
                    null!,
                    new GH_CanvasMouseEvent(Point.Round(busyBtnPt), busyBtnPt, System.Windows.Forms.MouseButtons.Left, 0, 1));
                Assert.Equal(GH_ObjectResponse.Handled, busyClickRes);
                Assert.Equal(MediaNodePhase.Running, busyNoHandle.RuntimeState.Phase);
                Assert.Equal("Freezing...", busyNoHandle.RuntimeState.StatusText);
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public async Task ProducerExecuteSnapshot_PublishesRunningAndCachedStatusesViaUiDispatcherAndInvalidatesLayout()
        {
            var imgPath = Path.Combine(Path.GetTempPath(), $"rook_prod_status_{Guid.NewGuid():N}.png");
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_prod_cache_{Guid.NewGuid():N}.json");
            try
            {
                using (var b = new Bitmap(16, 16)) b.Save(imgPath, System.Drawing.Imaging.ImageFormat.Png);

                var uiDispatches = new ConcurrentQueue<int>();
                var client = new GatedImportMediaClient(imgPath);
                var comp = new LoadImageComponent
                {
                    TestCacheStoreOverride = new RecipeCacheStore(tempCache),
                    TestMediaClientOverride = client,
                    TestUiDispatcherOverride = action =>
                    {
                        uiDispatches.Enqueue(Environment.CurrentManagedThreadId);
                        action();
                    },
                };
                comp.CreateAttributes();
                var attrs = Assert.IsType<MediaComponentAttributes>(comp.Attributes);
                comp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = imgPath,
                        [1] = false,
                        [2] = false,
                    }),
                });

                comp.RuntimeState.Phase = MediaNodePhase.Queued;
                comp.RuntimeState.StatusText = "Queued...";
                comp.NotifyStatusStripStateChanged();
                attrs.PerformLayout();
                Assert.Equal("Queued...", attrs.StatusStripPrimaryText);
                while (uiDispatches.TryDequeue(out _)) { }

                var runTask = Task.Run(() => comp.ExecuteNodeAsync(CancellationToken.None));
                await client.ImportEntered.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(MediaNodePhase.Running, comp.RuntimeState.Phase);
                Assert.Equal("Importing...", comp.RuntimeState.StatusText);
                attrs.PerformLayout();
                Assert.Equal("Importing...", attrs.StatusStripPrimaryText);
                Assert.False(uiDispatches.IsEmpty);

                client.ReleaseImport();
                await runTask.WaitAsync(TimeSpan.FromSeconds(5));

                Assert.Equal(MediaNodePhase.Cached, comp.RuntimeState.Phase);
                Assert.Equal("Ready", comp.RuntimeState.StatusText);
                attrs.PerformLayout();
                Assert.Equal("Ready", attrs.StatusStripPrimaryText);
            }
            finally
            {
                try { File.Delete(imgPath); } catch { }
                try { File.Delete(tempCache); } catch { }
            }
        }

        [Fact]
        public async Task ExecutionQuoteForEditedRecipe_DoesNotOverwriteNewRecipePrice()
        {
            var tempCache = Path.Combine(Path.GetTempPath(), $"rook_exec_quote_{Guid.NewGuid():N}.json");
            try
            {
                var cache = new RecipeCacheStore(tempCache);

                // 1) ImageGenerateComponent:
                // 1a) Single-item edit A -> B while execution quote A completes & returns: must NOT overwrite B's unsupported null cost
                var imgClient = new GatedEstimateMediaClient { HoldPrompt = "exec prompt A" };
                var imgComp = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = imgClient,
                    TestUiDispatcherOverride = a => a(),
                };
                imgComp.CreateAttributes();
                imgComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "exec prompt A",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                    }),
                });

                var imgPlan = imgComp.CaptureScopedExecutionPlan(null);
                using var imgCts = new CancellationTokenSource();
                var imgExecTask = imgPlan.ExecuteSnapshotAsync(imgCts.Token);
                await imgClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

                imgClient.UnsupportedPrompts.Add("exec prompt B");
                imgComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "exec prompt B",
                        [1] = "nano-banana-3",
                        [7] = false,
                        [8] = false,
                    }),
                });
                Assert.Null(imgComp.RuntimeState.EstimatedCostUsd);

                // Release estimate WITHOUT cancelling token so EstimateImageAsync completes and enters quote publication
                imgClient.ThrowOnSubmit = true;
                imgClient.ReleaseEstimate();
                await Assert.ThrowsAsync<OperationCanceledException>(() => imgExecTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Null(imgComp.RuntimeState.EstimatedCostUsd);

                // 1b) Batch addition [A] -> [A, B] while execution quote A completes & returns:
                // individual A quote ($0.04) must preserve aggregate $0.08 ($0.04 + $0.04), NOT overwrite with $0.04!
                var imgBatchClient = new GatedEstimateMediaClient { HoldPrompt = "img batch A", SkipFirstHeldPromptCall = true };
                var imgBatchComp = new ImageGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = imgBatchClient,
                    TestUiDispatcherOverride = a => a(),
                };
                imgBatchComp.CreateAttributes();
                imgBatchComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "img batch A", [1] = "nano-banana-3", [7] = false, [8] = false }),
                });
                var imgDeadline = DateTime.UtcNow.AddSeconds(5);
                while (imgBatchComp.EstimatedPendingCostUsd != 0.04m && DateTime.UtcNow < imgDeadline)
                    await Task.Delay(10);
                Assert.Equal(0.04m, imgBatchComp.EstimatedPendingCostUsd);

                var imgBatchPlan = imgBatchComp.CaptureScopedExecutionPlan(null);
                var imgBatchExecTask = imgBatchPlan.ExecuteSnapshotAsync(CancellationToken.None);
                await imgBatchClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

                imgBatchComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "img batch A", [1] = "nano-banana-3", [7] = false, [8] = false }),
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "img batch B", [1] = "nano-banana-3", [7] = false, [8] = false }),
                });
                imgDeadline = DateTime.UtcNow.AddSeconds(5);
                while (imgBatchComp.RuntimeState.EstimatedCostUsd != 0.08m && DateTime.UtcNow < imgDeadline)
                    await Task.Delay(10);
                Assert.Equal(0.08m, imgBatchComp.RuntimeState.EstimatedCostUsd);

                imgBatchClient.ThrowOnSubmit = true;
                imgBatchClient.ReleaseEstimate();
                await Assert.ThrowsAsync<OperationCanceledException>(() => imgBatchExecTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(0.08m, imgBatchComp.RuntimeState.EstimatedCostUsd);

                // 2) VideoGenerateComponent:
                // 2a) Single-item edit A -> B while execution quote A completes & returns
                var vidClient = new GatedEstimateMediaClient { HoldPrompt = "vid prompt A" };
                var vidComp = new VideoGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = vidClient,
                    TestUiDispatcherOverride = a => a(),
                };
                vidComp.CreateAttributes();
                vidComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "vid prompt A",
                        [1] = "fal-ai/veo3.1/fast",
                        [8] = false,
                        [9] = false,
                    }),
                });

                var vidPlan = vidComp.CaptureScopedExecutionPlan(null);
                using var vidCts = new CancellationTokenSource();
                var vidExecTask = vidPlan.ExecuteSnapshotAsync(vidCts.Token);
                await vidClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

                vidClient.UnsupportedPrompts.Add("vid prompt B");
                vidComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?>
                    {
                        [0] = "vid prompt B",
                        [1] = "fal-ai/veo3.1/fast",
                        [8] = false,
                        [9] = false,
                    }),
                });
                Assert.Null(vidComp.RuntimeState.EstimatedCostUsd);

                vidClient.ThrowOnSubmit = true;
                vidClient.ReleaseEstimate();
                await Assert.ThrowsAsync<OperationCanceledException>(() => vidExecTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Null(vidComp.RuntimeState.EstimatedCostUsd);

                // 2b) Batch addition [A] -> [A, B] while execution quote A completes & returns:
                // individual A quote ($0.50) must preserve aggregate $1.00 ($0.50 + $0.50), NOT overwrite with $0.50!
                var vidBatchClient = new GatedEstimateMediaClient { HoldPrompt = "vid batch A", SkipFirstHeldPromptCall = true };
                var vidBatchComp = new VideoGenerateComponent
                {
                    TestCacheStoreOverride = cache,
                    TestMediaClientOverride = vidBatchClient,
                    TestUiDispatcherOverride = a => a(),
                };
                vidBatchComp.CreateAttributes();
                vidBatchComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "vid batch A", [1] = "fal-ai/veo3.1/fast", [8] = false, [9] = false }),
                });
                var vidDeadline = DateTime.UtcNow.AddSeconds(5);
                while (vidBatchComp.EstimatedPendingCostUsd != 0.50m && DateTime.UtcNow < vidDeadline)
                    await Task.Delay(10);
                Assert.Equal(0.50m, vidBatchComp.EstimatedPendingCostUsd);

                var vidBatchPlan = vidBatchComp.CaptureScopedExecutionPlan(null);
                var vidBatchExecTask = vidBatchPlan.ExecuteSnapshotAsync(CancellationToken.None);
                await vidBatchClient.EstimateEnteredTask.WaitAsync(TimeSpan.FromSeconds(5));

                vidBatchComp.RunTestSolvePass(new[]
                {
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "vid batch A", [1] = "fal-ai/veo3.1/fast", [8] = false, [9] = false }),
                    new SimpleDataAccess(new Dictionary<int, object?> { [0] = "vid batch B", [1] = "fal-ai/veo3.1/fast", [8] = false, [9] = false }),
                });
                vidDeadline = DateTime.UtcNow.AddSeconds(5);
                while (vidBatchComp.RuntimeState.EstimatedCostUsd != 1.00m && DateTime.UtcNow < vidDeadline)
                    await Task.Delay(10);
                Assert.Equal(1.00m, vidBatchComp.RuntimeState.EstimatedCostUsd);

                vidBatchClient.ThrowOnSubmit = true;
                vidBatchClient.ReleaseEstimate();
                await Assert.ThrowsAsync<OperationCanceledException>(() => vidBatchExecTask.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(1.00m, vidBatchComp.RuntimeState.EstimatedCostUsd);
            }
            finally
            {
                try { File.Delete(tempCache); } catch { }
            }
        }

        private static GH_TooltipDisplayEventArgs CreateTooltipArgs()
        {
            var ctor = typeof(GH_TooltipDisplayEventArgs).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)[0];
            var args = ctor.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
            return (GH_TooltipDisplayEventArgs)ctor.Invoke(args);
        }

        private sealed class SimpleDataAccess : IGH_DataAccess
        {
            private readonly Dictionary<int, object?> _inputs;
            public Dictionary<int, object?> Outputs { get; } = new();
            public int Iteration => 0;

            public SimpleDataAccess(Dictionary<int, object?> inputs) => _inputs = inputs;
            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;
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
                if (!_inputs.TryGetValue(index, out var val) || val == null) return false;
                if (val is System.Collections.IEnumerable seq)
                {
                    foreach (var item in seq)
                        if (item is T t) list.Add(t);
                    return list.Count > 0;
                }
                return false;
            }
            public bool GetDataList<T>(string name, List<T> list) => false;
            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool SetData(int paramIndex, object? data) { Outputs[paramIndex] = data; return true; }
            public bool SetData(int paramIndex, object? data, int itemIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;
            public bool SetDataTree(int paramIndex, Grasshopper.Kernel.Data.IGH_DataTree tree) { Outputs[paramIndex] = tree; return true; }
            public bool SetDataTree(int paramIndex, IGH_Structure tree) { Outputs[paramIndex] = tree; return true; }
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
        }

        private sealed class RecordingMediaClient : IRookMediaClient
        {
            private readonly Guid _artId = Guid.NewGuid();
            private readonly Guid _jobId = Guid.NewGuid();
            public List<ImageJobStartRequestDto> StartedImageJobs { get; } = new();
            public List<VideoJobStartRequestDto> StartedVideoJobs { get; } = new();

            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>(new[] { "nano-banana-3" });
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>(new[] { "fal-ai/veo3.1/fast" });
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.04m, 0.04m, "quote-img", "est-img", request.Model));
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.50m, 0.50m, "quote-vid", "est-vid", request.Model));
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
            {
                StartedImageJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(_jobId, "queued"));
            }
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
            {
                StartedVideoJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(_jobId, "queued"));
            }
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _artId, null));
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", _artId, new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _artId, null));
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", _artId, new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(artifactId, "image", null, new Dictionary<string, string>(StringComparer.Ordinal), Array.Empty<Guid>(), new Dictionary<string, string?>()));
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class GatedEstimateMediaClient : IRookMediaClient
        {
            private readonly TaskCompletionSource<bool> _estimateEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _estimateRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _heldFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool HoldEstimate { get; set; }
            public string? HoldPrompt { get; set; }
            public bool SkipFirstHeldPromptCall { get; set; }
            public bool ThrowOnSubmit { get; set; }
            private int _heldPromptCount;
            public HashSet<string> UnsupportedPrompts { get; } = new(StringComparer.Ordinal);
            public Task EstimateEnteredTask => _estimateEntered.Task;
            public List<ImageJobStartRequestDto> StartedImageJobs { get; } = new();
            public List<VideoJobStartRequestDto> StartedVideoJobs { get; } = new();

            public void ReleaseEstimate() => _estimateRelease.TrySetResult(true);
            public Task WaitForHeldEstimateFinishedAsync() => _heldFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));

            public async Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
            {
                if (request.Prompt != null && UnsupportedPrompts.Contains(request.Prompt))
                    return new MediaEstimateDto(false, null, null, null, null, request.Model);

                bool promptMatch = HoldPrompt != null && string.Equals(HoldPrompt, request.Prompt, StringComparison.Ordinal);
                bool shouldHold = HoldEstimate || (promptMatch && (!SkipFirstHeldPromptCall || Interlocked.Increment(ref _heldPromptCount) > 1));
                if (shouldHold)
                {
                    _estimateEntered.TrySetResult(true);
                    await _estimateRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                    _heldFinished.TrySetResult(true);
                }
                return new MediaEstimateDto(true, 0.04m, 0.04m, "quote-img", "est-img", request.Model);
            }

            public async Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
            {
                if (request.Prompt != null && UnsupportedPrompts.Contains(request.Prompt))
                    return new MediaEstimateDto(false, null, null, null, null, request.Model);

                bool promptMatch = HoldPrompt != null && string.Equals(HoldPrompt, request.Prompt, StringComparison.Ordinal);
                bool shouldHold = HoldEstimate || (promptMatch && (!SkipFirstHeldPromptCall || Interlocked.Increment(ref _heldPromptCount) > 1));
                if (shouldHold)
                {
                    _estimateEntered.TrySetResult(true);
                    await _estimateRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                    _heldFinished.TrySetResult(true);
                }
                return new MediaEstimateDto(true, 0.50m, 0.50m, "quote-vid", "est-vid", request.Model);
            }
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
            {
                if (ThrowOnSubmit)
                    throw new OperationCanceledException("Stopped immediately after estimate publication.");
                StartedImageJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued"));
            }
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
            {
                if (ThrowOnSubmit)
                    throw new OperationCanceledException("Stopped immediately after estimate publication.");
                StartedVideoJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued"));
            }
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class DeterministicRoleArtifactClient : IRookMediaClient
        {
            private readonly IReadOnlyDictionary<Guid, ArtifactEnvelopeDto> _map;
            private readonly ConcurrentDictionary<Guid, int> _callCounters = new();
            private readonly ConcurrentDictionary<Guid, int> _nextHoldPlanSeq = new();
            private readonly ConcurrentDictionary<(Guid Id, int Seq), TaskCompletionSource<bool>> _started = new();
            private readonly ConcurrentDictionary<(Guid Id, int Seq), TaskCompletionSource<bool>> _holds = new();

            public HashSet<Guid> FailingArtifactIds { get; } = new();

            public DeterministicRoleArtifactClient(IReadOnlyDictionary<Guid, ArtifactEnvelopeDto> map) => _map = map;

            public void HoldNextCalls(Guid id, int count)
            {
                for (int i = 0; i < count; i++)
                    HoldNextCall(id);
            }

            public int HoldNextCall(Guid id)
            {
                int seq = _nextHoldPlanSeq.AddOrUpdate(id, _ => _callCounters.GetOrAdd(id, 0) + 1, (_, prev) => Math.Max(prev, _callCounters.GetOrAdd(id, 0)) + 1);
                HoldCall(id, seq);
                return seq;
            }

            public void HoldCall(Guid id, int expectedCallSeq)
            {
                _started[(id, expectedCallSeq)] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _holds[(id, expectedCallSeq)] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            public void ReleaseCall(Guid id, int seq)
            {
                if (_holds.TryRemove((id, seq), out var gate))
                    gate.TrySetResult(true);
            }

            public async Task WaitForCallStartedAsync(Guid id, int seq)
            {
                var tcs = _started.GetOrAdd((id, seq), _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            public async Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
            {
                int seq = _callCounters.AddOrUpdate(artifactId, 1, (_, prev) => prev + 1);
                _started.GetOrAdd((artifactId, seq), _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(true);
                if (_holds.TryGetValue((artifactId, seq), out var hold))
                    await hold.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

                if (FailingArtifactIds.Contains(artifactId))
                    throw new InvalidOperationException("Simulated artifact lookup failure");

                return _map.TryGetValue(artifactId, out var dto)
                    ? dto
                    : new ArtifactEnvelopeDto(artifactId, "image", null, new Dictionary<string, string>(StringComparer.Ordinal), Array.Empty<Guid>(), new Dictionary<string, string?>());
            }

            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class SharedProducerCascadeClient : IRookMediaClient
        {
            private readonly string _sidecarImg;
            private readonly TaskCompletionSource<bool> _firstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _firstRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Guid _imgArtId = Guid.NewGuid();
            private readonly Guid _vidArtId = Guid.NewGuid();
            private int _estCalls;

            private volatile bool _holdNextEstimate;

            public SharedProducerCascadeClient(string sidecarImg) => _sidecarImg = sidecarImg;
            public void HoldNextImageEstimate() => _holdNextEstimate = true;
            public Task FirstEstimateEntered => _firstEntered.Task;
            public void ReleaseFirstEstimate() => _firstRelease.TrySetResult(true);

            public ConcurrentBag<ImageJobStartRequestDto> StartedImageJobs { get; } = new();
            public ConcurrentBag<VideoJobStartRequestDto> StartedVideoJobs { get; } = new();

            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>(new[] { "nano-banana-3" });
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default)
                => Task.FromResult<IReadOnlyList<string>>(new[] { "fal-ai/veo3.1/fast" });
            public async Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
            {
                if (_holdNextEstimate && Interlocked.Exchange(ref _estCalls, 1) == 0)
                {
                    _holdNextEstimate = false;
                    _firstEntered.TrySetResult(true);
                    await _firstRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                return new MediaEstimateDto(true, 0.04m, 0.04m, "quote-img", "est-img", request.Model);
            }
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.50m, 0.50m, "quote-vid", "est-vid", request.Model));
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
            {
                StartedImageJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued"));
            }
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
            {
                StartedVideoJobs.Add(request);
                return Task.FromResult(new JobSubmitDto(Guid.NewGuid(), "queued"));
            }
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _imgArtId, null));
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", _imgArtId, new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _vidArtId, null));
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", _vidArtId, new Dictionary<string, string>(StringComparer.Ordinal)));
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
            {
                string kind = artifactId == _vidArtId ? "video" : "image";
                string role = artifactId == _vidArtId ? "video" : "image";
                return Task.FromResult(new ArtifactEnvelopeDto(
                    artifactId, kind, _sidecarImg,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [role] = _sidecarImg },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>()));
            }
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class GatedImportMediaClient : IRookMediaClient
        {
            private readonly string _imgPath;
            private readonly TaskCompletionSource<bool> _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public GatedImportMediaClient(string imgPath) => _imgPath = imgPath;
            public Task ImportEntered => _entered.Task;
            public void ReleaseImport() => _release.TrySetResult(true);

            public async Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default)
            {
                _entered.TrySetResult(true);
                await _release.Task.WaitAsync(ct).ConfigureAwait(false);
                var id = Guid.NewGuid();
                return new ArtifactEnvelopeDto(id, kind, _imgPath, new Dictionary<string, string> { ["image"] = _imgPath }, Array.Empty<Guid>(), new Dictionary<string, string?>());
            }

            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(artifactId, "imported_image", _imgPath, new Dictionary<string, string> { ["image"] = _imgPath }, Array.Empty<Guid>(), new Dictionary<string, string?>()));
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
        }
    }

    [Collection("SequentialVideoTests")]
    public class UxPolishRound2VideoTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _smokeH264;

        public UxPolishRound2VideoTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"rook_ux_r2_vid_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            var repoRoot = FindRepoRoot();
            _smokeH264 = Path.Combine(repoRoot, "third_party", "ffmpeg", "fixtures", "sidecar-smoke-h264.mp4");
            GhMediaFfmpegLocator.TestFfmpegPathOverride = () => Path.Combine(repoRoot, "third_party", "ffmpeg", "ffmpeg.exe");
            GhMediaFfmpegJobRunner.TestPreviewsRootOverride = () => Path.Combine(_tempDir, "previews");
            VideoFreezeStore.TestStoreRootOverride = () => Path.Combine(_tempDir, "freeze-store");
            VideoMetadataCache.Shared.TestProbeOverride = null;
        }

        public void Dispose()
        {
            GhMediaFfmpegLocator.TestFfmpegPathOverride = null;
            GhMediaFfmpegJobRunner.TestPreviewsRootOverride = null;
            VideoFreezeStore.TestStoreRootOverride = null;
            VideoMetadataCache.Shared.TestProbeOverride = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private static string FindRepoRoot()
        {
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            while (cur != null)
            {
                if (File.Exists(Path.Combine(cur.FullName, "third_party", "ffmpeg", "ffmpeg.exe")))
                    return cur.FullName;
                cur = cur.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate Rook repository root.");
        }

        [Fact]
        public async Task FrozenFrameExtract_ResolvesPngPreviewViaArtifactClientWithoutVideoValidationFailure()
        {
            var extractedPng = Path.Combine(_tempDir, "extracted-frame-720p.png");
            using (var bmp = new Bitmap(1280, 720)) bmp.Save(extractedPng, System.Drawing.Imaging.ImageFormat.Png);

            var artId = Guid.NewGuid();
            var client = new FrameFreezeArtifactClient(artId, extractedPng);
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "freeze-frame-cache.json"));

            var fe = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            fe.CreateAttributes();

            // Execute once on real video to populate extracted frame & frozen slot, then freeze + strip paths via Write/Read
            var clipPath = Path.Combine(_tempDir, "freeze-src.mp4");
            File.Copy(_smokeH264, clipPath);
            var probe = await VideoMetadataCache.Shared.VerifyProbeAndPosterAsync(clipPath, generatePoster: false, CancellationToken.None);
            var vidTok = new MediaToken(
                MediaKind.Video,
                LoadVideoComponent.ComputeLocalSourceRecipeHash(clipPath),
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: clipPath)
            {
                ContentSha256 = probe.Sha256,
            };

            fe.RunTestSolvePass(new[]
            {
                new VideoSimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), 0.25, "Normalized", false, false }),
            });
            await fe.ExecuteNodeAsync(CancellationToken.None);

            // Re-solve so _currentFrozenSlots captures materialized slot, then Freeze -> serialize/reload (strips local paths)
            var tcsWarm = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fe.TestOnThumbnailLoadFinished = (_, applied) => { if (applied) tcsWarm.TrySetResult(true); };
            fe.RunTestSolvePass(new[]
            {
                new VideoSimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), 0.25, "Normalized", false, false }),
            });
            fe.OnFreezeToggled();
            Assert.True(fe.IsFrozen);

            var archiveChunk = new GH_LooseChunk("FrozenFeReload");
            Assert.True(fe.Write(archiveChunk));

            var reloaded = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            reloaded.CreateAttributes();
            var finTcs = new TaskCompletionSource<(MediaToken? Tok, bool Applied)>(TaskCreationOptions.RunContinuationsAsynchronously);
            reloaded.TestOnThumbnailLoadFinished = (tok, applied) => finTcs.TrySetResult((tok, applied));

            Assert.True(reloaded.Read(archiveChunk));
            Assert.True(reloaded.IsFrozen);

            var replayDa = new VideoSimpleDataAccess(new object?[] { null, null, "Normalized", false, false });
            reloaded.RunTestSolvePass(new[] { replayDa });

            var fin = await finTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(fin.Applied);
            Assert.Equal(MediaKind.Image, Assert.IsType<ImageTokenGoo>(replayDa.Outputs[0]).Value!.Kind);
            var scaledThumb = reloaded.RuntimeState.GetThumbnailForUiThread();
            Assert.NotNull(scaledThumb);
            Assert.Equal(512, scaledThumb!.Width);
            Assert.Equal(288, scaledThumb.Height);
            Assert.DoesNotContain(reloaded.RuntimeMessages(GH_RuntimeMessageLevel.Error), _ => true);
        }

        [Fact]
        public async Task CancelledScrubbing_DuringOutstandingInitialDecode_RestartsExactDecodeAndPopulatesPreview()
        {
            var clipPath = Path.Combine(_tempDir, "scrub-held.mp4");
            File.Copy(_smokeH264, clipPath);
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "scrub-held-cache.json"));

            var probe = await VideoMetadataCache.Shared.VerifyProbeAndPosterAsync(clipPath, generatePoster: false, CancellationToken.None);
            var vidTok = new MediaToken(
                MediaKind.Video,
                LoadVideoComponent.ComputeLocalSourceRecipeHash(clipPath),
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: clipPath)
            {
                ContentSha256 = probe.Sha256,
            };

            var fe = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestUiDispatcherOverride = a => a(),
                TestPreviewDebounceDelayMs = 4000,
            };
            fe.CreateAttributes();
            var attrs = Assert.IsType<FrameExtractAttributes>(fe.Attributes);
            attrs.PerformLayout();

            // Solve with _suppressNextSolvePreviewDecode after initial filmstrip loads
            fe.RunTestSolvePass(new[]
            {
                new VideoSimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), null, "Normalized", false, false }),
            });
            if (fe.TestLastPreviewOrFilmstripTask != null)
                await fe.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (fe.RuntimeState.TestLastThumbnailLoadTask != null)
                await fe.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Clear preview so snapshot for second scrub is null, and commit 0.50 with 4000ms debounce delay (no file written yet)
            typeof(FrameExtractComponent).GetField("_interactivePlayheadT", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fe, 0.50);
            var clearTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            fe.RuntimeState.EnsureThumbnailLoadedAsync(null, a => a(), () => { }, onCompleted: ok => clearTcs.TrySetResult(ok));
            await clearTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(fe.RuntimeState.GetThumbnailForUiThread());

            fe.OnScrubCommit(0.50, 0.0);

            // While 0.50 decode is still waiting in debounce, start drag -> swap filmstrip -> cancel BEFORE 0.50 png exists!
            attrs.StartScrubForTest(0.85);
            Assert.NotNull(fe.RuntimeState.GetThumbnailForUiThread());

            fe.CancelScrubRestore(0.50, preDragBitmap: null, preDragIdentity: null);
            Assert.Equal(0.50, fe.InteractivePlayheadT, 3);

            // Restarted immediate restore decode (delayMs=0) completes quickly without waiting 4s and populates 0.50 preview!
            Assert.NotNull(fe.TestLastDebouncePreviewTask);
            await fe.TestLastDebouncePreviewTask!.WaitAsync(TimeSpan.FromSeconds(10));
            if (fe.RuntimeState.TestLastThumbnailLoadTask != null)
                await fe.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));

            var restoredBmp = fe.RuntimeState.GetThumbnailForUiThread();
            Assert.NotNull(restoredBmp);
            Assert.Contains("0.5", fe.RuntimeState.DisplayedBitmapIdentity ?? string.Empty, StringComparison.Ordinal);

            // P2.2: Archived SHA-only video token (no ArtifactId, FilePath == null) stored in VideoFreezeStore
            // also restores preview via CancelScrubRestore without requiring a live FilePath or ArtifactId.
            var frozenStoreRoot = VideoFreezeStore.GetStoreRoot();
            Directory.CreateDirectory(frozenStoreRoot);
            File.Copy(clipPath, VideoFreezeStore.ResolveContainedTargetPath(frozenStoreRoot, probe.Sha256, ".mp4"), overwrite: true);
            var archivedShaOnlyTok = new MediaToken(
                MediaKind.Video,
                LoadVideoComponent.ComputeLocalSourceRecipeHash(clipPath),
                ArtifactId: null,
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: null)
            {
                ContentSha256 = probe.Sha256,
            };

            var feArchived = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestUiDispatcherOverride = a => a(),
                TestPreviewDebounceDelayMs = 4000,
            };
            feArchived.CreateAttributes();
            var attrsArchived = Assert.IsType<FrameExtractAttributes>(feArchived.Attributes);
            attrsArchived.PerformLayout();

            feArchived.RunTestSolvePass(new[]
            {
                new VideoSimpleDataAccess(new object?[] { new VideoTokenGoo(archivedShaOnlyTok), null, "Normalized", false, false }),
            });
            if (feArchived.TestLastPreviewOrFilmstripTask != null)
                await feArchived.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));

            typeof(FrameExtractComponent).GetField("_interactivePlayheadT", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(feArchived, 0.25);
            var archClearTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            feArchived.RuntimeState.EnsureThumbnailLoadedAsync(null, a => a(), () => { }, onCompleted: ok => archClearTcs.TrySetResult(ok));
            await archClearTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            attrsArchived.StartScrubForTest(0.85);
            feArchived.CancelScrubRestore(0.25, preDragBitmap: null, preDragIdentity: null);
            Assert.NotNull(feArchived.TestLastDebouncePreviewTask);
            await feArchived.TestLastDebouncePreviewTask!.WaitAsync(TimeSpan.FromSeconds(10));
            if (feArchived.RuntimeState.TestLastThumbnailLoadTask != null)
                await feArchived.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(feArchived.RuntimeState.GetThumbnailForUiThread());
            Assert.Contains("0.25", feArchived.RuntimeState.DisplayedBitmapIdentity ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LoadVideoComponent_MixedTreePendingGalleryAndLocal_DisplaysAccurateSlotStatusAndModelBadge()
        {
            var clipAlpha = Path.Combine(_tempDir, "clip_alpha.mp4");
            var clipBeta = Path.Combine(_tempDir, "clip_beta.mp4");
            File.Copy(_smokeH264, clipAlpha);
            File.Copy(_smokeH264, clipBeta);

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "loadvid-mixed.json"));
            var loadVid = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestUiDispatcherOverride = a => a(),
            };
            loadVid.CreateAttributes();
            var attrs = Assert.IsType<MediaComponentAttributes>(loadVid.Attributes);

            // Solve 1: verify clip_alpha.mp4 via real ffmpeg
            loadVid.RunTestSolvePass(new[]
            {
                new VideoSimpleDataAccess(new object?[] { clipAlpha, false, false }),
            });
            if (loadVid.TestLastBackgroundVerificationTask != null)
                await loadVid.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));

            // Block clip_beta verification so Solve 2 simultaneously holds:
            // slot 0 = VerifiedLocal (clip_alpha.mp4), slot 1 = Pending Gallery GUID, slot 2 = VerifyingLocal (clip_beta.mp4)
            var betaEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var betaRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            VideoMetadataCache.Shared.TestProbeOverride = async (path, ct) =>
            {
                if (path.EndsWith("clip_beta.mp4", StringComparison.OrdinalIgnoreCase))
                {
                    betaEntered.TrySetResult(true);
                    await betaRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                }
                var pr = await FfmpegVideoService.ProbeAsync(path, ct).ConfigureAwait(false);
                return new VideoProbeAndHashResult(path, new string('c', 64), pr, null);
            };

            try
            {
                var galleryGuid = Guid.Parse("11223344-5566-7788-99aa-bbccddeeff00");
                loadVid.RunTestSolvePass(new[]
                {
                    new VideoSimpleDataAccess(new object?[] { clipAlpha, false, false }),
                    new VideoSimpleDataAccess(new object?[] { galleryGuid.ToString("D"), false, false }),
                    new VideoSimpleDataAccess(new object?[] { clipBeta, false, false }),
                });

                await betaEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Page 0: VerifiedLocal
                Assert.Equal(0, loadVid.RuntimeState.CurrentPageIndex);
                Assert.Equal(MediaNodePhase.Cached, loadVid.RuntimeState.Phase);
                Assert.Equal("Verified", loadVid.RuntimeState.StatusText);
                Assert.Equal("clip_alpha.mp4", loadVid.RuntimeState.ModelBadge);

                // Page 1: Pending Gallery -> must say Pending, NOT "Verifying..." or "Verified", and update ModelBadge
                loadVid.RuntimeState.StepPage(1);
                loadVid.OnPageChanged(loadVid.RuntimeState.CurrentPageIndex);
                attrs.PerformLayout();
                Assert.StartsWith("Pending", loadVid.RuntimeState.StatusText, StringComparison.Ordinal);
                Assert.Equal("Gallery 11223344", loadVid.RuntimeState.ModelBadge);

                // Page 2: VerifyingLocal -> shows "Verifying..." and "clip_beta.mp4"
                loadVid.RuntimeState.StepPage(1);
                loadVid.OnPageChanged(loadVid.RuntimeState.CurrentPageIndex);
                attrs.PerformLayout();
                Assert.Equal("Verifying...", loadVid.RuntimeState.StatusText);
                Assert.Equal("clip_beta.mp4", loadVid.RuntimeState.ModelBadge);

                // Paging back to Gallery page clears "Verifying..." and "clip_beta.mp4"
                loadVid.RuntimeState.StepPage(-1);
                loadVid.OnPageChanged(loadVid.RuntimeState.CurrentPageIndex);
                attrs.PerformLayout();
                Assert.StartsWith("Pending", loadVid.RuntimeState.StatusText, StringComparison.Ordinal);
                Assert.Equal("Gallery 11223344", loadVid.RuntimeState.ModelBadge);

                // Aggregate verification state applies when selected token is empty
                loadVid.RuntimeState.SetOutputTokens(Array.Empty<MediaToken>(), 0);
                loadVid.OnPageChanged(0);
                attrs.PerformLayout();
                Assert.Equal("Verifying...", loadVid.RuntimeState.StatusText);
            }
            finally
            {
                betaRelease.TrySetResult(true);
                VideoMetadataCache.Shared.TestProbeOverride = null;
            }

            // P1.3a: Freeze -> Unfreeze recovery must NOT retain stale "Frozen (empty)" presentation
            var recGallery = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestUiDispatcherOverride = a => a(),
            };
            recGallery.CreateAttributes();
            var freezeGuid = Guid.Parse("abcdef01-2345-6789-abcd-ef0123456789");

            recGallery.RunTestSolvePass(new[] { new VideoSimpleDataAccess(new object?[] { freezeGuid.ToString("D"), false, false }) });
            Assert.Equal("Pending", recGallery.RuntimeState.StatusText);

            recGallery.OnFreezeToggled(); // Frozen
            recGallery.RunTestSolvePass(new[] { new VideoSimpleDataAccess(new object?[] { freezeGuid.ToString("D"), false, false }) });
            Assert.Equal(MediaNodePhase.Frozen, recGallery.RuntimeState.Phase);
            Assert.Equal("Frozen (empty)", recGallery.RuntimeState.StatusText);

            recGallery.OnFreezeToggled(); // Unfreeze
            recGallery.RunTestSolvePass(new[] { new VideoSimpleDataAccess(new object?[] { freezeGuid.ToString("D"), false, false }) });
            Assert.Equal(MediaNodePhase.Stale, recGallery.RuntimeState.Phase);
            Assert.Equal("Pending", recGallery.RuntimeState.StatusText);

            // P1.3b: Invalid path Error -> valid Gallery GUID recovery must clear Error status immediately
            var badPath = Path.Combine(_tempDir, "missing_clip.mp4");
            recGallery.RunTestSolvePass(new[] { new VideoSimpleDataAccess(new object?[] { badPath, false, false }) });
            Assert.Equal(MediaNodePhase.Error, recGallery.RuntimeState.Phase);

            recGallery.RunTestSolvePass(new[] { new VideoSimpleDataAccess(new object?[] { freezeGuid.ToString("D"), false, false }) });
            Assert.Equal(MediaNodePhase.Stale, recGallery.RuntimeState.Phase);
            Assert.Equal("Pending", recGallery.RuntimeState.StatusText);
        }

        private sealed class VideoSimpleDataAccess : IGH_DataAccess
        {
            private readonly object?[] _inputs;
            public Dictionary<int, object?> Outputs { get; } = new();
            public int Iteration => 0;

            public VideoSimpleDataAccess(object?[] inputs) => _inputs = inputs;
            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;
            public bool GetData<T>(int index, ref T destination)
            {
                if (index < 0 || index >= _inputs.Length || _inputs[index] == null)
                    return false;

                var val = _inputs[index]!;
                if (val is T direct)
                {
                    destination = direct;
                    return true;
                }
                if (val is IGH_Goo goo)
                {
                    var sv = goo.ScriptVariable();
                    if (sv is T svTyped)
                    {
                        destination = svTyped;
                        return true;
                    }
                    if (goo.CastTo(out T castVal))
                    {
                        destination = castVal;
                        return true;
                    }
                }
                return false;
            }
            public bool GetData<T>(string name, ref T destination) => false;
            public bool GetDataList<T>(int index, List<T> list) => false;
            public bool GetDataList<T>(string name, List<T> list) => false;
            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool SetData(int paramIndex, object? data) { Outputs[paramIndex] = data; return true; }
            public bool SetData(int paramIndex, object? data, int itemIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;
            public bool SetDataTree(int paramIndex, Grasshopper.Kernel.Data.IGH_DataTree tree) { Outputs[paramIndex] = tree; return true; }
            public bool SetDataTree(int paramIndex, IGH_Structure tree) { Outputs[paramIndex] = tree; return true; }
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
        }

        private sealed class FrameFreezeArtifactClient : IRookMediaClient
        {
            private readonly Guid _artId;
            private readonly string _pngPath;
            public FrameFreezeArtifactClient(Guid artId, string pngPath)
            {
                _artId = artId;
                _pngPath = pngPath;
            }
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(_artId, kind, _pngPath, new Dictionary<string, string> { ["image"] = _pngPath }, parentIds ?? Array.Empty<Guid>(), new Dictionary<string, string?>()));
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(artifactId, "frame_extract", _pngPath, new Dictionary<string, string> { ["image"] = _pngPath }, Array.Empty<Guid>(), new Dictionary<string, string?>()));
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }
    }
}
