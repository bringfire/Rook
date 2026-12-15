using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public enum FormatQualityTier
    {
        SD = 0,
        Draft = 1,
        HD = 2,
        Ultra4K = 3,
    }

    public sealed class FormatPickerComponent : RookPickerComponentBase
    {
        public static readonly IReadOnlyList<string> SupportedAspects = new[]
        {
            "16:9", "9:16", "1:1", "4:3", "3:4", "3:2", "2:3", "21:9",
        };

        private string _aspect = "16:9";
        private FormatQualityTier _tier = FormatQualityTier.Draft;

        public FormatPickerComponent()
            : base(
                "Rook Format",
                "RookFormat",
                "Unified Aspect Ratio + Quality preset emitter producing Aspect, ImgRes, VidRes, Width, and Height.")
        {
        }

        public override Guid ComponentGuid => RookPinPalette.FormatPickerGuid;
        protected override Bitmap Icon => RookMediaIcons.FormatPicker();

        internal string Aspect => _aspect;
        internal FormatQualityTier QualityTier => _tier;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("AspectRatio", "Aspect", "Selected aspect ratio token (e.g. 16:9).", GH_ParamAccess.item);
            pManager.AddTextParameter("ImageRes", "ImgRes", "Image resolution tier (1K, 2K, 4K).", GH_ParamAccess.item);
            pManager.AddTextParameter("VideoRes", "VidRes", "Video resolution tier (360p, 720p, 1080p, 4k).", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Width", "Width", "Proportional capture/render width in [100..4000] px.", GH_ParamAccess.item);
            pManager.AddIntegerParameter("Height", "Height", "Proportional capture/render height in [100..4000] px.", GH_ParamAccess.item);
        }

        internal static (string ImgRes, string VidRes, int BaselineShortSide, string DropdownLabel) GetTierSpec(FormatQualityTier tier) => tier switch
        {
            FormatQualityTier.SD => ("1K", "360p", 360, "SD (360p / 1K)"),
            FormatQualityTier.Draft => ("1K", "720p", 720, "Draft (720p / 1K)"),
            FormatQualityTier.HD => ("2K", "1080p", 1080, "HD (1080p / 2K · Veo 8s)"),
            FormatQualityTier.Ultra4K => ("4K", "4k", 2160, "4K (2160p / 4K · Veo 8s, non-Vertex/Lite)"),
            _ => ("1K", "720p", 720, "Draft (720p / 1K)"),
        };

        internal static (int Width, int Height) ComputePixelDimensions(string? aspect, FormatQualityTier tier)
        {
            var (_, _, shortSide, _) = GetTierSpec(tier);
            if (!TryParseAspect(aspect, out int num, out int den))
            {
                num = 16;
                den = 9;
            }

            double rawW;
            double rawH;
            if (num >= den)
            {
                rawH = shortSide;
                rawW = shortSide * (num / (double)den);
            }
            else
            {
                rawW = shortSide;
                rawH = shortSide * (den / (double)num);
            }

            double maxDim = Math.Max(rawW, rawH);
            if (maxDim > 4000.0)
            {
                double scale = 4000.0 / maxDim;
                rawW *= scale;
                rawH *= scale;
            }

            int width = Math.Clamp(RoundToMultipleOf8(rawW), 100, 4000);
            int height = Math.Clamp(RoundToMultipleOf8(rawH), 100, 4000);
            return (width, height);
        }

        private static int RoundToMultipleOf8(double value)
            => (int)(Math.Round(value / 8.0, MidpointRounding.AwayFromZero) * 8.0);

        private static bool TryParseAspect(string? aspect, out int num, out int den)
        {
            num = 16;
            den = 9;
            if (string.IsNullOrWhiteSpace(aspect)) return false;
            var parts = aspect!.Trim().Split(':');
            if (parts.Length != 2) return false;
            return int.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out num)
                   && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out den)
                   && num > 0
                   && den > 0;
        }

        internal override (string[] Values, bool Flag) CapturePickerState()
            => (new[] { _aspect, ((int)_tier).ToString(CultureInfo.InvariantCulture) }, false);

        public override void ApplyPickerStateWithoutUndo(string[] values, bool flag)
        {
            _ = flag;
            if (values == null) return;
            if (values.Length > 0 && !string.IsNullOrEmpty(values[0]))
                _aspect = values[0];
            if (values.Length > 1 && int.TryParse(values[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawTier)
                && Enum.IsDefined(typeof(FormatQualityTier), rawTier))
            {
                _tier = (FormatQualityTier)rawTier;
            }
        }

        internal override IReadOnlyList<PickerPillDescriptor> BuildPickerPills()
        {
            var (_, _, _, tierLabel) = GetTierSpec(_tier);
            return new[]
            {
                new PickerPillDescriptor("Aspect", _aspect, OpenAspectPopup),
                new PickerPillDescriptor("Quality", tierLabel, OpenQualityPopup),
            };
        }

        internal override string? GetPickerStatusCaption()
        {
            var (imgRes, vidRes, _, _) = GetTierSpec(_tier);
            var (w, h) = ComputePixelDimensions(_aspect, _tier);
            return $"{w}×{h} · {imgRes} / {vidRes}";
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var (imgRes, vidRes, _, _) = GetTierSpec(_tier);
            var (w, h) = ComputePixelDimensions(_aspect, _tier);

            if (!SupportedAspects.Contains(_aspect, StringComparer.Ordinal))
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Custom aspect '{_aspect}' preserved.");

            DA.SetData(0, _aspect);
            DA.SetData(1, imgRes);
            DA.SetData(2, vidRes);
            DA.SetData(3, w);
            DA.SetData(4, h);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);

            var aspectSub = new ToolStripMenuItem("Aspect Ratio");
            PopulateAspectMenu(aspectSub.DropDown);
            menu.Items.Add(aspectSub);

            var qualitySub = new ToolStripMenuItem("Quality Preset");
            PopulateQualityMenu(qualitySub.DropDown);
            menu.Items.Add(qualitySub);
        }

        private void OpenAspectPopup(Point screenPt)
        {
            if (Locked) return;
            ShowDisposablePopup(screenPt, PopulateAspectMenu);
        }

        private void OpenQualityPopup(Point screenPt)
        {
            if (Locked) return;
            ShowDisposablePopup(screenPt, PopulateQualityMenu);
        }

        private void PopulateAspectMenu(ToolStrip menu)
        {
            if (!SupportedAspects.Contains(_aspect, StringComparer.Ordinal))
            {
                var custom = new ToolStripMenuItem($"{_aspect} (saved)") { Checked = true };
                var capturedCustom = _aspect;
                custom.Click += (_, _) => CommitPickerChange("Select Format Aspect", new[] { capturedCustom, ((int)_tier).ToString(CultureInfo.InvariantCulture) }, false);
                menu.Items.Add(custom);
                menu.Items.Add(new ToolStripSeparator());
            }

            foreach (var aspect in SupportedAspects)
            {
                var item = new ToolStripMenuItem(aspect) { Checked = string.Equals(_aspect, aspect, StringComparison.Ordinal) };
                var captured = aspect;
                item.Click += (_, _) => CommitPickerChange("Select Format Aspect", new[] { captured, ((int)_tier).ToString(CultureInfo.InvariantCulture) }, false);
                menu.Items.Add(item);
            }
        }

        private void PopulateQualityMenu(ToolStrip menu)
        {
            foreach (FormatQualityTier tier in Enum.GetValues(typeof(FormatQualityTier)))
            {
                var (_, _, _, label) = GetTierSpec(tier);
                var item = new ToolStripMenuItem(label) { Checked = _tier == tier };
                var captured = tier;
                item.Click += (_, _) => CommitPickerChange("Select Format Quality", new[] { _aspect, ((int)captured).ToString(CultureInfo.InvariantCulture) }, false);
                menu.Items.Add(item);
            }
        }
    }
}
