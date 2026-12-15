using System;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Undo;

namespace Rook.GhMedia.Execution
{
    internal interface IRookPickerUndoHost : IGH_DocumentObject
    {
        void ApplyPickerStateWithoutUndo(string[] values, bool flag);
    }

    /// <summary>
    /// Serializable undo/redo action for Rook Preset picker components (<c>Rook → Presets</c>).
    /// Uses <see cref="ExpiresSolution"/> = <c>true</c> and <c>component.ExpireSolution(false)</c>
    /// so <see cref="GH_UndoServer"/> schedules a single clean downstream recomputation on undo/redo.
    /// </summary>
    public sealed class RookPickerUndoAction : GH_UndoAction
    {
        private Guid _componentId;
        private string[] _oldValues = Array.Empty<string>();
        private string[] _newValues = Array.Empty<string>();
        private bool _oldFlag;
        private bool _newFlag;

        public RookPickerUndoAction()
        {
        }

        public RookPickerUndoAction(
            Guid componentId,
            string[] oldValues,
            string[] newValues,
            bool oldFlag,
            bool newFlag)
        {
            _componentId = componentId;
            _oldValues = oldValues != null ? (string[])oldValues.Clone() : Array.Empty<string>();
            _newValues = newValues != null ? (string[])newValues.Clone() : Array.Empty<string>();
            _oldFlag = oldFlag;
            _newFlag = newFlag;
        }

        public override bool ExpiresSolution => true;
        public override bool ExpiresDisplay => true;

        internal Guid ComponentId => _componentId;
        internal string[] OldValues => (string[])_oldValues.Clone();
        internal string[] NewValues => (string[])_newValues.Clone();
        internal bool OldFlag => _oldFlag;
        internal bool NewFlag => _newFlag;

        internal static void ApplyState(
            IRookPickerUndoHost host,
            string[] values,
            bool flag)
        {
            if (host == null) throw new ArgumentNullException(nameof(host));
            host.ApplyPickerStateWithoutUndo(values, flag);
            host.Attributes?.ExpireLayout();
            host.ExpireSolution(false);
        }

        internal void ApplyUndoToComponentForTest(IRookPickerUndoHost host)
            => ApplyState(host, _oldValues, _oldFlag);

        internal void ApplyRedoToComponentForTest(IRookPickerUndoHost host)
            => ApplyState(host, _newValues, _newFlag);

        protected override void Internal_Undo(GH_Document doc)
        {
            if (doc?.FindObject(_componentId, false) is not IRookPickerUndoHost host)
                return;

            ApplyState(host, _oldValues, _oldFlag);
            doc.Modified();
        }

        protected override void Internal_Redo(GH_Document doc)
        {
            if (doc?.FindObject(_componentId, false) is not IRookPickerUndoHost host)
                return;

            ApplyState(host, _newValues, _newFlag);
            doc.Modified();
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetGuid("ComponentId", _componentId);
            WriteStringArray(writer, "OldValues", _oldValues);
            WriteStringArray(writer, "NewValues", _newValues);
            writer.SetBoolean("OldFlag", _oldFlag);
            writer.SetBoolean("NewFlag", _newFlag);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("ComponentId"))
                _componentId = reader.GetGuid("ComponentId");
            _oldValues = ReadStringArray(reader, "OldValues");
            _newValues = ReadStringArray(reader, "NewValues");
            if (reader.ItemExists("OldFlag"))
                _oldFlag = reader.GetBoolean("OldFlag");
            if (reader.ItemExists("NewFlag"))
                _newFlag = reader.GetBoolean("NewFlag");
            return base.Read(reader);
        }

        private static void WriteStringArray(GH_IWriter writer, string prefix, string[] values)
        {
            writer.SetInt32($"{prefix}_Count", values.Length);
            for (int i = 0; i < values.Length; i++)
                writer.SetString($"{prefix}_{i}", values[i] ?? string.Empty);
        }

        private static string[] ReadStringArray(GH_IReader reader, string prefix)
        {
            if (!reader.ItemExists($"{prefix}_Count"))
                return Array.Empty<string>();

            int count = Math.Clamp(reader.GetInt32($"{prefix}_Count"), 0, 1024);
            var arr = new string[count];
            for (int i = 0; i < count; i++)
                arr[i] = reader.ItemExists($"{prefix}_{i}") ? reader.GetString($"{prefix}_{i}") ?? string.Empty : string.Empty;
            return arr;
        }
    }
}
