using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;

namespace Rook.GhMedia.UI
{
    internal interface IPickerDocumentAdapter
    {
        void AddObject(IGH_DocumentObject obj, bool update);
        void RecordAddObjectEvent(string name, IGH_DocumentObject obj);
        void RecordPersistentDataEvent<T>(string name, GH_PersistentParam<T> param) where T : class, IGH_Goo;
        void Modified();
    }

    internal sealed class GhPickerDocumentAdapter : IPickerDocumentAdapter
    {
        private readonly GH_Document _doc;

        public GhPickerDocumentAdapter(GH_Document doc)
            => _doc = doc ?? throw new ArgumentNullException(nameof(doc));

        public void AddObject(IGH_DocumentObject obj, bool update) => _doc.AddObject(obj, update);
        public void RecordAddObjectEvent(string name, IGH_DocumentObject obj) => _doc.UndoUtil.RecordAddObjectEvent(name, obj);
        public void RecordPersistentDataEvent<T>(string name, GH_PersistentParam<T> param) where T : class, IGH_Goo
            => _doc.UndoUtil.RecordPersistentDataEvent(name, param);
        public void Modified() => _doc.Modified();
    }

    internal static class PickerDocumentHooks
    {
        private static readonly ConditionalWeakTable<IGH_DocumentObject, IPickerDocumentAdapter> TestAdapters = new();

        internal static void AttachForTest(IGH_DocumentObject obj, IPickerDocumentAdapter adapter)
        {
            TestAdapters.Remove(obj);
            TestAdapters.Add(obj, adapter);
        }

        internal static void DetachForTest(IGH_DocumentObject obj) => TestAdapters.Remove(obj);

        internal static IPickerDocumentAdapter? Resolve(IGH_DocumentObject? obj)
        {
            if (obj == null) return null;
            var doc = obj.OnPingDocument();
            if (doc != null)
                return new GhPickerDocumentAdapter(doc);
            return TestAdapters.TryGetValue(obj, out var adapter) ? adapter : null;
        }
    }

    internal readonly record struct ValueListChoiceEntry(
        string DisplayName,
        string ValueKey,
        bool IsInteger = false,
        int? IntegerValue = null);

    /// <summary>
    /// Creates properly quoted, initialized, recipe-preserving <see cref="GH_ValueList"/> nodes
    /// (DropDown or CheckList) wired upstream of existing component inputs with atomic undo.
    /// </summary>
    internal static class RookValueListSpawner
    {
        private static readonly GH_Path RootPath = new(0);

        /// <summary>
        /// Escapes a string literal for Grasshopper's <c>GH_ExpressionParser.SolveStringContinuation</c>
        /// by doubling embedded quotes inside outer quotes.
        /// </summary>
        internal static string QuoteStringExpression(string? value)
        {
            var raw = value ?? string.Empty;
            return "\"" + raw.Replace("\"", "\"\"") + "\"";
        }

        internal static bool CanSpawnValueList(
            IGH_Component? owner,
            IGH_Param? param,
            bool allowEmptyUnset,
            out string? disabledReason)
        {
            disabledReason = null;
            if (owner == null || param == null)
            {
                disabledReason = "Parameter unavailable";
                return false;
            }

            if (PickerDocumentHooks.Resolve(owner) == null)
            {
                disabledReason = "Component is not attached to a document";
                return false;
            }

            if (owner.Locked)
            {
                disabledReason = "Component is locked";
                return false;
            }

            if (param.SourceCount > 0)
            {
                disabledReason = "Pin is wired upstream";
                return false;
            }

            int pathCount;
            IList<GH_Path> paths;
            int dataCount;

            if (param is Param_String strParam)
            {
                pathCount = strParam.PersistentData.PathCount;
                paths = strParam.PersistentData.Paths;
                dataCount = strParam.PersistentData.DataCount;
            }
            else if (param is Param_Integer intParam)
            {
                pathCount = intParam.PersistentData.PathCount;
                paths = intParam.PersistentData.Paths;
                dataCount = intParam.PersistentData.DataCount;
            }
            else
            {
                disabledReason = "Unsupported parameter type for Value List";
                return false;
            }

            if (pathCount > 1)
            {
                disabledReason = "Multiple persistent branches cannot be represented by one Value List";
                return false;
            }

            if (pathCount == 1 && !paths[0].IsCoincident(RootPath))
            {
                disabledReason = $"Non-root persistent path {paths[0]} cannot be preserved by a Value List";
                return false;
            }

            if (param.Access == GH_ParamAccess.item && dataCount > 1)
            {
                disabledReason = "Multiple persistent values cannot be represented by one Value List";
                return false;
            }

            if (!allowEmptyUnset && dataCount == 0)
            {
                disabledReason = "Set an explicit value first";
                return false;
            }

            if (!allowEmptyUnset && param is Param_String spEmpty)
            {
                var firstStr = spEmpty.PersistentData.AllData(true).FirstOrDefault() as GH_String;
                if (firstStr == null || string.IsNullOrWhiteSpace(firstStr.Value))
                {
                    disabledReason = "Set an explicit value first";
                    return false;
                }
            }

            if (param.Access == GH_ParamAccess.list && param is Param_String listStrParam)
            {
                var seenListItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var goo in listStrParam.PersistentData.AllData(true))
                {
                    var key = (goo as GH_String)?.Value ?? string.Empty;
                    if (!seenListItems.Add(key))
                    {
                        disabledReason = "Duplicate persistent entries cannot be represented by a CheckList";
                        return false;
                    }
                }
            }

            return true;
        }

        internal static bool TrySpawnValueList(
            IGH_Component owner,
            IGH_Param param,
            IReadOnlyList<ValueListChoiceEntry> catalogEntries,
            bool isCheckList,
            bool allowEmptyUnset,
            IReadOnlyList<string> savedValues,
            bool hasExplicitSavedValue,
            out GH_ValueList? spawnedList,
            out string? failureReason)
        {
            spawnedList = null;
            if (!CanSpawnValueList(owner, param, allowEmptyUnset, out failureReason))
                return false;

            var doc = PickerDocumentHooks.Resolve(owner);
            if (doc == null)
            {
                failureReason = "Component is not attached to a document";
                return false;
            }

            bool isIntParam = param is Param_Integer;

            var vl = new GH_ValueList
            {
                NickName = $"{owner.NickName}.{param.NickName}",
                ListMode = isCheckList ? GH_ValueListMode.CheckList : GH_ValueListMode.DropDown,
            };

            // GH_ValueList constructor seeds default items; clear before populating.
            vl.ListItems.Clear();

            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            var catalogByKey = new Dictionary<string, ValueListChoiceEntry>(StringComparer.Ordinal);
            foreach (var entry in catalogEntries)
            {
                if (!catalogByKey.ContainsKey(entry.ValueKey))
                    catalogByKey[entry.ValueKey] = entry;
            }

            if (isCheckList)
            {
                // Preserve exact saved order first for CheckList outputs, unselected catalog entries after.
                foreach (var saved in savedValues)
                {
                    var key = saved ?? string.Empty;
                    if (!seenKeys.Add(key))
                        continue;

                    string display = catalogByKey.TryGetValue(key, out var match)
                        ? match.DisplayName
                        : (string.IsNullOrEmpty(key) ? "(Empty)" : $"{key} (saved)");

                    string expr = isIntParam ? key : QuoteStringExpression(key);
                    var item = new GH_ValueListItem(display, expr) { Selected = true };
                    vl.ListItems.Add(item);
                }

                foreach (var entry in catalogEntries)
                {
                    if (!seenKeys.Add(entry.ValueKey))
                        continue;

                    string expr = entry.IsInteger
                        ? (entry.IntegerValue?.ToString(CultureInfo.InvariantCulture) ?? entry.ValueKey)
                        : QuoteStringExpression(entry.ValueKey);
                    var item = new GH_ValueListItem(entry.DisplayName, expr) { Selected = false };
                    vl.ListItems.Add(item);
                }
            }
            else
            {
                string targetKey = hasExplicitSavedValue && savedValues.Count > 0
                    ? (savedValues[0] ?? string.Empty)
                    : string.Empty;

                if (hasExplicitSavedValue && !catalogByKey.ContainsKey(targetKey))
                {
                    string savedDisplay = string.IsNullOrEmpty(targetKey) ? "(Empty)" : $"{targetKey} (saved)";
                    string expr = isIntParam ? targetKey : QuoteStringExpression(targetKey);
                    vl.ListItems.Add(new GH_ValueListItem(savedDisplay, expr));
                    seenKeys.Add(targetKey);
                }

                foreach (var entry in catalogEntries)
                {
                    if (!seenKeys.Add(entry.ValueKey))
                        continue;

                    string expr = entry.IsInteger
                        ? (entry.IntegerValue?.ToString(CultureInfo.InvariantCulture) ?? entry.ValueKey)
                        : QuoteStringExpression(entry.ValueKey);
                    vl.ListItems.Add(new GH_ValueListItem(entry.DisplayName, expr));
                }

                if (vl.ListItems.Count > 0)
                {
                    int matchIdx = -1;
                    for (int i = 0; i < vl.ListItems.Count; i++)
                    {
                        var itemVal = EvaluateItemValueString(vl.ListItems[i]);
                        if (string.Equals(itemVal, targetKey, StringComparison.Ordinal))
                        {
                            matchIdx = i;
                            break;
                        }
                    }

                    if (matchIdx >= 0)
                        vl.SelectItem(matchIdx);
                    else if (!hasExplicitSavedValue)
                    {
                        // Pre-select empty default item if present.
                        for (int i = 0; i < vl.ListItems.Count; i++)
                        {
                            var itemVal = EvaluateItemValueString(vl.ListItems[i]);
                            if (string.IsNullOrEmpty(itemVal))
                            {
                                vl.SelectItem(i);
                                break;
                            }
                        }
                    }
                }
            }

            vl.CreateAttributes();
            var anchor = param.Attributes != null
                ? param.Attributes.InputGrip
                : (owner.Attributes?.Pivot ?? new PointF(200f, 200f));
            vl.Attributes.Pivot = new PointF(anchor.X - 180f, anchor.Y - 12f);

            doc.AddObject(vl, false);
            param.AddSource(vl);
            doc.RecordAddObjectEvent($"Create {param.NickName} Value List", vl);
            doc.Modified();
            vl.ExpireSolution(false);
            owner.ExpireSolution(true);

            spawnedList = vl;
            return true;
        }

        private static string EvaluateItemValueString(GH_ValueListItem item)
        {
            try
            {
                var goo = item.Value;
                if (goo is GH_String gs) return gs.Value ?? string.Empty;
                if (goo is GH_Integer gi) return gi.Value.ToString(CultureInfo.InvariantCulture);
                return goo?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
