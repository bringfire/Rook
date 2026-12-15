using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class DisplayModePickerComponent : RookPickerComponentBase
    {
        private List<string> _selectedModes = new() { "Rendered" };
        private bool _multiSelect;

        public DisplayModePickerComponent()
            : base(
                "Rook Display Mode",
                "RookDisplayMode",
                "Selects Rhino display mode(s) synchronized from the running Rhino document (single Mode or multi-select Extra passes).")
        {
        }

        public override Guid ComponentGuid => RookPinPalette.DisplayModePickerGuid;
        protected override Bitmap Icon => RookMediaIcons.DisplayModePicker();

        internal IReadOnlyList<string> SelectedModes => _selectedModes;
        internal bool IsMultiSelect => _multiSelect;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddTextParameter("Modes", "Modes", "Selected Rhino display mode name(s).", GH_ParamAccess.list);
        }

        internal override (string[] Values, bool Flag) CapturePickerState()
            => (_selectedModes.ToArray(), _multiSelect);

        public override void ApplyPickerStateWithoutUndo(string[] values, bool flag)
        {
            _multiSelect = flag;
            if (values == null)
            {
                _selectedModes = _multiSelect ? new List<string>() : new List<string> { "Rendered" };
                return;
            }

            if (!_multiSelect)
            {
                _selectedModes = values.Length > 0 && values[0] != null
                    ? new List<string> { values[0] }
                    : new List<string> { "Rendered" };
            }
            else
            {
                // Preserve exact order & explicit empty list in multi-select mode.
                _selectedModes = values.Where(v => v != null).ToList();
            }
        }

        internal void ToggleModeForTest(string mode)
        {
            if (Locked) return;
            var next = new List<string>(_selectedModes);
            if (!_multiSelect)
            {
                next = new List<string> { mode };
            }
            else
            {
                int idx = next.FindIndex(m => string.Equals(m, mode, StringComparison.Ordinal));
                if (idx >= 0) next.RemoveAt(idx);
                else next.Add(mode);
            }
            CommitPickerChange("Toggle Display Mode", next.ToArray(), _multiSelect);
        }

        internal void SetMultiSelectForTest(bool enabled)
        {
            if (Locked || _multiSelect == enabled) return;
            var next = enabled
                ? _selectedModes.ToArray()
                : (_selectedModes.Count > 0 ? new[] { _selectedModes[0] } : new[] { "Rendered" });
            CommitPickerChange("Toggle Multi-Select", next, enabled);
        }

        internal override IReadOnlyList<PickerPillDescriptor> BuildPickerPills()
        {
            var pillValue = !_multiSelect
                ? (_selectedModes.Count > 0 ? _selectedModes[0] : "Rendered")
                : (_selectedModes.Count switch
                {
                    0 => "(None)",
                    1 => _selectedModes[0],
                    _ => $"{_selectedModes[0]} (+{_selectedModes.Count - 1})",
                });

            return new[]
            {
                new PickerPillDescriptor(_multiSelect ? "Modes" : "Mode", pillValue, OpenModePopup),
            };
        }

        internal override string? GetPickerStatusCaption()
        {
            var available = CatalogService.GetDisplayModes();
            int missing = _selectedModes.Count(m => !available.Contains(m, StringComparer.OrdinalIgnoreCase));
            if (missing > 0)
                return _multiSelect ? $"{_selectedModes.Count} modes ({missing} missing)" : "Not installed";

            return _multiSelect
                ? (_selectedModes.Count == 1 ? "1 mode (multi)" : $"{_selectedModes.Count} modes (multi)")
                : "Single mode";
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var available = CatalogService.GetDisplayModes();
            foreach (var m in _selectedModes)
            {
                if (!available.Contains(m, StringComparer.OrdinalIgnoreCase))
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Display mode '{m}' is not installed in this Rhino session; preserving saved value.");
            }

            // Always emit exact persisted modes unchanged (including empty list in multi-select mode).
            DA.SetDataList(0, _selectedModes);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);

            var sub = new ToolStripMenuItem(_multiSelect ? "Select Display Modes" : "Select Display Mode");
            PopulateDisplayModeMenu(sub.DropDown, keepOpenOnMultiClick: false);
            menu.Items.Add(sub);

            Menu_AppendItem(
                menu,
                "Multi-Select Mode (Extra Passes)",
                (_, _) => SetMultiSelectForTest(!_multiSelect),
                enabled: !Locked,
                @checked: _multiSelect);

            if (_multiSelect && _selectedModes.Count > 0)
            {
                Menu_AppendItem(
                    menu,
                    "Clear All Modes",
                    (_, _) => CommitPickerChange("Clear Display Modes", Array.Empty<string>(), true),
                    enabled: !Locked);
            }
        }

        private static readonly object ModeToggleMarker = new();

        internal ContextMenuStrip BuildDisplayModePopupForTest()
        {
            var strip = new ContextMenuStrip();
            PopulateDisplayModeMenu(strip, keepOpenOnMultiClick: true);
            return strip;
        }

        private void OpenModePopup(Point screenPt)
        {
            if (Locked) return;
            ShowDisposablePopup(screenPt, strip => PopulateDisplayModeMenu(strip, keepOpenOnMultiClick: true));
        }

        private void PopulateDisplayModeMenu(ToolStripDropDown menu, bool keepOpenOnMultiClick)
        {
            var available = CatalogService.GetDisplayModes();
            bool suppressCloseOnce = false;

            if (keepOpenOnMultiClick && _multiSelect)
            {
                // In WinForms, ToolStripDropDown.ItemClicked fires BEFORE ToolStripItem.OnClick.
                menu.ItemClicked += (_, e) =>
                {
                    if (_multiSelect && ReferenceEquals(e.ClickedItem?.Tag, ModeToggleMarker))
                        suppressCloseOnce = true;
                };
                menu.Closing += (_, e) =>
                {
                    if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked && suppressCloseOnce)
                    {
                        e.Cancel = true;
                        suppressCloseOnce = false;
                    }
                };
            }

            foreach (var custom in _selectedModes)
            {
                if (!available.Contains(custom, StringComparer.OrdinalIgnoreCase))
                {
                    var missingItem = new ToolStripMenuItem($"{custom} (Not installed)")
                    {
                        Checked = true,
                        Tag = ModeToggleMarker,
                    };
                    var capturedCustom = custom;
                    missingItem.Click += (_, _) =>
                    {
                        if (_multiSelect)
                        {
                            ToggleModeForTest(capturedCustom);
                            missingItem.Checked = _selectedModes.Contains(capturedCustom, StringComparer.Ordinal);
                        }
                    };
                    menu.Items.Add(missingItem);
                }
            }

            foreach (var mode in available)
            {
                bool isSelected = _selectedModes.Contains(mode, StringComparer.Ordinal);
                var item = new ToolStripMenuItem(mode)
                {
                    Checked = isSelected,
                    Tag = ModeToggleMarker,
                };
                var captured = mode;
                item.Click += (_, _) =>
                {
                    if (_multiSelect)
                    {
                        ToggleModeForTest(captured);
                        item.Checked = _selectedModes.Contains(captured, StringComparer.Ordinal);
                    }
                    else
                    {
                        CommitPickerChange("Select Display Mode", new[] { captured }, false);
                    }
                };
                menu.Items.Add(item);
            }

            if (_multiSelect)
            {
                menu.Items.Add(new ToolStripSeparator());
                var doneItem = new ToolStripMenuItem("Done");
                doneItem.Click += (_, _) =>
                {
                    suppressCloseOnce = false;
                    menu.Close(ToolStripDropDownCloseReason.ItemClicked);
                };
                menu.Items.Add(doneItem);
            }
        }
    }
}
