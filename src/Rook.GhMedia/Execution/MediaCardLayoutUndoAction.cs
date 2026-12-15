using System;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Undo;
using Rook.GhMedia.Components;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Execution
{
    /// <summary>
    /// Undo/Redo record for non-solving media card layout edits (preview collapse toggle &amp; card resize).
    /// Restores full layout state, expires attributes layout/display without triggering a solution recompute,
    /// and marks the owning Grasshopper document modified.
    /// </summary>
    public sealed class MediaCardLayoutUndoAction : GH_UndoAction
    {
        private Guid _componentId;
        private float _oldWidth;
        private float _oldHeight;
        private bool _oldCollapsed;
        private float _newWidth;
        private float _newHeight;
        private bool _newCollapsed;

        public MediaCardLayoutUndoAction()
        {
        }

        public MediaCardLayoutUndoAction(
            Guid componentId,
            float oldWidth,
            float oldHeight,
            bool oldCollapsed,
            float newWidth,
            float newHeight,
            bool newCollapsed)
        {
            _componentId = componentId;
            _oldWidth = oldWidth;
            _oldHeight = oldHeight;
            _oldCollapsed = oldCollapsed;
            _newWidth = newWidth;
            _newHeight = newHeight;
            _newCollapsed = newCollapsed;
        }

        public override bool ExpiresSolution => false;
        public override bool ExpiresDisplay => true;

        internal Guid ComponentId => _componentId;
        internal float OldWidth => _oldWidth;
        internal float OldHeight => _oldHeight;
        internal bool OldCollapsed => _oldCollapsed;
        internal float NewWidth => _newWidth;
        internal float NewHeight => _newHeight;
        internal bool NewCollapsed => _newCollapsed;

        internal static void ApplyState(
            MediaComponentBase component,
            float cardWidth,
            float cardHeight,
            bool isPreviewCollapsed)
        {
            if (component == null) throw new ArgumentNullException(nameof(component));
            if (component.Attributes is MediaComponentAttributes attrs)
                attrs.CancelActiveInteraction(null);

            component.ApplyLayoutStateWithoutUndo(cardWidth, cardHeight, isPreviewCollapsed);
            component.Attributes?.ExpireLayout();
            component.OnDisplayExpired(true);
        }

        internal void ApplyUndoToComponentForTest(MediaComponentBase component)
            => ApplyState(component, _oldWidth, _oldHeight, _oldCollapsed);

        internal void ApplyRedoToComponentForTest(MediaComponentBase component)
            => ApplyState(component, _newWidth, _newHeight, _newCollapsed);

        protected override void Internal_Undo(GH_Document doc)
        {
            if (doc?.FindObject(_componentId, true) is not MediaComponentBase component)
                return;

            ApplyState(component, _oldWidth, _oldHeight, _oldCollapsed);
            doc.Modified();
        }

        protected override void Internal_Redo(GH_Document doc)
        {
            if (doc?.FindObject(_componentId, true) is not MediaComponentBase component)
                return;

            ApplyState(component, _newWidth, _newHeight, _newCollapsed);
            doc.Modified();
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetGuid("ComponentId", _componentId);
            writer.SetDouble("OldW", _oldWidth);
            writer.SetDouble("OldH", _oldHeight);
            writer.SetBoolean("OldCollapsed", _oldCollapsed);
            writer.SetDouble("NewW", _newWidth);
            writer.SetDouble("NewH", _newHeight);
            writer.SetBoolean("NewCollapsed", _newCollapsed);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("ComponentId"))
                _componentId = reader.GetGuid("ComponentId");
            if (reader.ItemExists("OldW"))
                _oldWidth = (float)reader.GetDouble("OldW");
            if (reader.ItemExists("OldH"))
                _oldHeight = (float)reader.GetDouble("OldH");
            if (reader.ItemExists("OldCollapsed"))
                _oldCollapsed = reader.GetBoolean("OldCollapsed");
            if (reader.ItemExists("NewW"))
                _newWidth = (float)reader.GetDouble("NewW");
            if (reader.ItemExists("NewH"))
                _newHeight = (float)reader.GetDouble("NewH");
            if (reader.ItemExists("NewCollapsed"))
                _newCollapsed = reader.GetBoolean("NewCollapsed");
            return base.Read(reader);
        }
    }
}
