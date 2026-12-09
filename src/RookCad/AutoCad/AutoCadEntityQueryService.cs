using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadEntityQueryService
    {
        private const int MaxXrefNestingDepth = 16;
        private static readonly TimeSpan QueryTimeout = TimeSpan.FromMilliseconds(15000);
        private static readonly TimeSpan InfoTimeout = TimeSpan.FromMilliseconds(10000);

        private static readonly IReadOnlyDictionary<string, string[]> EntityTypeAliases =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["text"] = new[] { "DBText", "MText" },
                ["dbtext"] = new[] { "DBText" },
                ["mtext"] = new[] { "MText" },
                ["lwpolyline"] = new[] { "Polyline" },
                ["pline"] = new[] { "Polyline" },
                ["polyline"] = new[] { "Polyline", "Polyline2d", "Polyline3d" },
                ["block"] = new[] { "BlockReference" },
                ["insert"] = new[] { "BlockReference" },
                ["blockreference"] = new[] { "BlockReference" },
            };

        private readonly AutoCadApiDispatcher dispatcher;

        public AutoCadEntityQueryService(AutoCadApiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public CadApiResponse QueryEntities(CadQueryEntitiesRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            var budget = QueryTimeout - TimeSpan.FromMilliseconds(250);
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteQueryEntities(request, stopwatch, budget),
                    QueryTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out querying AutoCAD entities: {ex.Message}",
                    503);
            }
        }

        public CadApiResponse EntityInfo(CadEntityInfoRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var stopwatch = Stopwatch.StartNew();
            var budget = InfoTimeout - TimeSpan.FromMilliseconds(250);
            try
            {
                return dispatcher.InvokeOnApplicationContextAsync(
                    () => ExecuteEntityInfo(request, stopwatch, budget),
                    InfoTimeout).GetAwaiter().GetResult();
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"Timed out reading AutoCAD entity info: {ex.Message}",
                    503);
            }
        }

        private static CadApiResponse ExecuteQueryEntities(
            CadQueryEntitiesRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error))
            {
                return error!;
            }

            var db = doc!.Database;
            var spacesToVisit = request.Spaces != null && request.Spaces.Count > 0
                ? request.Spaces
                : new[] { "model_space" };

            var page = new List<CadEntityRecord>(Math.Min(request.Limit, 256));
            var totalMatched = 0;
            var xrefsTraversed = new List<string>();
            var xrefSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using var tr = db.TransactionManager.StartTransaction();
            var spaceTargets = CollectSpaceTargets(tr, db, spacesToVisit, stopwatch, budget);

            foreach (var (spaceLabel, btr) in spaceTargets)
            {
                CheckExecutionBudget(stopwatch, budget);
                var visitedStack = new HashSet<ObjectId> { btr.ObjectId };
                TraverseSpaceOrXref(
                    tr,
                    db,
                    docSummary!,
                    btr,
                    spaceLabel,
                    parentTransform: Matrix3d.Identity,
                    sourceDwgPath: docSummary!.Path,
                    inXref: false,
                    emitDirectEntities: true,
                    xrefChain: null,
                    hostXrefHandle: null,
                    depth: 0,
                    visitedStack,
                    request,
                    stopwatch,
                    budget,
                    xrefSeen,
                    xrefsTraversed,
                    ref totalMatched,
                    page);
            }

            tr.Commit();

            return CadApiResponse.Ok(new CadQueryEntitiesResponse
            {
                Document = docSummary!,
                TotalMatched = totalMatched,
                ReturnedCount = page.Count,
                Offset = request.Offset,
                Limit = request.Limit,
                Truncated = totalMatched > request.Offset + page.Count,
                XrefsTraversed = xrefsTraversed,
                Entities = page,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        private static CadApiResponse ExecuteEntityInfo(
            CadEntityInfoRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var docSummary,
                out var error))
            {
                return error!;
            }

            var db = doc!.Database;
            using var tr = db.TransactionManager.StartTransaction();

            if (string.IsNullOrWhiteSpace(request.HostXrefName) && string.IsNullOrWhiteSpace(request.HostXrefHandle))
            {
                if (!AutoCadDocumentResolver.TryResolveHostEntityId(db, request.Handle, out var entityId) ||
                    tr.GetObject(entityId, OpenMode.ForRead) is not Entity entity ||
                    entity.IsErased)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.EntityNotFound,
                        $"AutoCAD entity handle '{request.Handle}' was not found in '{docSummary!.Name}'.",
                        404);
                }

                var ownerBtr = ResolveOwningBlockTableRecord(tr, entity.OwnerId);
                if (ownerBtr == null || ownerBtr.IsFromExternalReference || ownerBtr.IsDependent)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.EntityNotFound,
                        $"AutoCAD entity handle '{request.Handle}' is not a host entity in '{docSummary!.Name}'. Provide hostXrefName/hostXrefHandle for xref entities.",
                        404);
                }

                var space = AutoCadXrefService.ResolveOwnerSpaceName(tr, ownerBtr.ObjectId, db.BlockTableId);
                if (!string.IsNullOrWhiteSpace(request.Space) &&
                    !MatchesSpace(space, new[] { request.Space! }))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.EntityNotFound,
                        $"AutoCAD entity handle '{request.Handle}' is in '{space}', not requested space '{request.Space}'.",
                        404);
                }

                var record = BuildEntityRecord(
                    tr,
                    entity,
                    docSummary!,
                    docSummary!.Path,
                    space,
                    Matrix3d.Identity,
                    inXref: false,
                    hostXrefName: null,
                    hostXrefHandle: null,
                    includeGeometrySummary: true,
                    includeXdata: true);

                tr.Commit();
                return CadApiResponse.Ok(new CadEntityInfoResponse
                {
                    Document = docSummary!,
                    Entity = record,
                    ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            // Look up inside an xref insertion matching hostXrefName and/or hostXrefHandle.
            var found = FindEntityInXref(tr, db, docSummary!, request, stopwatch, budget);
            if (found == null)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.EntityNotFound,
                    $"AutoCAD xref entity handle '{request.Handle}' was not found for hostXrefName='{request.HostXrefName ?? "*"}' hostXrefHandle='{request.HostXrefHandle ?? "*"}'.",
                    404);
            }

            tr.Commit();
            return CadApiResponse.Ok(new CadEntityInfoResponse
            {
                Document = docSummary!,
                Entity = found,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        private static CadEntityRecord? FindEntityInXref(
            Transaction tr,
            Database db,
            CadOpenDocumentSummary docSummary,
            CadEntityInfoRequest request,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable blockTable)
            {
                return null;
            }

            if (!AutoCadDocumentResolver.TryParseHexHandle(request.Handle, out var targetHandleNum))
            {
                return null;
            }

            foreach (ObjectId btrId in blockTable)
            {
                CheckExecutionBudget(stopwatch, budget);
                if (btrId.IsNull || btrId.IsErased ||
                    tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord spaceBtr ||
                    spaceBtr.IsFromExternalReference ||
                    spaceBtr.IsDependent ||
                    (!spaceBtr.IsLayout && spaceBtr.IsAnonymous))
                {
                    continue;
                }

                var spaceName = ResolveContainerSpaceLabel(tr, spaceBtr);
                if (spaceName == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(request.Space) &&
                    !MatchesSpace(spaceName, new[] { request.Space! }))
                {
                    continue;
                }

                var stack = new HashSet<ObjectId> { spaceBtr.ObjectId };
                var match = FindEntityInXrefRecursive(
                    tr,
                    docSummary,
                    spaceBtr,
                    spaceName,
                    Matrix3d.Identity,
                    xrefChain: null,
                    hostXrefHandle: null,
                    emitDirectEntities: true,
                    depth: 0,
                    stack,
                    request,
                    targetHandleNum,
                    stopwatch,
                    budget);
                if (match != null)
                {
                    return match;
                }
            }

            return null;
        }

        private static CadEntityRecord? FindEntityInXrefRecursive(
            Transaction tr,
            CadOpenDocumentSummary docSummary,
            BlockTableRecord container,
            string spaceName,
            Matrix3d parentTransform,
            string? xrefChain,
            string? hostXrefHandle,
            bool emitDirectEntities,
            int depth,
            HashSet<ObjectId> stack,
            CadEntityInfoRequest request,
            long targetHandleNum,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            CheckExecutionBudget(stopwatch, budget);
            if (depth > MaxXrefNestingDepth)
            {
                return null;
            }

            var iterCount = 0;
            foreach (ObjectId id in container)
            {
                if ((++iterCount & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (id.IsNull || id.IsErased || tr.GetObject(id, OpenMode.ForRead) is not Entity entity)
                {
                    continue;
                }

                if (emitDirectEntities && xrefChain != null && entity.Handle.Value == targetHandleNum)
                {
                    var leafName = SplitLeafXrefName(xrefChain);
                    var chainMatches = MatchesXrefNameFilter(leafName, xrefChain, string.IsNullOrWhiteSpace(request.HostXrefName) ? null : new[] { request.HostXrefName! });
                    var handleMatches = MatchesHostXrefHandle(hostXrefHandle, request.HostXrefHandle);

                    if (chainMatches && handleMatches)
                    {
                        var sourcePath = ReadBtrSourcePath(container, docSummary.Path);
                        return BuildEntityRecord(
                            tr,
                            entity,
                            docSummary,
                            sourcePath,
                            spaceName,
                            parentTransform,
                            inXref: true,
                            hostXrefName: xrefChain,
                            hostXrefHandle: hostXrefHandle,
                            includeGeometrySummary: true,
                            includeXdata: true);
                    }
                }

                if (depth < MaxXrefNestingDepth && entity is BlockReference blockRef && !blockRef.BlockTableRecord.IsNull)
                {
                    if (tr.GetObject(blockRef.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord targetBtr &&
                        !stack.Contains(targetBtr.ObjectId))
                    {
                        var nextHandleSegment = AutoCadDocumentResolver.FormatHandle(blockRef.Handle);
                        var nextHostHandle = string.IsNullOrEmpty(hostXrefHandle)
                            ? nextHandleSegment
                            : $"{hostXrefHandle}>{nextHandleSegment}";
                        var combined = parentTransform * blockRef.BlockTransform;

                        if (targetBtr.IsFromExternalReference)
                        {
                            if (targetBtr.XrefStatus == XrefStatus.Resolved)
                            {
                                var nextName = targetBtr.Name ?? string.Empty;
                                var nextChain = string.IsNullOrEmpty(xrefChain) ? nextName : $"{xrefChain}>{nextName}";
                                stack.Add(targetBtr.ObjectId);
                                try
                                {
                                    var found = FindEntityInXrefRecursive(
                                        tr,
                                        docSummary,
                                        targetBtr,
                                        spaceName,
                                        combined,
                                        nextChain,
                                        nextHostHandle,
                                        emitDirectEntities: true,
                                        depth + 1,
                                        stack,
                                        request,
                                        targetHandleNum,
                                        stopwatch,
                                        budget);
                                    if (found != null)
                                    {
                                        return found;
                                    }
                                }
                                finally
                                {
                                    stack.Remove(targetBtr.ObjectId);
                                }
                            }
                        }
                        else if (!targetBtr.IsLayout)
                        {
                            stack.Add(targetBtr.ObjectId);
                            try
                            {
                                var found = FindEntityInXrefRecursive(
                                    tr,
                                    docSummary,
                                    targetBtr,
                                    spaceName,
                                    combined,
                                    xrefChain,
                                    nextHostHandle,
                                    emitDirectEntities: false,
                                    depth + 1,
                                    stack,
                                    request,
                                    targetHandleNum,
                                    stopwatch,
                                    budget);
                                if (found != null)
                                {
                                    return found;
                                }
                            }
                            finally
                            {
                                stack.Remove(targetBtr.ObjectId);
                            }
                        }
                    }
                }
            }

            return null;
        }

        private static string? ResolveContainerSpaceLabel(Transaction tr, BlockTableRecord btr)
        {
            if (string.Equals(btr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase))
            {
                return "model_space";
            }

            if (btr.IsLayout && !btr.LayoutId.IsNull && tr.GetObject(btr.LayoutId, OpenMode.ForRead) is Layout layout)
            {
                return "paper_space:" + layout.LayoutName;
            }

            if (!btr.IsLayout && !btr.IsAnonymous)
            {
                return "block:" + btr.Name;
            }

            return null;
        }

        private static IReadOnlyList<(string SpaceLabel, BlockTableRecord Btr)> CollectSpaceTargets(
            Transaction tr,
            Database db,
            IReadOnlyList<string> requestedSpaces,
            Stopwatch stopwatch,
            TimeSpan budget)
        {
            var results = new List<(string SpaceLabel, BlockTableRecord Btr)>();
            var seen = new HashSet<ObjectId>();

            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable blockTable)
            {
                return results;
            }

            var iterCount = 0;
            foreach (ObjectId btrId in blockTable)
            {
                if ((++iterCount & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (btrId.IsNull || btrId.IsErased || tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr)
                {
                    continue;
                }

                if (btr.IsFromExternalReference || btr.IsDependent)
                {
                    continue;
                }

                var spaceLabel = ResolveContainerSpaceLabel(tr, btr);
                if (spaceLabel == null)
                {
                    continue;
                }

                if (MatchesSpace(spaceLabel, requestedSpaces) && seen.Add(btr.ObjectId))
                {
                    results.Add((spaceLabel, btr));
                }
            }

            return results;
        }

        private static void TraverseSpaceOrXref(
            Transaction tr,
            Database db,
            CadOpenDocumentSummary docSummary,
            BlockTableRecord btr,
            string spaceLabel,
            Matrix3d parentTransform,
            string sourceDwgPath,
            bool inXref,
            bool emitDirectEntities,
            string? xrefChain,
            string? hostXrefHandle,
            int depth,
            HashSet<ObjectId> visitedStack,
            CadQueryEntitiesRequest request,
            Stopwatch stopwatch,
            TimeSpan budget,
            HashSet<string> xrefSeen,
            List<string> xrefsTraversed,
            ref int totalMatched,
            List<CadEntityRecord> page)
        {
            CheckExecutionBudget(stopwatch, budget);
            if (depth > MaxXrefNestingDepth)
            {
                return;
            }

            var hasXdataFilter = !string.IsNullOrWhiteSpace(request.XdataApp) ||
                !string.IsNullOrWhiteSpace(request.XdataKey);
            var xrefMatchesSelf = !inXref ||
                MatchesXrefNameFilter(SplitLeafXrefName(xrefChain), xrefChain ?? string.Empty, request.XrefNames);

            var iterCount = 0;
            foreach (ObjectId entId in btr)
            {
                if ((++iterCount & 31) == 0)
                {
                    CheckExecutionBudget(stopwatch, budget);
                }

                if (entId.IsNull || entId.IsErased || tr.GetObject(entId, OpenMode.ForRead) is not Entity entity)
                {
                    continue;
                }

                if (emitDirectEntities && xrefMatchesSelf)
                {
                    var rawTypeName = entity.GetType().Name;
                    var rawLayer = entity.Layer ?? string.Empty;
                    var effectiveLayer = SplitXrefLayer(rawLayer);

                    var typeOk = MatchesEntityType(rawTypeName, request.Types);
                    var layerOk = typeOk && MatchesLayer(rawLayer, effectiveLayer, request.Layers);

                    IReadOnlyList<CadXdataAppRecord>? xdata = null;
                    var xdataOk = true;
                    if (layerOk && hasXdataFilter)
                    {
                        xdata = ReadEntityXdata(entity);
                        xdataOk = MatchesXdata(xdata, request.XdataApp, request.XdataKey);
                    }

                    if (typeOk && layerOk && xdataOk)
                    {
                        var matchIndex = totalMatched;
                        totalMatched++;
                        if (matchIndex >= request.Offset && page.Count < request.Limit)
                        {
                            var record = BuildEntityRecord(
                                tr,
                                entity,
                                docSummary,
                                sourceDwgPath,
                                spaceLabel,
                                parentTransform,
                                inXref,
                                xrefChain,
                                hostXrefHandle,
                                request.IncludeGeometrySummary,
                                request.IncludeXdata,
                                xdata);
                            page.Add(record);
                        }
                    }
                }

                if (request.IncludeXrefs && depth < MaxXrefNestingDepth && entity is BlockReference blockRef && !blockRef.BlockTableRecord.IsNull)
                {
                    if (tr.GetObject(blockRef.BlockTableRecord, OpenMode.ForRead) is BlockTableRecord targetBtr &&
                        !visitedStack.Contains(targetBtr.ObjectId))
                    {
                        var nextHandleSegment = AutoCadDocumentResolver.FormatHandle(blockRef.Handle);
                        var nextHostHandle = string.IsNullOrEmpty(hostXrefHandle)
                            ? nextHandleSegment
                            : $"{hostXrefHandle}>{nextHandleSegment}";
                        var combinedTransform = parentTransform * blockRef.BlockTransform;

                        if (targetBtr.IsFromExternalReference)
                        {
                            if (targetBtr.XrefStatus == XrefStatus.Resolved)
                            {
                                var xrefName = targetBtr.Name ?? string.Empty;
                                var nextChain = string.IsNullOrEmpty(xrefChain) ? xrefName : $"{xrefChain}>{xrefName}";
                                if (ShouldTraverseXref(xrefName, nextChain, request.XrefNames))
                                {
                                    if (MatchesXrefNameFilter(xrefName, nextChain, request.XrefNames) &&
                                        xrefSeen.Add(nextChain))
                                    {
                                        xrefsTraversed.Add(nextChain);
                                    }

                                    var nextSourcePath = ReadBtrSourcePath(targetBtr, sourceDwgPath);
                                    visitedStack.Add(targetBtr.ObjectId);
                                    try
                                    {
                                        TraverseSpaceOrXref(
                                            tr,
                                            db,
                                            docSummary,
                                            targetBtr,
                                            spaceLabel,
                                            combinedTransform,
                                            nextSourcePath,
                                            inXref: true,
                                            emitDirectEntities: true,
                                            nextChain,
                                            nextHostHandle,
                                            depth + 1,
                                            visitedStack,
                                            request,
                                            stopwatch,
                                            budget,
                                            xrefSeen,
                                            xrefsTraversed,
                                            ref totalMatched,
                                            page);
                                    }
                                    finally
                                    {
                                        visitedStack.Remove(targetBtr.ObjectId);
                                    }
                                }
                            }
                        }
                        else if (!targetBtr.IsLayout)
                        {
                            visitedStack.Add(targetBtr.ObjectId);
                            try
                            {
                                TraverseSpaceOrXref(
                                    tr,
                                    db,
                                    docSummary,
                                    targetBtr,
                                    spaceLabel,
                                    combinedTransform,
                                    sourceDwgPath,
                                    inXref,
                                    emitDirectEntities: false,
                                    xrefChain,
                                    nextHostHandle,
                                    depth + 1,
                                    visitedStack,
                                    request,
                                    stopwatch,
                                    budget,
                                    xrefSeen,
                                    xrefsTraversed,
                                    ref totalMatched,
                                    page);
                            }
                            finally
                            {
                                visitedStack.Remove(targetBtr.ObjectId);
                            }
                        }
                    }
                }
            }
        }

        private static void CheckExecutionBudget(Stopwatch stopwatch, TimeSpan budget)
        {
            if (stopwatch.Elapsed >= budget)
            {
                throw new TimeoutException(
                    $"AutoCAD query exceeded execution time budget ({budget.TotalMilliseconds:0} ms) on the UI thread.");
            }
        }

        private static string SplitLeafXrefName(string? xrefChain)
        {
            if (string.IsNullOrEmpty(xrefChain))
            {
                return string.Empty;
            }

            var sep = xrefChain!.LastIndexOf('>');
            return sep >= 0 && sep + 1 < xrefChain.Length
                ? xrefChain.Substring(sep + 1)
                : xrefChain;
        }

        private static string ReadBtrSourcePath(BlockTableRecord btr, string fallbackPath)
        {
            try
            {
                return btr.GetXrefDatabase(false)?.Filename
                    ?? (!string.IsNullOrWhiteSpace(btr.PathName) ? btr.PathName : fallbackPath);
            }
            catch
            {
                return !string.IsNullOrWhiteSpace(btr.PathName) ? btr.PathName : fallbackPath;
            }
        }

        private static CadEntityRecord BuildEntityRecord(
            Transaction tr,
            Entity entity,
            CadOpenDocumentSummary docSummary,
            string sourceDwgPath,
            string spaceLabel,
            Matrix3d transform,
            bool inXref,
            string? hostXrefName,
            string? hostXrefHandle,
            bool includeGeometrySummary,
            bool includeXdata,
            IReadOnlyList<CadXdataAppRecord>? cachedXdata = null)
        {
            var handle = AutoCadDocumentResolver.FormatHandle(entity.Handle);
            var rawLayer = entity.Layer ?? string.Empty;
            var effectiveLayer = SplitXrefLayer(rawLayer);
            var rawType = entity.GetType().Name;

            CadBoundingBox? bounds = null;
            string? text = null;
            double? area = null;
            double? length = null;
            bool? closed = null;
            string? patternName = null;
            string? blockName = null;
            IReadOnlyDictionary<string, string>? attributes = null;

            if (includeGeometrySummary)
            {
                bounds = TryExtractBounds(entity, transform);

                if (entity is DBText dbText)
                {
                    text = dbText.TextString;
                }
                else if (entity is MText mText)
                {
                    text = mText.Text;
                }
                else if (entity is Hatch hatch)
                {
                    patternName = hatch.PatternName;
                    try
                    {
                        area = hatch.Area;
                    }
                    catch
                    {
                        area = null;
                    }
                }
                else if (entity is Curve curve)
                {
                    try
                    {
                        closed = curve.Closed;
                    }
                    catch
                    {
                        closed = null;
                    }

                    try
                    {
                        length = curve.GetDistanceAtParameter(curve.EndParam);
                    }
                    catch
                    {
                        length = null;
                    }

                    if (closed == true)
                    {
                        try
                        {
                            area = curve.Area;
                        }
                        catch
                        {
                            area = null;
                        }
                    }
                }
                else if (entity is BlockReference blockRef)
                {
                    try
                    {
                        var defId = !blockRef.DynamicBlockTableRecord.IsNull
                            ? blockRef.DynamicBlockTableRecord
                            : blockRef.BlockTableRecord;
                        if (!defId.IsNull && tr.GetObject(defId, OpenMode.ForRead) is BlockTableRecord btrDef)
                        {
                            blockName = btrDef.Name;
                        }
                        else
                        {
                            blockName = blockRef.Name;
                        }
                    }
                    catch
                    {
                        blockName = blockRef.Name;
                    }

                    attributes = ReadBlockAttributes(tr, blockRef);
                }
            }

            IReadOnlyList<CadXdataAppRecord>? xdata = null;
            if (includeXdata)
            {
                xdata = cachedXdata ?? ReadEntityXdata(entity);
            }

            return new CadEntityRecord
            {
                Identity = new CadEntityIdentity
                {
                    Source = "autocad",
                    DocumentKey = docSummary.DocumentKey,
                    SourceDwgPath = sourceDwgPath,
                    Handle = handle,
                    InXref = inXref,
                    HostXrefName = hostXrefName,
                    HostXrefHandle = hostXrefHandle,
                    Space = spaceLabel,
                    EntityKey = BuildEntityKey(inXref, hostXrefName, hostXrefHandle, handle),
                },
                EntityType = rawType,
                Layer = rawLayer,
                EffectiveLayer = effectiveLayer,
                Color = ReadColorString(entity),
                Linetype = entity.Linetype ?? string.Empty,
                Bounds = bounds,
                Text = text,
                Area = area,
                Length = length,
                Closed = closed,
                PatternName = patternName,
                BlockName = blockName,
                Attributes = attributes,
                Xdata = xdata,
            };
        }

        private static string ReadColorString(Entity entity)
        {
            try
            {
                return entity.Color?.ColorNameForDisplay ?? entity.Color?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static IReadOnlyDictionary<string, string>? ReadBlockAttributes(
            Transaction tr,
            BlockReference blockRef)
        {
            var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (ObjectId attId in blockRef.AttributeCollection)
                {
                    if (attId.IsNull || attId.IsErased)
                    {
                        continue;
                    }

                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att &&
                        !string.IsNullOrWhiteSpace(att.Tag))
                    {
                        attrs[att.Tag] = att.TextString ?? string.Empty;
                    }
                }
            }
            catch
            {
                return null;
            }

            return attrs.Count > 0 ? attrs : null;
        }

        private static CadBoundingBox? TryExtractBounds(Entity entity, Matrix3d transform)
        {
            try
            {
                var extents = entity.Bounds;
                if (!extents.HasValue)
                {
                    return null;
                }

                var min = new[] { extents.Value.MinPoint.X, extents.Value.MinPoint.Y, extents.Value.MinPoint.Z };
                var max = new[] { extents.Value.MaxPoint.X, extents.Value.MaxPoint.Y, extents.Value.MaxPoint.Z };
                if (transform.IsEqualTo(Matrix3d.Identity))
                {
                    return new CadBoundingBox { Min = min, Max = max };
                }

                return TransformBoundingBox(min, max, transform.ToArray());
            }
            catch
            {
                return null;
            }
        }

        private static IReadOnlyList<CadXdataAppRecord> ReadEntityXdata(DBObject obj)
        {
            try
            {
                using var rb = obj.XData;
                if (rb == null)
                {
                    return Array.Empty<CadXdataAppRecord>();
                }

                var pairs = rb.AsArray().Select(tv => ((int)tv.TypeCode, (object?)tv.Value));
                return DecodeXdataTypedValues(pairs);
            }
            catch
            {
                return Array.Empty<CadXdataAppRecord>();
            }
        }

        internal static string SplitXrefLayer(string? rawLayer)
        {
            if (string.IsNullOrEmpty(rawLayer))
            {
                return string.Empty;
            }

            var bar = rawLayer!.LastIndexOf('|');
            return bar >= 0 && bar + 1 < rawLayer.Length
                ? rawLayer.Substring(bar + 1)
                : rawLayer;
        }

        internal static string BuildEntityKey(
            bool inXref,
            string? hostXrefName,
            string? hostXrefHandle,
            string handle)
        {
            if (!inXref)
            {
                return $"host:{handle}";
            }

            return $"xref:{hostXrefName ?? string.Empty}@{hostXrefHandle ?? string.Empty}:{handle}";
        }

        internal static bool MatchesEntityType(string actualTypeName, IReadOnlyList<string>? requestedTypes)
        {
            if (requestedTypes == null || requestedTypes.Count == 0)
            {
                return true;
            }

            foreach (var raw in requestedTypes)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var trimmed = raw.Trim();
                if (string.Equals(actualTypeName, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (EntityTypeAliases.TryGetValue(trimmed, out var aliases))
                {
                    foreach (var alias in aliases)
                    {
                        if (string.Equals(actualTypeName, alias, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        internal static bool MatchesLayer(
            string rawLayer,
            string effectiveLayer,
            IReadOnlyList<string>? requestedLayers)
        {
            if (requestedLayers == null || requestedLayers.Count == 0)
            {
                return true;
            }

            foreach (var pattern in requestedLayers)
            {
                if (MatchesGlob(rawLayer, pattern) || MatchesGlob(effectiveLayer, pattern))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool MatchesSpace(string actualSpace, IReadOnlyList<string>? requestedSpaces)
        {
            if (requestedSpaces == null || requestedSpaces.Count == 0)
            {
                return string.Equals(actualSpace, "model_space", StringComparison.OrdinalIgnoreCase);
            }

            foreach (var raw in requestedSpaces)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var token = raw.Trim();
                if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "*", StringComparison.Ordinal))
                {
                    return true;
                }

                if (string.Equals(token, actualSpace, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if ((string.Equals(token, "model", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "model_space", StringComparison.OrdinalIgnoreCase)) &&
                    string.Equals(actualSpace, "model_space", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if ((string.Equals(token, "paper", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(token, "paper_space", StringComparison.OrdinalIgnoreCase)) &&
                    actualSpace.StartsWith("paper_space:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (string.Equals(token, "block", StringComparison.OrdinalIgnoreCase) &&
                    actualSpace.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool MatchesXrefNameFilter(
            string leafXrefName,
            string chain,
            IReadOnlyList<string>? xrefNames)
        {
            if (xrefNames == null || xrefNames.Count == 0)
            {
                return true;
            }

            foreach (var pattern in xrefNames)
            {
                if (MatchesGlob(leafXrefName, pattern) || MatchesGlob(chain, pattern))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool ShouldTraverseXref(
            string xrefName,
            string nextChain,
            IReadOnlyList<string>? xrefNames)
        {
            if (xrefNames == null || xrefNames.Count == 0)
            {
                return true;
            }

            if (MatchesXrefNameFilter(xrefName, nextChain, xrefNames))
            {
                return true;
            }

            foreach (var rawPattern in xrefNames)
            {
                if (string.IsNullOrWhiteSpace(rawPattern))
                {
                    continue;
                }

                var pattern = rawPattern.Trim();
                if (pattern.IndexOf('>') < 0)
                {
                    // A leaf name/glob filter without '>' may match nested descendants of this xref.
                    return true;
                }

                if (CanMatchDescendant(nextChain, pattern))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool CanMatchDescendant(string chainPrefix, string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return false;
            }

            var pat = pattern.Trim();
            var m = pat.Length;
            var reachable = new bool[m + 1];
            reachable[0] = true;
            ExpandStars(reachable, pat);

            var prefixWithSep = (chainPrefix ?? string.Empty) + ">";
            foreach (var ch in prefixWithSep)
            {
                var next = new bool[m + 1];
                for (var j = 0; j < m; j++)
                {
                    if (!reachable[j])
                    {
                        continue;
                    }

                    var p = pat[j];
                    if (p == '*')
                    {
                        if (ch != '\n')
                        {
                            next[j] = true;
                        }
                    }
                    else if ((p == '?' && ch != '\n') ||
                             char.ToUpperInvariant(p) == char.ToUpperInvariant(ch))
                    {
                        next[j + 1] = true;
                    }
                }

                ExpandStars(next, pat);
                reachable = next;
            }

            // A real descendant appends a non-empty child xref segment after '>',
            // so a reachable pattern state before the end of `pat` is required.
            for (var j = 0; j < m; j++)
            {
                if (reachable[j])
                {
                    return true;
                }
            }

            return false;
        }

        private static void ExpandStars(bool[] states, string pattern)
        {
            for (var j = 0; j < pattern.Length; j++)
            {
                if (states[j] && pattern[j] == '*')
                {
                    states[j + 1] = true;
                }
            }
        }

        internal static bool MatchesHostXrefHandle(string? actualChain, string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested))
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(actualChain))
            {
                return false;
            }

            var req = requested!.Trim();
            if (req.IndexOf('>') >= 0)
            {
                return string.Equals(actualChain, req, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(actualChain, req, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var sep = actualChain!.IndexOf('>');
            return sep > 0 && string.Equals(actualChain.Substring(0, sep), req, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool MatchesXdata(
            IReadOnlyList<CadXdataAppRecord>? xdata,
            string? xdataApp,
            string? xdataKey)
        {
            var hasAppFilter = !string.IsNullOrWhiteSpace(xdataApp);
            var hasKeyFilter = !string.IsNullOrWhiteSpace(xdataKey);
            if (!hasAppFilter && !hasKeyFilter)
            {
                return true;
            }

            if (xdata == null || xdata.Count == 0)
            {
                return false;
            }

            foreach (var record in xdata)
            {
                if (hasAppFilter && !string.Equals(record.AppName, xdataApp!.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!hasKeyFilter)
                {
                    return true;
                }

                foreach (var entry in record.Entries)
                {
                    if (entry.Value.IndexOf(xdataKey!.Trim(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        internal static IReadOnlyList<CadXdataAppRecord> DecodeXdataTypedValues(
            IEnumerable<(int TypeCode, object? Value)> values)
        {
            var records = new List<CadXdataAppRecord>();
            string? currentApp = null;
            List<CadXdataEntry>? currentEntries = null;

            foreach (var (typeCode, value) in values)
            {
                if (typeCode == 1001)
                {
                    if (currentApp != null && currentEntries != null)
                    {
                        records.Add(new CadXdataAppRecord
                        {
                            AppName = currentApp,
                            Entries = currentEntries,
                        });
                    }

                    currentApp = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                    currentEntries = new List<CadXdataEntry>();
                    continue;
                }

                if (currentApp != null && currentEntries != null)
                {
                    var formattedValue = value is byte[] bytes
                        ? BitConverter.ToString(bytes).Replace("-", string.Empty)
                        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                    currentEntries.Add(new CadXdataEntry
                    {
                        TypeCode = typeCode,
                        Value = formattedValue,
                    });
                }
            }

            if (currentApp != null && currentEntries != null)
            {
                records.Add(new CadXdataAppRecord
                {
                    AppName = currentApp,
                    Entries = currentEntries,
                });
            }

            return records;
        }

        internal static CadBoundingBox TransformBoundingBox(double[] min, double[] max, double[] matrix16)
        {
            var outMin = new[] { double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity };
            var outMax = new[] { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };

            for (var xi = 0; xi < 2; xi++)
            {
                var x = xi == 0 ? min[0] : max[0];
                for (var yi = 0; yi < 2; yi++)
                {
                    var y = yi == 0 ? min[1] : max[1];
                    for (var zi = 0; zi < 2; zi++)
                    {
                        var z = zi == 0 ? min[2] : max[2];
                        var tx = matrix16[0] * x + matrix16[1] * y + matrix16[2] * z + matrix16[3];
                        var ty = matrix16[4] * x + matrix16[5] * y + matrix16[6] * z + matrix16[7];
                        var tz = matrix16[8] * x + matrix16[9] * y + matrix16[10] * z + matrix16[11];

                        if (tx < outMin[0]) outMin[0] = tx;
                        if (ty < outMin[1]) outMin[1] = ty;
                        if (tz < outMin[2]) outMin[2] = tz;
                        if (tx > outMax[0]) outMax[0] = tx;
                        if (ty > outMax[1]) outMax[1] = ty;
                        if (tz > outMax[2]) outMax[2] = tz;
                    }
                }
            }

            return new CadBoundingBox { Min = outMin, Max = outMax };
        }

        private static BlockTableRecord? ResolveOwningBlockTableRecord(Transaction tr, ObjectId ownerId)
        {
            var currentId = ownerId;
            for (var hop = 0; hop < 16 && !currentId.IsNull; hop++)
            {
                if (tr.GetObject(currentId, OpenMode.ForRead) is not DBObject obj)
                {
                    return null;
                }

                if (obj is BlockTableRecord btr)
                {
                    return btr;
                }

                currentId = obj.OwnerId;
            }

            return null;
        }

        internal static bool MatchesGlob(string candidate, string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                return false;
            }

            var patLines = pattern.Trim().Split('\n');
            var textLines = (candidate ?? string.Empty).Split('\n');
            if (patLines.Length != textLines.Length)
            {
                return false;
            }

            for (var lineIdx = 0; lineIdx < patLines.Length; lineIdx++)
            {
                if (!MatchesSingleLineGlob(textLines[lineIdx], patLines[lineIdx]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool MatchesSingleLineGlob(string lineText, string linePat)
        {
            var segments = linePat.Split('*');
            if (segments.Length == 1)
            {
                return lineText.Length == segments[0].Length && MatchesSegmentAt(lineText, 0, segments[0]);
            }

            var first = segments[0];
            if (lineText.Length < first.Length || !MatchesSegmentAt(lineText, 0, first))
            {
                return false;
            }

            var pos = first.Length;
            var last = segments[segments.Length - 1];
            var endLimit = lineText.Length - last.Length;
            if (endLimit < pos || !MatchesSegmentAt(lineText, endLimit, last))
            {
                return false;
            }

            for (var s = 1; s < segments.Length - 1; s++)
            {
                var seg = segments[s];
                if (seg.Length == 0)
                {
                    continue;
                }

                if (pos + seg.Length > endLimit)
                {
                    return false;
                }

                var idx = seg.IndexOf('?') < 0
                    ? FindSegmentKmp(lineText, pos, endLimit, seg)
                    : FindSegmentWithQuestion(lineText, pos, endLimit, seg);
                if (idx < 0)
                {
                    return false;
                }

                pos = idx + seg.Length;
            }

            return true;
        }

        private static bool MatchesSegmentAt(string text, int offset, string seg)
        {
            for (var j = 0; j < seg.Length; j++)
            {
                var p = seg[j];
                if (p != '?' && char.ToUpperInvariant(p) != char.ToUpperInvariant(text[offset + j]))
                {
                    return false;
                }
            }

            return true;
        }

        private static int FindSegmentWithQuestion(string text, int start, int endLimit, string seg)
        {
            var maxStart = endLimit - seg.Length;
            for (var i = start; i <= maxStart; i++)
            {
                if (MatchesSegmentAt(text, i, seg))
                {
                    return i;
                }
            }

            return -1;
        }

        private static int FindSegmentKmp(string text, int start, int endLimit, string seg)
        {
            var lps = new int[seg.Length];
            var len = 0;
            for (var i = 1; i < seg.Length;)
            {
                if (char.ToUpperInvariant(seg[i]) == char.ToUpperInvariant(seg[len]))
                {
                    lps[i++] = ++len;
                }
                else if (len > 0)
                {
                    len = lps[len - 1];
                }
                else
                {
                    lps[i++] = 0;
                }
            }

            var ti = start;
            var pi = 0;
            while (ti < endLimit)
            {
                if (char.ToUpperInvariant(text[ti]) == char.ToUpperInvariant(seg[pi]))
                {
                    ti++;
                    pi++;
                    if (pi == seg.Length)
                    {
                        return ti - pi;
                    }
                }
                else if (pi > 0)
                {
                    pi = lps[pi - 1];
                }
                else
                {
                    ti++;
                }
            }

            return -1;
        }
    }
}
