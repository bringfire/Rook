using System;
using System.Collections.Generic;
using System.Drawing;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.UI
{
    /// <summary>
    /// Semantic color coding, historical default pin label compatibility mapping,
    /// and visual-only display-row ordering across all Rook GH Media &amp; Camera components.
    /// Registered parameter ordinal indices are never reordered.
    /// </summary>
    internal static class RookPinPalette
    {
        internal static readonly Guid ViewportCaptureV1Guid = new("3E7C8F92-45C4-4A84-9F1A-200000000001");
        internal static readonly Guid GeometricMaskV1Guid = new("3E7C8F92-45C4-4A84-9F1A-200000000002");
        internal static readonly Guid ImageGenerateGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000003");
        internal static readonly Guid VideoGenerateGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000004");
        internal static readonly Guid MediaPreviewGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000005");
        internal static readonly Guid ViewportCaptureV2Guid = new("3E7C8F92-45C4-4A84-9F1A-200000000011");
        internal static readonly Guid GeometricMaskV2Guid = new("3E7C8F92-45C4-4A84-9F1A-200000000012");
        internal static readonly Guid CameraGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000013");
        internal static readonly Guid GetCameraGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000014");
        internal static readonly Guid LoadImageGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000015");
        internal static readonly Guid LoadVideoGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000018");
        internal static readonly Guid FrameExtractGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000019");
        internal static readonly Guid CompositeGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000016");
        internal static readonly Guid ContactSheetGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000017");
        internal static readonly Guid ImageModelPickerGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000020");
        internal static readonly Guid VideoModelPickerGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000021");
        internal static readonly Guid DisplayModePickerGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000022");
        internal static readonly Guid FormatPickerGuid = new("3E7C8F92-45C4-4A84-9F1A-200000000023");

        internal static readonly Color ImageViolet = Color.FromArgb(167, 139, 250);
        internal static readonly Color VideoCoral = Color.FromArgb(251, 113, 133);
        internal static readonly Color CameraCyan = Color.FromArgb(34, 211, 238);
        internal static readonly Color MediaIndigo = Color.FromArgb(129, 140, 248);
        internal static readonly Color GeometryEmerald = Color.FromArgb(52, 211, 153);
        internal static readonly Color ControlMutedDot = Color.FromArgb(100, 116, 139);
        internal static readonly Color ControlMutedLabel = Color.FromArgb(148, 163, 184);
        internal static readonly Color ScalarNeutralDot = Color.FromArgb(203, 213, 225);
        internal static readonly Color DefaultLabelColor = Color.FromArgb(226, 232, 240);

        private readonly record struct PinLabelUpgradeEntry(string LegacyNickName, string CanonicalNickName);

        private static readonly Dictionary<(Guid ComponentGuid, bool IsInput, int Index), PinLabelUpgradeEntry> LegacyLabelMap =
            new()
            {
                // ViewportCapture V2 (RookView) & V1
                [(ViewportCaptureV2Guid, true, 0)] = new("V", "View"),
                [(ViewportCaptureV2Guid, true, 1)] = new("DM", "Mode"),
                [(ViewportCaptureV2Guid, true, 2)] = new("W", "Width"),
                [(ViewportCaptureV2Guid, true, 3)] = new("H", "Height"),
                [(ViewportCaptureV2Guid, true, 4)] = new("D", "Depth"),
                [(ViewportCaptureV2Guid, true, 5)] = new("R", "Run"),
                [(ViewportCaptureV2Guid, true, 6)] = new("F", "Freeze"),
                [(ViewportCaptureV2Guid, true, 8)] = new("EM", "Extra"),
                [(ViewportCaptureV2Guid, false, 1)] = new("D", "Depth"),
                [(ViewportCaptureV2Guid, false, 3)] = new("S", "Status"),

                [(ViewportCaptureV1Guid, true, 0)] = new("V", "View"),
                [(ViewportCaptureV1Guid, true, 1)] = new("DM", "Mode"),
                [(ViewportCaptureV1Guid, true, 2)] = new("W", "Width"),
                [(ViewportCaptureV1Guid, true, 3)] = new("H", "Height"),
                [(ViewportCaptureV1Guid, true, 4)] = new("D", "Depth"),
                [(ViewportCaptureV1Guid, true, 5)] = new("R", "Run"),
                [(ViewportCaptureV1Guid, true, 6)] = new("F", "Freeze"),
                [(ViewportCaptureV1Guid, false, 1)] = new("D", "Depth"),
                [(ViewportCaptureV1Guid, false, 3)] = new("S", "Status"),

                // GeometricMask V2 (RookMask) & V1
                [(GeometricMaskV2Guid, true, 0)] = new("G", "Geo"),
                [(GeometricMaskV2Guid, true, 1)] = new("L", "Layers"),
                [(GeometricMaskV2Guid, true, 2)] = new("Ids", "ObjIds"),
                [(GeometricMaskV2Guid, true, 3)] = new("V", "View"),
                [(GeometricMaskV2Guid, true, 4)] = new("W", "Width"),
                [(GeometricMaskV2Guid, true, 5)] = new("H", "Height"),
                [(GeometricMaskV2Guid, true, 6)] = new("Dil", "Dilate"),
                [(GeometricMaskV2Guid, true, 7)] = new("Fth", "Feather"),
                [(GeometricMaskV2Guid, true, 8)] = new("Inv", "Invert"),
                [(GeometricMaskV2Guid, true, 9)] = new("R", "Run"),
                [(GeometricMaskV2Guid, true, 10)] = new("F", "Freeze"),
                [(GeometricMaskV2Guid, false, 0)] = new("M", "Mask"),
                [(GeometricMaskV2Guid, false, 2)] = new("S", "Status"),

                [(GeometricMaskV1Guid, true, 0)] = new("G", "Geo"),
                [(GeometricMaskV1Guid, true, 1)] = new("L", "Layers"),
                [(GeometricMaskV1Guid, true, 2)] = new("Ids", "ObjIds"),
                [(GeometricMaskV1Guid, true, 3)] = new("V", "View"),
                [(GeometricMaskV1Guid, true, 4)] = new("W", "Width"),
                [(GeometricMaskV1Guid, true, 5)] = new("H", "Height"),
                [(GeometricMaskV1Guid, true, 6)] = new("Dil", "Dilate"),
                [(GeometricMaskV1Guid, true, 7)] = new("Fth", "Feather"),
                [(GeometricMaskV1Guid, true, 8)] = new("Inv", "Invert"),
                [(GeometricMaskV1Guid, true, 9)] = new("R", "Run"),
                [(GeometricMaskV1Guid, true, 10)] = new("F", "Freeze"),
                [(GeometricMaskV1Guid, false, 0)] = new("M", "Mask"),
                [(GeometricMaskV1Guid, false, 2)] = new("S", "Status"),

                // ImageGenerate (RookImage)
                [(ImageGenerateGuid, true, 0)] = new("P", "Prompt"),
                [(ImageGenerateGuid, true, 1)] = new("M", "Model"),
                [(ImageGenerateGuid, true, 4)] = new("AR", "Aspect"),
                [(ImageGenerateGuid, true, 7)] = new("R", "Run"),
                [(ImageGenerateGuid, true, 8)] = new("F", "Freeze"),
                [(ImageGenerateGuid, true, 10)] = new("N", "Layers"),
                [(ImageGenerateGuid, false, 2)] = new("$", "Cost"),
                [(ImageGenerateGuid, false, 3)] = new("S", "Status"),
                [(ImageGenerateGuid, false, 4)] = new("L", "Layers"),

                // VideoGenerate (RookVideo)
                [(VideoGenerateGuid, true, 0)] = new("P", "Prompt"),
                [(VideoGenerateGuid, true, 1)] = new("M", "Model"),
                [(VideoGenerateGuid, true, 6)] = new("AR", "Aspect"),
                [(VideoGenerateGuid, true, 8)] = new("R", "Run"),
                [(VideoGenerateGuid, true, 9)] = new("F", "Freeze"),
                [(VideoGenerateGuid, false, 1)] = new("Post", "Poster"),
                [(VideoGenerateGuid, false, 4)] = new("S", "Status"),

                // LoadImage (RookLoadImage)
                [(LoadImageGuid, true, 0)] = new("Src", "Source"),
                [(LoadImageGuid, true, 1)] = new("R", "Run"),
                [(LoadImageGuid, true, 2)] = new("F", "Freeze"),
                [(LoadImageGuid, false, 2)] = new("S", "Status"),

                // LoadVideo (RookLoadVideo)
                [(LoadVideoGuid, true, 0)] = new("Src", "Source"),
                [(LoadVideoGuid, true, 1)] = new("R", "Run"),
                [(LoadVideoGuid, true, 2)] = new("F", "Freeze"),
                [(LoadVideoGuid, false, 5)] = new("S", "Status"),

                // FrameExtract (RookFrameExtract)
                [(FrameExtractGuid, true, 2)] = new("M", "Mode"),
                [(FrameExtractGuid, true, 3)] = new("R", "Run"),
                [(FrameExtractGuid, true, 4)] = new("F", "Freeze"),
                [(FrameExtractGuid, false, 1)] = new("T", "Time"),
                [(FrameExtractGuid, false, 2)] = new("Idx", "Frame"),
                [(FrameExtractGuid, false, 5)] = new("S", "Status"),

                // Composite (RookComposite)
                [(CompositeGuid, true, 0)] = new("B", "Base"),
                [(CompositeGuid, true, 1)] = new("Ov", "Overlay"),
                [(CompositeGuid, true, 2)] = new("M", "Mask"),
                [(CompositeGuid, true, 4)] = new("Op", "Opacity"),
                [(CompositeGuid, true, 6)] = new("R", "Run"),
                [(CompositeGuid, true, 7)] = new("F", "Freeze"),
                [(CompositeGuid, false, 2)] = new("S", "Status"),

                // ContactSheet (RookContactSheet)
                [(ContactSheetGuid, true, 2)] = new("Lbl", "Labels"),
                [(ContactSheetGuid, true, 5)] = new("R", "Run"),
                [(ContactSheetGuid, true, 6)] = new("F", "Freeze"),
                [(ContactSheetGuid, false, 2)] = new("S", "Status"),

                // MediaPreview (RookPreview)
                [(MediaPreviewGuid, true, 0)] = new("M", "Media"),
                [(MediaPreviewGuid, false, 0)] = new("M", "Media"),

                // Camera (RookCamera)
                [(CameraGuid, true, 2)] = new("t", "Param"),
                [(CameraGuid, false, 1)] = new("F", "Frame"),
                [(CameraGuid, false, 3)] = new("Tgt", "Target"),

                // GetCamera (RookGetCamera)
                [(GetCameraGuid, true, 0)] = new("V", "View"),
                [(GetCameraGuid, false, 4)] = new("Asp", "Aspect"),
                [(GetCameraGuid, false, 6)] = new("S", "Status"),
            };

        private static readonly int[] RookViewInputsOrder = { 0, 1, 2, 3, 4, 7, 8, 5, 6 };
        private static readonly int[] RookViewOutputsOrder = { 0, 1, 4, 2, 3 };
        private static readonly int[] RookMaskInputsOrder = { 0, 1, 2, 3, 11, 4, 5, 6, 7, 8, 9, 10 };
        private static readonly int[] RookImageInputsOrder = { 0, 1, 2, 3, 4, 5, 6, 9, 10, 7, 8 };
        private static readonly int[] RookImageOutputsOrder = { 0, 4, 2, 1, 3 };
        private static readonly int[] RookVideoInputsOrder = { 0, 1, 10, 11, 2, 3, 4, 5, 6, 7, 12, 8, 9 };

        public static (Color DotColor, Color LabelColor) ResolvePinColor(Guid componentGuid, IGH_Param param, bool isInput, int registeredIndex)
        {
            if (isInput && (string.Equals(param.Name, "Run", StringComparison.Ordinal)
                            || string.Equals(param.Name, "Freeze", StringComparison.Ordinal)))
            {
                return (ControlMutedDot, ControlMutedLabel);
            }

            if (param is ImageTokenParam)
                return (ImageViolet, DefaultLabelColor);
            if (param is VideoTokenParam)
                return (VideoCoral, DefaultLabelColor);
            if (param is CameraTokenParam)
                return (CameraCyan, DefaultLabelColor);
            if (param is MediaTokenParam)
                return (MediaIndigo, DefaultLabelColor);

            if (param is Param_Geometry
                || param is Param_Point
                || param is Param_Vector
                || param is Param_Plane
                || param is Param_Curve
                || param is Param_Brep
                || param is Param_Mesh
                || (componentGuid == CameraGuid && isInput && (registeredIndex == 0 || registeredIndex == 1)))
            {
                return (GeometryEmerald, DefaultLabelColor);
            }

            return (ScalarNeutralDot, DefaultLabelColor);
        }

        public static string ResolvePinLabel(
            Guid componentGuid,
            IGH_Param param,
            bool isInput,
            int registeredIndex,
            bool drawFullNames)
        {
            if (drawFullNames)
            {
                if (componentGuid == CameraGuid
                    && isInput
                    && registeredIndex == 2
                    && string.Equals(param.Name, "t", StringComparison.Ordinal))
                {
                    return "Parameter";
                }
                return string.IsNullOrEmpty(param.Name) ? param.NickName : param.Name;
            }

            if (LegacyLabelMap.TryGetValue((componentGuid, isInput, registeredIndex), out var upgrade)
                && string.Equals(param.NickName, upgrade.LegacyNickName, StringComparison.Ordinal))
            {
                return upgrade.CanonicalNickName;
            }

            return string.IsNullOrEmpty(param.NickName) ? param.Name : param.NickName;
        }

        public static int[] GetVisualInputOrder(Guid componentGuid, int count)
        {
            if (componentGuid == ViewportCaptureV2Guid && count == RookViewInputsOrder.Length)
                return (int[])RookViewInputsOrder.Clone();
            if (componentGuid == GeometricMaskV2Guid && count == RookMaskInputsOrder.Length)
                return (int[])RookMaskInputsOrder.Clone();
            if (componentGuid == ImageGenerateGuid && count == RookImageInputsOrder.Length)
                return (int[])RookImageInputsOrder.Clone();
            if (componentGuid == VideoGenerateGuid && count == RookVideoInputsOrder.Length)
                return (int[])RookVideoInputsOrder.Clone();

            return Identity(count);
        }

        public static int[] GetVisualOutputOrder(Guid componentGuid, int count)
        {
            if (componentGuid == ViewportCaptureV2Guid && count == RookViewOutputsOrder.Length)
                return (int[])RookViewOutputsOrder.Clone();
            if (componentGuid == ImageGenerateGuid && count == RookImageOutputsOrder.Length)
                return (int[])RookImageOutputsOrder.Clone();

            return Identity(count);
        }

        public static int GetInputDividerBeforeDisplayIndex(IGH_Component owner, int[] visualInputOrder)
        {
            if (owner == null || visualInputOrder.Length < 3)
                return -1;

            int secondLastReg = visualInputOrder[visualInputOrder.Length - 2];
            int lastReg = visualInputOrder[visualInputOrder.Length - 1];
            if (secondLastReg >= 0 && secondLastReg < owner.Params.Input.Count
                && lastReg >= 0 && lastReg < owner.Params.Input.Count)
            {
                var p1 = owner.Params.Input[secondLastReg].Name;
                var p2 = owner.Params.Input[lastReg].Name;
                if (string.Equals(p1, "Run", StringComparison.Ordinal)
                    && string.Equals(p2, "Freeze", StringComparison.Ordinal))
                {
                    return visualInputOrder.Length - 2;
                }
            }

            return -1;
        }

        private static int[] Identity(int count)
        {
            if (count <= 0)
                return Array.Empty<int>();

            var arr = new int[count];
            for (int i = 0; i < count; i++)
                arr[i] = i;
            return arr;
        }
    }
}
