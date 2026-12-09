using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadXrefService
    {
        private const int MaxXrefNestingDepth = 16;
        private static readonly TimeSpan XrefTimeout = TimeSpan.FromMilliseconds(10000);
        private readonly AutoCadApiDispatcher dispatcher;

        public AutoCadXrefService(AutoCadApiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public CadApiResponse GetXrefs(CadXrefsRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            var budget = XrefTimeout - TimeSpan.FromMilliseconds(250);
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteGetXrefs(request, stopwatch, budget),
                    XrefTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out reading AutoCAD xrefs: {ex.Message}",
                    503);
            }
        }

        private static CadApiResponse ExecuteGetXrefs(
            CadXrefsRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var summary,
                out var error))
            {
                return error!;
            }

            var db = doc!.Database;
            var pageXrefs = new List<CadXrefNodeInfo>();

            using var tr = db.TransactionManager.StartTransaction();
            CheckExecutionBudget(stopwatch, budget);
            using var graph = db.GetHostDwgXrefGraph(request.IncludeGhosts);
            var hostNode = graph.HostDrawing;
            var nodeCount = graph.NumNodes;

            var entries = new List<(XrefGraphNode Node, BlockTableRecord? Btr)>(Math.Max(0, nodeCount - 1));
            for (var i = 0; i < nodeCount; i++)
            {
                if ((i & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (graph.GetXrefNode(i) is not XrefGraphNode node ||
                    IsHostRootNode(i, node, hostNode, db))
                {
                    continue;
                }

                if (node.BlockTableRecordId.IsNull)
                {
                    entries.Add((node, null));
                    continue;
                }

                if (tr.GetObject(node.BlockTableRecordId, OpenMode.ForRead) is BlockTableRecord btr)
                {
                    entries.Add((node, btr));
                }
            }

            var totalXrefs = entries.Count;
            var pagedEntries = entries.Skip(request.Offset).Take(request.Limit).ToList();
            var targetBtrIds = pagedEntries
                .Where(e => e.Btr != null)
                .Select(e => e.Btr!.ObjectId)
                .ToHashSet();

            var insertionsByBtrId = request.IncludeInsertions && targetBtrIds.Count > 0
                ? CollectXrefInsertions(tr, db, targetBtrIds, request.MaxInsertionsPerXref, stopwatch, budget)
                : new Dictionary<ObjectId, XrefInsertionBucket>();

            foreach (var (node, btr) in pagedEntries)
            {
                CheckExecutionBudget(stopwatch, budget);
                var parentNames = new List<string>();
                for (var p = 0; p < node.NumIn; p++)
                {
                    if ((p & 31) == 0)
                    {
                        CheckExecutionBudget(stopwatch, budget);
                    }
                    if (node.In(p) is XrefGraphNode parentNode && !string.IsNullOrWhiteSpace(parentNode.Name))
                    {
                        parentNames.Add(parentNode.Name);
                    }
                }

                var childNames = new List<string>();
                for (var c = 0; c < node.NumOut; c++)
                {
                    if ((c & 31) == 0)
                    {
                        CheckExecutionBudget(stopwatch, budget);
                    }
                    if (node.Out(c) is XrefGraphNode childNode && !string.IsNullOrWhiteSpace(childNode.Name))
                    {
                        childNames.Add(childNode.Name);
                    }
                }

                if (btr == null)
                {
                    pageXrefs.Add(new CadXrefNodeInfo
                    {
                        Name = node.Name ?? string.Empty,
                        Path = string.Empty,
                        ResolvedPath = string.Empty,
                        PathType = "none",
                        ReferenceType = "unknown",
                        Status = NormalizeXrefStatus(node.XrefStatus),
                        IsNested = node.IsNested,
                        ParentNames = parentNames,
                        ChildNames = childNames,
                        TotalInsertions = request.IncludeInsertions ? 0 : null,
                        InsertionsTruncated = request.IncludeInsertions ? false : null,
                        Insertions = Array.Empty<CadXrefInsertionInfo>(),
                    });
                    continue;
                }

                var rawPath = btr.PathName ?? string.Empty;
                var resolvedPath = string.Empty;
                try
                {
                    resolvedPath = node.Database?.Filename ?? btr.GetXrefDatabase(false)?.Filename ?? string.Empty;
                }
                catch
                {
                    resolvedPath = string.Empty;
                }

                List<CadXrefInsertionInfo> insertions;
                int? totalInsertions;
                bool? insertionsTruncated;
                if (!request.IncludeInsertions)
                {
                    insertions = new List<CadXrefInsertionInfo>();
                    totalInsertions = null;
                    insertionsTruncated = null;
                }
                else if (insertionsByBtrId.TryGetValue(btr.ObjectId, out var bucket))
                {
                    insertions = bucket.Items;
                    totalInsertions = bucket.TotalCount;
                    insertionsTruncated = bucket.TotalCount > bucket.Items.Count;
                }
                else
                {
                    insertions = new List<CadXrefInsertionInfo>();
                    totalInsertions = 0;
                    insertionsTruncated = false;
                }

                pageXrefs.Add(new CadXrefNodeInfo
                {
                    Name = node.Name ?? btr.Name ?? string.Empty,
                    Path = rawPath,
                    ResolvedPath = resolvedPath,
                    PathType = ClassifyPathType(rawPath),
                    ReferenceType = btr.IsFromOverlayReference ? "overlay" : "attach",
                    Status = NormalizeXrefStatus(node.XrefStatus),
                    IsNested = node.IsNested,
                    ParentNames = parentNames,
                    ChildNames = childNames,
                    TotalInsertions = totalInsertions,
                    InsertionsTruncated = insertionsTruncated,
                    Insertions = insertions,
                });
            }

            tr.Commit();

            return CadApiResponse.Ok(new CadXrefsResponse
            {
                Document = summary!,
                XrefCount = pageXrefs.Count,
                TotalXrefs = totalXrefs,
                Truncated = totalXrefs > request.Offset + pageXrefs.Count,
                Xrefs = pageXrefs,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        private sealed class XrefInsertionBucket
        {
            public List<CadXrefInsertionInfo> Items { get; } = new List<CadXrefInsertionInfo>();
            public int TotalCount { get; set; }
        }

        private static bool IsHostRootNode(
            int index,
            XrefGraphNode node,
            XrefGraphNode? hostNode,
            Database db)
        {
            return index == 0 ||
                   ReferenceEquals(node, hostNode) ||
                   node.Equals(hostNode) ||
                   ReferenceEquals(node.Database, db) ||
                   node.XrefStatus == XrefStatus.NotAnXref;
        }

        private static Dictionary<ObjectId, XrefInsertionBucket> CollectXrefInsertions(
            Transaction tr,
            Database db,
            HashSet<ObjectId> targetBtrIds,
            int maxInsertionsPerXref,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            var result = new Dictionary<ObjectId, XrefInsertionBucket>();
            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable blockTable)
            {
                return result;
            }

            var iterCount = 0;
            foreach (ObjectId btrId in blockTable)
            {
                if ((++iterCount & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (btrId.IsNull || btrId.IsErased || tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord hostBtr)
                {
                    continue;
                }

                // Traverse host layouts as roots so nested xrefs inside ordinary blocks receive
                // their real model/paper-space host placements instead of definition-local coordinates.
                if (hostBtr.IsFromExternalReference || !hostBtr.IsLayout)
                {
                    continue;
                }

                var rootOwnerSpace = ResolveOwnerSpaceName(tr, hostBtr.ObjectId, db.BlockTableId);
                var stack = new HashSet<ObjectId> { hostBtr.ObjectId };
                CollectNestedXrefInsertions(
                    tr,
                    hostBtr,
                    rootOwnerSpace,
                    parentTransform: Matrix3d.Identity,
                    parentHandleChain: null,
                    depth: 0,
                    stack,
                    targetBtrIds,
                    maxInsertionsPerXref,
                    stopwatch,
                    budget,
                    result);
            }

            return result;
        }

        private static void CollectNestedXrefInsertions(
            Transaction tr,
            BlockTableRecord container,
            string rootOwnerSpace,
            Matrix3d parentTransform,
            string? parentHandleChain,
            int depth,
            HashSet<ObjectId> visitedStack,
            HashSet<ObjectId> targetBtrIds,
            int maxInsertionsPerXref,
            Stopwatch stopwatch,
            TimeSpan budget,
            Dictionary<ObjectId, XrefInsertionBucket> result)
        {
            CheckExecutionBudget(stopwatch, budget);
            if (depth >= MaxXrefNestingDepth)
            {
                return;
            }

            var iterCount = 0;
            foreach (ObjectId entId in container)
            {
                if ((++iterCount & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (entId.IsNull || entId.IsErased || tr.GetObject(entId, OpenMode.ForRead) is not BlockReference blockRef ||
                    blockRef.BlockTableRecord.IsNull)
                {
                    continue;
                }

                if (tr.GetObject(blockRef.BlockTableRecord, OpenMode.ForRead) is not BlockTableRecord targetBtr)
                {
                    continue;
                }

                var refHandle = AutoCadDocumentResolver.FormatHandle(blockRef.Handle);
                var handleChain = string.IsNullOrEmpty(parentHandleChain)
                    ? refHandle
                    : $"{parentHandleChain}>{refHandle}";

                var combinedTransform = depth == 0
                    ? blockRef.BlockTransform
                    : parentTransform * blockRef.BlockTransform;

                if (targetBtr.IsFromExternalReference)
                {
                    if (targetBtrIds.Contains(targetBtr.ObjectId))
                    {
                        if (!result.TryGetValue(targetBtr.ObjectId, out var bucket))
                        {
                            bucket = new XrefInsertionBucket();
                            result[targetBtr.ObjectId] = bucket;
                        }

                        bucket.TotalCount++;
                        if (bucket.Items.Count < maxInsertionsPerXref)
                        {
                            CadXrefInsertionInfo insertion;
                            if (depth == 0)
                            {
                                insertion = new CadXrefInsertionInfo
                                {
                                    Handle = handleChain,
                                    OwnerSpace = rootOwnerSpace,
                                    Layer = blockRef.Layer ?? string.Empty,
                                    InsertionPoint = new[] { blockRef.Position.X, blockRef.Position.Y, blockRef.Position.Z },
                                    Rotation = blockRef.Rotation,
                                    Scale = new[] { blockRef.ScaleFactors.X, blockRef.ScaleFactors.Y, blockRef.ScaleFactors.Z },
                                    Transform = combinedTransform.ToArray(),
                                };
                            }
                            else
                            {
                                var matrix16 = combinedTransform.ToArray();
                                DecomposeTransformMatrix(matrix16, out _, out var scale, out var rotationRad);
                                var hostPos = blockRef.Position.TransformBy(parentTransform);
                                insertion = new CadXrefInsertionInfo
                                {
                                    Handle = handleChain,
                                    OwnerSpace = rootOwnerSpace,
                                    Layer = blockRef.Layer ?? string.Empty,
                                    InsertionPoint = new[] { hostPos.X, hostPos.Y, hostPos.Z },
                                    Rotation = rotationRad,
                                    Scale = scale,
                                    Transform = matrix16,
                                };
                            }

                            bucket.Items.Add(insertion);
                        }
                    }

                    if (!visitedStack.Contains(targetBtr.ObjectId))
                    {
                        visitedStack.Add(targetBtr.ObjectId);
                        try
                        {
                            CollectNestedXrefInsertions(
                                tr,
                                targetBtr,
                                rootOwnerSpace,
                                combinedTransform,
                                handleChain,
                                depth + 1,
                                visitedStack,
                                targetBtrIds,
                                maxInsertionsPerXref,
                                stopwatch,
                                budget,
                                result);
                        }
                        finally
                        {
                            visitedStack.Remove(targetBtr.ObjectId);
                        }
                    }
                }
                else if (!targetBtr.IsLayout && !visitedStack.Contains(targetBtr.ObjectId))
                {
                    visitedStack.Add(targetBtr.ObjectId);
                    try
                    {
                        CollectNestedXrefInsertions(
                            tr,
                            targetBtr,
                            rootOwnerSpace,
                            combinedTransform,
                            handleChain,
                            depth + 1,
                            visitedStack,
                            targetBtrIds,
                            maxInsertionsPerXref,
                            stopwatch,
                            budget,
                            result);
                    }
                    finally
                    {
                        visitedStack.Remove(targetBtr.ObjectId);
                    }
                }
            }
        }

        private static void CheckExecutionBudget(Stopwatch stopwatch, TimeSpan budget)
        {
            if (stopwatch.Elapsed >= budget)
            {
                throw new TimeoutException(
                    $"AutoCAD xref enumeration exceeded execution time budget ({budget.TotalMilliseconds:0} ms) on the UI thread.");
            }
        }

        internal static string ResolveOwnerSpaceName(Transaction tr, ObjectId ownerId, ObjectId blockTableId)
        {
            if (ownerId.IsNull)
            {
                return string.Empty;
            }

            if (tr.GetObject(ownerId, OpenMode.ForRead) is not BlockTableRecord ownerBtr)
            {
                return string.Empty;
            }

            if (ownerBtr.IsLayout && !ownerBtr.LayoutId.IsNull)
            {
                if (tr.GetObject(ownerBtr.LayoutId, OpenMode.ForRead) is Layout layout)
                {
                    if (string.Equals(layout.LayoutName, "Model", StringComparison.OrdinalIgnoreCase))
                    {
                        return "model_space";
                    }

                    return "paper_space:" + layout.LayoutName;
                }
            }

            if (string.Equals(ownerBtr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase))
            {
                return "model_space";
            }

            return "block:" + (ownerBtr.Name ?? string.Empty);
        }

        internal static string ClassifyPathType(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "none";
            }

            var trimmed = path!.Trim().Replace('/', '\\');
            if (trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':'))
            {
                return "absolute";
            }

            return trimmed.Contains('\\') ? "relative" : "saved_path_only";
        }

        internal static string NormalizeXrefStatus(XrefStatus status)
        {
            return status switch
            {
                XrefStatus.Resolved => "resolved",
                XrefStatus.Unloaded => "unloaded",
                XrefStatus.Unreferenced => "unreferenced",
                XrefStatus.FileNotFound => "file_not_found",
                XrefStatus.Unresolved => "unresolved",
                XrefStatus.NotAnXref => "not_an_xref",
                _ => "unknown",
            };
        }

        internal static void DecomposeTransformMatrix(
            double[] matrix16,
            out double[] insertionPoint,
            out double[] scale,
            out double rotationRadians)
        {
            if (matrix16 == null || matrix16.Length != 16)
            {
                insertionPoint = new[] { 0.0, 0.0, 0.0 };
                scale = new[] { 1.0, 1.0, 1.0 };
                rotationRadians = 0.0;
                return;
            }

            // Matrix3d.ToArray() is row-major: column 3 holds translation, columns 0..2 hold basis vectors.
            insertionPoint = new[] { matrix16[3], matrix16[7], matrix16[11] };

            var sx = Math.Sqrt(matrix16[0] * matrix16[0] + matrix16[4] * matrix16[4] + matrix16[8] * matrix16[8]);
            var sy = Math.Sqrt(matrix16[1] * matrix16[1] + matrix16[5] * matrix16[5] + matrix16[9] * matrix16[9]);
            var sz = Math.Sqrt(matrix16[2] * matrix16[2] + matrix16[6] * matrix16[6] + matrix16[10] * matrix16[10]);

            // Preserve mirror sign when the 3x3 linear part has negative determinant.
            var det =
                matrix16[0] * (matrix16[5] * matrix16[10] - matrix16[6] * matrix16[9]) -
                matrix16[1] * (matrix16[4] * matrix16[10] - matrix16[6] * matrix16[8]) +
                matrix16[2] * (matrix16[4] * matrix16[9] - matrix16[5] * matrix16[8]);

            if (det < 0)
            {
                sx = -sx;
                scale = new[] { sx, sy, sz };
                rotationRadians = Math.Abs(sx) > 1e-12 ? Math.Atan2(-matrix16[4], -matrix16[0]) : 0.0;
                return;
            }

            scale = new[] { sx, sy, sz };
            rotationRadians = sx > 1e-12 ? Math.Atan2(matrix16[4], matrix16[0]) : 0.0;
        }
    }
}
