using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Components;
using Grasshopper2.Components.Standard;
using Grasshopper2.Data;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.UI;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino;
using Rook.Gh2.Support;
using EtoPointF = Eto.Drawing.PointF;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;
using SysAction = System.Action;

namespace Rook.Gh2
{
    public static class Gh2CanvasOrderPlanner
    {
        public static List<(Guid Id, int TargetIndex)> SortTargets(IReadOnlyDictionary<Guid, int> replaceTargetIndices) =>
            replaceTargetIndices
                .OrderBy(kv => kv.Value)
                .ThenBy(kv => kv.Key)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();

        public static Dictionary<Guid, int> ComputeTargetsFromReferenceOrder(
            IReadOnlyList<Guid> currentCanvasOrder,
            IReadOnlyList<Guid> referenceOrder,
            IReadOnlySet<Guid> replacedIds,
            bool fullOrderWhenReferencePresent)
        {
            var currentIndexById = new Dictionary<Guid, int>();
            for (var i = 0; i < currentCanvasOrder.Count; i++)
            {
                currentIndexById[currentCanvasOrder[i]] = i;
            }

            var survivingRef = referenceOrder.Where(id => currentIndexById.ContainsKey(id)).ToList();
            var targets = new Dictionary<Guid, int>();
            for (var desiredIdx = 0; desiredIdx < survivingRef.Count; desiredIdx++)
            {
                var id = survivingRef[desiredIdx];
                var curIdx = currentIndexById[id];
                if (replacedIds.Contains(id) || (fullOrderWhenReferencePresent && curIdx != desiredIdx))
                {
                    targets[id] = desiredIdx;
                }
            }

            return targets;
        }

        public static bool ShouldSkipUntrackedDepartureFallback(
            IReadOnlyList<Guid> currentCanvasOrder,
            IReadOnlyDictionary<Guid, int> lastKnownIndices)
        {
            foreach (var id in currentCanvasOrder)
            {
                if (!lastKnownIndices.ContainsKey(id))
                {
                    return true;
                }
            }
            return false;
        }

        public static Dictionary<Guid, int> ComputeAnchorRelativeTargets(
            IReadOnlyList<Guid> currentCanvasOrder,
            IReadOnlyList<Guid> referenceOrder,
            IReadOnlySet<Guid> replacedIds)
        {
            var currentIndexById = new Dictionary<Guid, int>(currentCanvasOrder.Count);
            for (var i = 0; i < currentCanvasOrder.Count; i++)
            {
                if (!currentIndexById.ContainsKey(currentCanvasOrder[i]))
                {
                    currentIndexById[currentCanvasOrder[i]] = i;
                }
            }

            var survivingSet = new HashSet<Guid>(currentCanvasOrder);
            var baseOrder = currentCanvasOrder.Where(id => !replacedIds.Contains(id)).ToList();
            var nonReplacedSet = new HashSet<Guid>(baseOrder);

            var replacedInRefOrder = new List<Guid>();
            var seenReplaced = new HashSet<Guid>();
            for (var i = 0; i < referenceOrder.Count; i++)
            {
                var id = referenceOrder[i];
                if (replacedIds.Contains(id) && survivingSet.Contains(id) && seenReplaced.Add(id))
                {
                    replacedInRefOrder.Add(id);
                }
            }
            foreach (var id in currentCanvasOrder)
            {
                if (replacedIds.Contains(id) && seenReplaced.Add(id))
                {
                    replacedInRefOrder.Add(id);
                }
            }

            var refIndexById = new Dictionary<Guid, int>(referenceOrder.Count);
            for (var i = 0; i < referenceOrder.Count; i++)
            {
                if (!refIndexById.ContainsKey(referenceOrder[i]))
                {
                    refIndexById[referenceOrder[i]] = i;
                }
            }

            foreach (var rid in replacedInRefOrder)
            {
                var preferredDestIdx = baseOrder.Count;
                if (currentIndexById.TryGetValue(rid, out var curRidIdx))
                {
                    for (var k = 0; k < baseOrder.Count; k++)
                    {
                        if (nonReplacedSet.Contains(baseOrder[k]) &&
                            currentIndexById.TryGetValue(baseOrder[k], out var baseCurIdx) &&
                            baseCurIdx > curRidIdx)
                        {
                            preferredDestIdx = k;
                            break;
                        }
                    }
                }

                var insertIdx = preferredDestIdx;
                if (refIndexById.TryGetValue(rid, out var rIdx))
                {
                    var basePosById = new Dictionary<Guid, int>(baseOrder.Count);
                    for (var i = 0; i < baseOrder.Count; i++)
                    {
                        basePosById[baseOrder[i]] = i;
                    }

                    var prevNonReplacedBound = 0;
                    for (var j = rIdx - 1; j >= 0; j--)
                    {
                        var cand = referenceOrder[j];
                        if (nonReplacedSet.Contains(cand) && basePosById.TryGetValue(cand, out var pos))
                        {
                            prevNonReplacedBound = pos + 1;
                            break;
                        }
                    }

                    var prevReplacedBound = 0;
                    for (var j = rIdx - 1; j >= 0; j--)
                    {
                        var cand = referenceOrder[j];
                        if (replacedIds.Contains(cand) && basePosById.TryGetValue(cand, out var pos))
                        {
                            prevReplacedBound = pos + 1;
                            break;
                        }
                    }

                    var prevBound = Math.Max(prevNonReplacedBound, prevReplacedBound);
                    var nextNonReplacedBound = baseOrder.Count;
                    for (var j = rIdx + 1; j < referenceOrder.Count; j++)
                    {
                        var cand = referenceOrder[j];
                        if (nonReplacedSet.Contains(cand) && basePosById.TryGetValue(cand, out var pos))
                        {
                            nextNonReplacedBound = pos;
                            break;
                        }
                    }

                    if (prevBound <= nextNonReplacedBound)
                    {
                        insertIdx = Math.Clamp(preferredDestIdx, prevBound, nextNonReplacedBound);
                    }
                    else
                    {
                        insertIdx = Math.Clamp(preferredDestIdx, Math.Min(prevReplacedBound, baseOrder.Count), baseOrder.Count);
                    }
                }

                baseOrder.Insert(insertIdx, rid);
            }

            var targets = new Dictionary<Guid, int>();
            for (var i = 0; i < baseOrder.Count; i++)
            {
                if (replacedIds.Contains(baseOrder[i]))
                {
                    targets[baseOrder[i]] = i;
                }
            }
            return targets;
        }

        public static List<Guid> SimulateAscendingReplaceRepair(
            IReadOnlyList<Guid> postUndoOrder,
            IReadOnlyDictionary<Guid, int> replaceTargetIndices)
        {
            var working = new List<Guid>(postUndoOrder);
            var sorted = SortTargets(replaceTargetIndices)
                .Where(entry => working.Contains(entry.Id))
                .ToList();
            if (sorted.Count == 0)
            {
                return working;
            }

            foreach (var (id, _) in sorted)
            {
                working.Remove(id);
            }

            foreach (var (id, targetIdx) in sorted)
            {
                var clamped = Math.Clamp(targetIdx, 0, working.Count);
                working.Insert(clamped, id);
            }

            return working;
        }
    }
}
