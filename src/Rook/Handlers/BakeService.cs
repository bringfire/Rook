using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;

namespace Rook.Handlers
{
    #region DTOs

    internal sealed class BakeRequest
    {
        public List<BakeTargetDto> Targets { get; init; } = new();
        public string LayerName { get; init; } = "RookBake";
        public bool CreateSublayers { get; init; } = true;
        public bool ClearExisting { get; init; }
        public string? ClearMode { get; init; }
    }

    internal sealed class BakeTargetDto
    {
        public string InstanceGuid { get; init; } = "";
        public int OutputIndex { get; init; }
        public string? Nickname { get; init; }
        public List<BakeItem> Items { get; init; } = new();
    }

    internal sealed class BakeItem
    {
        public object? Value { get; init; }
        public string BranchPath { get; init; } = "{0}";
        public int ItemIndex { get; init; }
    }

    internal sealed class BakeResult
    {
        public bool Success { get; init; }
        public string? Error { get; init; }
        public int TotalBaked { get; init; }
        public int TotalAdded { get; init; }
        public int TotalReplaced { get; init; }
        public int TotalUnchanged { get; init; }
        public int TotalRemoved { get; init; }
        public int TotalSkipped { get; init; }
        public List<BakeTargetResult> PerTarget { get; init; } = new();
    }

    internal sealed class BakeTargetResult
    {
        public string InstanceGuid { get; init; } = "";
        public int OutputIndex { get; init; }
        public string? Sublayer { get; init; }
        public int BakedCount { get; init; }
        public int AddedCount { get; init; }
        public int ReplacedCount { get; init; }
        public int UnchangedCount { get; init; }
        public int RemovedCount { get; init; }
        public List<string> BakedIds { get; init; } = new();
        public List<string> GeometryTypes { get; init; } = new();
        public int SkippedCount { get; init; }
        public List<string> SkippedReasons { get; init; } = new();
    }

    internal readonly struct BakeSlotKey : IEquatable<BakeSlotKey>
    {
        public BakeSlotKey(string bakeSource, string branchPath, int itemIndex)
        {
            BakeSource = bakeSource ?? "";
            BranchPath = branchPath ?? "{0}";
            ItemIndex = itemIndex;
        }

        public string BakeSource { get; }
        public string BranchPath { get; }
        public int ItemIndex { get; }

        public bool Equals(BakeSlotKey other) =>
            string.Equals(BakeSource, other.BakeSource, StringComparison.Ordinal) &&
            string.Equals(BranchPath, other.BranchPath, StringComparison.Ordinal) &&
            ItemIndex == other.ItemIndex;

        public override bool Equals(object? obj) => obj is BakeSlotKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(BakeSource);
                hash = (hash * 31) + StringComparer.Ordinal.GetHashCode(BranchPath);
                hash = (hash * 31) + ItemIndex.GetHashCode();
                return hash;
            }
        }
    }

    internal sealed class BakeSlotIndex<T> where T : class
    {
        private readonly List<(T Item, Guid Id)> _entries = new();
        private readonly Dictionary<BakeSlotKey, Queue<int>> _bySlot = new();

        public int Count => _entries.Count;

        public void Add(T item, Guid id, string? bakeSource, string? branchPath, string? itemIndexText)
        {
            int entryIdx = _entries.Count;
            _entries.Add((item, id));
            if (BakeService.TryParseSlotKey(bakeSource, branchPath, itemIndexText, out var key))
            {
                if (!_bySlot.TryGetValue(key, out var queue))
                {
                    queue = new Queue<int>();
                    _bySlot[key] = queue;
                }
                queue.Enqueue(entryIdx);
            }
        }

        public bool TryTakeMatch(BakeSlotKey key, ISet<Guid> matchedIds, out T? item, out Guid id)
        {
            item = null;
            id = Guid.Empty;
            if (!_bySlot.TryGetValue(key, out var queue))
                return false;

            while (queue.Count > 0)
            {
                int idx = queue.Dequeue();
                var entry = _entries[idx];
                if (matchedIds.Add(entry.Id))
                {
                    item = entry.Item;
                    id = entry.Id;
                    return true;
                }
            }
            return false;
        }

        public List<T> GetUnmatched(ISet<Guid> matchedIds)
        {
            var unmatched = new List<T>();
            foreach (var entry in _entries)
            {
                if (!matchedIds.Contains(entry.Id))
                    unmatched.Add(entry.Item);
            }
            return unmatched;
        }
    }

    #endregion

    /// <summary>
    /// RhinoCommon-facing bake service. Accepts raw values and DTOs only —
    /// never sees Grasshopper objects. GrasshopperHandler owns the GH reflection;
    /// this class owns materialization into the Rhino document.
    /// </summary>
    internal enum BakeSlotAction
    {
        Add,
        SkipUnchanged,
        Replace,
    }

    internal static class BakeService
    {
        internal static BakeSlotAction DetermineSlotAction(
            bool hasExistingMatch,
            bool sameLayerTag,
            bool geometryEqual)
        {
            if (!hasExistingMatch)
                return BakeSlotAction.Add;
            return sameLayerTag && geometryEqual
                ? BakeSlotAction.SkipUnchanged
                : BakeSlotAction.Replace;
        }

        internal static bool ValidateTargets(IReadOnlyList<BakeTargetDto> targets, out string? error)
        {
            error = null;
            if (targets.Count == 0)
            {
                error = "No targets to bake";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                string key = $"{target.InstanceGuid.Trim()}:{target.OutputIndex}";
                if (!seen.Add(key))
                {
                    error = $"Duplicate bake target '{target.InstanceGuid}' outputIndex={target.OutputIndex}";
                    return false;
                }
            }
            return true;
        }

        internal static bool ValidateClearMode(BakeRequest request, out string? error)
        {
            error = null;
            if (!string.IsNullOrWhiteSpace(request.ClearMode) &&
                !string.Equals(request.ClearMode, "layer", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.ClearMode, "recreate", StringComparison.OrdinalIgnoreCase))
            {
                error = $"Unsupported clearMode '{request.ClearMode}'. Expected 'layer' or 'recreate'.";
                return false;
            }

            if (request.ClearExisting && !request.CreateSublayers &&
                !string.Equals(request.ClearMode, "layer", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(request.ClearMode, "recreate", StringComparison.OrdinalIgnoreCase))
            {
                error = "clearExisting with createSublayers=false requires clearMode=\"layer\" or clearMode=\"recreate\". " +
                        "Whole-layer clearing must be explicitly opted into.";
                return false;
            }

            return true;
        }

        internal static bool ShouldUseRecreateMode(BakeRequest request) =>
            request.ClearExisting &&
            string.Equals(request.ClearMode, "recreate", StringComparison.OrdinalIgnoreCase);

        internal static bool TryParseSlotKey(
            string? bakeSource,
            string? branchPath,
            string? itemIndexText,
            out BakeSlotKey key)
        {
            key = default;
            if (string.IsNullOrWhiteSpace(bakeSource) || branchPath == null || string.IsNullOrWhiteSpace(itemIndexText))
                return false;
            if (!int.TryParse(itemIndexText!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int itemIdx) || itemIdx < 0)
                return false;

            key = new BakeSlotKey(bakeSource!.Trim(), branchPath.Trim(), itemIdx);
            return true;
        }

        internal static bool AreGeometriesEqual(GeometryBase? a, GeometryBase? b)
        {
            if (a == null || b == null)
                return false;
            if (a.GetType() != b.GetType())
                return false;
            return GeometryBase.GeometryEquals(a, b);
        }

        public static BakeResult Execute(BakeRequest request)
        {
            if (!ValidateTargets(request.Targets, out var targetError))
                return new BakeResult { Success = false, Error = targetError };

            if (!ValidateClearMode(request, out var validationError))
                return new BakeResult { Success = false, Error = validationError };

            var doc = DocumentContext.GetDocument();
            if (doc == null)
                return new BakeResult { Success = false, Error = "No active Rhino document" };

            var bakeTime = DateTime.UtcNow.ToString("o");
            var perTarget = new List<BakeTargetResult>();
            int totalBaked = 0;
            int totalAdded = 0;
            int totalReplaced = 0;
            int totalUnchanged = 0;
            int sharedRemoved = 0;
            int totalSkipped = 0;

            uint undoSerial = doc.BeginUndoRecord("Rook GH Bake");
            try
            {
                // Ensure parent layer exists
                int parentLayerIndex = EnsureLayer(doc, request.LayerName);
                if (parentLayerIndex < 0)
                    return new BakeResult { Success = false, Error = $"Failed to create layer '{request.LayerName}'" };

                if (!request.CreateSublayers && doc.Layers[parentLayerIndex].IsLocked)
                    return new BakeResult { Success = false, Error = $"Target layer is locked: {request.LayerName}" };

                bool recreate = ShouldUseRecreateMode(request);
                BakeSlotIndex<RhinoObject>? sharedSlotIndex = null;
                HashSet<Guid>? sharedMatchedIds = null;

                if (request.ClearExisting && !request.CreateSublayers)
                {
                    if (recreate)
                    {
                        sharedRemoved += ClearObjectsOnLayer(doc, parentLayerIndex);
                    }
                    else
                    {
                        sharedSlotIndex = SnapshotLayerObjects(doc, parentLayerIndex);
                        sharedMatchedIds = new HashSet<Guid>();
                    }
                }

                foreach (var target in request.Targets)
                {
                    var targetResult = BakeTarget(
                        doc,
                        request,
                        target,
                        parentLayerIndex,
                        bakeTime,
                        recreate,
                        sharedSlotIndex,
                        sharedMatchedIds);
                    perTarget.Add(targetResult);
                    totalBaked += targetResult.BakedCount;
                    totalAdded += targetResult.AddedCount;
                    totalReplaced += targetResult.ReplacedCount;
                    totalUnchanged += targetResult.UnchangedCount;
                    totalSkipped += targetResult.SkippedCount;
                }

                if (sharedSlotIndex != null && sharedMatchedIds != null)
                {
                    foreach (var stale in sharedSlotIndex.GetUnmatched(sharedMatchedIds))
                    {
                        if (doc.Objects.Delete(stale, true, true))
                            sharedRemoved++;
                    }
                }

                doc.Views.Redraw();

                int totalRemoved = perTarget.Sum(t => t.RemovedCount) + sharedRemoved;
                return new BakeResult
                {
                    Success = true,
                    TotalBaked = totalBaked,
                    TotalAdded = totalAdded,
                    TotalReplaced = totalReplaced,
                    TotalUnchanged = totalUnchanged,
                    TotalRemoved = totalRemoved,
                    TotalSkipped = totalSkipped,
                    PerTarget = perTarget
                };
            }
            finally
            {
                if (undoSerial > 0)
                    doc.EndUndoRecord(undoSerial);
            }
        }

        private static BakeTargetResult BakeTarget(
            RhinoDoc doc,
            BakeRequest request,
            BakeTargetDto target,
            int parentLayerIndex,
            string bakeTime,
            bool recreate,
            BakeSlotIndex<RhinoObject>? sharedSlotIndex,
            HashSet<Guid>? sharedMatchedIds)
        {
            var bakedIds = new List<string>();
            var geometryTypes = new List<string>();
            var skippedReasons = new List<string>();
            int addedCount = 0;
            int replacedCount = 0;
            int unchangedCount = 0;
            int removedCount = 0;

            // Resolve target layer
            string? sublayerPath = null;
            int targetLayerIndex = parentLayerIndex;

            if (request.CreateSublayers)
            {
                sublayerPath = BuildSublayerPath(request.LayerName, target.Nickname, target.InstanceGuid, target.OutputIndex);
                targetLayerIndex = EnsureSublayerHierarchy(doc, parentLayerIndex, target.Nickname, target.InstanceGuid, target.OutputIndex);

                if (targetLayerIndex < 0)
                {
                    return new BakeTargetResult
                    {
                        InstanceGuid = target.InstanceGuid,
                        OutputIndex = target.OutputIndex,
                        Sublayer = sublayerPath,
                        SkippedCount = target.Items.Count,
                        SkippedReasons = new List<string> { $"Failed to create sublayer: {sublayerPath}" }
                    };
                }
            }

            BakeSlotIndex<RhinoObject>? slotIndex = sharedSlotIndex;
            HashSet<Guid>? matchedIds = sharedMatchedIds;
            string targetLayerPath = sublayerPath ?? request.LayerName;

            if (doc.Layers[targetLayerIndex].IsLocked)
            {
                return new BakeTargetResult
                {
                    InstanceGuid = target.InstanceGuid,
                    OutputIndex = target.OutputIndex,
                    Sublayer = sublayerPath,
                    SkippedCount = target.Items.Count,
                    SkippedReasons = new List<string> { $"Target layer is locked: {targetLayerPath}" }
                };
            }

            if (request.ClearExisting && request.CreateSublayers)
            {
                if (recreate)
                {
                    removedCount += ClearObjectsOnLayer(doc, targetLayerIndex);
                }
                else
                {
                    slotIndex = SnapshotLayerObjects(doc, targetLayerIndex);
                    matchedIds = new HashSet<Guid>();
                }
            }

            // Bake each item
            string bakeSource = $"{target.InstanceGuid}:{target.OutputIndex}";

            foreach (var item in target.Items)
            {
                if (!TryNormalizeBakeGeometry(item.Value, out var geometry, out var sourceType, out var skipReason))
                {
                    skippedReasons.Add($"[{item.BranchPath}][{item.ItemIndex}] {skipReason} (type: {sourceType})");
                    continue;
                }

                var slotKey = new BakeSlotKey(bakeSource, item.BranchPath, item.ItemIndex);
                if (slotIndex != null && matchedIds != null &&
                    slotIndex.TryTakeMatch(slotKey, matchedIds, out var existingObj, out var existingId) &&
                    existingObj != null)
                {
                    bool sameLayerTag = string.Equals(
                        existingObj.Attributes.GetUserString("rook:bake_layer"),
                        targetLayerPath,
                        StringComparison.Ordinal);

                    if (DetermineSlotAction(true, sameLayerTag, AreGeometriesEqual(existingObj.Geometry, geometry)) == BakeSlotAction.SkipUnchanged)
                    {
                        unchangedCount++;
                        bakedIds.Add(existingId.ToString());
                        geometryTypes.Add(sourceType);
                        continue;
                    }

                    var updatedAttrs = existingObj.Attributes.Duplicate();
                    updatedAttrs.LayerIndex = targetLayerIndex;
                    StampBakeMetadata(updatedAttrs, bakeSource, targetLayerPath, bakeTime, item.BranchPath, item.ItemIndex);

                    if (doc.Objects.Replace(existingId, geometry!, true))
                    {
                        doc.Objects.ModifyAttributes(existingId, updatedAttrs, true);
                        replacedCount++;
                        bakedIds.Add(existingId.ToString());
                        geometryTypes.Add(sourceType);
                    }
                    else
                    {
                        // Incompatible ObjectType change (e.g. Curve -> Brep): add before deleting so Add failure never loses the existing object.
                        updatedAttrs.ObjectId = Guid.Empty;
                        var replacementId = doc.Objects.Add(geometry!, updatedAttrs);
                        if (replacementId == Guid.Empty)
                        {
                            skippedReasons.Add($"[{item.BranchPath}][{item.ItemIndex}] Replace and Add fallback failed; preserved existing object {existingId} (type: {sourceType})");
                        }
                        else if (doc.Objects.Delete(existingObj, true, true))
                        {
                            removedCount++;
                            addedCount++;
                            bakedIds.Add(replacementId.ToString());
                            geometryTypes.Add(sourceType);
                        }
                        else
                        {
                            var rollbackObj = doc.Objects.FindId(replacementId);
                            if (rollbackObj != null)
                                doc.Objects.Delete(rollbackObj, true, true);
                            skippedReasons.Add($"[{item.BranchPath}][{item.ItemIndex}] Failed to delete prior object {existingId} during type swap; rolled back replacement (type: {sourceType})");
                        }
                    }
                    continue;
                }

                var attrs = new ObjectAttributes();
                attrs.LayerIndex = targetLayerIndex;
                StampBakeMetadata(attrs, bakeSource, targetLayerPath, bakeTime, item.BranchPath, item.ItemIndex);

                var id = doc.Objects.Add(geometry!, attrs);
                if (id != Guid.Empty)
                {
                    addedCount++;
                    bakedIds.Add(id.ToString());
                    geometryTypes.Add(sourceType);
                }
                else
                {
                    skippedReasons.Add($"[{item.BranchPath}][{item.ItemIndex}] doc.Objects.Add returned empty GUID (type: {sourceType})");
                }
            }

            if (request.ClearExisting && request.CreateSublayers && !recreate &&
                slotIndex != null && matchedIds != null)
            {
                foreach (var stale in slotIndex.GetUnmatched(matchedIds))
                {
                    if (doc.Objects.Delete(stale, true, true))
                        removedCount++;
                }
            }

            return new BakeTargetResult
            {
                InstanceGuid = target.InstanceGuid,
                OutputIndex = target.OutputIndex,
                Sublayer = sublayerPath,
                BakedCount = addedCount + replacedCount + unchangedCount,
                AddedCount = addedCount,
                ReplacedCount = replacedCount,
                UnchangedCount = unchangedCount,
                RemovedCount = removedCount,
                BakedIds = bakedIds,
                GeometryTypes = geometryTypes.Distinct().ToList(),
                SkippedCount = skippedReasons.Count,
                SkippedReasons = skippedReasons
            };
        }

        private static void StampBakeMetadata(
            ObjectAttributes attrs,
            string bakeSource,
            string bakeLayer,
            string bakeTime,
            string branchPath,
            int itemIndex)
        {
            attrs.SetUserString("rook:bake_source", bakeSource);
            attrs.SetUserString("rook:bake_layer", bakeLayer);
            attrs.SetUserString("rook:bake_time", bakeTime);
            attrs.SetUserString("rook:bake_branch", branchPath);
            attrs.SetUserString("rook:bake_item_index", itemIndex.ToString(CultureInfo.InvariantCulture));
        }

        private static BakeSlotIndex<RhinoObject> SnapshotLayerObjects(RhinoDoc doc, int layerIndex)
        {
            var index = new BakeSlotIndex<RhinoObject>();
            var layer = doc.Layers[layerIndex];
            if (layer.IsLocked)
                return index;

            var objects = doc.Objects.FindByLayer(layer);
            if (objects != null)
            {
                foreach (var obj in objects)
                {
                    if (obj == null || obj.IsDeleted || obj.IsLocked || obj.IsReference)
                        continue;

                    index.Add(
                        obj,
                        obj.Id,
                        obj.Attributes.GetUserString("rook:bake_source"),
                        obj.Attributes.GetUserString("rook:bake_branch"),
                        obj.Attributes.GetUserString("rook:bake_item_index"));
                }
            }
            return index;
        }

        #region Geometry Normalization

        /// <summary>
        /// Normalize a raw value from GH VolatileData into a bakeable GeometryBase.
        /// Handles struct-to-class conversions (Line → LineCurve, etc.) and skips
        /// non-geometry data types with explicit reasons.
        /// </summary>
        internal static bool ShouldNormalizeSurfaceToBrep(Type geometryType) =>
            typeof(Surface).IsAssignableFrom(geometryType) &&
            !typeof(Extrusion).IsAssignableFrom(geometryType) &&
            !typeof(ClippingPlaneSurface).IsAssignableFrom(geometryType);

        internal static bool TryNormalizeBakeGeometry(
            object? value,
            out GeometryBase? geometry,
            out string sourceType,
            out string? skipReason)
        {
            geometry = null;
            skipReason = null;

            if (value == null)
            {
                sourceType = "null";
                skipReason = "Null value";
                return false;
            }

            sourceType = value.GetType().Name;

            // Rhino materializes pure Surface subclasses as BrepObject, whereas Extrusion and
            // ClippingPlaneSurface have dedicated native RhinoObject types and must remain untouched.
            if (value is Surface surface && ShouldNormalizeSurfaceToBrep(surface.GetType()))
            {
                if (!surface.IsValid) { skipReason = "Invalid Surface"; return false; }
                var brep = surface.ToBrep();
                if (brep == null || !brep.IsValid) { skipReason = "Surface.ToBrep() returned invalid Brep"; return false; }
                geometry = brep;
                return true;
            }

            // Pass through if already GeometryBase
            if (value is GeometryBase gb)
            {
                if (!gb.IsValid) { skipReason = $"Invalid {sourceType}"; return false; }
                geometry = gb;
                return true;
            }

            // Struct-to-class conversions
            if (value is Line line)
            {
                if (!line.IsValid) { skipReason = "Invalid Line"; return false; }
                geometry = new LineCurve(line);
                return true;
            }

            if (value is Arc arc)
            {
                if (!arc.IsValid) { skipReason = "Invalid Arc"; return false; }
                geometry = new ArcCurve(arc);
                return true;
            }

            if (value is Circle circle)
            {
                if (!circle.IsValid) { skipReason = "Invalid Circle"; return false; }
                geometry = new ArcCurve(circle);
                return true;
            }

            if (value is Box box)
            {
                if (!box.IsValid) { skipReason = "Invalid Box"; return false; }
                geometry = box.ToBrep();
                return true;
            }

            if (value is Point3d pt)
            {
                geometry = new Point(pt);
                return true;
            }

            if (value is Polyline polyline)
            {
                if (!polyline.IsValid) { skipReason = "Invalid Polyline"; return false; }
                geometry = new PolylineCurve(polyline);
                return true;
            }

            if (value is Rectangle3d rect)
            {
                if (!rect.IsValid) { skipReason = "Invalid Rectangle3d"; return false; }
                geometry = rect.ToNurbsCurve();
                return true;
            }

            // Explicit skips with reasons
            if (value is Plane)
            {
                skipReason = "Infinite plane has no canonical bake representation";
                return false;
            }

            if (value is int or double or float or string or bool or decimal or long)
            {
                skipReason = $"Non-geometry data type: {sourceType}";
                return false;
            }

            skipReason = $"Unsupported type: {sourceType}";
            return false;
        }

        #endregion

        #region Layer Helpers

        /// <summary>
        /// Build the deterministic sublayer path. Always includes GUID suffix for stability.
        /// Format: {layerName}::{sanitizedNickname}_{guid8}::O{index}
        /// </summary>
        internal static string BuildSublayerPath(string layerName, string? nickname, string instanceGuid, int outputIndex)
        {
            var sanitized = SanitizeLayerName(nickname ?? "Output");
            var guid8 = instanceGuid.Replace("-", "").Substring(0, Math.Min(8, instanceGuid.Replace("-", "").Length));
            return $"{layerName}::{sanitized}_{guid8}::O{outputIndex}";
        }

        private static string SanitizeLayerName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "Output";

            var chars = name.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (!char.IsLetterOrDigit(chars[i]) && chars[i] != '_' && chars[i] != '-')
                    chars[i] = '_';
            }

            var result = new string(chars).Trim('_');
            return string.IsNullOrEmpty(result) ? "Output" : result;
        }

        private static int EnsureLayer(RhinoDoc doc, string layerName)
        {
            int idx = doc.Layers.FindByFullPath(layerName, -1);
            if (idx >= 0) return idx;

            var layer = new Layer { Name = layerName };
            return doc.Layers.Add(layer);
        }

        /// <summary>
        /// Ensure the full sublayer hierarchy: {layerName}::{mid}::O{index}
        /// where {mid} = {sanitizedNickname}_{guid8}
        /// </summary>
        private static int EnsureSublayerHierarchy(
            RhinoDoc doc,
            int parentLayerIndex,
            string? nickname,
            string instanceGuid,
            int outputIndex)
        {
            // Middle tier: {sanitizedNickname}_{guid8}
            var sanitized = SanitizeLayerName(nickname ?? "Output");
            var guid8 = instanceGuid.Replace("-", "").Substring(0, Math.Min(8, instanceGuid.Replace("-", "").Length));
            string midName = $"{sanitized}_{guid8}";

            int midIndex = FindChildLayer(doc, parentLayerIndex, midName);
            if (midIndex < 0)
            {
                var midLayer = new Layer
                {
                    Name = midName,
                    ParentLayerId = doc.Layers[parentLayerIndex].Id
                };
                midIndex = doc.Layers.Add(midLayer);
                if (midIndex < 0) return -1;
            }

            // Leaf tier: O{index}
            string leafName = $"O{outputIndex}";
            int leafIndex = FindChildLayer(doc, midIndex, leafName);
            if (leafIndex < 0)
            {
                var leafLayer = new Layer
                {
                    Name = leafName,
                    ParentLayerId = doc.Layers[midIndex].Id
                };
                leafIndex = doc.Layers.Add(leafLayer);
            }

            return leafIndex;
        }

        private static int FindChildLayer(RhinoDoc doc, int parentIndex, string childName)
        {
            var parentId = doc.Layers[parentIndex].Id;
            for (int i = 0; i < doc.Layers.Count; i++)
            {
                var layer = doc.Layers[i];
                if (!layer.IsDeleted && layer.ParentLayerId == parentId &&
                    string.Equals(layer.Name, childName, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            return -1;
        }

        private static int ClearObjectsOnLayer(RhinoDoc doc, int layerIndex)
        {
            int removed = 0;
            var layer = doc.Layers[layerIndex];
            if (layer.IsLocked)
                return 0;

            var objects = doc.Objects.FindByLayer(layer);
            if (objects != null)
            {
                foreach (var obj in objects)
                {
                    if (obj == null || obj.IsDeleted || obj.IsLocked || obj.IsReference)
                        continue;
                    if (doc.Objects.Delete(obj, true, true))
                        removed++;
                }
            }
            return removed;
        }

        #endregion
    }
}
