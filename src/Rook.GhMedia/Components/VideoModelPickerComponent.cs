using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Rook.GhMedia.Client;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class VideoModelPickerComponent : RookPickerComponentBase
    {
        private string _selectedModel = "fal-ai/veo3.1/fast";

        public VideoModelPickerComponent()
            : base(
                "Rook Video Model",
                "RookVideoModel",
                "Selects a Rook video model ID or preferred alias (live catalog status).")
        {
        }

        public override Guid ComponentGuid => RookPinPalette.VideoModelPickerGuid;
        protected override Bitmap Icon => RookMediaIcons.VideoModelPicker();
        protected override bool SubscribeToVideoCatalog => true;

        internal string SelectedModel => _selectedModel;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Model", "Model", "Selected Rook video model ID or alias.", GH_ParamAccess.item);
        }

        internal override (string[] Values, bool Flag) CapturePickerState()
            => (new[] { _selectedModel }, false);

        public override void ApplyPickerStateWithoutUndo(string[] values, bool flag)
        {
            _ = flag;
            if (values is { Length: > 0 } && values[0] != null)
                _selectedModel = values[0];
        }

        internal override IReadOnlyList<PickerPillDescriptor> BuildPickerPills()
            => new[]
            {
                new PickerPillDescriptor("Model", _selectedModel, OpenModelPopup),
            };

        internal override string? GetPickerStatusCaption()
        {
            var models = CatalogService.GetVideoCatalogSnapshot(out var meta);
            var match = models.FirstOrDefault(m => string.Equals(m.ModelId, _selectedModel, StringComparison.OrdinalIgnoreCase));
            if (meta.IsStale)
                return match?.Availability == ModelAvailabilityState.Ready ? "Ready · Stale" : "Offline · Stale";
            if (!meta.IsFromLiveServer)
                return "Offline catalog";
            return match == null
                ? "Custom model"
                : match.Availability switch
                {
                    ModelAvailabilityState.Ready => "Ready",
                    ModelAvailabilityState.MissingCredentials => "Needs API key",
                    ModelAvailabilityState.CredentialStoreError => "Credential error",
                    ModelAvailabilityState.EndpointUnavailable => "Unavailable",
                    _ => "Status unknown",
                };
        }

        internal override Color GetPickerStatusColor()
        {
            var models = CatalogService.GetVideoCatalogSnapshot(out _);
            var match = models.FirstOrDefault(m => string.Equals(m.ModelId, _selectedModel, StringComparison.OrdinalIgnoreCase));
            return match?.Availability switch
            {
                ModelAvailabilityState.Ready => Color.FromArgb(52, 211, 153),
                ModelAvailabilityState.MissingCredentials or ModelAvailabilityState.CredentialStoreError or ModelAvailabilityState.EndpointUnavailable
                    => Color.FromArgb(251, 191, 36),
                _ => Color.FromArgb(148, 163, 184),
            };
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var models = CatalogService.GetVideoCatalogSnapshot(out var meta);
            var match = models.FirstOrDefault(m => string.Equals(m.ModelId, _selectedModel, StringComparison.OrdinalIgnoreCase));

            if (meta.IsFromLiveServer)
            {
                if (match == null)
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Model '{_selectedModel}' not present in current catalog; preserving saved value.");
                else if (match.Availability != ModelAvailabilityState.Ready)
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Model '{_selectedModel}': {RookComponentPickerMenu.FormatAvailabilitySuffix(match.Availability, match.AvailabilityDetail)}");
            }

            // Always emit exact persisted model ID unchanged.
            DA.SetData(0, _selectedModel);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);

            var sub = new ToolStripMenuItem("Select Video Model");
            PopulateVideoChoices(sub.DropDown);
            menu.Items.Add(sub);

            Menu_AppendItem(menu, "Refresh Video Models", (_, _) => _ = CatalogService.ForceRefreshVideoAsync());
        }

        private void OpenModelPopup(Point screenPt)
        {
            if (Locked) return;
            ShowDisposablePopup(screenPt, PopulateVideoChoices);
        }

        private void PopulateVideoChoices(ToolStrip menu)
        {
            var models = CatalogService.GetVideoCatalogSnapshot(out _);
            var choices = RookComponentPickerMenu.BuildGroupedVideoModelChoices(models, _selectedModel);
            PopulateModelMenuItems(
                menu,
                choices,
                _selectedModel,
                chosen => CommitPickerChange("Select Video Model", new[] { chosen }, false),
                "Refresh Models",
                () => _ = CatalogService.ForceRefreshVideoAsync());
        }
    }
}
