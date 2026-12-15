using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Rhino;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    /// <summary>
    /// Shared lightweight base for dark inline dropdown pickers under <c>Rook → Presets</c>.
    /// Does not inherit <see cref="MediaComponentBase"/> and adds zero Run/Freeze/preview overhead.
    /// </summary>
    public abstract class RookPickerComponentBase : GH_Component, IRookPickerPillHost, IRookPickerUndoHost, IDisposable
    {
        private RookPickerCatalogService _catalogService;
        private volatile bool _subscribed;
        private volatile bool _disposed;
        private int _lifecycleGeneration;
        private string? _lastKnownCaption;

        internal Action<RookPickerUndoAction>? TestOnUndoRecorded { get; set; }
        internal Action<Action>? TestUiDispatcherOverride { get; set; }

        protected RookPickerComponentBase(
            string name,
            string nickname,
            string description)
            : base(name, nickname, description, "Rook", "Presets")
        {
            _catalogService = RookPickerCatalogService.Shared;
        }

        public override GH_Exposure Exposure => GH_Exposure.primary;

        internal RookPickerCatalogService CatalogService => _catalogService;

        internal void SetCatalogServiceForTest(RookPickerCatalogService service)
        {
            if (service == null) throw new ArgumentNullException(nameof(service));
            bool wasSubscribed = _subscribed;
            UnsubscribeCatalog();
            _catalogService = service;
            if (wasSubscribed && !_disposed && PickerDocumentHooks.Resolve(this) != null)
                SubscribeCatalog();
        }

        public override void CreateAttributes()
        {
            m_attributes = new RookPickerAttributes(this);
            OnAttributesChanged();
            OnPingDocument()?.DestroyAttributeCache();
        }

        protected virtual bool SubscribeToImageCatalog => false;
        protected virtual bool SubscribeToVideoCatalog => false;

        IReadOnlyList<PickerPillDescriptor> IRookPickerPillHost.GetPickerPills() => BuildPickerPills();
        string? IRookPickerPillHost.PickerStatusCaption => GetPickerStatusCaption();
        Color IRookPickerPillHost.PickerStatusColor => GetPickerStatusColor();

        internal abstract IReadOnlyList<PickerPillDescriptor> BuildPickerPills();
        internal virtual string? GetPickerStatusCaption() => null;
        internal virtual Color GetPickerStatusColor() => Color.FromArgb(148, 163, 184);

        internal abstract (string[] Values, bool Flag) CapturePickerState();
        public abstract void ApplyPickerStateWithoutUndo(string[] values, bool flag);

        public override void AddedToDocument(GH_Document document)
        {
            base.AddedToDocument(document);
            HandleAddedToDocument();
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            HandleRemovedFromDocument();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            base.DocumentContextChanged(document, context);
            HandleDocumentContextChanged(context);
        }

        internal void SimulateAddedToDocumentForTest() => HandleAddedToDocument();
        internal void SimulateRemovedFromDocumentForTest() => HandleRemovedFromDocument();
        internal void SimulateDocumentContextChangedForTest(GH_DocumentContext context) => HandleDocumentContextChanged(context);

        private void HandleAddedToDocument()
        {
            System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
            _disposed = false;
            _lastKnownCaption = GetPickerStatusCaption();
            SubscribeCatalog();
        }

        private void HandleRemovedFromDocument()
        {
            System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
            _disposed = true;
            UnsubscribeCatalog();
        }

        private void HandleDocumentContextChanged(GH_DocumentContext context)
        {
            switch (context)
            {
                case GH_DocumentContext.Loaded:
                case GH_DocumentContext.Open:
                    System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
                    _disposed = false;
                    SubscribeCatalog();
                    break;
                case GH_DocumentContext.Unloaded:
                    System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
                    UnsubscribeCatalog();
                    break;
                case GH_DocumentContext.Close:
                    System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
                    _disposed = true;
                    UnsubscribeCatalog();
                    break;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            UnsubscribeCatalog();
            GC.SuppressFinalize(this);
        }

        private void SubscribeCatalog()
        {
            if (_subscribed || _disposed) return;
            if (SubscribeToImageCatalog)
                _catalogService.ImageCatalogUpdated += OnCatalogUpdated;
            if (SubscribeToVideoCatalog)
                _catalogService.VideoCatalogUpdated += OnCatalogUpdated;
            _subscribed = SubscribeToImageCatalog || SubscribeToVideoCatalog;
        }

        private void UnsubscribeCatalog()
        {
            if (!_subscribed) return;
            _catalogService.ImageCatalogUpdated -= OnCatalogUpdated;
            _catalogService.VideoCatalogUpdated -= OnCatalogUpdated;
            _subscribed = false;
        }

        private void OnCatalogUpdated(object? sender, EventArgs e)
        {
            if (_disposed || !_subscribed)
                return;

            int capturedGen = System.Threading.Volatile.Read(ref _lifecycleGeneration);

            void ApplyDisplayRefresh()
            {
                if (_disposed
                    || !_subscribed
                    || System.Threading.Volatile.Read(ref _lifecycleGeneration) != capturedGen
                    || PickerDocumentHooks.Resolve(this) == null)
                {
                    return;
                }

                var newCaption = GetPickerStatusCaption();
                if (!string.Equals(newCaption, _lastKnownCaption, StringComparison.Ordinal))
                {
                    _lastKnownCaption = newCaption;
                    m_attributes?.ExpireLayout();
                }

                // Never expire solution or downstream outputs on catalog refresh completion.
                OnDisplayExpired(true);
            }

            if (TestUiDispatcherOverride != null)
            {
                TestUiDispatcherOverride(ApplyDisplayRefresh);
                return;
            }

            try
            {
                RhinoApp.InvokeOnUiThread((Action)ApplyDisplayRefresh);
            }
            catch
            {
                // Headless or shutting-down Rhino host can skip UI dispatch safely.
            }
        }

        protected static void ShowDisposablePopup(Point screenPt, Action<ContextMenuStrip> populate)
        {
            var strip = new ContextMenuStrip();
            bool shown = false;
            try
            {
                populate(strip);
                strip.Closed += (_, _) =>
                {
                    try
                    {
                        if (strip.IsHandleCreated && !strip.IsDisposed)
                            strip.BeginInvoke((Action)(() => strip.Dispose()));
                        else
                            strip.Dispose();
                    }
                    catch
                    {
                        try { strip.Dispose(); } catch { }
                    }
                };
                strip.Show(screenPt);
                shown = true;
            }
            finally
            {
                if (!shown && !strip.IsDisposed)
                    strip.Dispose();
            }
        }

        internal void CommitPickerChange(string undoName, string[] newValues, bool newFlag)
        {
            if (Locked) return;

            var (oldValues, oldFlag) = CapturePickerState();
            ApplyPickerStateWithoutUndo(newValues, newFlag);

            var undoAction = new RookPickerUndoAction(InstanceGuid, oldValues, newValues, oldFlag, newFlag);
            TestOnUndoRecorded?.Invoke(undoAction);

            var doc = OnPingDocument();
            if (doc != null)
            {
                RecordUndoEvent(undoName, undoAction);
                doc.Modified();
            }
            else
            {
                PickerDocumentHooks.Resolve(this)?.Modified();
            }

            _lastKnownCaption = GetPickerStatusCaption();
            m_attributes?.ExpireLayout();
            ExpireSolution(true);
        }

        public override bool Write(GH_IWriter writer)
        {
            var (values, flag) = CapturePickerState();
            writer.SetInt32("RookPicker_ValueCount", values.Length);
            for (int i = 0; i < values.Length; i++)
                writer.SetString($"RookPicker_Value_{i}", values[i] ?? string.Empty);
            writer.SetBoolean("RookPicker_Flag", flag);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("RookPicker_ValueCount"))
            {
                int count = Math.Clamp(reader.GetInt32("RookPicker_ValueCount"), 0, 1024);
                var values = new string[count];
                for (int i = 0; i < count; i++)
                    values[i] = reader.ItemExists($"RookPicker_Value_{i}") ? reader.GetString($"RookPicker_Value_{i}") ?? string.Empty : string.Empty;
                bool flag = reader.ItemExists("RookPicker_Flag") && reader.GetBoolean("RookPicker_Flag");
                ApplyPickerStateWithoutUndo(values, flag);
            }

            return base.Read(reader);
        }

        internal static void PopulateModelMenuItems(
            ToolStrip menu,
            IReadOnlyList<MenuChoiceItem> choices,
            string? currentSelection,
            Action<string> onSelected,
            string refreshLabel,
            Action onRefresh)
        {
            if (!string.IsNullOrWhiteSpace(currentSelection)
                && !AnyChoiceMatches(choices, currentSelection!))
            {
                var saved = new ToolStripMenuItem($"{currentSelection} (saved)") { Checked = true };
                var capturedSaved = currentSelection!;
                saved.Click += (_, _) => onSelected(capturedSaved);
                menu.Items.Add(saved);
                menu.Items.Add(new ToolStripSeparator());
            }

            string? lastGroup = null;
            foreach (var choice in choices)
            {
                if (!string.IsNullOrEmpty(choice.GroupHeader)
                    && !string.Equals(choice.GroupHeader, lastGroup, StringComparison.Ordinal))
                {
                    if (lastGroup != null)
                        menu.Items.Add(new ToolStripSeparator());
                    menu.Items.Add(new ToolStripMenuItem($"— {choice.GroupHeader} —") { Enabled = false });
                    lastGroup = choice.GroupHeader;
                }

                var item = new ToolStripMenuItem(choice.Label)
                {
                    Checked = choice.IsChecked,
                    Enabled = choice.IsEnabled,
                };
                var captured = choice.RawValue;
                item.Click += (_, _) => onSelected(captured);
                menu.Items.Add(item);
            }

            menu.Items.Add(new ToolStripSeparator());
            var refreshItem = new ToolStripMenuItem(refreshLabel);
            refreshItem.Click += (_, _) => onRefresh();
            menu.Items.Add(refreshItem);
        }

        private static bool AnyChoiceMatches(IReadOnlyList<MenuChoiceItem> choices, string selection)
        {
            foreach (var c in choices)
            {
                if (string.Equals(c.RawValue, selection, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
