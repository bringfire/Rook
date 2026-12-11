using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Rhino;
using Rhino.DocObjects;
using Rook.Cad;
using AcadColors = Autodesk.AutoCAD.Colors;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;
using AcadGeom = Autodesk.AutoCAD.Geometry;
using RhinoGeom = Rhino.Geometry;
using AreaMassProperties = Rhino.Geometry.AreaMassProperties;
using ArcCurve = Rhino.Geometry.ArcCurve;
using BoundingBox = Rhino.Geometry.BoundingBox;
using Brep = Rhino.Geometry.Brep;
using GeometryBase = Rhino.Geometry.GeometryBase;
using Interval = Rhino.Geometry.Interval;
using LineCurve = Rhino.Geometry.LineCurve;
using Mesh = Rhino.Geometry.Mesh;
using NurbsCurve = Rhino.Geometry.NurbsCurve;
using Plane = Rhino.Geometry.Plane;
using Point3d = Rhino.Geometry.Point3d;
using PolyCurve = Rhino.Geometry.PolyCurve;
using PolylineCurve = Rhino.Geometry.PolylineCurve;
using TextEntity = Rhino.Geometry.TextEntity;
using Vector3d = Rhino.Geometry.Vector3d;

namespace RookCad.AutoCad
{
    internal sealed class CadResourceLimitException : Exception
    {
        public CadResourceLimitException(string message)
            : base(message)
        {
        }
    }

    internal sealed class CadTranslatedLayerInfo
    {
        public string CadLayer { get; init; } = "0";

        public string RhinoLayer { get; init; } = "0";

        public bool InXref { get; init; }

        public string? XrefName { get; init; }

        public System.Drawing.Color Color { get; init; } = System.Drawing.Color.Black;
    }

    internal sealed class CadTranslatedBlockDefInfo
    {
        public string CacheKey { get; init; } = string.Empty;

        public string UniqueRhinoName { get; set; } = string.Empty;

        public string BlockName { get; init; } = string.Empty;

        public string Handle { get; init; } = string.Empty;

        public List<CadTranslatedEntityItem> Members { get; } = new List<CadTranslatedEntityItem>();
    }

    internal sealed class CadTranslatedEntityItem
    {
        public string EntityKey { get; init; } = string.Empty;

        public string OccurrenceChain { get; init; } = string.Empty;

        public string RootSource { get; init; } = string.Empty;

        public string SourceDwgPath { get; init; } = string.Empty;

        public string Handle { get; init; } = string.Empty;

        public string CadEntityType { get; init; } = string.Empty;

        public string CanonicalType { get; init; } = "other";

        public string CadLayer { get; init; } = "0";

        public string SplitCadLayer { get; init; } = "0";

        public string RhinoLayer { get; init; } = "0";

        public string Space { get; init; } = "model_space";

        public bool InXref { get; init; }

        public string? HostXrefName { get; init; }

        public string? BlockName { get; init; }

        public string? BlockCacheKey { get; init; }

        public RhinoGeom.Transform InsertTransform { get; init; } = RhinoGeom.Transform.Identity;

        public GeometryBase? Geometry { get; init; }

        public string RhinoGeometryType { get; init; } = string.Empty;

        public string GeometryClass { get; init; } = "Other";

        public System.Drawing.Color EffectiveColor { get; init; } = System.Drawing.Color.Black;

        public int PartIndex { get; set; }

        public int PartCount { get; set; } = 1;

        public bool IsSplitHatchPart { get; set; }

        public int? RawPartIndex { get; init; }

        public int? RawPartCount { get; init; }

        public string? RookRhinoId { get; init; }

        public string? RookOriginId { get; init; }

        public string? RookSplitGroup { get; init; }

        public IReadOnlyDictionary<string, string>? ExtraSystemStamps { get; init; }

        public bool IsHiddenDefinitionMember { get; init; }

        public bool IsInvisibleConstantAttDef { get; init; }

        public bool IsGeneratedBoundary { get; init; }

        public string AreaStatus { get; init; } = "not_applicable";

        public double? Area { get; init; }

        public string? Text { get; init; }

        public double[]? BboxMin { get; set; }

        public double[]? BboxMax { get; set; }

        public Point3d? Centroid { get; set; }

        public IReadOnlyList<CadImportAttributeEntry> Attributes { get; init; } =
            Array.Empty<CadImportAttributeEntry>();

        public IReadOnlyList<KeyValuePair<string, string>> OrdinaryXDataPairs { get; init; } =
            Array.Empty<KeyValuePair<string, string>>();

        public IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, string>>> XDataByRegApp { get; init; } =
            new Dictionary<string, IReadOnlyList<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, string> AllRegAppXDataPairs { get; init; } =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, string> BuildRhinoUserStrings()
        {
            var stamps = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rook_cad_root_source"] = RootSource,
                ["rook_cad_source_dwg"] = SourceDwgPath,
                ["rook_cad_entity_key"] = EntityKey,
                ["rook_cad_entity_type"] = CadEntityType,
                ["rook_cad_layer"] = CadLayer,
                ["rook_cad_handle"] = Handle,
                ["rook_cad_in_xref"] = InXref ? "true" : "false",
                ["rook_cad_part_index"] = PartIndex.ToString(CultureInfo.InvariantCulture),
                ["rook_cad_part_count"] = PartCount.ToString(CultureInfo.InvariantCulture),
            };

            if (!string.IsNullOrEmpty(HostXrefName))
            {
                stamps["rook_cad_host_xref"] = HostXrefName!;
            }

            if (Area.HasValue)
            {
                stamps["rook_cad_source_area"] = Area.Value.ToString("R", CultureInfo.InvariantCulture);
            }

            if (!string.IsNullOrEmpty(RookRhinoId))
            {
                stamps["rook_cad_rhino_origin_id"] = RookRhinoId!;
            }

            if (!string.IsNullOrEmpty(RookSplitGroup))
            {
                stamps["rook_cad_split_group"] = RookSplitGroup!;
            }

            if (!string.IsNullOrEmpty(BlockName))
            {
                stamps["rook_cad_block_name"] = BlockName!;
            }

            if (ExtraSystemStamps != null)
            {
                foreach (var kv in ExtraSystemStamps)
                {
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        stamps[kv.Key] = kv.Value ?? string.Empty;
                    }
                }
            }

            return CadImportDiffHelpers.BuildImportedUserStrings(stamps, OrdinaryXDataPairs, Attributes);
        }
    }

    internal sealed class CadSceneSnapshot
    {
        public string SourceMode { get; init; } = "file";

        public string RootSource { get; init; } = string.Empty;

        public string? FilePath { get; init; }

        public string? DocumentKey { get; init; }

        public string SourceUnitsLabel { get; init; } = string.Empty;

        public UnitSystem TargetRhinoUnit { get; init; }

        public string TargetUnitsLabel { get; init; } = string.Empty;

        public double UnitScale { get; init; } = 1.0;

        public int GeneratedHatchBoundaryCount { get; set; }

        public int UnsupportedTotalCount { get; set; }

        public bool ScopeComplete => IncompleteScopes.Count == 0;

        public Dictionary<string, CadTranslatedLayerInfo> Layers { get; } =
            new Dictionary<string, CadTranslatedLayerInfo>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, CadTranslatedBlockDefInfo> BlockDefs { get; } =
            new Dictionary<string, CadTranslatedBlockDefInfo>(StringComparer.Ordinal);

        public List<CadTranslatedEntityItem> TopLevelItems { get; } = new List<CadTranslatedEntityItem>();

        public List<CadImportUnsupportedItem> UnsupportedItems { get; } = new List<CadImportUnsupportedItem>();

        public List<CadUnsupportedEntityRef> UnsupportedEntityRefs { get; } = new List<CadUnsupportedEntityRef>();

        public List<CadIncompleteScopeInfo> IncompleteScopes { get; } = new List<CadIncompleteScopeInfo>();

        public List<string> Warnings { get; } = new List<string>();

        public Dictionary<ObjectId, (List<CadImportAttributeEntry> ConstantAttrs, bool HasNonConstantAttDef)> BlockDefAttributeCache { get; } =
            new Dictionary<ObjectId, (List<CadImportAttributeEntry> ConstantAttrs, bool HasNonConstantAttDef)>();
    }

    internal sealed class CadUnsupportedEntityRef
    {
        public string RootSource { get; init; } = string.Empty;

        public string EntityKey { get; init; } = string.Empty;

        public string Handle { get; init; } = string.Empty;

        public string? RookRhinoId { get; init; }

        public string CadLayer { get; init; } = string.Empty;

        public string Reason { get; init; } = string.Empty;

        public IReadOnlyList<KeyValuePair<string, string>> OrdinaryXDataPairs { get; init; } =
            Array.Empty<KeyValuePair<string, string>>();

        public IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, string>>> XDataByRegApp { get; init; } =
            new Dictionary<string, IReadOnlyList<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class CadReadOptions
    {
        public string? FilePath { get; init; }

        public AutoCadFileIdentity.DestinationBaselineSnapshot? PreQueueSourceBaseline { get; init; }

        public string? DocumentKey { get; init; }

        public string? ExplicitSourceUnits { get; init; }

        public string? RequestedTargetUnits { get; init; }

        public bool IsStandalone3dm { get; init; }

        public UnitSystem? LiveRhinoUnit { get; init; }

        public double? LiveMetersPerCustomUnit { get; init; }

        public IReadOnlyList<string>? Spaces { get; init; }

        public bool IncludeXrefs { get; init; } = true;

        public IReadOnlyList<string>? EntityTypes { get; init; }

        public IReadOnlyList<string>? Layers { get; init; }

        public string XdataRegAppName { get; init; } = "ROOKCAD";

        public string? FilterXdataApp { get; init; }

        public string? FilterXdataKey { get; init; }

        public string LayerPolicy { get; init; } = "prefix_root";

        public string TargetRootLayer { get; init; } = "RookCad";

        public bool ExplodeBlocks { get; init; }

        public bool IncludeInvisibleAttributes { get; init; }

        public bool ExcludeGeneratedHatchBoundaries { get; init; } = true;

        public bool ExcludeLegacyUnstampedHatchBoundaries { get; init; } = true;

        public string OnUnsupportedGeometry { get; init; } = "skip_and_report";

        public int MaxUnsupportedItems { get; init; } = 100;

        public bool ConsolidateSplitHatches { get; init; } = true;
    }

    internal static class AutoCadCadSceneReader
    {
        public const int MaxVisitedEntities = 250_000;
        public const int MaxExpandedInstances = 50_000;
        public const int MaxEntityVertices = 100_000;
        public const int MaxXrefNestingDepth = 16;

        private sealed class TraversalBudget
        {
            public long RemainingXrefBytes = CadImportDiffHelpers.MaxCumulativeXrefSnapshotBytes;
            public int VisitedEntities;
            public int ExpandedInstances;

            public void IncrementEntity()
            {
                VisitedEntities++;
                if (VisitedEntities > MaxVisitedEntities)
                {
                    throw new CadResourceLimitException(
                        $"CAD traversal exceeded maximum visited entity limit ({MaxVisitedEntities}). Narrow spaces/layers/entityTypes.");
                }
            }

            public void IncrementInstance()
            {
                ExpandedInstances++;
                if (ExpandedInstances > MaxExpandedInstances)
                {
                    throw new CadResourceLimitException(
                        $"CAD block/xref expansion exceeded maximum expanded instance limit ({MaxExpandedInstances}).");
                }
            }
        }

        private sealed class CadFatalApiException : Exception
        {
            public CadFatalApiException(CadApiResponse error) : base(error.Message) => Error = error;
            public CadApiResponse Error { get; }
        }

        private sealed class ExtractedXData
        {
            public string? RookRhinoId { get; set; }

            public string? RookSplitGroup { get; set; }

            public int? PartIndex { get; set; }

            public int? PartCount { get; set; }

            public bool IsGeneratedBoundary { get; set; }

            public string? RookAttrsJson { get; set; }

            public int? RookAttrsJsonCount { get; set; }

            public Dictionary<int, string> RookAttrsJsonChunks { get; } = new Dictionary<int, string>();

            public HashSet<string> ProvenanceApps { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, List<KeyValuePair<string, string>>> PairsByApp { get; } =
                new Dictionary<string, List<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, string> RegAppPairs { get; } =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            public List<KeyValuePair<string, string>> OrdinaryPairs { get; } =
                new List<KeyValuePair<string, string>>();

            public IReadOnlyDictionary<string, IReadOnlyList<KeyValuePair<string, string>>> ToReadOnlyPairsByApp()
            {
                var dict = new Dictionary<string, IReadOnlyList<KeyValuePair<string, string>>>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in PairsByApp)
                {
                    dict[kv.Key] = kv.Value.ToArray();
                }

                return dict;
            }
        }

        public static bool TryReadScene(
            CadReadOptions options,
            out CadSceneSnapshot? snapshot,
            out CadApiResponse? error)
        {
            snapshot = null;
            error = null;

            var stageReadRoot = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "rook",
                "cad_read",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stageReadRoot);

            try
            {
                var budget = new TraversalBudget();
                var warnings = new List<string>();
                var incomplete = new List<CadIncompleteScopeInfo>();
                var unsupported = new List<CadImportUnsupportedItem>();
                var unsupportedTotal = 0;

                if (!string.IsNullOrWhiteSpace(options.FilePath))
                {
                    return TryReadFromFile(
                        options,
                        stageReadRoot,
                        budget,
                        warnings,
                        incomplete,
                        unsupported,
                        ref unsupportedTotal,
                        out snapshot,
                        out error);
                }

                return TryReadFromOpenDocument(
                    options,
                    budget,
                    warnings,
                    incomplete,
                    unsupported,
                    ref unsupportedTotal,
                    out snapshot,
                    out error);
            }
            catch (CadResourceLimitException ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.ResourceLimitExceeded,
                    ex.Message,
                    422,
                    retryable: false,
                    outcome: "not_committed");
                return false;
            }
            catch (CadFatalApiException ex)
            {
                error = ex.Error;
                return false;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stageReadRoot))
                    {
                        Directory.Delete(stageReadRoot, recursive: true);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup
                }
            }
        }

        private static bool TryReadFromFile(
            CadReadOptions options,
            string stageReadRoot,
            TraversalBudget budget,
            List<string> warnings,
            List<CadIncompleteScopeInfo> incomplete,
            List<CadImportUnsupportedItem> unsupported,
            ref int unsupportedTotal,
            out CadSceneSnapshot? snapshot,
            out CadApiResponse? error)
        {
            snapshot = null;
            error = null;

            var sourcePath = options.FilePath!;
            if (options.PreQueueSourceBaseline.HasValue)
            {
                var baseline = options.PreQueueSourceBaseline.Value;
                if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(sourcePath, baseline, out var dirErr))
                {
                    error = dirErr!;
                    return false;
                }
            }

            var stagedRootPath = Path.Combine(stageReadRoot, "root_" + Path.GetFileName(sourcePath));
            if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                sourcePath,
                stagedRootPath,
                budget.RemainingXrefBytes,
                out var rootIdentity,
                out var copiedBytes,
                out var headerBytes,
                out var snapErr))
            {
                error = snapErr!;
                return false;
            }

            if (options.PreQueueSourceBaseline.HasValue &&
                !AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(
                    options.PreQueueSourceBaseline.Value,
                    rootIdentity,
                    sourcePath,
                    out var srcRaceErr))
            {
                error = srcRaceErr!;
                return false;
            }

            budget.RemainingXrefBytes = Math.Max(0, budget.RemainingXrefBytes - copiedBytes);

            var headerInfo = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(headerBytes);
            if (!AutoCadFileIdentity.ValidateCodePageGate(headerInfo, allowLossyCodePageConversion: false, out var cpErr))
            {
                error = cpErr!;
                return false;
            }

            var rootSourceCanonical = sourcePath.ToLowerInvariant();
            using var rootDb = new Database(false, true);
            var previousWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = rootDb;
                rootDb.ReadDwgFile(stagedRootPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                rootDb.CloseInput(true);

                if (!TryResolveUnits(rootDb, options, out var sourceLabel, out var targetRhinoUnit, out var targetLabel, out var unitScale, out error))
                {
                    return false;
                }

                snapshot = new CadSceneSnapshot
                {
                    SourceMode = "file",
                    RootSource = rootSourceCanonical,
                    FilePath = sourcePath,
                    SourceUnitsLabel = sourceLabel,
                    TargetRhinoUnit = targetRhinoUnit,
                    TargetUnitsLabel = targetLabel,
                    UnitScale = unitScale,
                };

                var cycleStack = new HashSet<WindowsFileIdentity> { rootIdentity };
                var snapshotCounter = 0;

                using var tr = rootDb.TransactionManager.StartTransaction();
                CollectDatabaseSpaces(
                    tr,
                    rootDb,
                    sourcePath,
                    rootSourceCanonical,
                    isHeadlessFileMode: true,
                    stageReadRoot,
                    ref snapshotCounter,
                    cycleStack,
                    options,
                    budget,
                    snapshot);
                tr.Commit();

                FinalizeSceneSnapshot(snapshot, options, budget, ref unsupportedTotal, warnings, incomplete, unsupported, out error);
                return error == null;
            }
            catch (CadFatalApiException)
            {
                throw;
            }
            catch (CadResourceLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    $"Failed to read AutoCAD drawing '{sourcePath}': {ex.Message}",
                    422,
                    retryable: false,
                    outcome: "not_committed");
                snapshot = null;
                return false;
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = previousWorking;
            }
        }

        private static bool TryReadFromOpenDocument(
            CadReadOptions options,
            TraversalBudget budget,
            List<string> warnings,
            List<CadIncompleteScopeInfo> incomplete,
            List<CadImportUnsupportedItem> unsupported,
            ref int unsupportedTotal,
            out CadSceneSnapshot? snapshot,
            out CadApiResponse? error)
        {
            snapshot = null;
            error = null;

            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                options.DocumentKey,
                out var doc,
                out var docSummary,
                out var docErr))
            {
                error = docErr!;
                return false;
            }

            var db = doc!.Database;
            if (!TryResolveUnits(db, options, out var sourceLabel, out var targetRhinoUnit, out var targetLabel, out var unitScale, out error))
            {
                return false;
            }

            var hasSavedPath = !docSummary!.NeverSaved && !string.IsNullOrWhiteSpace(docSummary.Path);
            var rootSource = hasSavedPath
                ? Path.GetFullPath(docSummary.Path).ToLowerInvariant()
                : "editor:" + docSummary.DocumentKey.ToLowerInvariant();

            snapshot = new CadSceneSnapshot
            {
                SourceMode = "document",
                RootSource = rootSource,
                DocumentKey = docSummary.DocumentKey,
                FilePath = hasSavedPath ? docSummary.Path : null,
                SourceUnitsLabel = sourceLabel,
                TargetRhinoUnit = targetRhinoUnit,
                TargetUnitsLabel = targetLabel,
                UnitScale = unitScale,
            };

            var dummyCounter = 0;
            var cycleStack = new HashSet<WindowsFileIdentity>();
            using var tr = db.TransactionManager.StartTransaction();
            CollectDatabaseSpaces(
                tr,
                db,
                string.IsNullOrWhiteSpace(docSummary.Path) ? docSummary.Name : docSummary.Path,
                rootSource,
                isHeadlessFileMode: false,
                stageReadRoot: string.Empty,
                ref dummyCounter,
                cycleStack,
                options,
                budget,
                snapshot);
            tr.Commit();

            FinalizeSceneSnapshot(snapshot, options, budget, ref unsupportedTotal, warnings, incomplete, unsupported, out error);
            return error == null;
        }

        private static bool TryResolveUnits(
            Database db,
            CadReadOptions options,
            out string sourceLabel,
            out UnitSystem targetRhinoUnit,
            out string targetLabel,
            out double unitScale,
            out CadApiResponse? error)
        {
            targetRhinoUnit = UnitSystem.Meters;
            targetLabel = "meters";
            unitScale = 1.0;

            if (!CadImportDiffHelpers.TryResolveSourceUnits(
                db.Insunits,
                options.ExplicitSourceUnits,
                out var resolvedInsunits,
                out var metersPerSource,
                out sourceLabel,
                out error))
            {
                return false;
            }

            return CadImportDiffHelpers.TryResolveImportTargetUnits(
                options.IsStandalone3dm,
                options.LiveRhinoUnit,
                options.LiveMetersPerCustomUnit,
                options.RequestedTargetUnits,
                resolvedInsunits,
                metersPerSource,
                out targetRhinoUnit,
                out targetLabel,
                out unitScale,
                out error);
        }

        private static void CollectDatabaseSpaces(
            Transaction tr,
            Database db,
            string rootDwgPath,
            string rootSource,
            bool isHeadlessFileMode,
            string stageReadRoot,
            ref int snapshotCounter,
            HashSet<WindowsFileIdentity> cycleStack,
            CadReadOptions options,
            TraversalBudget budget,
            CadSceneSnapshot snapshot)
        {
            var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
            var spaces = (options.Spaces != null && options.Spaces.Count > 0)
                ? options.Spaces
                : new[] { "model_space" };

            var includeModel = spaces.Any(s => string.Equals(s, "model_space", StringComparison.OrdinalIgnoreCase));
            var includePaper = spaces.Any(s => string.Equals(s, "paper_space", StringComparison.OrdinalIgnoreCase));
            var includeAllLayouts = spaces.Any(s => string.Equals(s, "all_layouts", StringComparison.OrdinalIgnoreCase));

            var spaceEntries = new List<(BlockTableRecord Btr, string SpaceLabel, string? LayoutName)>();
            if (includeModel && bt.Has(BlockTableRecord.ModelSpace))
            {
                var ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                spaceEntries.Add((ms, "model_space", null));
            }

            if (includePaper || includeAllLayouts)
            {
                var activePaperBtrId = bt.Has(BlockTableRecord.PaperSpace) ? bt[BlockTableRecord.PaperSpace] : ObjectId.Null;
                foreach (ObjectId btrId in bt)
                {
                    if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr ||
                        !btr.IsLayout ||
                        btr.IsFromExternalReference ||
                        string.Equals(btr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!includeAllLayouts && includePaper && btrId != activePaperBtrId)
                    {
                        continue;
                    }

                    string? layoutName = btr.Name;
                    if (!btr.LayoutId.IsNull && tr.GetObject(btr.LayoutId, OpenMode.ForRead) is Layout layout &&
                        !string.IsNullOrWhiteSpace(layout.LayoutName))
                    {
                        layoutName = layout.LayoutName;
                    }

                    spaceEntries.Add((btr, "paper_space", layoutName));
                }
            }

            foreach (var entry in spaceEntries)
            {
                TraverseBlockSpace(
                    tr,
                    db,
                    entry.Btr,
                    sourceDwgPath: rootDwgPath,
                    originalOwnerDir: Path.GetDirectoryName(rootDwgPath) ?? string.Empty,
                    rootSource: rootSource,
                    spaceLabel: entry.SpaceLabel,
                    layoutName: entry.LayoutName,
                    cumulativeTransform: AcadGeom.Matrix3d.Identity,
                    inXref: false,
                    xrefChain: Array.Empty<string>(),
                    insertionHandleChain: Array.Empty<string>(),
                    blockHandleChain: Array.Empty<string>(),
                    xrefDepth: 0,
                    blockDepth: 0,
                    blockVisitedIds: new HashSet<ObjectId>(),
                    isHeadlessFileMode: isHeadlessFileMode,
                    stageReadRoot: stageReadRoot,
                    ref snapshotCounter,
                    cycleStack: cycleStack,
                    inheritedColor: System.Drawing.Color.Black,
                    options: options,
                    budget: budget,
                    snapshot: snapshot,
                    targetList: snapshot.TopLevelItems,
                    collectInsideDefinition: false);
            }
        }

        private static void TraverseBlockSpace(
            Transaction tr,
            Database db,
            BlockTableRecord btr,
            string sourceDwgPath,
            string originalOwnerDir,
            string rootSource,
            string spaceLabel,
            string? layoutName,
            AcadGeom.Matrix3d cumulativeTransform,
            bool inXref,
            IReadOnlyList<string> xrefChain,
            IReadOnlyList<string> insertionHandleChain,
            IReadOnlyList<string> blockHandleChain,
            int xrefDepth,
            int blockDepth,
            HashSet<ObjectId> blockVisitedIds,
            bool isHeadlessFileMode,
            string stageReadRoot,
            ref int snapshotCounter,
            HashSet<WindowsFileIdentity> cycleStack,
            System.Drawing.Color inheritedColor,
            CadReadOptions options,
            TraversalBudget budget,
            CadSceneSnapshot snapshot,
            List<CadTranslatedEntityItem> targetList,
            bool collectInsideDefinition)
        {
            var layerColorCache = new Dictionary<string, System.Drawing.Color>(StringComparer.OrdinalIgnoreCase);

            // Pre-pass for legacy/tagged associative hatch boundary detection
            var taggedAssoc = new HashSet<ObjectId>();
            var nonTaggedAssoc = new HashSet<ObjectId>();
            var entityCache = new List<Entity>();
            var xdataCache = new Dictionary<ObjectId, ExtractedXData>();

            foreach (ObjectId id in btr)
            {
                if (tr.GetObject(id, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                {
                    continue;
                }

                budget.IncrementEntity();
                entityCache.Add(ent);
                var xd = ReadEntityXData(tr, ent, options.XdataRegAppName);
                xdataCache[id] = xd;

                if (ent is Hatch hatch)
                {
                    var isTagged = !string.IsNullOrEmpty(xd.RookRhinoId);
                    for (var li = 0; li < hatch.NumberOfLoops; li++)
                    {
                        try
                        {
                            var assoc = hatch.GetAssociatedObjectIdsAt(li);
                            if (assoc == null)
                            {
                                continue;
                            }

                            foreach (ObjectId aid in assoc)
                            {
                                if (aid.IsNull)
                                {
                                    continue;
                                }

                                if (isTagged)
                                {
                                    taggedAssoc.Add(aid);
                                }
                                else
                                {
                                    nonTaggedAssoc.Add(aid);
                                }
                            }
                        }
                        catch
                        {
                            // Ignore unreadable loop associations
                        }
                    }
                }
            }

            foreach (var ent in entityCache)
            {
                var xd = xdataCache[ent.ObjectId];
                var handle = AutoCadDocumentResolver.FormatHandle(ent.Handle);
                var rawLayer = string.IsNullOrWhiteSpace(ent.Layer) ? "0" : ent.Layer;
                var qualifiedLayer = (inXref && xrefChain.Count > 0 && !rawLayer.Contains("|"))
                    ? $"{string.Join("|", xrefChain)}|{rawLayer}"
                    : rawLayer;
                var splitLayer = AutoCadEntityQueryService.SplitXrefLayer(qualifiedLayer);
                var effColor = ResolveEffectiveEntityColor(tr, db, ent, layerColorCache, inheritedColor);

                // Handle BlockReference / Xref attachment separately
                if (ent is BlockReference bref)
                {
                    var btrRefId = bref.BlockTableRecord;
                    if (!btrRefId.IsNull && tr.GetObject(btrRefId, OpenMode.ForRead) is BlockTableRecord targetBtr &&
                        targetBtr.IsFromExternalReference)
                    {
                        if (!options.IncludeXrefs)
                        {
                            continue;
                        }

                        if (xrefDepth > 0 && targetBtr.IsFromOverlayReference)
                        {
                            continue;
                        }

                        if (xrefDepth + 1 > MaxXrefNestingDepth)
                        {
                            throw new CadResourceLimitException(
                                $"Xref nesting depth exceeded maximum limit ({MaxXrefNestingDepth}) at '{targetBtr.Name}'.");
                        }

                        budget.IncrementInstance();

                        var nextXrefChain = new List<string>(xrefChain) { targetBtr.Name };
                        var nextHandleChain = new List<string>(insertionHandleChain) { handle };
                        var nextTransform = cumulativeTransform * bref.BlockTransform;

                        HandleXrefBranch(
                            tr,
                            targetBtr,
                            originalOwnerDir,
                            rootSource,
                            spaceLabel,
                            layoutName,
                            nextTransform,
                            nextXrefChain,
                            nextHandleChain,
                            blockHandleChain,
                            collectInsideDefinition,
                            xrefDepth + 1,
                            isHeadlessFileMode,
                            stageReadRoot,
                            ref snapshotCounter,
                            cycleStack,
                            effColor,
                            options,
                            budget,
                            snapshot,
                            targetList);
                        continue;
                    }

                    // Normal or Dynamic BlockReference
                    if (btrRefId.IsNull)
                    {
                        continue;
                    }

                    budget.IncrementInstance();
                    var evaluatedBtrId = !btr.IsFromExternalReference && !bref.AnonymousBlockTableRecord.IsNull
                        ? bref.AnonymousBlockTableRecord
                        : (!bref.AnonymousBlockTableRecord.IsNull ? bref.AnonymousBlockTableRecord : bref.BlockTableRecord);
                    var labelBtrId = !bref.DynamicBlockTableRecord.IsNull ? bref.DynamicBlockTableRecord : bref.BlockTableRecord;
                    var evaluatedBtr = tr.GetObject(evaluatedBtrId, OpenMode.ForRead) as BlockTableRecord;
                    var labelBtr = tr.GetObject(labelBtrId, OpenMode.ForRead) as BlockTableRecord;
                    if (evaluatedBtr == null || evaluatedBtr.IsLayout)
                    {
                        continue;
                    }

                    var rhinoLayer = CadImportDiffHelpers.BuildRhinoLayerPath(
                        options.LayerPolicy,
                        options.TargetRootLayer,
                        qualifiedLayer,
                        inXref,
                        xrefChain,
                        string.Equals(spaceLabel, "paper_space", StringComparison.OrdinalIgnoreCase),
                        layoutName);

                    if (options.ExplodeBlocks)
                    {
                        if (!blockVisitedIds.Add(evaluatedBtr.ObjectId))
                        {
                            continue;
                        }

                        try
                        {
                            var nextBlockHandles = new List<string>(blockHandleChain) { handle };
                            var nextTransform = cumulativeTransform * bref.BlockTransform;
                            TraverseBlockSpace(
                                tr,
                                db,
                                evaluatedBtr,
                                sourceDwgPath,
                                originalOwnerDir,
                                rootSource,
                                spaceLabel,
                                layoutName,
                                nextTransform,
                                inXref,
                                xrefChain,
                                insertionHandleChain,
                                nextBlockHandles,
                                xrefDepth,
                                blockDepth + 1,
                                blockVisitedIds,
                                isHeadlessFileMode,
                                stageReadRoot,
                                ref snapshotCounter,
                                cycleStack,
                                effColor,
                                options,
                                budget,
                                snapshot,
                                targetList,
                                collectInsideDefinition: false);

                            // Emit visible (or all) non-constant AttributeReferences when exploding
                            foreach (ObjectId attId in bref.AttributeCollection)
                            {
                                budget.IncrementEntity();
                                if (attId.IsNull || tr.GetObject(attId, OpenMode.ForRead) is not AttributeReference attRef || attRef.IsErased)
                                {
                                    continue;
                                }

                                if (attRef.Invisible && !options.IncludeInvisibleAttributes)
                                {
                                    continue;
                                }

                                var attHandle = AutoCadDocumentResolver.FormatHandle(attRef.Handle);
                                var attKey = BuildExtendedEntityKey(inXref, xrefChain, insertionHandleChain, nextBlockHandles, attHandle);
                                var attLayer = string.IsNullOrWhiteSpace(attRef.Layer) ? rawLayer : attRef.Layer;
                                var qualifiedAttLayer = (inXref && xrefChain.Count > 0 && !attLayer.Contains("|"))
                                    ? $"{string.Join("|", xrefChain)}|{attLayer}"
                                    : attLayer;
                                var attSplitLayer = AutoCadEntityQueryService.SplitXrefLayer(qualifiedAttLayer);
                                var attRhinoLayer = CadImportDiffHelpers.BuildRhinoLayerPath(
                                    options.LayerPolicy, options.TargetRootLayer, qualifiedAttLayer, inXref, xrefChain,
                                    string.Equals(spaceLabel, "paper_space", StringComparison.OrdinalIgnoreCase), layoutName);

                                if (!MatchesImportFilters(qualifiedAttLayer, attSplitLayer, "DBText", ReadEntityXData(tr, attRef, options.XdataRegAppName), options))
                                {
                                    continue;
                                }

                                var destXf = CadImportDiffHelpers.ComputeEntityDestTransform(snapshot.UnitScale, ToRhinoTransform(cumulativeTransform));
                                var attGeoms = TranslateEntityGeometries(attRef, destXf, snapshot.UnitScale, string.Equals(options.OnUnsupportedGeometry, "fail", StringComparison.Ordinal), out var unsupportedReason, out _, out _);
                                var translated = attGeoms?.FirstOrDefault();
                                if (translated != null)
                                {
                                    EnsureLayerRegistered(snapshot, qualifiedAttLayer, attRhinoLayer, inXref, xrefChain, effColor);
                                    var bbox = translated.GetBoundingBox(accurate: true);
                                    targetList.Add(new CadTranslatedEntityItem
                                    {
                                        EntityKey = attKey,
                                        OccurrenceChain = BuildOccurrenceChain(xrefChain, insertionHandleChain, nextBlockHandles),
                                        RootSource = rootSource,
                                        SourceDwgPath = sourceDwgPath,
                                        Handle = attHandle,
                                        CadEntityType = "AttributeReference",
                                        CanonicalType = "text",
                                        CadLayer = qualifiedAttLayer,
                                        SplitCadLayer = attSplitLayer,
                                        RhinoLayer = attRhinoLayer,
                                        Space = spaceLabel,
                                        InXref = inXref,
                                        HostXrefName = xrefChain.Count > 0 ? string.Join(">", xrefChain) : null,
                                        Geometry = translated,
                                        RhinoGeometryType = "TextEntity",
                                        GeometryClass = "TextEntity",
                                        EffectiveColor = effColor,
                                        Text = attRef.TextString,
                                        BboxMin = ToArray3(bbox.Min),
                                        BboxMax = ToArray3(bbox.Max),
                                        Centroid = bbox.IsValid ? bbox.Center : null,
                                    });
                                }
                                else if (!string.IsNullOrEmpty(unsupportedReason))
                                {
                                    RecordUnsupported(snapshot, attKey, "AttributeReference", attLayer, unsupportedReason!, options.MaxUnsupportedItems);
                                }
                            }
                        }
                        finally
                        {
                            blockVisitedIds.Remove(evaluatedBtr.ObjectId);
                        }

                        continue;
                    }

                    // Preserved BlockReference -> InstanceDefinition + InstanceObject
                    if (!collectInsideDefinition && !MatchesImportFilters(qualifiedLayer, splitLayer, "BlockReference", xd, options))
                    {
                        continue;
                    }

                    var blockDisplayName = labelBtr?.Name ?? evaluatedBtr.Name;
                    var blockAttrs = ExtractBlockAttributes(
                        tr,
                        bref,
                        evaluatedBtr,
                        xd.RookAttrsJson,
                        options.IncludeInvisibleAttributes || !options.ConsolidateSplitHatches,
                        budget,
                        snapshot);

                    var scaleBits = BitConverter.DoubleToInt64Bits(snapshot.UnitScale);
                    var evaluatedHandle = AutoCadDocumentResolver.FormatHandle(evaluatedBtr.Handle);
                    var defCacheKey = $"{sourceDwgPath.ToLowerInvariant()}|{evaluatedHandle}|{scaleBits}|{(options.IncludeInvisibleAttributes ? 1 : 0)}";

                    if (!snapshot.BlockDefs.TryGetValue(defCacheKey, out var cachedDef))
                    {
                        if (!blockVisitedIds.Add(evaluatedBtr.ObjectId))
                        {
                            RecordUnsupported(
                                snapshot,
                                BuildExtendedEntityKey(inXref, xrefChain, insertionHandleChain, blockHandleChain, handle),
                                "BlockReference",
                                qualifiedLayer,
                                "recursive_block_definition_cycle",
                                options.MaxUnsupportedItems);
                            continue;
                        }

                        cachedDef = new CadTranslatedBlockDefInfo
                        {
                            CacheKey = defCacheKey,
                            BlockName = blockDisplayName,
                            Handle = evaluatedHandle,
                        };
                        snapshot.BlockDefs[defCacheKey] = cachedDef;

                        try
                        {
                            TraverseBlockSpace(
                                tr,
                                db,
                                evaluatedBtr,
                                sourceDwgPath,
                                originalOwnerDir,
                                rootSource,
                                spaceLabel,
                                layoutName,
                                AcadGeom.Matrix3d.Identity, // Cached InstanceDefinition members use identity M -> destTransform = S!
                                inXref,
                                xrefChain,
                                insertionHandleChain,
                                new List<string>(blockHandleChain) { evaluatedHandle },
                                xrefDepth,
                                blockDepth + 1,
                                blockVisitedIds,
                                isHeadlessFileMode,
                                stageReadRoot,
                                ref snapshotCounter,
                                cycleStack,
                                System.Drawing.Color.Black,
                                options,
                                budget,
                                snapshot,
                                cachedDef.Members,
                                collectInsideDefinition: true);
                        }
                        finally
                        {
                            blockVisitedIds.Remove(evaluatedBtr.ObjectId);
                        }
                    }

                    EnsureLayerRegistered(snapshot, qualifiedLayer, rhinoLayer, inXref, xrefChain, effColor);
                    var entityKey = BuildExtendedEntityKey(inXref, xrefChain, insertionHandleChain, blockHandleChain, handle);
                    var mTotal = ToRhinoTransform(cumulativeTransform * bref.BlockTransform);
                    // TraverseBlockSpace already resets cumulativeTransform to Identity when entering evaluatedBtr;
                    // keeping mTotal preserves any enclosing xref attachment/nested transforms inside blocks.
                    var insertDestXf = CadImportDiffHelpers.ComputeInsertDestTransform(snapshot.UnitScale, mTotal);

                    var rawText = string.Join(" | ", blockAttrs.Select(a => $"{a.Tag}={a.Value}"));
                    var posPt = new Point3d(insertDestXf.M03, insertDestXf.M13, insertDestXf.M23);

                    targetList.Add(new CadTranslatedEntityItem
                    {
                        EntityKey = entityKey,
                        OccurrenceChain = BuildOccurrenceChain(xrefChain, insertionHandleChain, blockHandleChain),
                        RootSource = rootSource,
                        SourceDwgPath = sourceDwgPath,
                        Handle = handle,
                        CadEntityType = "BlockReference",
                        CanonicalType = "block",
                        CadLayer = qualifiedLayer,
                        SplitCadLayer = splitLayer,
                        RhinoLayer = rhinoLayer,
                        Space = spaceLabel,
                        InXref = inXref,
                        HostXrefName = xrefChain.Count > 0 ? string.Join(">", xrefChain) : null,
                        BlockName = blockDisplayName,
                        BlockCacheKey = defCacheKey,
                        InsertTransform = insertDestXf,
                        RhinoGeometryType = "InstanceObject",
                        GeometryClass = "InstanceObject",
                        EffectiveColor = effColor,
                        RookRhinoId = xd.RookRhinoId,
                        RookSplitGroup = xd.RookSplitGroup,
                        Attributes = blockAttrs,
                        OrdinaryXDataPairs = xd.OrdinaryPairs,
                        XDataByRegApp = xd.ToReadOnlyPairsByApp(),
                        AllRegAppXDataPairs = xd.RegAppPairs,
                        Text = blockAttrs.Count > 0 ? rawText : null,
                        BboxMin = ToArray3(posPt),
                        BboxMax = ToArray3(posPt),
                        Centroid = posPt,
                    });
                    continue;
                }

                // Non-Block entity
                IReadOnlyDictionary<string, string>? attDefExtraStamps = null;
                var isHiddenDefMember = false;
                var isInvisibleConstAttDef = false;
                if (ent is AttributeDefinition attDef)
                {
                    if (!collectInsideDefinition)
                    {
                        if (!attDef.Constant || (attDef.Invisible && !options.IncludeInvisibleAttributes))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        isHiddenDefMember = !attDef.Constant || (attDef.Invisible && !options.IncludeInvisibleAttributes);
                        isInvisibleConstAttDef = attDef.Constant && attDef.Invisible;
                        attDefExtraStamps = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["rook_cad_is_attdef"] = "1",
                            ["rook_cad_attdef_tag"] = attDef.Tag ?? string.Empty,
                            ["rook_cad_attdef_prompt"] = attDef.Prompt ?? string.Empty,
                            ["rook_cad_attdef_constant"] = attDef.Constant ? "1" : "0",
                            ["rook_cad_attdef_invisible"] = attDef.Invisible ? "1" : "0",
                        };
                    }
                }

                var cadTypeName = ent.GetType().Name;
                var entKey = BuildExtendedEntityKey(inXref, xrefChain, insertionHandleChain, blockHandleChain, handle);

                // Check generated hatch boundary exclusion
                var isLegacyGenerated = ent is AcadDb.Curve &&
                                        string.IsNullOrEmpty(xd.RookRhinoId) &&
                                        xd.OrdinaryPairs.Count == 0 &&
                                        taggedAssoc.Contains(ent.ObjectId) &&
                                        !nonTaggedAssoc.Contains(ent.ObjectId);
                var isExplicitGenerated = xd.IsGeneratedBoundary;
                if (isExplicitGenerated || (isLegacyGenerated && options.ExcludeLegacyUnstampedHatchBoundaries))
                {
                    if (options.ExcludeGeneratedHatchBoundaries)
                    {
                        snapshot.GeneratedHatchBoundaryCount++;
                        continue;
                    }
                }

                if (!collectInsideDefinition && !MatchesImportFilters(qualifiedLayer, splitLayer, cadTypeName, xd, options))
                {
                    continue;
                }

                var entDestXf = CadImportDiffHelpers.ComputeEntityDestTransform(snapshot.UnitScale, ToRhinoTransform(cumulativeTransform));

                var entRhinoLayer = CadImportDiffHelpers.BuildRhinoLayerPath(
                    options.LayerPolicy,
                    options.TargetRootLayer,
                    qualifiedLayer,
                    inXref,
                    xrefChain,
                    string.Equals(spaceLabel, "paper_space", StringComparison.OrdinalIgnoreCase),
                    layoutName);

                var failOnApprox = string.Equals(options.OnUnsupportedGeometry, "fail", StringComparison.Ordinal);
                var geoms = TranslateEntityGeometries(
                    ent,
                    entDestXf,
                    snapshot.UnitScale,
                    failOnApprox,
                    out var unsupReason,
                    out var translatedText,
                    out var entityWarn);
                if (!string.IsNullOrEmpty(entityWarn))
                {
                    snapshot.Warnings.Add($"{entKey}: {entityWarn}");
                }

                if (geoms == null || geoms.Count == 0)
                {
                    if (!string.IsNullOrEmpty(unsupReason))
                    {
                        RecordUnsupported(snapshot, entKey, cadTypeName, qualifiedLayer, unsupReason!, options.MaxUnsupportedItems);
                        if (!collectInsideDefinition)
                        {
                            snapshot.UnsupportedEntityRefs.Add(new CadUnsupportedEntityRef
                            {
                                RootSource = rootSource,
                                EntityKey = entKey,
                                Handle = handle,
                                RookRhinoId = xd.RookRhinoId,
                                CadLayer = qualifiedLayer,
                                Reason = unsupReason!,
                                OrdinaryXDataPairs = xd.OrdinaryPairs,
                                XDataByRegApp = xd.ToReadOnlyPairsByApp(),
                            });
                        }
                    }

                    continue;
                }

                EnsureLayerRegistered(snapshot, qualifiedLayer, entRhinoLayer, inXref, xrefChain, effColor);

                var regAppMap = xd.ToReadOnlyPairsByApp();
                for (var gIdx = 0; gIdx < geoms.Count; gIdx++)
                {
                    var geom = geoms[gIdx];
                    ComputeAreaAndBounds(ent, geom, entDestXf, out var areaStatus, out var areaVal, out var bboxMin, out var bboxMax, out var centroid);

                    var hasExplicitSplit = xd.PartCount.HasValue && xd.PartCount.Value > 1 && xd.PartIndex.HasValue;
                    var isSplitHatch = ent is AcadDb.Hatch && (hasExplicitSplit || geoms.Count > 1);
                    var rawPartIdx = xd.PartIndex ?? (isSplitHatch ? gIdx : (int?)null);
                    var rawPartCnt = xd.PartCount ?? (isSplitHatch ? geoms.Count : (int?)null);
                    var partIdx = rawPartIdx ?? gIdx;
                    var partCnt = rawPartCnt ?? geoms.Count;
                    targetList.Add(new CadTranslatedEntityItem
                    {
                        EntityKey = entKey,
                        OccurrenceChain = BuildOccurrenceChain(xrefChain, insertionHandleChain, blockHandleChain),
                        RootSource = rootSource,
                        SourceDwgPath = sourceDwgPath,
                        Handle = handle,
                        CadEntityType = cadTypeName,
                        CanonicalType = CadImportDiffHelpers.NormalizeEntityType(cadTypeName),
                        CadLayer = qualifiedLayer,
                        SplitCadLayer = splitLayer,
                        RhinoLayer = entRhinoLayer,
                        Space = spaceLabel,
                        InXref = inXref,
                        HostXrefName = xrefChain.Count > 0 ? string.Join(">", xrefChain) : null,
                        Geometry = geom,
                        RhinoGeometryType = geom.GetType().Name,
                        GeometryClass = GetGeometryClass(geom),
                        EffectiveColor = effColor,
                        PartIndex = partIdx,
                        PartCount = partCnt,
                        IsSplitHatchPart = isSplitHatch,
                        RawPartIndex = rawPartIdx,
                        RawPartCount = rawPartCnt,
                        RookRhinoId = xd.RookRhinoId,
                        RookSplitGroup = xd.RookSplitGroup,
                        ExtraSystemStamps = attDefExtraStamps,
                        IsHiddenDefinitionMember = isHiddenDefMember,
                        IsInvisibleConstantAttDef = isInvisibleConstAttDef,
                        IsGeneratedBoundary = isExplicitGenerated || isLegacyGenerated,
                        AreaStatus = areaStatus,
                        Area = areaVal,
                        Text = translatedText,
                        BboxMin = bboxMin,
                        BboxMax = bboxMax,
                        Centroid = centroid,
                        OrdinaryXDataPairs = xd.OrdinaryPairs,
                        XDataByRegApp = regAppMap,
                        AllRegAppXDataPairs = xd.RegAppPairs,
                    });
                }
            }
        }

        private static void HandleXrefBranch(
            Transaction hostTr,
            BlockTableRecord targetBtr,
            string originalOwnerDir,
            string rootSource,
            string spaceLabel,
            string? layoutName,
            AcadGeom.Matrix3d nextTransform,
            List<string> nextXrefChain,
            List<string> nextHandleChain,
            IReadOnlyList<string> blockHandleChain,
            bool collectInsideDefinition,
            int nextDepth,
            bool isHeadlessFileMode,
            string stageReadRoot,
            ref int snapshotCounter,
            HashSet<WindowsFileIdentity> cycleStack,
            System.Drawing.Color inheritedColor,
            CadReadOptions options,
            TraversalBudget budget,
            CadSceneSnapshot snapshot,
            List<CadTranslatedEntityItem> targetList)
        {
            var chainStr = string.Join(">", nextXrefChain);
            var handleStr = string.Join(">", nextHandleChain);

            if (!isHeadlessFileMode)
            {
                if (targetBtr.XrefStatus != XrefStatus.Resolved)
                {
                    var reason = targetBtr.IsUnloaded ? "xref_unloaded" : "xref_unresolved";
                    snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                    {
                        RootSource = rootSource,
                        XrefChain = chainStr,
                        InsertionHandleChain = handleStr,
                        ReasonCode = reason,
                        Path = targetBtr.PathName,
                    });
                    snapshot.Warnings.Add($"Skipped unresolved xref '{chainStr}' ({reason}): '{targetBtr.PathName}'.");
                    return;
                }

                var xrefDb = targetBtr.GetXrefDatabase(false);
                if (xrefDb == null)
                {
                    snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                    {
                        RootSource = rootSource,
                        XrefChain = chainStr,
                        InsertionHandleChain = handleStr,
                        ReasonCode = "xref_unresolved",
                        Path = targetBtr.PathName,
                    });
                    snapshot.Warnings.Add($"Skipped xref '{chainStr}': null xref database.");
                    return;
                }

                using var xrefTr = xrefDb.TransactionManager.StartTransaction();
                var xrefBt = (BlockTable)xrefTr.GetObject(xrefDb.BlockTableId, OpenMode.ForRead);
                var xrefMs = (BlockTableRecord)xrefTr.GetObject(xrefBt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                var xrefPath = !string.IsNullOrWhiteSpace(xrefDb.Filename) ? xrefDb.Filename : targetBtr.PathName;
                TraverseBlockSpace(
                    xrefTr,
                    xrefDb,
                    xrefMs,
                    xrefPath,
                    Path.GetDirectoryName(xrefPath) ?? originalOwnerDir,
                    rootSource,
                    spaceLabel,
                    layoutName,
                    nextTransform,
                    inXref: true,
                    nextXrefChain,
                    nextHandleChain,
                    blockHandleChain,
                    nextDepth,
                    blockDepth: 0,
                    blockVisitedIds: new HashSet<ObjectId>(),
                    isHeadlessFileMode: false,
                    stageReadRoot: string.Empty,
                    ref snapshotCounter,
                    cycleStack: cycleStack,
                    inheritedColor: inheritedColor,
                    options: options,
                    budget: budget,
                    snapshot: snapshot,
                    targetList: targetList,
                    collectInsideDefinition: collectInsideDefinition);
                xrefTr.Commit();
                return;
            }

            // Headless file mode: NO FindFile; validate strictly pre-probe!
            if (!AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                originalOwnerDir,
                targetBtr.PathName,
                out var validatedChildPath,
                out var policyRejected,
                out var rejectReason))
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_rejected_by_path_policy",
                    Path = targetBtr.PathName,
                });
                snapshot.Warnings.Add($"Skipped policy-rejected xref '{chainStr}' ('{targetBtr.PathName}'): {rejectReason}");
                return;
            }

            if (!File.Exists(validatedChildPath))
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_file_not_found",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Skipped missing xref '{chainStr}' at '{validatedChildPath}'.");
                return;
            }

            if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(validatedChildPath, out var repSeg, out var repErr) || repErr != null)
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_rejected_by_path_policy",
                    Path = repSeg ?? validatedChildPath,
                });
                snapshot.Warnings.Add(repErr != null
                    ? $"Skipped xref '{chainStr}' after reparse probe failure: {repErr}"
                    : $"Skipped xref '{chainStr}' with reparse point at '{repSeg}'.");
                return;
            }

            var childBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(validatedChildPath);
            if (childBaseline.IsDirectoryCollision ||
                !childBaseline.HasParentIdentity ||
                !AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(validatedChildPath, childBaseline, out _))
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_rejected_by_path_policy",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Skipped xref '{chainStr}' because parent directory binding failed for '{validatedChildPath}'.");
                return;
            }

            var childStagedPath = Path.Combine(stageReadRoot, $"xref_{++snapshotCounter:D4}_{Path.GetFileName(validatedChildPath)}");
            if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                validatedChildPath,
                childStagedPath,
                budget.RemainingXrefBytes,
                out var childId,
                out var childBytes,
                out var childHeader,
                out var childSnapErr))
            {
                if (childSnapErr?.ErrorCode == CadErrorCode.ResourceLimitExceeded)
                {
                    throw new CadResourceLimitException(childSnapErr.Message ?? "Cumulative xref snapshot budget exceeded.");
                }

                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_read_failed",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Failed to snapshot xref '{chainStr}': {childSnapErr?.Message}");
                return;
            }

            if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(validatedChildPath, childBaseline, out _) ||
                !AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(childBaseline, childId, validatedChildPath, out _))
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_read_failed",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Skipped xref '{chainStr}' due to concurrent source/parent modification during snapshot.");
                return;
            }

            budget.RemainingXrefBytes = Math.Max(0, budget.RemainingXrefBytes - childBytes);

            if (!cycleStack.Add(childId))
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_cycle_detected",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Skipped cyclic xref '{chainStr}' ('{validatedChildPath}').");
                return;
            }

            try
            {
                var childHdrInfo = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(childHeader);
                if (!AutoCadFileIdentity.ValidateCodePageGate(childHdrInfo, allowLossyCodePageConversion: false, out var childCpErr))
                {
                    throw new CadFatalApiException(childCpErr!);
                }

                using var childDb = new Database(false, true);
                var prevWorking = HostApplicationServices.WorkingDatabase;
                try
                {
                    HostApplicationServices.WorkingDatabase = childDb;
                    childDb.ReadDwgFile(childStagedPath, FileOpenMode.OpenForReadAndAllShare, true, string.Empty);
                    childDb.CloseInput(true);

                    using var childTr = childDb.TransactionManager.StartTransaction();
                    var childBt = (BlockTable)childTr.GetObject(childDb.BlockTableId, OpenMode.ForRead);
                    var childMs = (BlockTableRecord)childTr.GetObject(childBt[BlockTableRecord.ModelSpace], OpenMode.ForRead);
                    TraverseBlockSpace(
                        childTr,
                        childDb,
                        childMs,
                        validatedChildPath,
                        Path.GetDirectoryName(validatedChildPath) ?? originalOwnerDir,
                        rootSource,
                        spaceLabel,
                        layoutName,
                        nextTransform,
                        inXref: true,
                        nextXrefChain,
                        nextHandleChain,
                        blockHandleChain,
                        nextDepth,
                        blockDepth: 0,
                        blockVisitedIds: new HashSet<ObjectId>(),
                        isHeadlessFileMode: true,
                        stageReadRoot: stageReadRoot,
                        ref snapshotCounter,
                        cycleStack: cycleStack,
                        inheritedColor: inheritedColor,
                        options: options,
                        budget: budget,
                        snapshot: snapshot,
                        targetList: targetList,
                        collectInsideDefinition: collectInsideDefinition);
                    childTr.Commit();
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevWorking;
                }
            }
            catch (CadFatalApiException)
            {
                throw;
            }
            catch (CadResourceLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                snapshot.IncompleteScopes.Add(new CadIncompleteScopeInfo
                {
                    RootSource = rootSource,
                    XrefChain = chainStr,
                    InsertionHandleChain = handleStr,
                    ReasonCode = "xref_read_failed",
                    Path = validatedChildPath,
                });
                snapshot.Warnings.Add($"Failed to open xref '{chainStr}' ('{validatedChildPath}'): {ex.Message}");
            }
            finally
            {
                cycleStack.Remove(childId);
            }
        }

        private static void FinalizeSceneSnapshot(
            CadSceneSnapshot snapshot,
            CadReadOptions options,
            TraversalBudget budget,
            ref int unsupportedTotal,
            List<string> warnings,
            List<CadIncompleteScopeInfo> incomplete,
            List<CadImportUnsupportedItem> unsupported,
            out CadApiResponse? error)
        {
            error = null;
            foreach (var w in warnings)
            {
                snapshot.Warnings.Add(w);
            }

            foreach (var inc in incomplete)
            {
                snapshot.IncompleteScopes.Add(inc);
            }

            foreach (var u in unsupported)
            {
                snapshot.UnsupportedItems.Add(u);
            }

            snapshot.UnsupportedTotalCount += unsupportedTotal;

            if (string.Equals(options.OnUnsupportedGeometry, "fail", StringComparison.Ordinal) &&
                snapshot.UnsupportedTotalCount > 0)
            {
                var first = snapshot.UnsupportedItems.FirstOrDefault();
                error = CadApiResponse.Fail(
                    CadErrorCode.UnsupportedGeometry,
                    $"Encountered {snapshot.UnsupportedTotalCount} unsupported CAD entity(ies); first: '{first?.EntityType}' ({first?.EntityKey}) reason='{first?.Reason}'.",
                    422,
                    retryable: false,
                    outcome: "not_committed");
                return;
            }

            if (options.ConsolidateSplitHatches)
            {
                ConsolidateSplitHatchesForImport(snapshot.TopLevelItems);
                foreach (var def in snapshot.BlockDefs.Values)
                {
                    ConsolidateSplitHatchesForImport(def.Members);
                }
            }

            // Assign unique Rhino InstanceDefinition names for cached blocks
            var usedDefNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var def in snapshot.BlockDefs.Values)
            {
                var baseName = string.IsNullOrWhiteSpace(def.BlockName) ? $"RookBlock_{def.Handle}" : def.BlockName;
                var candidate = baseName;
                if (!usedDefNames.Add(candidate))
                {
                    candidate = $"{baseName}_{def.Handle}";
                    var suffix = 1;
                    while (!usedDefNames.Add(candidate))
                    {
                        candidate = $"{baseName}_{def.Handle}_{++suffix}";
                    }
                }

                def.UniqueRhinoName = candidate;
            }

            PopulatePlacedBlockBounds(snapshot, budget);
        }

        private static void PopulatePlacedBlockBounds(CadSceneSnapshot snapshot, TraversalBudget budget)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal);

            BoundingBox ComputeWorldBounds(string defKey, RhinoGeom.Transform worldTransform)
            {
                if (!visited.Add(defKey) || !snapshot.BlockDefs.TryGetValue(defKey, out var def))
                {
                    return BoundingBox.Empty;
                }

                var acc = BoundingBox.Empty;
                try
                {
                    foreach (var m in def.Members)
                    {
                        if (m.IsHiddenDefinitionMember || m.IsInvisibleConstantAttDef)
                        {
                            continue;
                        }

                        if (m.BlockCacheKey != null)
                        {
                            budget.IncrementInstance();
                            // Nested m.InsertTransform maps S-scaled child def into S-scaled parent def space.
                            var childBox = ComputeWorldBounds(m.BlockCacheKey, worldTransform * m.InsertTransform);
                            if (childBox.IsValid)
                            {
                                acc.Union(childBox);
                            }
                        }
                        else if (m.Geometry != null)
                        {
                            budget.IncrementEntity();
                            var gb = m.Geometry.GetBoundingBox(worldTransform);
                            if (gb.IsValid)
                            {
                                acc.Union(gb);
                            }
                        }
                    }
                }
                finally
                {
                    visited.Remove(defKey);
                }

                return acc;
            }

            foreach (var item in snapshot.TopLevelItems)
            {
                if (item.BlockCacheKey == null)
                {
                    continue;
                }

                var placedBox = ComputeWorldBounds(item.BlockCacheKey, item.InsertTransform);
                if (!placedBox.IsValid)
                {
                    continue;
                }

                item.BboxMin = ToArray3(placedBox.Min);
                item.BboxMax = ToArray3(placedBox.Max);
                item.Centroid = placedBox.Center;
            }
        }

        private static void ConsolidateSplitHatchesForImport(List<CadTranslatedEntityItem> items)
        {
            var splitCandidates = items
                .Where(i => string.Equals(i.CanonicalType, "hatch", StringComparison.Ordinal) &&
                            (!string.IsNullOrEmpty(i.RookSplitGroup) || !string.IsNullOrEmpty(i.RookRhinoId)) &&
                            i.RawPartIndex.HasValue &&
                            i.RawPartCount.HasValue &&
                            i.RawPartCount.Value > 1)
                .ToList();

            if (splitCandidates.Count == 0)
            {
                return;
            }

            var grpMap = new Dictionary<string, List<CadTranslatedEntityItem>>(StringComparer.OrdinalIgnoreCase);
            var consolInputs = new List<SplitHatchConsolidationItem>(splitCandidates.Count);
            for (var idx = 0; idx < splitCandidates.Count; idx++)
            {
                var item = splitCandidates[idx];
                var groupToken = !string.IsNullOrEmpty(item.RookSplitGroup)
                    ? "sg:" + item.RookSplitGroup
                    : item.RookRhinoId!;
                var gk = $"{item.RootSource}|{item.OccurrenceChain}|{groupToken}";
                if (!grpMap.TryGetValue(gk, out var list))
                {
                    list = new List<CadTranslatedEntityItem>();
                    grpMap[gk] = list;
                }

                list.Add(item);
                consolInputs.Add(new SplitHatchConsolidationItem
                {
                    GroupKey = gk,
                    PartIndex = item.RawPartIndex!.Value,
                    PartCount = item.RawPartCount!.Value,
                    ItemId = idx.ToString(CultureInfo.InvariantCulture),
                });
            }

            var results = CadImportDiffHelpers.ValidateAndConsolidateSplitHatchGroups(consolInputs);
            foreach (var res in results)
            {
                if (!res.IsValidCompleteSet || !grpMap.TryGetValue(res.GroupKey, out var groupItems) || groupItems.Count == 0)
                {
                    continue;
                }

                var ordered = groupItems.OrderBy(i => i.RawPartIndex!.Value).ToList();
                var primary = ordered[0];
                var totalArea = ordered.All(i => i.Area.HasValue) ? ordered.Sum(i => i.Area!.Value) : (double?)null;
                var allPolys = new List<RhinoGeom.Curve>();
                foreach (var part in ordered)
                {
                    if (part.Geometry is RhinoGeom.Hatch h)
                    {
                        foreach (var c in h.Get3dCurves(outer: true))
                        {
                            allPolys.Add(c);
                        }

                        foreach (var c in h.Get3dCurves(outer: false))
                        {
                            allPolys.Add(c);
                        }
                    }
                }

                if (ordered.All(i => i.Geometry is RhinoGeom.Hatch) && ordered.Count > 1 && ordered[0].Geometry is RhinoGeom.Hatch firstHatch)
                {
                    var bbox = BoundingBox.Empty;
                    foreach (var p in ordered)
                    {
                        if (p.Geometry != null)
                        {
                            bbox.Union(p.Geometry.GetBoundingBox(accurate: true));
                        }
                    }

                    // Keep consolidated parts logically linked while preserving individual Rhino hatch objects OR merging single Hatch
                    // Revision 4 rule: consolidate Slice 4A split hatches ONLY when complete unique 0..K-1 set exists.
                    // Consolidate into a single representative entry referencing index 0..K-1.
                    var combinedHatches = ordered.Select(o => (RhinoGeom.Hatch)o.Geometry!).ToList();
                    var outerCurves = new List<RhinoGeom.Curve>();
                    foreach (var h in combinedHatches)
                    {
                        outerCurves.AddRange(h.Get3dCurves(outer: true));
                        outerCurves.AddRange(h.Get3dCurves(outer: false));
                    }

                    RhinoGeom.Hatch[]? merged = null;
                    if (outerCurves.Count > 0)
                    {
                        try
                        {
                            merged = RhinoGeom.Hatch.Create(outerCurves, firstHatch.PatternIndex, firstHatch.PatternRotation, firstHatch.PatternScale, 1e-4);
                        }
                        catch
                        {
                            merged = null;
                        }
                    }

                    if (merged != null && merged.Length == 1)
                    {
                        var consolidated = new CadTranslatedEntityItem
                        {
                            EntityKey = primary.EntityKey,
                            OccurrenceChain = primary.OccurrenceChain,
                            RootSource = primary.RootSource,
                            SourceDwgPath = primary.SourceDwgPath,
                            Handle = primary.Handle,
                            CadEntityType = primary.CadEntityType,
                            CanonicalType = primary.CanonicalType,
                            CadLayer = primary.CadLayer,
                            SplitCadLayer = primary.SplitCadLayer,
                            RhinoLayer = primary.RhinoLayer,
                            Space = primary.Space,
                            InXref = primary.InXref,
                            HostXrefName = primary.HostXrefName,
                            Geometry = merged[0],
                            RhinoGeometryType = "Hatch",
                            GeometryClass = "Hatch",
                            EffectiveColor = primary.EffectiveColor,
                            PartIndex = 0,
                            PartCount = 1,
                            RookRhinoId = primary.RookRhinoId,
                            RookSplitGroup = primary.RookSplitGroup,
                            AreaStatus = totalArea.HasValue ? "measured" : primary.AreaStatus,
                            Area = totalArea,
                            BboxMin = ToArray3(bbox.Min),
                            BboxMax = ToArray3(bbox.Max),
                            Centroid = bbox.IsValid ? bbox.Center : primary.Centroid,
                            Attributes = primary.Attributes,
                            OrdinaryXDataPairs = primary.OrdinaryXDataPairs,
                            XDataByRegApp = primary.XDataByRegApp,
                            AllRegAppXDataPairs = primary.AllRegAppXDataPairs,
                        };

                        var insertAt = items.IndexOf(ordered[0]);
                        foreach (var rm in ordered)
                        {
                            items.Remove(rm);
                        }

                        items.Insert(Math.Min(insertAt, items.Count), consolidated);
                    }
                }
            }
        }

        private static List<GeometryBase>? TranslateEntityGeometries(
            Entity ent,
            RhinoGeom.Transform destTransform,
            double unitScale,
            bool failOnApproximation,
            out string? unsupportedReason,
            out string? textValue,
            out string? entityWarning)
        {
            unsupportedReason = null;
            textValue = null;
            entityWarning = null;

            GeometryBase? Single(GeometryBase? g) => g;

            List<GeometryBase>? Wrap(GeometryBase? g) =>
                g != null ? new List<GeometryBase>(1) { g } : null;

            switch (ent)
            {
                case Line line:
                {
                    var lc = new LineCurve(ToRhinoPt(line.StartPoint), ToRhinoPt(line.EndPoint));
                    lc.Transform(destTransform);
                    return Wrap(Single(lc));
                }

                case Circle circle:
                {
                    var plane = CreatePlaneFromNormal(ToRhinoPt(circle.Center), ToRhinoVec(circle.Normal));
                    var cc = new ArcCurve(new RhinoGeom.Circle(plane, circle.Radius));
                    var crv = cc.ToNurbsCurve();
                    crv.Transform(destTransform);
                    return Wrap(crv);
                }

                case Arc arc:
                {
                    var plane = CreatePlaneFromNormal(ToRhinoPt(arc.Center), ToRhinoVec(arc.Normal));
                    var angle = arc.EndAngle - arc.StartAngle;
                    while (angle <= 0.0)
                    {
                        angle += 2.0 * Math.PI;
                    }

                    var ac = new ArcCurve(new RhinoGeom.Arc(new RhinoGeom.Circle(plane, arc.Radius), new Interval(arc.StartAngle, arc.StartAngle + angle)));
                    var crv = ac.ToNurbsCurve();
                    crv.Transform(destTransform);
                    return Wrap(crv);
                }

                case AcadDb.Ellipse ell:
                {
                    var center = ToRhinoPt(ell.Center);
                    var major = ToRhinoVec(ell.MajorAxis);
                    var normal = ToRhinoVec(ell.Normal);
                    if (!normal.Unitize() || major.Length <= 1e-12)
                    {
                        unsupportedReason = "degenerate_ellipse";
                        return null;
                    }

                    var minorDir = Vector3d.CrossProduct(normal, major);
                    if (!minorDir.Unitize())
                    {
                        unsupportedReason = "degenerate_ellipse";
                        return null;
                    }

                    var xDir = major;
                    var a = major.Length;
                    var b = a * ell.RadiusRatio;
                    xDir.Unitize();
                    var ellPlane = new Plane(center, xDir, minorDir);
                    var rhinoEllipse = new RhinoGeom.Ellipse(ellPlane, a, b);
                    var fullNurbs = rhinoEllipse.ToNurbsCurve();
                    if (fullNurbs == null)
                    {
                        unsupportedReason = "ellipse_translation_failed";
                        return null;
                    }

                    if (!ell.Closed)
                    {
                        var pStart = ToRhinoPt(ell.GetPointAtParameter(ell.StartParam));
                        var pMid = ToRhinoPt(ell.GetPointAtParameter(0.5 * (ell.StartParam + ell.EndParam)));
                        var pEnd = ToRhinoPt(ell.GetPointAtParameter(ell.EndParam));

                        if (fullNurbs.ClosestPoint(pStart, out var t0) &&
                            fullNurbs.ClosestPoint(pMid, out var tm) &&
                            fullNurbs.ClosestPoint(pEnd, out var t1))
                        {
                            var pieces = fullNurbs.Split(new[] { t0, t1 });
                            RhinoGeom.Curve? chosen = null;
                            if (pieces != null)
                            {
                                var bestDist = double.MaxValue;
                                foreach (var piece in pieces)
                                {
                                    if (piece.ClosestPoint(pMid, out var pt))
                                    {
                                        var d = piece.PointAt(pt).DistanceTo(pMid);
                                        if (d < bestDist)
                                        {
                                            bestDist = d;
                                            chosen = piece;
                                        }
                                    }
                                }
                            }

                            if (chosen != null)
                            {
                                chosen.Transform(destTransform);
                                return Wrap(chosen);
                            }
                        }
                    }

                    fullNurbs.Transform(destTransform);
                    return Wrap(fullNurbs);
                }

                case AcadDb.Polyline pl:
                {
                    if (pl.NumberOfVertices < 2)
                    {
                        unsupportedReason = "degenerate_polyline";
                        return null;
                    }

                    if (pl.NumberOfVertices > MaxEntityVertices)
                    {
                        throw new CadResourceLimitException(
                            $"Polyline vertex count ({pl.NumberOfVertices}) exceeded maxEntityVertices ({MaxEntityVertices}).");
                    }

                    var pc = new PolyCurve();
                    var segCount = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
                    for (var i = 0; i < segCount; i++)
                    {
                        var p0 = ToRhinoPt(pl.GetPoint3dAt(i));
                        var p1 = ToRhinoPt(pl.GetPoint3dAt((i + 1) % pl.NumberOfVertices));
                        var bulge = pl.GetBulgeAt(i);
                        if (Math.Abs(bulge) > 1e-6 && p0.DistanceTo(p1) > 1e-9)
                        {
                            var v0 = pl.GetPoint2dAt(i);
                            var v1 = pl.GetPoint2dAt((i + 1) % pl.NumberOfVertices);
                            var mid2d = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(v0.X, v0.Y, v1.X, v1.Y, bulge, 1);
                            if (mid2d.Count > 0)
                            {
                                var ocs = pl.Ecs;
                                var midWcs = new AcadGeom.Point3d(mid2d[0].X, mid2d[0].Y, pl.Elevation).TransformBy(ocs);
                                var arc = new RhinoGeom.Arc(p0, ToRhinoPt(midWcs), p1);
                                if (arc.IsValid)
                                {
                                    pc.Append(arc);
                                    continue;
                                }
                            }
                        }

                        if (p0.DistanceTo(p1) > 1e-9)
                        {
                            pc.Append(new RhinoGeom.Line(p0, p1));
                        }
                    }

                    if (pc.SegmentCount == 0)
                    {
                        unsupportedReason = "degenerate_polyline";
                        return null;
                    }

                    pc.Transform(destTransform);
                    return Wrap(pc);
                }

                case Polyline2d pl2:
                {
                    var tr = pl2.Database.TransactionManager.TopTransaction;
                    if (tr != null && pl2.PolyType == Poly2dType.SimplePoly)
                    {
                        var verts = new List<(Point3d Pos, AcadGeom.Point3d OcsPos, double Bulge)>();
                        foreach (ObjectId vid in pl2)
                        {
                            if (vid.IsNull || tr.GetObject(vid, OpenMode.ForRead) is not Vertex2d v2 || v2.IsErased)
                            {
                                continue;
                            }

                            if (verts.Count >= MaxEntityVertices)
                            {
                                throw new CadResourceLimitException($"Polyline2d vertex count exceeded maxEntityVertices ({MaxEntityVertices}).");
                            }

                            verts.Add((ToRhinoPt(pl2.VertexPosition(v2)), v2.Position, v2.Bulge));
                        }

                        if (verts.Count < 2)
                        {
                            unsupportedReason = "degenerate_polyline";
                            return null;
                        }

                        var pc = new PolyCurve();
                        var segCount = pl2.Closed ? verts.Count : verts.Count - 1;
                        var ocsToWcs = AcadGeom.Matrix3d.PlaneToWorld(pl2.Normal);
                        for (var i = 0; i < segCount; i++)
                        {
                            var a = verts[i];
                            var b = verts[(i + 1) % verts.Count];
                            if (Math.Abs(a.Bulge) > 1e-6 && a.Pos.DistanceTo(b.Pos) > 1e-9)
                            {
                                var mid2d = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(
                                    a.OcsPos.X, a.OcsPos.Y, b.OcsPos.X, b.OcsPos.Y, a.Bulge, 1);
                                if (mid2d.Count > 0)
                                {
                                    var midWcs = new AcadGeom.Point3d(mid2d[0].X, mid2d[0].Y, pl2.Elevation).TransformBy(ocsToWcs);
                                    var arc = new RhinoGeom.Arc(a.Pos, ToRhinoPt(midWcs), b.Pos);
                                    if (arc.IsValid)
                                    {
                                        pc.Append(arc);
                                        continue;
                                    }
                                }
                            }

                            if (a.Pos.DistanceTo(b.Pos) > 1e-9)
                            {
                                pc.Append(new RhinoGeom.Line(a.Pos, b.Pos));
                            }
                        }

                        if (pc.SegmentCount == 0)
                        {
                            unsupportedReason = "degenerate_polyline";
                            return null;
                        }

                        pc.Transform(destTransform);
                        return Wrap(pc);
                    }

                    // Spline/fit Polyline2d -> use exact underlying Curve.Spline when available
                    using var fitSpline = pl2.Spline;
                    if (fitSpline != null)
                    {
                        var spGeoms = TranslateEntityGeometries(fitSpline, destTransform, unitScale, failOnApproximation, out unsupportedReason, out _, out entityWarning);
                        if (spGeoms != null && spGeoms.Count > 0)
                        {
                            return spGeoms;
                        }
                    }

                    return Wrap(SampleCurvedAcadPolyline((AcadDb.Curve)pl2, destTransform, failOnApproximation, out unsupportedReason, out entityWarning));
                }

                case Polyline3d pl3:
                {
                    var tr = pl3.Database.TransactionManager.TopTransaction;
                    if (tr != null && pl3.PolyType == Poly3dType.SimplePoly)
                    {
                        var pts = new List<Point3d>();
                        foreach (ObjectId vid in pl3)
                        {
                            if (vid.IsNull || tr.GetObject(vid, OpenMode.ForRead) is not PolylineVertex3d v3 || v3.IsErased)
                            {
                                continue;
                            }

                            if (pts.Count >= MaxEntityVertices)
                            {
                                throw new CadResourceLimitException($"Polyline3d vertex count exceeded maxEntityVertices ({MaxEntityVertices}).");
                            }

                            pts.Add(ToRhinoPt(v3.Position));
                        }

                        if (pl3.Closed && pts.Count >= 2 && pts[0].DistanceTo(pts[pts.Count - 1]) > 1e-9)
                        {
                            pts.Add(pts[0]);
                        }

                        if (pts.Count < 2)
                        {
                            unsupportedReason = "degenerate_polyline";
                            return null;
                        }

                        var poly = new PolylineCurve(pts);
                        poly.Transform(destTransform);
                        return Wrap(poly);
                    }

                    using var fitSpline3 = pl3.Spline;
                    if (fitSpline3 != null)
                    {
                        var spGeoms = TranslateEntityGeometries(fitSpline3, destTransform, unitScale, failOnApproximation, out unsupportedReason, out _, out entityWarning);
                        if (spGeoms != null && spGeoms.Count > 0)
                        {
                            return spGeoms;
                        }
                    }

                    return Wrap(SampleCurvedAcadPolyline((AcadDb.Curve)pl3, destTransform, failOnApproximation, out unsupportedReason, out entityWarning));
                }

                case Spline spline:
                {
                    var nd = spline.NurbsData;
                    var ctrlPts = nd.GetControlPoints();
                    if (ctrlPts == null || ctrlPts.Count < 2)
                    {
                        unsupportedReason = "degenerate_spline";
                        return null;
                    }

                    if (ctrlPts.Count > MaxEntityVertices)
                    {
                        throw new CadResourceLimitException(
                            $"Spline control point count ({ctrlPts.Count}) exceeded maxEntityVertices ({MaxEntityVertices}).");
                    }

                    var rawPts = new Point3d[ctrlPts.Count];
                    for (var i = 0; i < ctrlPts.Count; i++)
                    {
                        rawPts[i] = ToRhinoPt(ctrlPts[i]);
                    }

                    var wCol = nd.GetWeights();
                    var rawWeights = new double[wCol?.Count ?? 0];
                    for (var i = 0; i < rawWeights.Length; i++)
                    {
                        rawWeights[i] = wCol![i];
                    }

                    var kCol = nd.GetKnots();
                    var rawKnots = new double[kCol?.Count ?? 0];
                    for (var i = 0; i < rawKnots.Length; i++)
                    {
                        rawKnots[i] = kCol![i];
                    }

                    return Wrap(TranslateNurbsData(
                        nd.Degree,
                        nd.Rational,
                        nd.Periodic,
                        rawPts,
                        rawWeights,
                        rawKnots,
                        t => ToRhinoPt(spline.GetPointAtParameter(t)),
                        spline.StartParam,
                        spline.EndParam,
                        destTransform,
                        failOnApproximation,
                        out unsupportedReason,
                        out entityWarning));
                }

                case AcadDb.Hatch hatch:
                {
                    return TranslateHatch(hatch, destTransform, failOnApproximation, out unsupportedReason, out entityWarning);
                }

                case DBPoint pt:
                {
                    var rp = ToRhinoPt(pt.Position);
                    rp.Transform(destTransform);
                    return Wrap(new RhinoGeom.Point(rp));
                }

                case DBText dbText:
                {
                    textValue = dbText.TextString ?? string.Empty;
                    var plane = CreatePlaneFromNormal(ToRhinoPt(dbText.Position), ToRhinoVec(dbText.Normal));
                    plane.Rotate(dbText.Rotation, plane.Normal);
                    var yLenBefore = plane.YAxis.Length;
                    var xVec = CadImportDiffHelpers.TransformLinearVector(destTransform, plane.XAxis);
                    var yVec = CadImportDiffHelpers.TransformLinearVector(destTransform, plane.YAxis);
                    var originPt = plane.Origin;
                    originPt.Transform(destTransform);
                    var scaleH = yLenBefore > 1e-12 ? yVec.Length / yLenBefore : 1.0;
                    var effectiveScaleH = (scaleH > 0.0 && !double.IsNaN(scaleH) && !double.IsInfinity(scaleH)) ? scaleH : 1.0;
                    var rawHeight = dbText.Height * effectiveScaleH;
                    var te = new TextEntity
                    {
                        PlainText = textValue,
                        Plane = new Plane(originPt, xVec, yVec),
                        TextHeight = (rawHeight > 0.0 && !double.IsNaN(rawHeight) && !double.IsInfinity(rawHeight)) ? rawHeight : 1e-4,
                    };
                    return Wrap(te);
                }

                case MText mtext:
                {
                    textValue = mtext.Text ?? string.Empty;
                    var origin = ToRhinoPt(mtext.Location);
                    var xDir = ToRhinoVec(mtext.Direction);
                    var normal = ToRhinoVec(mtext.Normal);
                    if (!normal.Unitize())
                    {
                        normal = Vector3d.ZAxis;
                    }

                    if (!xDir.Unitize())
                    {
                        xDir = Vector3d.XAxis;
                    }

                    var yDir = Vector3d.CrossProduct(normal, xDir);
                    yDir.Unitize();
                    var txOrigin = origin;
                    txOrigin.Transform(destTransform);
                    var txX = CadImportDiffHelpers.TransformLinearVector(destTransform, xDir);
                    var txY = CadImportDiffHelpers.TransformLinearVector(destTransform, yDir);
                    var scaleH = txY.Length;
                    var scaleW = txX.Length;
                    var effectiveScaleH = (scaleH > 0.0 && !double.IsNaN(scaleH) && !double.IsInfinity(scaleH)) ? scaleH : 1.0;
                    var effectiveScaleW = (scaleW > 0.0 && !double.IsNaN(scaleW) && !double.IsInfinity(scaleW)) ? scaleW : 1.0;
                    var rawHeight = mtext.TextHeight * effectiveScaleH;
                    var te = new TextEntity
                    {
                        PlainText = textValue,
                        Plane = new Plane(txOrigin, txX, txY),
                        TextHeight = (rawHeight > 0.0 && !double.IsNaN(rawHeight) && !double.IsInfinity(rawHeight)) ? rawHeight : 1e-4,
                        Justification = MapAcadAttachmentToRhinoJustification(mtext.Attachment),
                    };
                    if (mtext.Width > 1e-9)
                    {
                        te.TextIsWrapped = true;
                        te.FormatWidth = mtext.Width * effectiveScaleW;
                    }

                    return Wrap(te);
                }

                case Solid solid:
                {
                    var mesh = new Mesh();
                    for (short i = 0; i < 4; i++)
                    {
                        var p = ToRhinoPt(solid.GetPointAt(i));
                        p.Transform(destTransform);
                        mesh.Vertices.Add(p);
                    }

                    if (mesh.Vertices[2].DistanceTo(mesh.Vertices[3]) <= 1e-9)
                    {
                        mesh.Faces.AddFace(0, 1, 2);
                    }
                    else
                    {
                        mesh.Faces.AddFace(0, 1, 3, 2);
                    }

                    mesh.Normals.ComputeNormals();
                    mesh.Compact();
                    return Wrap(mesh);
                }

                case AcadDb.Trace trace:
                {
                    var mesh = new Mesh();
                    for (short i = 0; i < 4; i++)
                    {
                        var p = ToRhinoPt(trace.GetPointAt(i));
                        p.Transform(destTransform);
                        mesh.Vertices.Add(p);
                    }

                    if (mesh.Vertices[2].DistanceTo(mesh.Vertices[3]) <= 1e-9)
                    {
                        mesh.Faces.AddFace(0, 1, 2);
                    }
                    else
                    {
                        mesh.Faces.AddFace(0, 1, 3, 2);
                    }

                    mesh.Normals.ComputeNormals();
                    mesh.Compact();
                    return Wrap(mesh);
                }

                case Face face:
                {
                    var mesh = new Mesh();
                    for (short i = 0; i < 4; i++)
                    {
                        var p = ToRhinoPt(face.GetVertexAt(i));
                        p.Transform(destTransform);
                        mesh.Vertices.Add(p);
                    }

                    if (mesh.Vertices[2].DistanceTo(mesh.Vertices[3]) <= 1e-9)
                    {
                        mesh.Faces.AddFace(0, 1, 2);
                    }
                    else
                    {
                        mesh.Faces.AddFace(0, 1, 2, 3);
                    }

                    mesh.Normals.ComputeNormals();
                    mesh.Compact();
                    return Wrap(mesh);
                }

                default:
                    unsupportedReason = $"unsupported_entity_type_{ent.GetType().Name}";
                    return null;
            }
        }

        private static RhinoGeom.Curve? TranslateNurbsData(
            int degree,
            bool rational,
            bool periodic,
            Point3d[] rawPts,
            double[] rawWeights,
            double[] rawKnots,
            Func<double, Point3d> evalAtParam,
            double paramStart,
            double paramEnd,
            RhinoGeom.Transform destTransform,
            bool failOnApproximation,
            out string? unsupportedReason,
            out string? entityWarning)
        {
            unsupportedReason = null;
            entityWarning = null;
            if (periodic)
            {
                if (CadImportDiffHelpers.TryBuildPeriodicNurbsSpec(
                    degree,
                    rational,
                    rawPts,
                    rawWeights,
                    rawKnots,
                    out var pSpec,
                    out var requiresInterp,
                    out var pErr))
                {
                    var pNurbs = CadImportDiffHelpers.BuildRhinoPeriodicNurbsCurve(pSpec, destTransform);
                    if (pNurbs.IsValid)
                    {
                        return pNurbs;
                    }
                }

                if (!requiresInterp)
                {
                    unsupportedReason = pErr ?? "periodic_spline_translation_failed";
                    return null;
                }

                if (failOnApproximation)
                {
                    unsupportedReason = "non_uniform_periodic_spline_requires_approximation";
                    return null;
                }

                const double chordTol = 1e-4;
                var sampleCount = Math.Min(1024, Math.Max(128, rawPts.Length * 16));
                var sampled = new List<Point3d>(sampleCount + 1);
                for (var i = 0; i <= sampleCount; i++)
                {
                    var pt = evalAtParam(paramStart + ((paramEnd - paramStart) * i / sampleCount));
                    pt.Transform(destTransform);
                    sampled.Add(pt);
                }

                var interp = RhinoGeom.Curve.CreateInterpolatedCurve(sampled, Math.Min(3, degree));
                if (interp == null || !interp.IsValid)
                {
                    unsupportedReason = "non_uniform_periodic_spline_interpolation_failed";
                    return null;
                }

                // Evaluate EVERY interval midpoint BETWEEN adjacent interpolation samples so localized curvature spikes are caught.
                var maxDev = 0.0;
                for (var i = 0; i < sampleCount; i++)
                {
                    var u = (i + 0.5) / sampleCount;
                    var truth = evalAtParam(paramStart + ((paramEnd - paramStart) * u));
                    truth.Transform(destTransform);
                    if (interp.ClosestPoint(truth, out var tClosest))
                    {
                        var dev = interp.PointAt(tClosest).DistanceTo(truth);
                        if (dev > maxDev)
                        {
                            maxDev = dev;
                        }
                    }
                }

                if (maxDev > chordTol)
                {
                    unsupportedReason = $"non_uniform_periodic_spline_exceeded_chord_tolerance({maxDev:E2})";
                    return null;
                }

                entityWarning = $"Approximated non-uniform periodic spline within chord tolerance ({maxDev:E2}).";
                return interp;
            }

            // Non-periodic clamped NURBS
            var nc = new NurbsCurve(3, rational, degree + 1, rawPts.Length);
            for (var i = 0; i < rawPts.Length; i++)
            {
                var pt = rawPts[i];
                pt.Transform(destTransform);
                if (rational && i < rawWeights.Length && rawWeights[i] > 0.0)
                {
                    nc.Points.SetPoint(i, pt, rawWeights[i]);
                }
                else
                {
                    nc.Points.SetPoint(i, pt);
                }
            }

            if (rawKnots.Length == rawPts.Length + degree + 1)
            {
                for (var i = 0; i < nc.Knots.Count && i + 1 < rawKnots.Length - 1; i++)
                {
                    nc.Knots[i] = rawKnots[i + 1];
                }
            }
            else if (rawKnots.Length == nc.Knots.Count)
            {
                for (var i = 0; i < nc.Knots.Count; i++)
                {
                    nc.Knots[i] = rawKnots[i];
                }
            }

            if (!nc.IsValid)
            {
                unsupportedReason = "clamped_spline_invalid";
                return null;
            }

            return nc;
        }

        private static PolylineCurve? SampleCurvedAcadPolyline(
            AcadDb.Curve cadCurve,
            RhinoGeom.Transform destTransform,
            bool failOnApproximation,
            out string? unsupportedReason,
            out string? entityWarning)
        {
            unsupportedReason = null;
            entityWarning = null;
            if (failOnApproximation)
            {
                unsupportedReason = $"curved_polyline_requires_approximation_{cadCurve.GetType().Name}";
                return null;
            }

            var pts = new List<Point3d>();
            double p0, p1;
            int steps;
            try
            {
                p0 = cadCurve.StartParam;
                p1 = cadCurve.EndParam;
                steps = Math.Clamp((int)Math.Ceiling((p1 - p0) * 32), 64, 1024);
                for (var k = 0; k <= steps; k++)
                {
                    var param = p0 + ((p1 - p0) * k / steps);
                    var tp = ToRhinoPt(cadCurve.GetPointAtParameter(param));
                    tp.Transform(destTransform);
                    pts.Add(tp);
                }
            }
            catch
            {
                unsupportedReason = "polyline2d3d_sample_failed";
                return null;
            }

            if (pts.Count < 2)
            {
                unsupportedReason = "degenerate_polyline";
                return null;
            }

            var poly = new PolylineCurve(pts);
            var maxDev = 0.0;
            for (var k = 0; k < steps; k++)
            {
                var u = (k + 0.5) / steps;
                var truth = ToRhinoPt(cadCurve.GetPointAtParameter(p0 + ((p1 - p0) * u)));
                truth.Transform(destTransform);
                if (poly.ClosestPoint(truth, out var tc))
                {
                    var dev = poly.PointAt(tc).DistanceTo(truth);
                    if (dev > maxDev) maxDev = dev;
                }
            }

            if (maxDev > 1e-4)
            {
                unsupportedReason = $"polyline2d3d_exceeded_chord_tolerance({maxDev:E2})";
                return null;
            }

            entityWarning = $"Approximated fitted/spline polyline within chord tolerance ({maxDev:E2}).";
            return poly;
        }

        private static List<GeometryBase>? TranslateHatch(
            AcadDb.Hatch hatch,
            RhinoGeom.Transform destTransform,
            bool failOnApproximation,
            out string? unsupportedReason,
            out string? entityWarning)
        {
            unsupportedReason = null;
            entityWarning = null;
            if (hatch.NumberOfLoops <= 0)
            {
                unsupportedReason = "hatch_has_no_loops";
                return null;
            }

            var ocsToWcs = AcadGeom.Matrix3d.PlaneToWorld(hatch.Normal);
            var elevation = hatch.Elevation;
            var loopPolys = new List<(IReadOnlyList<(double X, double Y)> Polygon, double SignedArea)>();
            var loopCurvesWcs = new List<RhinoGeom.Curve?>();
            var rawLoopCount = 0;

            for (var li = 0; li < hatch.NumberOfLoops; li++)
            {
                HatchLoop loop;
                try
                {
                    loop = hatch.GetLoopAt(li);
                }
                catch
                {
                    unsupportedReason = $"hatch_loop_{li}_unreadable";
                    return null;
                }

                var poly2d = new List<(double X, double Y)>();
                RhinoGeom.Curve? rhinoCurve = null;

                if (loop.IsPolyline && loop.Polyline != null && loop.Polyline.Count >= 2)
                {
                    var bvCol = loop.Polyline;
                    var pc = new PolyCurve();
                    for (var vi = 0; vi < bvCol.Count; vi++)
                    {
                        var v0 = bvCol[vi].Vertex;
                        var v1 = bvCol[(vi + 1) % bvCol.Count].Vertex;
                        poly2d.Add((v0.X, v0.Y));
                        var bulge = bvCol[vi].Bulge;

                        var w0 = ToRhinoPt(new AcadGeom.Point3d(v0.X, v0.Y, elevation).TransformBy(ocsToWcs));
                        var w1 = ToRhinoPt(new AcadGeom.Point3d(v1.X, v1.Y, elevation).TransformBy(ocsToWcs));
                        if (Math.Abs(bulge) > 1e-6 && w0.DistanceTo(w1) > 1e-9)
                        {
                            var arcSamples = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(v0.X, v0.Y, v1.X, v1.Y, bulge, 5);
                            foreach (var sp in arcSamples)
                            {
                                poly2d.Add(sp);
                            }

                            var midIdx = arcSamples.Count / 2;
                            var wm = ToRhinoPt(new AcadGeom.Point3d(arcSamples[midIdx].X, arcSamples[midIdx].Y, elevation).TransformBy(ocsToWcs));
                            var arc = new RhinoGeom.Arc(w0, wm, w1);
                            if (arc.IsValid)
                            {
                                pc.Append(arc);
                                continue;
                            }
                        }

                        if (w0.DistanceTo(w1) > 1e-9)
                        {
                            pc.Append(new RhinoGeom.Line(w0, w1));
                        }
                    }

                    if (!pc.IsClosed && pc.SegmentCount > 0)
                    {
                        pc.MakeClosed(1e-4);
                    }

                    pc.Transform(destTransform);
                    rhinoCurve = pc;
                }
                else if (loop.Curves != null && loop.Curves.Count > 0)
                {
                    var segs = new List<RhinoGeom.Curve>();
                    foreach (AcadGeom.Curve2d c2d in loop.Curves)
                    {
                        if (c2d == null)
                        {
                            continue;
                        }

                        if (c2d is AcadGeom.LineSegment2d ls)
                        {
                            poly2d.Add((ls.StartPoint.X, ls.StartPoint.Y));
                            var p0 = ToRhinoPt(new AcadGeom.Point3d(ls.StartPoint.X, ls.StartPoint.Y, elevation).TransformBy(ocsToWcs));
                            var p1 = ToRhinoPt(new AcadGeom.Point3d(ls.EndPoint.X, ls.EndPoint.Y, elevation).TransformBy(ocsToWcs));
                            if (p0.DistanceTo(p1) > 1e-9)
                            {
                                var lineSeg = new LineCurve(p0, p1);
                                lineSeg.Transform(destTransform);
                                segs.Add(lineSeg);
                            }

                            continue;
                        }

                        if (c2d is AcadGeom.CircularArc2d ca)
                        {
                            var ivArc = ca.GetInterval();
                            var len = ivArc.UpperBound - ivArc.LowerBound;
                            for (var ai = 0; ai < 8; ai++)
                            {
                                var ap = ca.EvaluatePoint(ivArc.LowerBound + (len * ai / 8.0));
                                poly2d.Add((ap.X, ap.Y));
                            }

                            if (ca.IsClosed() || ca.StartPoint.IsEqualTo(ca.EndPoint))
                            {
                                var c0 = ToRhinoPt(new AcadGeom.Point3d(ca.StartPoint.X, ca.StartPoint.Y, elevation).TransformBy(ocsToWcs));
                                var pt1 = ca.EvaluatePoint(ivArc.LowerBound + (len / 3.0));
                                var pt2 = ca.EvaluatePoint(ivArc.LowerBound + (2.0 * len / 3.0));
                                var c1 = ToRhinoPt(new AcadGeom.Point3d(pt1.X, pt1.Y, elevation).TransformBy(ocsToWcs));
                                var c2 = ToRhinoPt(new AcadGeom.Point3d(pt2.X, pt2.Y, elevation).TransformBy(ocsToWcs));
                                var circle = new RhinoGeom.Circle(c0, c1, c2);
                                if (circle.IsValid)
                                {
                                    var arcCrv = new ArcCurve(circle);
                                    var nurbsArc = arcCrv.ToNurbsCurve();
                                    if (nurbsArc != null)
                                    {
                                        nurbsArc.Transform(destTransform);
                                        segs.Add(nurbsArc);
                                    }
                                    else
                                    {
                                        arcCrv.Transform(destTransform);
                                        segs.Add(arcCrv);
                                    }
                                    continue;
                                }
                            }
                            else
                            {
                                var midPt2 = ca.EvaluatePoint(0.5 * (ivArc.LowerBound + ivArc.UpperBound));
                                var sp = ToRhinoPt(new AcadGeom.Point3d(ca.StartPoint.X, ca.StartPoint.Y, elevation).TransformBy(ocsToWcs));
                                var mp = ToRhinoPt(new AcadGeom.Point3d(midPt2.X, midPt2.Y, elevation).TransformBy(ocsToWcs));
                                var ep = ToRhinoPt(new AcadGeom.Point3d(ca.EndPoint.X, ca.EndPoint.Y, elevation).TransformBy(ocsToWcs));
                                var arc = new RhinoGeom.Arc(sp, mp, ep);
                                if (arc.IsValid)
                                {
                                    var arcCrv = new ArcCurve(arc);
                                    var nurbsArc = arcCrv.ToNurbsCurve();
                                    if (nurbsArc != null)
                                    {
                                        nurbsArc.Transform(destTransform);
                                        segs.Add(nurbsArc);
                                    }
                                    else
                                    {
                                        arcCrv.Transform(destTransform);
                                        segs.Add(arcCrv);
                                    }
                                    continue;
                                }
                            }
                        }

                        if (c2d is AcadGeom.EllipticalArc2d ea)
                        {
                            var ivEll = ea.GetInterval();
                            var len = ivEll.UpperBound - ivEll.LowerBound;
                            for (var ei = 0; ei < 16; ei++)
                            {
                                var ep2 = ea.EvaluatePoint(ivEll.LowerBound + (len * ei / 16.0));
                                poly2d.Add((ep2.X, ep2.Y));
                            }

                            var centerWcs = ToRhinoPt(new AcadGeom.Point3d(ea.Center.X, ea.Center.Y, elevation).TransformBy(ocsToWcs));
                            var majWcs = ToRhinoVec(new AcadGeom.Vector3d(ea.MajorAxis.X, ea.MajorAxis.Y, 0.0).TransformBy(ocsToWcs));
                            var minWcs = ToRhinoVec(new AcadGeom.Vector3d(ea.MinorAxis.X, ea.MinorAxis.Y, 0.0).TransformBy(ocsToWcs));
                            if (majWcs.Unitize() && minWcs.Unitize() && ea.MajorRadius > 1e-12 && ea.MinorRadius > 1e-12)
                            {
                                var fullEll = new RhinoGeom.Ellipse(new Plane(centerWcs, majWcs, minWcs), ea.MajorRadius, ea.MinorRadius).ToNurbsCurve();
                                if (fullEll != null)
                                {
                                    if (ea.IsClosed())
                                    {
                                        fullEll.Transform(destTransform);
                                        segs.Add(fullEll);
                                        continue;
                                    }

                                    var pStart = ToRhinoPt(new AcadGeom.Point3d(ea.StartPoint.X, ea.StartPoint.Y, elevation).TransformBy(ocsToWcs));
                                    var mid2 = ea.EvaluatePoint(0.5 * (ivEll.LowerBound + ivEll.UpperBound));
                                    var pMid = ToRhinoPt(new AcadGeom.Point3d(mid2.X, mid2.Y, elevation).TransformBy(ocsToWcs));
                                    var pEnd = ToRhinoPt(new AcadGeom.Point3d(ea.EndPoint.X, ea.EndPoint.Y, elevation).TransformBy(ocsToWcs));
                                    if (fullEll.ClosestPoint(pStart, out var t0) &&
                                        fullEll.ClosestPoint(pMid, out var tm) &&
                                        fullEll.ClosestPoint(pEnd, out var t1))
                                    {
                                        var pieces = fullEll.Split(new[] { t0, t1 });
                                        RhinoGeom.Curve? chosen = null;
                                        var bestDist = double.MaxValue;
                                        if (pieces != null)
                                        {
                                            foreach (var piece in pieces)
                                            {
                                                if (piece.ClosestPoint(pMid, out var ptC))
                                                {
                                                    var d = piece.PointAt(ptC).DistanceTo(pMid);
                                                    if (d < bestDist)
                                                    {
                                                        bestDist = d;
                                                        chosen = piece;
                                                    }
                                                }
                                            }
                                        }

                                        if (chosen != null)
                                        {
                                            chosen.Transform(destTransform);
                                            segs.Add(chosen);
                                            continue;
                                        }
                                    }
                                }
                            }
                        }

                        if (c2d is AcadGeom.NurbCurve2d nc2)
                        {
                            var dd = nc2.DefinitionData;
                            var ivN = nc2.GetInterval();
                            var lenN = ivN.UpperBound - ivN.LowerBound;
                            for (var ni = 0; ni < 16; ni++)
                            {
                                var np2 = nc2.EvaluatePoint(ivN.LowerBound + (lenN * ni / 16.0));
                                poly2d.Add((np2.X, np2.Y));
                            }

                            var cp2 = dd.ControlPoints;
                            if (cp2 != null && cp2.Count >= 2)
                            {
                                var wPts = new Point3d[cp2.Count];
                                for (var ci = 0; ci < cp2.Count; ci++)
                                {
                                    wPts[ci] = ToRhinoPt(new AcadGeom.Point3d(cp2[ci].X, cp2[ci].Y, elevation).TransformBy(ocsToWcs));
                                }

                                var wts = new double[dd.Weights?.Count ?? 0];
                                for (var wi = 0; wi < wts.Length; wi++) wts[wi] = dd.Weights![wi];
                                var kts = new double[dd.Knots?.Count ?? 0];
                                for (var ki = 0; ki < kts.Length; ki++) kts[ki] = dd.Knots![ki];

                                var translatedNurb2 = TranslateNurbsData(
                                    dd.Degree,
                                    dd.Rational,
                                    dd.Periodic,
                                    wPts,
                                    wts,
                                    kts,
                                    u =>
                                    {
                                        var p2 = nc2.EvaluatePoint(u);
                                        return ToRhinoPt(new AcadGeom.Point3d(p2.X, p2.Y, elevation).TransformBy(ocsToWcs));
                                    },
                                    ivN.LowerBound,
                                    ivN.UpperBound,
                                    destTransform,
                                    failOnApproximation,
                                    out var n2Err,
                                    out var n2Warn);
                                if (translatedNurb2 != null)
                                {
                                    if (!string.IsNullOrEmpty(n2Warn))
                                    {
                                        entityWarning ??= n2Warn;
                                    }

                                    segs.Add(translatedNurb2);
                                    continue;
                                }

                                if (failOnApproximation)
                                {
                                    unsupportedReason = n2Err ?? "hatch_nurbcurve2d_translation_failed";
                                    return null;
                                }
                            }
                        }

                        if (failOnApproximation)
                        {
                            unsupportedReason = $"unsupported_hatch_edge_{c2d.GetType().Name}";
                            return null;
                        }

                        var iv = c2d.GetInterval();
                        const int samples = 64;
                        var pts3d = new List<Point3d>(samples + 1);
                        for (var si = 0; si <= samples; si++)
                        {
                            var param = iv.LowerBound + ((iv.UpperBound - iv.LowerBound) * si / samples);
                            var pt2 = c2d.EvaluatePoint(param);
                            if (si < samples)
                            {
                                poly2d.Add((pt2.X, pt2.Y));
                            }

                            var tp = ToRhinoPt(new AcadGeom.Point3d(pt2.X, pt2.Y, elevation).TransformBy(ocsToWcs));
                            tp.Transform(destTransform);
                            pts3d.Add(tp);
                        }

                        var polySeg = new PolylineCurve(pts3d);
                        var segMaxDev = 0.0;
                        for (var si = 0; si < samples; si++)
                        {
                            var uMid = iv.LowerBound + ((iv.UpperBound - iv.LowerBound) * (si + 0.5) / samples);
                            var mp2 = c2d.EvaluatePoint(uMid);
                            var truth = ToRhinoPt(new AcadGeom.Point3d(mp2.X, mp2.Y, elevation).TransformBy(ocsToWcs));
                            truth.Transform(destTransform);
                            if (polySeg.ClosestPoint(truth, out var tc))
                            {
                                var dev = polySeg.PointAt(tc).DistanceTo(truth);
                                if (dev > segMaxDev) segMaxDev = dev;
                            }
                        }

                        if (segMaxDev > 1e-4)
                        {
                            unsupportedReason = $"hatch_edge_{c2d.GetType().Name}_exceeded_chord_tolerance({segMaxDev:E2})";
                            return null;
                        }

                        entityWarning ??= $"Approximated hatch edge '{c2d.GetType().Name}' within chord tolerance ({segMaxDev:E2}).";
                        segs.Add(polySeg);
                    }

                    var joined = RhinoGeom.Curve.JoinCurves(segs, 1e-3);
                    if (joined != null && joined.Length > 0)
                    {
                        rhinoCurve = joined[0];
                        if (!rhinoCurve.IsClosed)
                        {
                            rhinoCurve.MakeClosed(1e-3);
                        }
                    }
                }

                if (rhinoCurve == null)
                {
                    unsupportedReason = $"hatch_loop_{li}_failed";
                    return null;
                }

                rawLoopCount += poly2d.Count;
                if (rawLoopCount > MaxEntityVertices)
                {
                    throw new CadResourceLimitException(
                        $"Hatch loop sample count exceeded maxEntityVertices ({MaxEntityVertices}).");
                }

                var signedArea = ComputeSignedPolygonArea2d(poly2d);
                loopPolys.Add((poly2d, signedArea));
                loopCurvesWcs.Add(rhinoCurve);
            }

            var classified = CadImportDiffHelpers.ClassifyHatchLoopsByStyle(loopPolys, hatch.HatchStyle);
            var boundaries = new List<RhinoGeom.Curve>();
            foreach (var outerIdx in classified.OuterLoopIndices)
            {
                var outerCrv = loopCurvesWcs[outerIdx];
                if (outerCrv == null)
                {
                    continue;
                }

                boundaries.Add(outerCrv);
                if (classified.OuterToInnerLoopIndices.TryGetValue(outerIdx, out var inners))
                {
                    foreach (var inIdx in inners)
                    {
                        var inCrv = loopCurvesWcs[inIdx];
                        if (inCrv != null)
                        {
                            boundaries.Add(inCrv);
                        }
                    }
                }
            }

            if (boundaries.Count == 0)
            {
                unsupportedReason = "hatch_no_valid_loops";
                return null;
            }

            var created = RhinoGeom.Hatch.Create(boundaries, 0, hatch.PatternAngle, hatch.PatternScale, 1e-3);
            if (created == null || created.Length == 0)
            {
                unsupportedReason = "hatch_creation_failed";
                return null;
            }

            var results = new List<GeometryBase>(created.Length);
            foreach (var h in created)
            {
                results.Add(h);
            }

            return results;
        }

        private static void ComputeAreaAndBounds(
            Entity ent,
            GeometryBase geom,
            RhinoGeom.Transform destTransform,
            out string areaStatus,
            out double? area,
            out double[]? bboxMin,
            out double[]? bboxMax,
            out Point3d? centroid)
        {
            var bbox = geom.GetBoundingBox(accurate: true);
            bboxMin = bbox.IsValid ? ToArray3(bbox.Min) : null;
            bboxMax = bbox.IsValid ? ToArray3(bbox.Max) : null;
            centroid = bbox.IsValid ? bbox.Center : null;

            areaStatus = "not_applicable";
            area = null;

            var isClosedPlanar = geom is RhinoGeom.Hatch ||
                                 geom is Mesh ||
                                 (geom is RhinoGeom.Curve crv && crv.IsClosed && crv.IsPlanar(1e-4));
            if (!isClosedPlanar)
            {
                return;
            }

            try
            {
                AreaMassProperties? amp = geom switch
                {
                    RhinoGeom.Hatch h => AreaMassProperties.Compute(h),
                    RhinoGeom.Curve c => AreaMassProperties.Compute(c),
                    Mesh m => AreaMassProperties.Compute(m),
                    _ => null,
                };

                if (amp != null && amp.Area >= 0.0 && !double.IsNaN(amp.Area) && !double.IsInfinity(amp.Area))
                {
                    areaStatus = "measured";
                    area = amp.Area;
                    centroid = amp.Centroid;
                    return;
                }
            }
            catch
            {
                // Fallback to CAD area scaled by Jacobian
            }

            try
            {
                if (ent is AcadDb.Curve cadCrv)
                {
                    if (!cadCrv.IsPlanar)
                    {
                        areaStatus = "unavailable";
                        area = null;
                        return;
                    }

                    var cadPlane = cadCrv.GetPlane();
                    var jac = CadImportDiffHelpers.ComputePlanarAreaScale(destTransform, ToRhinoVec(cadPlane.Normal));
                    var a = cadCrv.Area * jac;
                    if (!double.IsNaN(a) && !double.IsInfinity(a) && a >= 0.0)
                    {
                        areaStatus = "measured";
                        area = a;
                        return;
                    }
                }
                else if (ent is AcadDb.Hatch cadHatch)
                {
                    var jac = CadImportDiffHelpers.ComputePlanarAreaScale(destTransform, ToRhinoVec(cadHatch.Normal));
                    var a = cadHatch.Area * jac;
                    if (!double.IsNaN(a) && !double.IsInfinity(a) && a >= 0.0)
                    {
                        areaStatus = "measured";
                        area = a;
                        return;
                    }
                }
            }
            catch
            {
                // Marked unavailable below
            }

            areaStatus = "unavailable";
            area = null;
        }

        private static ExtractedXData ReadEntityXData(Transaction tr, Entity ent, string primaryRegAppName)
        {
            var res = new ExtractedXData();
            ResultBuffer? rb;
            try
            {
                rb = ent.XData;
            }
            catch
            {
                return res;
            }

            if (rb == null)
            {
                return res;
            }

            using (rb)
            {
                var currentApp = string.Empty;
                int idRank = 0, splitRank = 0, partIdxRank = 0, partCntRank = 0, genBoundRank = 0, attrsRank = 0, attrsCntRank = 0;
                var chunkRanks = new Dictionary<int, int>();

                foreach (TypedValue tv in rb)
                {
                    if (tv.TypeCode == (int)DxfCode.ExtendedDataRegAppName)
                    {
                        currentApp = tv.Value as string ?? string.Empty;
                        continue;
                    }

                    if (tv.TypeCode != (int)DxfCode.ExtendedDataAsciiString)
                    {
                        continue;
                    }

                    var raw = tv.Value as string;
                    if (string.IsNullOrEmpty(raw))
                    {
                        continue;
                    }

                    var eqIdx = raw.IndexOf('=');
                    if (eqIdx <= 0)
                    {
                        continue;
                    }

                    var key = raw.Substring(0, eqIdx);
                    var val = raw.Substring(eqIdx + 1);

                    var isPrimary = string.Equals(currentApp, primaryRegAppName, StringComparison.OrdinalIgnoreCase);
                    var isRookCadApp = string.Equals(currentApp, "ROOKCAD", StringComparison.OrdinalIgnoreCase);
                    var rank = isPrimary ? 3 : (isRookCadApp ? 2 : 1);

                    if (key.StartsWith("rook_", StringComparison.OrdinalIgnoreCase))
                    {
                        if (string.Equals(key, "rook_rhino_id", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= idRank) { res.RookRhinoId = val; idRank = rank; }
                        }
                        else if (string.Equals(key, "rook_split_group", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= splitRank) { res.RookSplitGroup = val; splitRank = rank; }
                        }
                        else if (string.Equals(key, "rook_part_index", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pIdx))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= partIdxRank) { res.PartIndex = pIdx; partIdxRank = rank; }
                        }
                        else if (string.Equals(key, "rook_part_count", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pCnt))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= partCntRank) { res.PartCount = pCnt; partCntRank = rank; }
                        }
                        else if (string.Equals(key, "rook_generated_boundary", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= genBoundRank)
                            {
                                res.IsGeneratedBoundary = string.Equals(val, "1", StringComparison.Ordinal) ||
                                                          string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                                genBoundRank = rank;
                            }
                        }
                        else if (string.Equals(key, "rook_attrs_json", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= attrsRank) { res.RookAttrsJson = val; attrsRank = rank; }
                        }
                        else if (string.Equals(key, "rook_attrs_json_count", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var aCnt) &&
                                 aCnt > 0)
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (rank >= attrsCntRank) { res.RookAttrsJsonCount = aCnt; attrsCntRank = rank; }
                        }
                        else if (key.StartsWith("rook_attrs_json_", StringComparison.OrdinalIgnoreCase) &&
                                 int.TryParse(key.Substring("rook_attrs_json_".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var aIdx) &&
                                 aIdx >= 0)
                        {
                            if (!string.IsNullOrEmpty(currentApp)) res.ProvenanceApps.Add(currentApp);
                            if (!chunkRanks.TryGetValue(aIdx, out var existingCR) || rank >= existingCR)
                            {
                                res.RookAttrsJsonChunks[aIdx] = val;
                                chunkRanks[aIdx] = rank;
                            }
                        }

                        continue;
                    }

                    if (string.IsNullOrEmpty(currentApp))
                    {
                        continue;
                    }

                    var pair = new KeyValuePair<string, string>(key, val);
                    if (isPrimary)
                    {
                        res.OrdinaryPairs.Add(pair);
                    }

                    if (isPrimary || isRookCadApp)
                    {
                        res.RegAppPairs[key] = val;
                    }

                    if (!res.PairsByApp.TryGetValue(currentApp, out var appList))
                    {
                        appList = new List<KeyValuePair<string, string>>();
                        res.PairsByApp[currentApp] = appList;
                    }

                    appList.Add(pair);
                }
            }

            if (string.IsNullOrEmpty(res.RookAttrsJson) && res.RookAttrsJsonCount.HasValue && res.RookAttrsJsonCount.Value > 0)
            {
                var sb = new System.Text.StringBuilder();
                var allPresent = true;
                for (var ci = 0; ci < res.RookAttrsJsonCount.Value; ci++)
                {
                    if (!res.RookAttrsJsonChunks.TryGetValue(ci, out var chunk))
                    {
                        allPresent = false;
                        break;
                    }

                    sb.Append(chunk);
                }

                if (allPresent)
                {
                    res.RookAttrsJson = sb.ToString();
                }
            }

            return res;
        }

        private static List<CadImportAttributeEntry> ExtractBlockAttributes(
            Transaction tr,
            BlockReference bref,
            BlockTableRecord evaluatedBtr,
            string? rookAttrsJson,
            bool includeInvisible,
            TraversalBudget budget,
            CadSceneSnapshot snapshot)
        {
            var allLive = new List<CadImportAttributeEntry>();
            foreach (ObjectId attId in bref.AttributeCollection)
            {
                budget.IncrementEntity();
                if (attId.IsNull || tr.GetObject(attId, OpenMode.ForRead) is not AttributeReference attRef || attRef.IsErased)
                {
                    continue;
                }

                allLive.Add(new CadImportAttributeEntry
                {
                    Tag = attRef.Tag ?? string.Empty,
                    Value = attRef.TextString ?? string.Empty,
                    IsConstant = false,
                    IsInvisible = attRef.Invisible,
                });
            }

            if (!snapshot.BlockDefAttributeCache.TryGetValue(evaluatedBtr.ObjectId, out var cachedDefAttrs))
            {
                var constAttrs = new List<CadImportAttributeEntry>();
                var hasNonConstantAttDef = false;
                foreach (ObjectId objId in evaluatedBtr)
                {
                    budget.IncrementEntity();
                    if (tr.GetObject(objId, OpenMode.ForRead) is not AttributeDefinition attDef || attDef.IsErased)
                    {
                        continue;
                    }

                    if (!attDef.Constant)
                    {
                        hasNonConstantAttDef = true;
                        continue;
                    }

                    constAttrs.Add(new CadImportAttributeEntry
                    {
                        Tag = attDef.Tag ?? string.Empty,
                        Value = attDef.TextString ?? string.Empty,
                        IsConstant = true,
                        IsInvisible = attDef.Invisible,
                    });
                }

                cachedDefAttrs = (constAttrs, hasNonConstantAttDef);
                snapshot.BlockDefAttributeCache[evaluatedBtr.ObjectId] = cachedDefAttrs;
            }

            if (cachedDefAttrs.ConstantAttrs.Count > 0)
            {
                allLive.AddRange(cachedDefAttrs.ConstantAttrs);
            }

            if (allLive.Count > 0)
            {
                return includeInvisible ? allLive : allLive.Where(a => !a.IsInvisible).ToList();
            }

            if (!cachedDefAttrs.HasNonConstantAttDef &&
                !string.IsNullOrEmpty(rookAttrsJson) &&
                CadImportDiffHelpers.TryDeserializeAttributesJson(rookAttrsJson, out var restored) &&
                restored.Count > 0)
            {
                return includeInvisible ? restored : restored.Where(a => !a.IsInvisible).ToList();
            }

            return allLive;
        }

        private static RhinoGeom.TextJustification MapAcadAttachmentToRhinoJustification(AttachmentPoint attachment) =>
            attachment switch
            {
                AttachmentPoint.TopLeft => RhinoGeom.TextJustification.TopLeft,
                AttachmentPoint.TopCenter => RhinoGeom.TextJustification.TopCenter,
                AttachmentPoint.TopRight => RhinoGeom.TextJustification.TopRight,
                AttachmentPoint.MiddleLeft => RhinoGeom.TextJustification.MiddleLeft,
                AttachmentPoint.MiddleCenter => RhinoGeom.TextJustification.MiddleCenter,
                AttachmentPoint.MiddleRight => RhinoGeom.TextJustification.MiddleRight,
                AttachmentPoint.BottomLeft => RhinoGeom.TextJustification.BottomLeft,
                AttachmentPoint.BottomCenter => RhinoGeom.TextJustification.BottomCenter,
                AttachmentPoint.BottomRight => RhinoGeom.TextJustification.BottomRight,
                _ => RhinoGeom.TextJustification.TopLeft,
            };

        private static bool MatchesImportFilters(
            string rawLayer,
            string splitLayer,
            string cadTypeName,
            ExtractedXData xdata,
            CadReadOptions options)
        {
            if (options.Layers != null && options.Layers.Count > 0)
            {
                var layerMatched = options.Layers.Any(pat =>
                    AutoCadEntityQueryService.MatchesGlob(rawLayer, pat) ||
                    AutoCadEntityQueryService.MatchesGlob(splitLayer, pat));
                if (!layerMatched)
                {
                    return false;
                }
            }

            if (options.EntityTypes != null && options.EntityTypes.Count > 0)
            {
                if (!AutoCadEntityQueryService.MatchesEntityType(cadTypeName, options.EntityTypes))
                {
                    return false;
                }
            }

            if (!string.IsNullOrWhiteSpace(options.FilterXdataApp) ||
                !string.IsNullOrWhiteSpace(options.FilterXdataKey))
            {
                var filterApp = !string.IsNullOrWhiteSpace(options.FilterXdataApp)
                    ? options.FilterXdataApp!.Trim()
                    : "ROOKCAD";
                xdata.PairsByApp.TryGetValue(filterApp, out var appPairs);
                if (!string.IsNullOrWhiteSpace(options.FilterXdataKey))
                {
                    var filterKey = options.FilterXdataKey!.Trim();
                    if (appPairs == null || !appPairs.Any(p => string.Equals(p.Key, filterKey, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }
                }
                else
                {
                    var hasAppOrdinaryPairs = appPairs != null && appPairs.Count > 0;
                    var hasAppProvenance = xdata.ProvenanceApps.Contains(filterApp);
                    if (!hasAppOrdinaryPairs && !hasAppProvenance)
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static string BuildExtendedEntityKey(
            bool inXref,
            IReadOnlyList<string> xrefChain,
            IReadOnlyList<string> insertionHandleChain,
            IReadOnlyList<string> blockHandleChain,
            string handle)
        {
            var baseKey = inXref
                ? $"xref:{string.Join(">", xrefChain)}@{string.Join(">", insertionHandleChain)}"
                : "host";
            if (blockHandleChain.Count > 0)
            {
                baseKey += $"/blk:{string.Join(">", blockHandleChain)}";
            }

            return $"{baseKey}:{handle}";
        }

        private static string BuildOccurrenceChain(
            IReadOnlyList<string> xrefChain,
            IReadOnlyList<string> insertionHandleChain,
            IReadOnlyList<string> blockHandleChain)
        {
            var xrefPart = xrefChain.Count > 0
                ? $"xref:{string.Join(">", xrefChain)}@{string.Join(">", insertionHandleChain)}"
                : "host";
            return blockHandleChain.Count > 0 ? $"{xrefPart}/blk:{string.Join(">", blockHandleChain)}" : xrefPart;
        }

        private static void EnsureLayerRegistered(
            CadSceneSnapshot snapshot,
            string cadLayer,
            string rhinoLayer,
            bool inXref,
            IReadOnlyList<string> xrefChain,
            System.Drawing.Color color)
        {
            if (!snapshot.Layers.ContainsKey(rhinoLayer))
            {
                snapshot.Layers[rhinoLayer] = new CadTranslatedLayerInfo
                {
                    CadLayer = cadLayer,
                    RhinoLayer = rhinoLayer,
                    InXref = inXref,
                    XrefName = xrefChain.Count > 0 ? string.Join(">", xrefChain) : null,
                    Color = color,
                };
            }
        }

        private static void RecordUnsupported(
            CadSceneSnapshot snapshot,
            string entityKey,
            string entityType,
            string layer,
            string reason,
            int maxItems)
        {
            snapshot.UnsupportedTotalCount++;
            if (snapshot.UnsupportedItems.Count < maxItems)
            {
                snapshot.UnsupportedItems.Add(new CadImportUnsupportedItem
                {
                    EntityKey = entityKey,
                    EntityType = entityType,
                    Layer = layer,
                    Reason = reason,
                });
            }
        }

        private static System.Drawing.Color ResolveEffectiveEntityColor(
            Transaction tr,
            Database db,
            Entity ent,
            Dictionary<string, System.Drawing.Color> layerColors,
            System.Drawing.Color inheritedColor)
        {
            var c = ent.Color;
            if (c.IsByBlock)
            {
                return inheritedColor;
            }

            if (c.IsByLayer)
            {
                var lyr = ent.Layer ?? "0";
                if (layerColors.TryGetValue(lyr, out var cached))
                {
                    return cached;
                }

                var col = System.Drawing.Color.Black;
                try
                {
                    var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    if (lt.Has(lyr) && tr.GetObject(lt[lyr], OpenMode.ForRead) is LayerTableRecord ltr)
                    {
                        col = ltr.Color.ColorValue;
                    }
                }
                catch
                {
                    // Fallback black
                }

                layerColors[lyr] = col;
                return col;
            }

            return c.ColorValue;
        }

        private static string GetGeometryClass(GeometryBase geom) =>
            geom switch
            {
                RhinoGeom.Curve => "Curve",
                RhinoGeom.Hatch => "Hatch",
                RhinoGeom.Point => "Point",
                TextEntity => "TextEntity",
                Mesh => "Mesh",
                Brep => "Brep",
                _ => geom.GetType().Name,
            };

        private static double ComputeSignedPolygonArea2d(IReadOnlyList<(double X, double Y)> poly)
        {
            if (poly.Count < 3)
            {
                return 0.0;
            }

            double sum = 0.0;
            for (var i = 0; i < poly.Count; i++)
            {
                var a = poly[i];
                var b = poly[(i + 1) % poly.Count];
                sum += (a.X * b.Y) - (b.X * a.Y);
            }

            return 0.5 * sum;
        }

        private static Point3d ToRhinoPt(AcadGeom.Point3d p) => new Point3d(p.X, p.Y, p.Z);

        private static Vector3d ToRhinoVec(AcadGeom.Vector3d v) => new Vector3d(v.X, v.Y, v.Z);

        private static RhinoGeom.Transform ToRhinoTransform(AcadGeom.Matrix3d m)
        {
            var t = RhinoGeom.Transform.Identity;
            t.M00 = m[0, 0]; t.M01 = m[0, 1]; t.M02 = m[0, 2]; t.M03 = m[0, 3];
            t.M10 = m[1, 0]; t.M11 = m[1, 1]; t.M12 = m[1, 2]; t.M13 = m[1, 3];
            t.M20 = m[2, 0]; t.M21 = m[2, 1]; t.M22 = m[2, 2]; t.M23 = m[2, 3];
            t.M30 = m[3, 0]; t.M31 = m[3, 1]; t.M32 = m[3, 2]; t.M33 = m[3, 3];
            return t;
        }

        private static Plane CreatePlaneFromNormal(Point3d origin, Vector3d normal)
        {
            if (!normal.Unitize())
            {
                return new Plane(origin, Vector3d.XAxis, Vector3d.YAxis);
            }

            // AutoCAD arbitrary axis algorithm for OCS X-axis alignment
            Vector3d xAxis;
            if (Math.Abs(normal.X) < 1.0 / 64.0 && Math.Abs(normal.Y) < 1.0 / 64.0)
            {
                xAxis = Vector3d.CrossProduct(Vector3d.YAxis, normal);
            }
            else
            {
                xAxis = Vector3d.CrossProduct(Vector3d.ZAxis, normal);
            }

            xAxis.Unitize();
            var yAxis = Vector3d.CrossProduct(normal, xAxis);
            yAxis.Unitize();
            return new Plane(origin, xAxis, yAxis);
        }

        private static double[] ToArray3(Point3d p) => new[] { p.X, p.Y, p.Z };
    }
}
