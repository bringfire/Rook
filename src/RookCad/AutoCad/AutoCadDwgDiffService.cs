using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.Cad;
using RhinoGeom = Rhino.Geometry;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgDiffService
    {
        private static readonly TimeSpan DiffTimeout = TimeSpan.FromSeconds(120);
        private const int MaxCollidersPerFinding = 20;

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly string hostSessionId;

        public AutoCadDwgDiffService(
            AutoCadApiDispatcher dispatcher,
            string hostSessionId)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.hostSessionId = hostSessionId ?? throw new ArgumentNullException(nameof(hostSessionId));
        }

        private sealed class DiffSideItem
        {
            public string ItemId { get; init; } = string.Empty;

            public Guid? RhinoObjectGuid { get; init; }

            public IReadOnlyCollection<Guid> MemberRhinoObjectGuids { get; init; } =
                Array.Empty<Guid>();

            public IReadOnlyCollection<string> MemberOriginRhinoIds { get; init; } =
                Array.Empty<string>();

            public string? SplitGroupId { get; init; }

            public string? Layer { get; init; }

            public IReadOnlyList<string> AllLayers { get; init; } =
                Array.Empty<string>();

            public string CanonicalType { get; init; } = "other";

            public string AreaStatus { get; init; } = "not_applicable";

            public double? Area { get; init; }

            public string? Text { get; init; }

            public Point3d? Centroid { get; init; }

            public BoundingBox Bounds { get; init; } = BoundingBox.Empty;

            public string? RootSource { get; init; }

            public string? EntityKey { get; init; }

            public string? Handle { get; init; }

            public string? OriginRhinoId { get; init; }

            public string? OccurrenceChain { get; init; }

            public int PartIndex { get; init; }

            public int PartCount { get; init; } = 1;

            public bool IsRawSplitPart { get; init; }

            public IReadOnlyList<CadImportAttributeEntry> Attributes { get; init; } =
                Array.Empty<CadImportAttributeEntry>();

            public IReadOnlyList<KeyValuePair<string, string>> UserKeyValues { get; init; } =
                Array.Empty<KeyValuePair<string, string>>();

            public bool HasIncompleteSplit { get; init; }
        }

        public CadApiResponse Diff(CadDiffRequest request)
        {
            if (request == null)
            {
                return CadApiResponse.Fail(CadErrorCode.InvalidRequest, "CAD diff request cannot be null.", 400);
            }

            var cadSel = request.Cad ?? new CadDiffCadSelector();
            var rhinoSel = request.Rhino ?? new CadDiffRhinoSelector();
            var matching = request.Matching ?? new CadDiffMatchingOptions();
            var tol = request.Tolerances ?? new CadDiffTolerances();
            var ownership = request.OwnershipManifest;

            if (!string.IsNullOrWhiteSpace(cadSel.FilePath) && !string.IsNullOrWhiteSpace(cadSel.DocumentKey))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD diff 'cad.filePath' and 'cad.documentKey' are mutually exclusive.",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            if (double.IsNaN(tol.AreaRelativeTolerance) || double.IsInfinity(tol.AreaRelativeTolerance) || tol.AreaRelativeTolerance < 0.0 ||
                double.IsNaN(tol.AreaAbsoluteTolerance) || double.IsInfinity(tol.AreaAbsoluteTolerance) || tol.AreaAbsoluteTolerance < 0.0 ||
                double.IsNaN(tol.PositionTolerance) || double.IsInfinity(tol.PositionTolerance) || tol.PositionTolerance < 0.0)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "Diff tolerances must be finite non-negative numbers.",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            if (ownership?.Layers != null)
            {
                var seenRules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pat in ownership.Layers.Keys)
                {
                    if (!seenRules.Add(pat))
                    {
                        return CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"ownershipManifest.layers contains case-duplicate rule key '{pat}'.",
                            400,
                            retryable: false,
                            outcome: "not_started");
                    }
                }
            }

            string? canonicalSourcePath = null;
            AutoCadFileIdentity.DestinationBaselineSnapshot? preQueueSourceBaseline = null;
            var preQueueDoc = request.DocumentSerialNumber.HasValue
                ? RhinoDoc.FromRuntimeSerialNumber(request.DocumentSerialNumber.Value)
                : RhinoDoc.ActiveDoc;
            if (preQueueDoc == null)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.NoActiveRhinoDocument,
                    request.DocumentSerialNumber.HasValue
                        ? $"Requested Rhino document serial {request.DocumentSerialNumber.Value} is not open."
                        : "No active Rhino document is currently open.",
                    409,
                    retryable: true,
                    outcome: "not_started",
                    hostSessionId: hostSessionId);
            }

            var pinnedDocSerial = preQueueDoc.RuntimeSerialNumber;
            if (!string.IsNullOrWhiteSpace(cadSel.FilePath))
            {
                if (!AutoCadFileIdentity.TryValidateLocalDwgPath(cadSel.FilePath, out canonicalSourcePath, out var pathErr, "cad.filePath"))
                {
                    return pathErr!;
                }

                if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(canonicalSourcePath!, out var repSeg, out var repErr) || repErr != null)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.InvalidPathPolicy,
                        repErr != null
                            ? $"Failed reparse-point safety check for CAD source path '{canonicalSourcePath}': {repErr}"
                            : $"CAD source path '{canonicalSourcePath}' traverses reparse point '{repSeg}'.",
                        400,
                        retryable: false,
                        outcome: "not_started",
                        hostSessionId: hostSessionId);
                }

                if (!File.Exists(canonicalSourcePath))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.FileNotFound,
                        $"CAD source file '{canonicalSourcePath}' does not exist.",
                        404,
                        retryable: false,
                        outcome: "not_started",
                        hostSessionId: hostSessionId);
                }

                preQueueSourceBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(canonicalSourcePath!);
                if (!preQueueSourceBaseline.Value.HasParentIdentity)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.FileModifiedConcurrently,
                        $"Parent directory identity for '{canonicalSourcePath}' could not be captured at preflight (win32:{preQueueSourceBaseline.Value.ParentIdentityError}).",
                        409,
                        retryable: true,
                        outcome: "not_started",
                        hostSessionId: hostSessionId);
                }
            }

            try
            {
                return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                    () => ExecuteDiffOnUiThread(
                        request,
                        pinnedDocSerial,
                        rhinoSel,
                        cadSel,
                        matching,
                        tol,
                        ownership,
                        canonicalSourcePath,
                        preQueueSourceBaseline),
                    DiffTimeout).GetAwaiter().GetResult();
            }
            catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"CAD diff timed out before execution started: {ex.Message}",
                    503,
                    retryable: true,
                    outcome: "not_started",
                    hostSessionId: hostSessionId);
            }
            catch (CadDispatchTimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"CAD diff exceeded UI execution timeout: {ex.Message}",
                    503,
                    retryable: true,
                    outcome: "indeterminate",
                    hostSessionId: hostSessionId);
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"CAD diff timed out: {ex.Message}",
                    503,
                    retryable: true,
                    outcome: "indeterminate",
                    hostSessionId: hostSessionId);
            }
        }

        private CadApiResponse ExecuteDiffOnUiThread(
            CadDiffRequest request,
            uint pinnedDocSerial,
            CadDiffRhinoSelector rhinoSel,
            CadDiffCadSelector cadSel,
            CadDiffMatchingOptions matching,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            string? canonicalSourcePath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? preQueueSourceBaseline)
        {
            var doc = RhinoDoc.FromRuntimeSerialNumber(pinnedDocSerial);
            if (doc == null)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.NoActiveRhinoDocument,
                    $"Target Rhino document serial {pinnedDocSerial} is no longer open.",
                    409,
                    retryable: true,
                    outcome: "not_started",
                    hostSessionId: hostSessionId);
            }

            double? metersPerCustom = null;
            if (doc.ModelUnitSystem == UnitSystem.CustomUnits)
            {
                doc.GetCustomUnitSystem(true, out _, out var mCustom);
                if (double.IsNaN(mCustom) || double.IsInfinity(mCustom) || mCustom <= 0.0)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        "Rhino document CustomUnits scale is invalid.",
                        422,
                        retryable: false,
                        outcome: "not_started");
                }

                metersPerCustom = mCustom;
            }

            // 1. Collect Rhino side items (enforcing instance/entity bounds expansion budget)
            List<DiffSideItem> rawRhinoItems;
            try
            {
                rawRhinoItems = CollectRhinoItems(doc, rhinoSel);
            }
            catch (CadResourceLimitException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.ResourceLimitExceeded,
                    ex.Message,
                    422,
                    retryable: false,
                    outcome: "not_committed",
                    hostSessionId: hostSessionId);
            }

            // 2. Collect CAD side scene WITHOUT automatic split-hatch collapse so diff runs symmetric 0..K-1 validation
            var effectiveXdataRegApp = string.IsNullOrWhiteSpace(matching.XdataRegAppName) ? "ROOKCAD" : matching.XdataRegAppName.Trim();
            var readOptions = new CadReadOptions
            {
                FilePath = canonicalSourcePath,
                PreQueueSourceBaseline = preQueueSourceBaseline,
                DocumentKey = cadSel.DocumentKey,
                ExplicitSourceUnits = cadSel.SourceUnits,
                IsStandalone3dm = false,
                LiveRhinoUnit = doc.ModelUnitSystem,
                LiveMetersPerCustomUnit = metersPerCustom,
                Spaces = cadSel.Spaces,
                IncludeXrefs = cadSel.IncludeXrefs,
                EntityTypes = cadSel.EntityTypes,
                Layers = cadSel.Layers,
                XdataRegAppName = effectiveXdataRegApp,
                ExplodeBlocks = false,
                IncludeInvisibleAttributes = true,
                ExcludeGeneratedHatchBoundaries = true,
                ExcludeLegacyUnstampedHatchBoundaries = matching.ExcludeLegacyUnstampedHatchBoundaries,
                OnUnsupportedGeometry = "skip_and_report",
                ConsolidateSplitHatches = false,
            };

            if (!AutoCadCadSceneReader.TryReadScene(readOptions, out var scene, out var readErr))
            {
                return readErr!;
            }

            var rawCadItems = scene!.TopLevelItems.Select(c => ConvertCadItem(c, effectiveXdataRegApp)).ToList();

            var summary = new CadDiffSummary
            {
                RhinoEvaluatedCount = rawRhinoItems.Count,
                CadEvaluatedCount = rawCadItems.Count,
                GeneratedHatchBoundaryCount = scene.GeneratedHatchBoundaryCount,
                ScopeComplete = scene.ScopeComplete,
            };

            var findings = new List<CadDiffFinding>();
            var warnings = new List<string>(scene.Warnings);

            // 3. Symmetric Split-Hatch Consolidation on BOTH Rhino & CAD sides
            var rhinoItems = ConsolidateSideSplitHatches(rawRhinoItems, isRhinoSide: true, ownership, summary, findings);
            var cadItems = ConsolidateSideSplitHatches(rawCadItems, isRhinoSide: false, ownership, summary, findings);

            // 4. Match & Evaluate
            var matchBy = (matching.MatchBy ?? "provenance").Trim().ToLowerInvariant();
            if (string.Equals(matchBy, "provenance", StringComparison.Ordinal))
            {
                RunProvenanceDiff(rhinoItems, cadItems, scene, tol, ownership, request.IncludeMatched, summary, findings);
            }
            else if (string.Equals(matchBy, "handle", StringComparison.Ordinal))
            {
                RunHandleDiff(rhinoItems, cadItems, scene, tol, ownership, request.IncludeMatched, summary, findings);
            }
            else
            {
                RunUserKeyDiff(rhinoItems, cadItems, scene, matching, tol, ownership, request.IncludeMatched, summary, findings);
            }

            var boundedFindings = findings.Take(request.MaxFindings).ToList();

            return CadApiResponse.Ok(new CadDiffResponse
            {
                HostSessionId = hostSessionId,
                RhinoDocumentSerialNumber = doc.RuntimeSerialNumber,
                SourceMode = scene.SourceMode,
                FilePath = scene.FilePath,
                DocumentKey = scene.DocumentKey,
                MatchBy = matchBy,
                GroupByKey = matching.GroupByKey,
                SourceUnits = scene.SourceUnitsLabel,
                TargetUnits = scene.TargetUnitsLabel,
                UnitScale = scene.UnitScale,
                Summary = summary,
                TotalCount = findings.Count,
                ReturnedCount = boundedFindings.Count,
                Truncated = findings.Count > boundedFindings.Count,
                Findings = boundedFindings,
                IncompleteScopes = scene.IncompleteScopes,
                HasWarnings = warnings.Count > 0,
                Warnings = warnings,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            });
        }

        private static List<DiffSideItem> CollectRhinoItems(RhinoDoc doc, CadDiffRhinoSelector sel)
        {
            var layerFullPaths = new Dictionary<int, string>();
            var layerVisible = new Dictionary<int, bool>();
            var layerLocked = new Dictionary<int, bool>();
            foreach (var lyr in doc.Layers)
            {
                if (lyr == null || lyr.IsDeleted)
                {
                    continue;
                }

                layerFullPaths[lyr.Index] = lyr.FullPath ?? lyr.Name ?? string.Empty;
                layerVisible[lyr.Index] = lyr.IsVisible;
                layerLocked[lyr.Index] = lyr.IsLocked;
            }

            HashSet<Guid>? requestedIds = null;
            if (sel.ObjectIds != null && sel.ObjectIds.Count > 0)
            {
                requestedIds = new HashSet<Guid>();
                foreach (var idStr in sel.ObjectIds)
                {
                    if (Guid.TryParse(idStr, out var g))
                    {
                        requestedIds.Add(g);
                    }
                }
            }

            var enumSettings = new ObjectEnumeratorSettings
            {
                NormalObjects = true,
                HiddenObjects = sel.IncludeHidden,
                LockedObjects = sel.IncludeLocked,
                IdefObjects = false,
                DeletedObjects = false,
                ReferenceObjects = false,
            };

            var visitedBoundsInstances = 0;
            var visitedBoundsEntities = 0;
            var items = new List<DiffSideItem>();
            foreach (var obj in doc.Objects.GetObjectList(enumSettings))
            {
                if (obj == null || obj.IsDeleted || obj.Attributes.Space != ActiveSpace.ModelSpace)
                {
                    continue;
                }

                if (!layerFullPaths.TryGetValue(obj.Attributes.LayerIndex, out var lyrPath))
                {
                    lyrPath = "Default";
                }

                if (!sel.IncludeHidden && (!obj.Visible || (layerVisible.TryGetValue(obj.Attributes.LayerIndex, out var lv) && !lv)))
                {
                    continue;
                }

                if (!sel.IncludeLocked && (obj.IsLocked || (layerLocked.TryGetValue(obj.Attributes.LayerIndex, out var ll) && ll)))
                {
                    continue;
                }

                if (requestedIds != null && !requestedIds.Contains(obj.Id))
                {
                    continue;
                }

                if (!MatchesRhinoLayerFilters(lyrPath, sel))
                {
                    continue;
                }

                var userStrings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var rawStrings = obj.Attributes.GetUserStrings();
                if (rawStrings != null)
                {
                    foreach (var k in rawStrings.AllKeys)
                    {
                        if (!string.IsNullOrEmpty(k))
                        {
                            userStrings[k!] = rawStrings[k] ?? string.Empty;
                        }
                    }
                }

                var rootSource = userStrings.TryGetValue("rook_cad_root_source", out var rs) ? rs : null;
                var entityKey = userStrings.TryGetValue("rook_cad_entity_key", out var ek) ? ek : null;
                var handle = userStrings.TryGetValue("rook_cad_handle", out var hdl) ? hdl : null;
                var originId = userStrings.TryGetValue("rook_cad_rhino_origin_id", out var oid) ? oid : null;
                var splitGroupId = userStrings.TryGetValue("rook_cad_split_group", out var sgId) ? sgId : null;
                var pIdx = userStrings.TryGetValue("rook_cad_part_index", out var pi) && int.TryParse(pi, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx)
                    ? parsedIdx
                    : (int?)null;
                var pCnt = userStrings.TryGetValue("rook_cad_part_count", out var pc) && int.TryParse(pc, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCnt)
                    ? parsedCnt
                    : (int?)null;

                var attrs = ExtractRhinoBlockAttributes(userStrings);

                string canonicalType;
                string areaStatus = "not_applicable";
                double? areaVal = null;
                string? textVal = null;
                BoundingBox bbox = BoundingBox.Empty;
                Point3d? centroid = null;

                if (obj is InstanceObject inst)
                {
                    canonicalType = "block";
                    var placedBounds = ComputeRhinoInstanceWorldBounds(
                        inst.InstanceDefinition,
                        inst.InstanceXform,
                        new HashSet<Guid>(),
                        ref visitedBoundsInstances,
                        ref visitedBoundsEntities);
                    if (placedBounds.IsValid)
                    {
                        bbox = placedBounds;
                        centroid = placedBounds.Center;
                    }
                    else
                    {
                        var pt = new Point3d(inst.InstanceXform.M03, inst.InstanceXform.M13, inst.InstanceXform.M23);
                        centroid = pt;
                        bbox = new BoundingBox(pt, pt);
                    }

                    if (attrs.Count > 0)
                    {
                        textVal = string.Join(" | ", attrs.Select(a => $"{a.Tag}={a.Value}"));
                    }
                }
                else if (obj.Geometry != null)
                {
                    canonicalType = CadImportDiffHelpers.NormalizeEntityType(obj.ObjectType.ToString());
                    bbox = obj.Geometry is TextEntity teForBounds
                        ? ComputeConsistentTextBounds(teForBounds)
                        : obj.Geometry.GetBoundingBox(accurate: true);
                    centroid = bbox.IsValid ? bbox.Center : null;

                    if (obj.Geometry is TextEntity te)
                    {
                        canonicalType = "text";
                        textVal = te.PlainText;
                    }
                    else if (obj.Geometry is RhinoGeom.Hatch ||
                             obj.Geometry is Mesh ||
                             obj.Geometry is Brep ||
                             (obj.Geometry is Curve c && c.IsClosed && c.IsPlanar(1e-4)))
                    {
                        try
                        {
                            AreaMassProperties? amp = obj.Geometry switch
                            {
                                RhinoGeom.Hatch hh => AreaMassProperties.Compute(hh),
                                Curve cc => AreaMassProperties.Compute(cc),
                                Mesh mm => AreaMassProperties.Compute(mm),
                                Brep bb => AreaMassProperties.Compute(bb),
                                _ => null,
                            };

                            if (amp != null && amp.Area >= 0.0 && !double.IsNaN(amp.Area) && !double.IsInfinity(amp.Area))
                            {
                                areaStatus = "measured";
                                areaVal = amp.Area;
                                centroid = amp.Centroid;
                            }
                            else
                            {
                                areaStatus = "unavailable";
                            }
                        }
                        catch
                        {
                            areaStatus = "unavailable";
                        }
                    }
                }
                else
                {
                    canonicalType = "other";
                }

                string? occChain = null;
                if (!string.IsNullOrEmpty(entityKey))
                {
                    var colonIdx = entityKey!.LastIndexOf(':');
                    occChain = colonIdx > 0 ? entityKey.Substring(0, colonIdx) : string.Empty;
                }

                items.Add(new DiffSideItem
                {
                    ItemId = obj.Id.ToString("D"),
                    RhinoObjectGuid = obj.Id,
                    MemberRhinoObjectGuids = new[] { obj.Id },
                    MemberOriginRhinoIds = !string.IsNullOrEmpty(originId) ? new[] { originId! } : Array.Empty<string>(),
                    Layer = lyrPath,
                    AllLayers = new[] { lyrPath },
                    CanonicalType = canonicalType,
                    AreaStatus = areaStatus,
                    Area = areaVal,
                    Text = textVal,
                    Centroid = centroid,
                    Bounds = bbox,
                    RootSource = rootSource,
                    EntityKey = entityKey,
                    Handle = handle,
                    OriginRhinoId = originId,
                    SplitGroupId = splitGroupId,
                    OccurrenceChain = occChain,
                    PartIndex = pIdx ?? 0,
                    PartCount = pCnt ?? 1,
                    IsRawSplitPart = string.Equals(canonicalType, "hatch", StringComparison.Ordinal) && pCnt.HasValue && pCnt.Value > 1 && pIdx.HasValue,
                    Attributes = attrs,
                    UserKeyValues = userStrings.ToList(),
                });
            }

            return items;
        }

        private static BoundingBox ComputeRhinoInstanceWorldBounds(
            InstanceDefinition? idef,
            Transform worldXform,
            HashSet<Guid> visited,
            ref int visitedInstances,
            ref int visitedEntities)
        {
            if (idef == null || idef.IsDeleted || !visited.Add(idef.Id))
            {
                return BoundingBox.Empty;
            }

            var acc = BoundingBox.Empty;
            try
            {
                foreach (var member in idef.GetObjects())
                {
                    if (member == null || member.IsDeleted)
                    {
                        continue;
                    }

                    if (string.Equals(member.Attributes.GetUserString("rook_cad_is_attdef"), "1", StringComparison.Ordinal) &&
                        (!member.Visible || string.Equals(member.Attributes.GetUserString("rook_cad_attdef_invisible"), "1", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    if (member is InstanceObject childInst)
                    {
                        visitedInstances++;
                        if (visitedInstances > AutoCadCadSceneReader.MaxExpandedInstances)
                        {
                            throw new CadResourceLimitException(
                                $"Rhino block bounds expansion exceeded maximum expanded instance limit ({AutoCadCadSceneReader.MaxExpandedInstances}).");
                        }

                        var childBox = ComputeRhinoInstanceWorldBounds(
                            childInst.InstanceDefinition,
                            worldXform * childInst.InstanceXform,
                            visited,
                            ref visitedInstances,
                            ref visitedEntities);
                        if (childBox.IsValid)
                        {
                            acc.Union(childBox);
                        }
                    }
                    else if (member.Geometry != null)
                    {
                        visitedEntities++;
                        if (visitedEntities > AutoCadCadSceneReader.MaxVisitedEntities)
                        {
                            throw new CadResourceLimitException(
                                $"Rhino block bounds expansion exceeded maximum visited entity limit ({AutoCadCadSceneReader.MaxVisitedEntities}).");
                        }

                        var gBox = member.Geometry is TextEntity memberTe
                            ? ComputeConsistentTextBounds(memberTe, worldXform)
                            : member.Geometry.GetBoundingBox(worldXform);
                        if (gBox.IsValid)
                        {
                            acc.Union(gBox);
                        }
                    }
                }
            }
            finally
            {
                visited.Remove(idef.Id);
            }

            return acc;
        }

        private static BoundingBox ComputeConsistentTextBounds(TextEntity te, Transform? worldXform = null)
        {
            using var detached = new TextEntity
            {
                PlainText = te.PlainText ?? string.Empty,
                Plane = te.Plane,
                TextHeight = te.TextHeight > 0 ? te.TextHeight : 1.0,
                Justification = te.Justification,
            };
            if (te.TextIsWrapped && te.FormatWidth > 0)
            {
                detached.TextIsWrapped = true;
                detached.FormatWidth = te.FormatWidth;
            }

            return worldXform.HasValue
                ? detached.GetBoundingBox(worldXform.Value)
                : detached.GetBoundingBox(accurate: true);
        }

        private static List<CadImportAttributeEntry> ExtractRhinoBlockAttributes(IReadOnlyDictionary<string, string> userStrings)
        {
            if (userStrings.TryGetValue("rook_cad_attrs_json", out var json) &&
                CadImportDiffHelpers.TryDeserializeAttributesJson(json, out var parsed) &&
                parsed.Count > 0)
            {
                return parsed;
            }

            var list = new List<CadImportAttributeEntry>();
            const string prefix = "rook_cad_attr_";
            foreach (var kv in userStrings)
            {
                if (kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && kv.Key.Length > prefix.Length)
                {
                    list.Add(new CadImportAttributeEntry
                    {
                        Tag = kv.Key.Substring(prefix.Length),
                        Value = kv.Value,
                    });
                }
            }

            return list;
        }

        private static bool MatchesRhinoLayerFilters(string layerPath, CadDiffRhinoSelector sel)
        {
            var hasParent = sel.ParentLayers != null && sel.ParentLayers.Count > 0;
            var hasLayers = sel.Layers != null && sel.Layers.Count > 0;
            if (!hasParent && !hasLayers)
            {
                return true;
            }

            if (hasParent)
            {
                var pMatch = sel.ParentLayers!.Any(p =>
                    string.Equals(layerPath, p, StringComparison.OrdinalIgnoreCase) ||
                    (sel.IncludeSublayers && layerPath.StartsWith(p + "::", StringComparison.OrdinalIgnoreCase)));
                if (!pMatch)
                {
                    return false;
                }
            }

            if (hasLayers)
            {
                var lMatch = sel.Layers!.Any(pat => AutoCadEntityQueryService.MatchesGlob(layerPath, pat));
                if (!lMatch)
                {
                    return false;
                }
            }

            return true;
        }

        private static DiffSideItem ConvertCadItem(CadTranslatedEntityItem item, string effectiveXdataRegApp)
        {
            var bounds = BoundingBox.Empty;
            if (item.BboxMin != null && item.BboxMax != null && item.BboxMin.Length == 3 && item.BboxMax.Length == 3)
            {
                bounds = new BoundingBox(
                    new Point3d(item.BboxMin[0], item.BboxMin[1], item.BboxMin[2]),
                    new Point3d(item.BboxMax[0], item.BboxMax[1], item.BboxMax[2]));
            }

            var xdataPairs = item.XDataByRegApp.TryGetValue(effectiveXdataRegApp, out var regPairs)
                ? regPairs
                : Array.Empty<KeyValuePair<string, string>>();

            return new DiffSideItem
            {
                ItemId = item.EntityKey,
                Layer = item.CadLayer,
                AllLayers = !string.IsNullOrEmpty(item.CadLayer) ? new[] { item.CadLayer } : Array.Empty<string>(),
                CanonicalType = item.CanonicalType,
                AreaStatus = item.AreaStatus,
                Area = item.Area,
                Text = item.Text,
                Centroid = item.Centroid,
                Bounds = bounds,
                RootSource = item.RootSource,
                EntityKey = item.EntityKey,
                Handle = item.Handle,
                OriginRhinoId = item.RookRhinoId,
                MemberOriginRhinoIds = !string.IsNullOrEmpty(item.RookRhinoId) ? new[] { item.RookRhinoId! } : Array.Empty<string>(),
                SplitGroupId = item.RookSplitGroup,
                OccurrenceChain = item.OccurrenceChain,
                PartIndex = item.RawPartIndex ?? 0,
                PartCount = item.RawPartCount ?? 1,
                IsRawSplitPart = item.IsSplitHatchPart,
                Attributes = item.Attributes,
                UserKeyValues = xdataPairs,
            };
        }

        private static List<DiffSideItem> ConsolidateSideSplitHatches(
            List<DiffSideItem> items,
            bool isRhinoSide,
            CadDiffOwnershipManifest? ownership,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            var result = new List<DiffSideItem>(items.Count);
            var splitCandidates = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            var inputs = new List<SplitHatchConsolidationItem>();

            foreach (var item in items)
            {
                if (!item.IsRawSplitPart)
                {
                    result.Add(item);
                    continue;
                }

                var groupOrigin = !string.IsNullOrEmpty(item.SplitGroupId)
                    ? "sg:" + item.SplitGroupId
                    : (!string.IsNullOrEmpty(item.OriginRhinoId) ? item.OriginRhinoId : item.EntityKey ?? item.ItemId);
                var gk = $"{item.RootSource ?? string.Empty}|{item.OccurrenceChain ?? string.Empty}|{groupOrigin}";
                if (!splitCandidates.TryGetValue(gk, out var list))
                {
                    list = new List<DiffSideItem>();
                    splitCandidates[gk] = list;
                }

                list.Add(item);
                inputs.Add(new SplitHatchConsolidationItem
                {
                    GroupKey = gk,
                    PartIndex = item.PartIndex,
                    PartCount = item.PartCount,
                    ItemId = item.ItemId,
                });
            }

            if (inputs.Count == 0)
            {
                return result;
            }

            foreach (var grpRes in CadImportDiffHelpers.ValidateAndConsolidateSplitHatchGroups(inputs))
            {
                var members = splitCandidates[grpRes.GroupKey].OrderBy(m => m.PartIndex).ToList();
                var primary = members[0];
                if (!grpRes.IsValidCompleteSet)
                {
                    if (IsIgnoredOwnership(isRhinoSide ? members : null, isRhinoSide ? null : members, ownership))
                    {
                        summary.IgnoredCount += members.Count;
                        continue;
                    }

                    summary.IncompleteSplitHatchCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = string.Equals(grpRes.ErrorReason, "duplicate_part_index", StringComparison.Ordinal)
                            ? "duplicate_key"
                            : "incomplete_split_hatch",
                        Authority = isRhinoSide ? "rhino_authoritative" : "dwg_authoritative",
                        Key = primary.OriginRhinoId ?? primary.EntityKey,
                        RhinoObjectId = isRhinoSide ? primary.ItemId : null,
                        RhinoLayer = isRhinoSide ? primary.Layer : null,
                        CadEntityKey = isRhinoSide ? null : primary.EntityKey,
                        CadLayer = isRhinoSide ? null : primary.Layer,
                        Reasons = new[] { grpRes.ErrorReason ?? "incomplete_split_hatch" },
                        RhinoColliders = isRhinoSide ? members.Take(MaxCollidersPerFinding).Select(m => m.ItemId).ToList() : null,
                        CadColliders = isRhinoSide ? null : members.Take(MaxCollidersPerFinding).Select(m => m.ItemId).ToList(),
                        ColliderTotalCount = members.Count,
                        CollidersTruncated = members.Count > MaxCollidersPerFinding,
                    });
                    continue;
                }

                var anyUnavailable = members.Any(m => string.Equals(m.AreaStatus, "unavailable", StringComparison.Ordinal));
                var totalArea = !anyUnavailable && members.All(m => m.Area.HasValue)
                    ? members.Sum(m => m.Area!.Value)
                    : (double?)null;

                var memberGuids = new HashSet<Guid>();
                var memberOrigins = new List<string>();
                var originSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var distinctLayers = new List<string>();
                var layerSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var unionBounds = BoundingBox.Empty;
                foreach (var m in members)
                {
                    foreach (var mg in m.MemberRhinoObjectGuids)
                    {
                        memberGuids.Add(mg);
                    }

                    if (m.RhinoObjectGuid.HasValue)
                    {
                        memberGuids.Add(m.RhinoObjectGuid.Value);
                    }

                    foreach (var mo in m.MemberOriginRhinoIds)
                    {
                        if (!string.IsNullOrEmpty(mo) && originSeen.Add(mo))
                        {
                            memberOrigins.Add(mo);
                        }
                    }

                    if (!string.IsNullOrEmpty(m.OriginRhinoId) && originSeen.Add(m.OriginRhinoId!))
                    {
                        memberOrigins.Add(m.OriginRhinoId!);
                    }

                    foreach (var lyr in GetEffectiveLayers(m))
                    {
                        if (!string.IsNullOrEmpty(lyr) && layerSeen.Add(lyr))
                        {
                            distinctLayers.Add(lyr);
                        }
                    }

                    if (m.Bounds.IsValid)
                    {
                        unionBounds.Union(m.Bounds);
                    }
                }

                distinctLayers.Sort(StringComparer.OrdinalIgnoreCase);
                Point3d? consolidatedCentroid = null;
                if (!anyUnavailable && totalArea.HasValue && totalArea.Value > 1e-12 &&
                    members.All(m => m.Centroid.HasValue && m.Area.HasValue))
                {
                    double sx = 0.0, sy = 0.0, sz = 0.0;
                    foreach (var m in members)
                    {
                        sx += m.Centroid!.Value.X * m.Area!.Value;
                        sy += m.Centroid!.Value.Y * m.Area!.Value;
                        sz += m.Centroid!.Value.Z * m.Area!.Value;
                    }

                    consolidatedCentroid = new Point3d(sx / totalArea.Value, sy / totalArea.Value, sz / totalArea.Value);
                }

                result.Add(new DiffSideItem
                {
                    ItemId = primary.ItemId,
                    RhinoObjectGuid = primary.RhinoObjectGuid,
                    MemberRhinoObjectGuids = memberGuids,
                    MemberOriginRhinoIds = memberOrigins,
                    SplitGroupId = primary.SplitGroupId,
                    Layer = distinctLayers.Count == 1 ? distinctLayers[0] : (distinctLayers.Count > 1 ? string.Join(", ", distinctLayers.Take(3)) : primary.Layer),
                    AllLayers = distinctLayers,
                    CanonicalType = primary.CanonicalType,
                    AreaStatus = anyUnavailable ? "unavailable" : (totalArea.HasValue ? "measured" : primary.AreaStatus),
                    Area = totalArea,
                    Text = primary.Text,
                    Centroid = consolidatedCentroid ?? (unionBounds.IsValid ? unionBounds.Center : primary.Centroid),
                    Bounds = unionBounds,
                    RootSource = primary.RootSource,
                    EntityKey = primary.EntityKey,
                    Handle = primary.Handle,
                    OriginRhinoId = primary.OriginRhinoId,
                    OccurrenceChain = primary.OccurrenceChain,
                    PartIndex = 0,
                    PartCount = 1,
                    Attributes = primary.Attributes,
                    UserKeyValues = primary.UserKeyValues,
                });
            }

            return result;
        }

        private static void RunProvenanceDiff(
            List<DiffSideItem> rhinoItems,
            List<DiffSideItem> cadItems,
            CadSceneSnapshot scene,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            bool includeMatched,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            var rhinoByGuid = new Dictionary<Guid, DiffSideItem>();
            foreach (var r in rhinoItems)
            {
                if (r.MemberRhinoObjectGuids.Count > 0)
                {
                    foreach (var g in r.MemberRhinoObjectGuids)
                    {
                        rhinoByGuid[g] = r;
                    }
                }
                else if (r.RhinoObjectGuid.HasValue)
                {
                    rhinoByGuid[r.RhinoObjectGuid.Value] = r;
                }
            }

            var usedRhino = new HashSet<DiffSideItem>();
            var usedCad = new HashSet<DiffSideItem>();
            var pairedMasterByGuid = new Dictionary<Guid, DiffSideItem>();

            // Step 1: CAD rook_rhino_id (including consolidated split members) == Rhino ObjectId
            var cadToMasters = new Dictionary<DiffSideItem, HashSet<DiffSideItem>>();
            var masterToCads = new Dictionary<DiffSideItem, HashSet<DiffSideItem>>();
            foreach (var c in cadItems)
            {
                foreach (var origin in GetOriginIds(c))
                {
                    if (!Guid.TryParse(origin, out var targetGuid) || !rhinoByGuid.TryGetValue(targetGuid, out var rMaster))
                    {
                        continue;
                    }

                    if (!cadToMasters.TryGetValue(c, out var mSet))
                    {
                        mSet = new HashSet<DiffSideItem>();
                        cadToMasters[c] = mSet;
                    }

                    mSet.Add(rMaster);
                    if (!masterToCads.TryGetValue(rMaster, out var cSet))
                    {
                        cSet = new HashSet<DiffSideItem>();
                        masterToCads[rMaster] = cSet;
                    }

                    cSet.Add(c);
                }
            }

            foreach (var cStart in cadToMasters.Keys)
            {
                if (usedCad.Contains(cStart))
                {
                    continue;
                }

                // Traverse bipartite connected component so 1:N, N:1, or N:M collisions all surface cleanly as duplicate_key.
                var compCads = new List<DiffSideItem>();
                var compMasters = new List<DiffSideItem>();
                var seenC = new HashSet<DiffSideItem> { cStart };
                var seenM = new HashSet<DiffSideItem>();
                var queueC = new Queue<DiffSideItem>();
                queueC.Enqueue(cStart);

                while (queueC.Count > 0)
                {
                    var curC = queueC.Dequeue();
                    compCads.Add(curC);
                    if (cadToMasters.TryGetValue(curC, out var masters))
                    {
                        foreach (var m in masters)
                        {
                            if (!seenM.Add(m))
                            {
                                continue;
                            }

                            compMasters.Add(m);
                            if (masterToCads.TryGetValue(m, out var cads))
                            {
                                foreach (var nextC in cads)
                                {
                                    if (seenC.Add(nextC))
                                    {
                                        queueC.Enqueue(nextC);
                                    }
                                }
                            }
                        }
                    }
                }

                if (compCads.Count > 1 || compMasters.Count > 1)
                {
                    foreach (var rm in compMasters) usedRhino.Add(rm);
                    foreach (var cm in compCads) usedCad.Add(cm);
                    if (IsIgnoredOwnership(compMasters, compCads, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    var keyLabel = compMasters[0].ItemId;
                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("provenance", keyLabel, compMasters, compCads));
                    continue;
                }

                var rhinoMaster = compMasters[0];
                var cItem = compCads[0];
                usedRhino.Add(rhinoMaster);
                usedCad.Add(cItem);
                if (rhinoMaster.MemberRhinoObjectGuids.Count > 0)
                {
                    foreach (var g in rhinoMaster.MemberRhinoObjectGuids)
                    {
                        pairedMasterByGuid[g] = rhinoMaster;
                    }
                }
                else if (rhinoMaster.RhinoObjectGuid.HasValue)
                {
                    pairedMasterByGuid[rhinoMaster.RhinoObjectGuid.Value] = rhinoMaster;
                }

                EvaluatePair(rhinoMaster, cItem, cItem.OriginRhinoId ?? rhinoMaster.ItemId, tol, ownership, includeMatched, summary, findings);
            }

            // Step 2 & Step 3: Check CAD rook_rhino_id (all member origins) against same-root Rhino rook_cad_rhino_origin_id imports
            var rhinoByRootOrigin = new Dictionary<(string Root, string Origin), HashSet<DiffSideItem>>();
            foreach (var r in rhinoItems)
            {
                if (string.IsNullOrEmpty(r.RootSource))
                {
                    continue;
                }

                foreach (var origin in GetOriginIds(r))
                {
                    var key = (r.RootSource!.ToLowerInvariant(), origin.ToLowerInvariant());
                    if (!rhinoByRootOrigin.TryGetValue(key, out var set))
                    {
                        set = new HashSet<DiffSideItem>();
                        rhinoByRootOrigin[key] = set;
                    }

                    set.Add(r);
                }
            }

            var reportedCoexistence = new HashSet<(string Root, string Origin)>();
            var checkedCoexistence = new HashSet<(string Root, string Origin)>();
            var cadWithOrigin = cadItems.Where(c => !string.IsNullOrEmpty(c.RootSource) && GetOriginIds(c).Count > 0).ToList();
            foreach (var cItem in cadWithOrigin)
            {
                foreach (var origin in GetOriginIds(cItem))
                {
                    var rootLower = cItem.RootSource!.ToLowerInvariant();
                    var originLower = origin.ToLowerInvariant();
                    if (!Guid.TryParse(origin, out var masterGuid) ||
                        !pairedMasterByGuid.TryGetValue(masterGuid, out var matchedMaster) ||
                        !rhinoByRootOrigin.TryGetValue((rootLower, originLower), out var importedCopies) ||
                        importedCopies.Count == 0 ||
                        !checkedCoexistence.Add((rootLower, originLower)))
                    {
                        continue;
                    }

                    // Exclude the master Rhino object itself if it also carries its own rook_cad_rhino_origin_id stamp after in-place re-import.
                    var trueCopies = importedCopies.Where(imp => !ReferenceEquals(imp, matchedMaster)).ToList();
                    if (trueCopies.Count == 0 || !reportedCoexistence.Add((rootLower, originLower)))
                    {
                        continue;
                    }

                    foreach (var imp in trueCopies) usedRhino.Add(imp);
                    if (IsIgnoredOwnership(trueCopies.Append(matchedMaster), new[] { cItem }, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    // Step 3: Coexistence conflict!
                    summary.CoexistenceConflictCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "coexisting_master_and_import",
                        Authority = "conflict",
                        Key = origin,
                        RhinoObjectId = masterGuid.ToString("D"),
                        CadEntityKey = cItem.EntityKey,
                        Reasons = new[] { "Selected Rhino scope contains BOTH the master ObjectId and an imported copy from the same root DWG." },
                        RhinoColliders = trueCopies.Take(MaxCollidersPerFinding).Select(m => m.ItemId).ToList(),
                        ColliderTotalCount = trueCopies.Count,
                        CollidersTruncated = trueCopies.Count > MaxCollidersPerFinding,
                    });
                }
            }

            // Step 2: Remaining unmatched CAD with rootSource + OriginRhinoId matched via O(N+M) origin-bucket BFS
            var remRhinoByRootOrigin = new Dictionary<(string Root, string Origin), HashSet<DiffSideItem>>();
            foreach (var r in rhinoItems)
            {
                if (usedRhino.Contains(r) || string.IsNullOrEmpty(r.RootSource))
                {
                    continue;
                }

                var rootLower = r.RootSource!.ToLowerInvariant();
                foreach (var origin in GetOriginIds(r))
                {
                    var key = (rootLower, origin.ToLowerInvariant());
                    if (!remRhinoByRootOrigin.TryGetValue(key, out var set))
                    {
                        set = new HashSet<DiffSideItem>();
                        remRhinoByRootOrigin[key] = set;
                    }

                    set.Add(r);
                }
            }

            var cadByRootOrigin = new Dictionary<(string Root, string Origin), HashSet<DiffSideItem>>();
            var remCadList = new List<DiffSideItem>();
            foreach (var c in cadWithOrigin)
            {
                if (usedCad.Contains(c))
                {
                    continue;
                }

                remCadList.Add(c);
                var rootLower = c.RootSource!.ToLowerInvariant();
                foreach (var origin in GetOriginIds(c))
                {
                    var key = (rootLower, origin.ToLowerInvariant());
                    if (!cadByRootOrigin.TryGetValue(key, out var set))
                    {
                        set = new HashSet<DiffSideItem>();
                        cadByRootOrigin[key] = set;
                    }

                    set.Add(c);
                }
            }

            var visitedOriginKeys = new HashSet<(string Root, string Origin)>();
            foreach (var cStart in remCadList)
            {
                if (usedCad.Contains(cStart))
                {
                    continue;
                }

                var startRootLower = cStart.RootSource!.ToLowerInvariant();
                var hasAnyRhinoMatch = false;
                foreach (var origin in GetOriginIds(cStart))
                {
                    var originKey = (startRootLower, origin.ToLowerInvariant());
                    if (!visitedOriginKeys.Contains(originKey) && remRhinoByRootOrigin.ContainsKey(originKey))
                    {
                        hasAnyRhinoMatch = true;
                        break;
                    }
                }

                if (!hasAnyRhinoMatch)
                {
                    continue;
                }

                var compC = new List<DiffSideItem>();
                var compR = new List<DiffSideItem>();
                var seenC = new HashSet<DiffSideItem> { cStart };
                var seenR = new HashSet<DiffSideItem>();
                var qC = new Queue<DiffSideItem>();
                var qR = new Queue<DiffSideItem>();
                qC.Enqueue(cStart);
                string? keyLabel = null;

                while (qC.Count > 0 || qR.Count > 0)
                {
                    while (qC.Count > 0)
                    {
                        var curC = qC.Dequeue();
                        compC.Add(curC);
                        var curRootLower = curC.RootSource!.ToLowerInvariant();
                        foreach (var origin in GetOriginIds(curC))
                        {
                            var originKey = (curRootLower, origin.ToLowerInvariant());
                            if (!remRhinoByRootOrigin.TryGetValue(originKey, out var rMatches) ||
                                !visitedOriginKeys.Add(originKey))
                            {
                                continue;
                            }

                            keyLabel ??= origin;
                            foreach (var rr in rMatches)
                            {
                                if (seenR.Add(rr))
                                {
                                    qR.Enqueue(rr);
                                }
                            }

                            if (cadByRootOrigin.TryGetValue(originKey, out var cPeers))
                            {
                                foreach (var peerC in cPeers)
                                {
                                    if (seenC.Add(peerC))
                                    {
                                        qC.Enqueue(peerC);
                                    }
                                }
                            }
                        }
                    }

                    while (qR.Count > 0)
                    {
                        var curR = qR.Dequeue();
                        compR.Add(curR);
                        if (string.IsNullOrEmpty(curR.RootSource))
                        {
                            continue;
                        }

                        var rRootLower = curR.RootSource!.ToLowerInvariant();
                        foreach (var origin in GetOriginIds(curR))
                        {
                            var originKey = (rRootLower, origin.ToLowerInvariant());
                            if (!visitedOriginKeys.Add(originKey))
                            {
                                continue;
                            }

                            if (cadByRootOrigin.TryGetValue(originKey, out var cMatches))
                            {
                                foreach (var nextC in cMatches)
                                {
                                    if (seenC.Add(nextC))
                                    {
                                        qC.Enqueue(nextC);
                                    }
                                }
                            }

                            if (remRhinoByRootOrigin.TryGetValue(originKey, out var rPeers))
                            {
                                foreach (var peerR in rPeers)
                                {
                                    if (seenR.Add(peerR))
                                    {
                                        qR.Enqueue(peerR);
                                    }
                                }
                            }
                        }
                    }
                }

                foreach (var r in compR) usedRhino.Add(r);
                foreach (var c in compC) usedCad.Add(c);
                var keyStr = keyLabel ?? compC[0].OriginRhinoId ?? compC[0].ItemId;

                if (compC.Count > 1 || compR.Count > 1)
                {
                    if (IsIgnoredOwnership(compR, compC, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("provenance", keyStr, compR, compC));
                }
                else
                {
                    EvaluatePair(compR[0], compC[0], keyStr, tol, ownership, includeMatched, summary, findings);
                }
            }

            // Step 4: Unprovenanced CAD entities via exact (rootSource, entityKey)
            var remCad = cadItems.Where(c => !usedCad.Contains(c) && GetOriginIds(c).Count == 0).ToList();
            var rhinoByRootKey = rhinoItems
                .Where(r => !usedRhino.Contains(r) && !string.IsNullOrEmpty(r.RootSource) && !string.IsNullOrEmpty(r.EntityKey))
                .GroupBy(r => $"{r.RootSource!.ToLowerInvariant()}|{r.EntityKey}")
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var grp in remCad.GroupBy(c => $"{(c.RootSource ?? string.Empty).ToLowerInvariant()}|{c.EntityKey}"))
            {
                var cList = grp.ToList();
                rhinoByRootKey.TryGetValue(grp.Key, out var rList);
                if (rList == null || rList.Count == 0)
                {
                    continue;
                }

                if (cList.Count > 1 || rList.Count > 1)
                {
                    foreach (var r in rList) usedRhino.Add(r);
                    foreach (var c in cList) usedCad.Add(c);
                    if (IsIgnoredOwnership(rList, cList, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("provenance", cList[0].EntityKey ?? grp.Key, rList, cList));
                    continue;
                }

                usedRhino.Add(rList[0]);
                usedCad.Add(cList[0]);
                EvaluatePair(rList[0], cList[0], cList[0].EntityKey, tol, ownership, includeMatched, summary, findings);
            }

            EmitUnmatchedFindings(rhinoItems, cadItems, usedRhino, usedCad, scene, ownership, summary, findings);
        }

        private static void RunHandleDiff(
            List<DiffSideItem> rhinoItems,
            List<DiffSideItem> cadItems,
            CadSceneSnapshot scene,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            bool includeMatched,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            var usedRhino = new HashSet<DiffSideItem>();
            var usedCad = new HashSet<DiffSideItem>();

            // Pass 1: Match full EntityKey when present on both sides (or Handle-only when neither has EntityKey)
            var rByExact = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            var cByExact = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rhinoItems)
            {
                var k = !string.IsNullOrEmpty(r.EntityKey) ? r.EntityKey : null;
                if (k == null) continue;
                if (!rByExact.TryGetValue(k, out var list)) { list = new List<DiffSideItem>(); rByExact[k] = list; }
                list.Add(r);
            }

            foreach (var c in cadItems)
            {
                var k = !string.IsNullOrEmpty(c.EntityKey) ? c.EntityKey : (!string.IsNullOrEmpty(c.Handle) ? c.Handle!.ToUpperInvariant() : null);
                if (k == null) continue;
                if (!cByExact.TryGetValue(k, out var list)) { list = new List<DiffSideItem>(); cByExact[k] = list; }
                list.Add(c);
            }

            foreach (var kv in rByExact)
            {
                if (!cByExact.TryGetValue(kv.Key, out var cList))
                {
                    continue;
                }

                var rList = kv.Value;
                if (rList.Count > 1 || cList.Count > 1)
                {
                    foreach (var r in rList) usedRhino.Add(r);
                    foreach (var c in cList) usedCad.Add(c);
                    if (IsIgnoredOwnership(rList, cList, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("handle", kv.Key, rList, cList));
                    continue;
                }

                usedRhino.Add(rList[0]);
                usedCad.Add(cList[0]);
                EvaluatePair(rList[0], cList[0], kv.Key, tol, ownership, includeMatched, summary, findings);
            }

            // Pass 2: Fallback bare rook_cad_handle matching for Rhino objects lacking rook_cad_entity_key
            var rByHandle = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in rhinoItems)
            {
                if (usedRhino.Contains(r)) continue;
                if (string.IsNullOrEmpty(r.EntityKey) && !string.IsNullOrEmpty(r.Handle))
                {
                    var hk = r.Handle!.ToUpperInvariant();
                    if (!rByHandle.TryGetValue(hk, out var list)) { list = new List<DiffSideItem>(); rByHandle[hk] = list; }
                    list.Add(r);
                }
                else if (string.IsNullOrEmpty(r.EntityKey) && string.IsNullOrEmpty(r.Handle))
                {
                    summary.UnkeyedRhinoCount++;
                    usedRhino.Add(r);
                }
            }

            var cByHandle = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in cadItems)
            {
                if (usedCad.Contains(c)) continue;
                if (!string.IsNullOrEmpty(c.Handle))
                {
                    var hk = c.Handle!.ToUpperInvariant();
                    if (!cByHandle.TryGetValue(hk, out var list)) { list = new List<DiffSideItem>(); cByHandle[hk] = list; }
                    list.Add(c);
                }
                else if (string.IsNullOrEmpty(c.EntityKey))
                {
                    summary.UnkeyedCadCount++;
                    usedCad.Add(c);
                }
            }

            foreach (var kv in rByHandle)
            {
                if (!cByHandle.TryGetValue(kv.Key, out var cList))
                {
                    continue;
                }

                var rList = kv.Value;
                if (rList.Count > 1 || cList.Count > 1)
                {
                    foreach (var r in rList) usedRhino.Add(r);
                    foreach (var c in cList) usedCad.Add(c);
                    if (IsIgnoredOwnership(rList, cList, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("handle", kv.Key, rList, cList));
                    continue;
                }

                usedRhino.Add(rList[0]);
                usedCad.Add(cList[0]);
                EvaluatePair(rList[0], cList[0], kv.Key, tol, ownership, includeMatched, summary, findings);
            }

            EmitUnmatchedFindings(rhinoItems, cadItems, usedRhino, usedCad, scene, ownership, summary, findings);
        }

        private static void RunUserKeyDiff(
            List<DiffSideItem> rhinoItems,
            List<DiffSideItem> cadItems,
            CadSceneSnapshot scene,
            CadDiffMatchingOptions matching,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            bool includeMatched,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            var cadKeyName = (matching.KeyName ?? string.Empty).Trim();
            var rhinoKeyName = !string.IsNullOrWhiteSpace(matching.RhinoKeyName) ? matching.RhinoKeyName!.Trim() : cadKeyName;
            var keySource = (matching.CadKeySource ?? "auto").Trim().ToLowerInvariant();

            var usedRhino = new HashSet<DiffSideItem>();
            var usedCad = new HashSet<DiffSideItem>();
            var rKeyed = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            var cKeyed = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in rhinoItems)
            {
                if (!TryExtractUserKey(r, rhinoKeyName, keySource, isRhinoSide: true, out var keyVal, out var ambiguous))
                {
                    if (ambiguous)
                    {
                        usedRhino.Add(r);
                        if (IsIgnoredOwnership(new[] { r }, null, ownership))
                        {
                            summary.IgnoredCount++;
                            continue;
                        }

                        summary.AmbiguousKeyCount++;
                        findings.Add(new CadDiffFinding
                        {
                            Kind = "ambiguous_key",
                            Authority = "rhino_authoritative",
                            Key = rhinoKeyName,
                            RhinoObjectId = r.ItemId,
                            RhinoLayer = r.Layer,
                            Reasons = new[] { $"Rhino object has conflicting values for key '{rhinoKeyName}' under cadKeySource='{keySource}'." },
                        });
                    }
                    else
                    {
                        summary.UnkeyedRhinoCount++;
                        usedRhino.Add(r);
                    }

                    continue;
                }

                if (!rKeyed.TryGetValue(keyVal!, out var list))
                {
                    list = new List<DiffSideItem>();
                    rKeyed[keyVal!] = list;
                }

                list.Add(r);
            }

            foreach (var c in cadItems)
            {
                if (!TryExtractUserKey(c, cadKeyName, keySource, isRhinoSide: false, out var keyVal, out var ambiguous))
                {
                    if (ambiguous)
                    {
                        usedCad.Add(c);
                        if (IsIgnoredOwnership(null, new[] { c }, ownership))
                        {
                            summary.IgnoredCount++;
                            continue;
                        }

                        summary.AmbiguousKeyCount++;
                        findings.Add(new CadDiffFinding
                        {
                            Kind = "ambiguous_key",
                            Authority = "dwg_authoritative",
                            Key = cadKeyName,
                            CadEntityKey = c.EntityKey,
                            CadLayer = c.Layer,
                            Reasons = new[] { $"CAD entity has conflicting values for key '{cadKeyName}' under cadKeySource='{keySource}'." },
                        });
                    }
                    else
                    {
                        summary.UnkeyedCadCount++;
                        usedCad.Add(c);
                    }

                    continue;
                }

                if (!cKeyed.TryGetValue(keyVal!, out var list))
                {
                    list = new List<DiffSideItem>();
                    cKeyed[keyVal!] = list;
                }

                list.Add(c);
            }

            var allKeys = new HashSet<string>(rKeyed.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (var k in cKeyed.Keys) allKeys.Add(k);

            foreach (var k in allKeys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                rKeyed.TryGetValue(k, out var rList);
                cKeyed.TryGetValue(k, out var cList);

                if (matching.GroupByKey)
                {
                    if (rList != null && cList != null)
                    {
                        var aggR = AggregateGroup(rList, isRhinoSide: true);
                        var aggC = AggregateGroup(cList, isRhinoSide: false);
                        foreach (var r in rList) usedRhino.Add(r);
                        foreach (var c in cList) usedCad.Add(c);
                        if (IsIgnoredOwnership(rList, cList, ownership))
                        {
                            summary.IgnoredCount++;
                            continue;
                        }

                        if (!scene.ScopeComplete &&
                            (rList.Any(r => CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                                scene.ScopeComplete, scene.IncompleteScopes, r.RootSource, r.EntityKey,
                                isMasterWithoutCad: rList.Count > cList.Count &&
                                    string.IsNullOrEmpty(r.RootSource) &&
                                    string.IsNullOrEmpty(r.EntityKey),
                                isGroupWithIncompleteMember: false)) ||
                             cList.Any(c => CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                                scene.ScopeComplete, scene.IncompleteScopes, c.RootSource, c.EntityKey,
                                isMasterWithoutCad: false,
                                isGroupWithIncompleteMember: false))))
                        {
                            summary.UnverifiedIncompleteScopeCount++;
                            findings.Add(new CadDiffFinding
                            {
                                Kind = "unverified_due_to_incomplete_scope",
                                Authority = "unknown",
                                Key = k,
                                RhinoObjectId = aggR.ItemId,
                                CadEntityKey = aggC.EntityKey ?? aggC.ItemId,
                                RhinoColliders = rList.Take(MaxCollidersPerFinding).Select(i => i.ItemId).ToList(),
                                CadColliders = cList.Take(MaxCollidersPerFinding).Select(i => i.ItemId).ToList(),
                                ColliderTotalCount = rList.Count + cList.Count,
                                CollidersTruncated = rList.Count > MaxCollidersPerFinding || cList.Count > MaxCollidersPerFinding,
                                Reasons = new[] { "CAD traversal reported incompleteScopes for members contributing to grouped comparison." },
                            });
                        }
                        else
                        {
                            EvaluatePair(aggR, aggC, k, tol, ownership, includeMatched, summary, findings);
                        }
                    }

                    continue;
                }

                if (rList != null && cList != null && rList.Count == 1 && cList.Count == 1)
                {
                    usedRhino.Add(rList[0]);
                    usedCad.Add(cList[0]);
                    EvaluatePair(rList[0], cList[0], k, tol, ownership, includeMatched, summary, findings);
                }
                else if ((rList != null && rList.Count > 1) || (cList != null && cList.Count > 1))
                {
                    if (rList != null) foreach (var r in rList) usedRhino.Add(r);
                    if (cList != null) foreach (var c in cList) usedCad.Add(c);
                    if (IsIgnoredOwnership(rList, cList, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("user_key", k, rList, cList));
                }
            }

            EmitUnmatchedFindings(rhinoItems, cadItems, usedRhino, usedCad, scene, ownership, summary, findings, matching);
        }

        private static bool TryExtractUserKey(
            DiffSideItem item,
            string keyName,
            string keySource,
            bool isRhinoSide,
            out string? value,
            out bool isAmbiguous)
        {
            value = null;
            isAmbiguous = false;
            if (string.IsNullOrWhiteSpace(keyName))
            {
                return false;
            }

            var attrValues = new List<string>();
            if (string.Equals(keySource, "attribute", StringComparison.Ordinal) ||
                string.Equals(keySource, "auto", StringComparison.Ordinal))
            {
                foreach (var a in item.Attributes)
                {
                    if (string.Equals(a.Tag?.Trim(), keyName, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(a.Value))
                    {
                        attrValues.Add(a.Value.Trim());
                    }
                }
            }

            var xdataValues = new List<string>();
            if (string.Equals(keySource, "xdata", StringComparison.Ordinal) ||
                string.Equals(keySource, "auto", StringComparison.Ordinal))
            {
                foreach (var kv in item.UserKeyValues)
                {
                    if (kv.Key.StartsWith("rook_", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(kv.Key.Trim(), keyName, StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(kv.Value))
                    {
                        xdataValues.Add(kv.Value.Trim());
                    }
                }
            }

            var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in attrValues) distinct.Add(v);
            foreach (var v in xdataValues) distinct.Add(v);

            if (distinct.Count > 1)
            {
                isAmbiguous = true;
                return false;
            }

            if (distinct.Count == 1)
            {
                value = distinct.First();
                return true;
            }

            return false;
        }

        private static DiffSideItem AggregateGroup(List<DiffSideItem> members, bool isRhinoSide)
        {
            var first = members[0];
            var anyUnavailable = members.Any(m => string.Equals(m.AreaStatus, "unavailable", StringComparison.Ordinal));
            var measured = members.Where(m => string.Equals(m.AreaStatus, "measured", StringComparison.Ordinal) && m.Area.HasValue).ToList();
            double? totalArea = anyUnavailable ? null : (measured.Count > 0 ? measured.Sum(m => m.Area!.Value) : (double?)null);
            var bbox = BoundingBox.Empty;
            foreach (var m in members)
            {
                if (m.Bounds.IsValid) bbox.Union(m.Bounds);
            }

            var distinctLayers = members
                .SelectMany(GetEffectiveLayers)
                .Where(l => !string.IsNullOrEmpty(l))
                .Select(l => l!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(l => l, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var mergedAttrs = members
                .SelectMany(m => m.Attributes)
                .ToList();
            return new DiffSideItem
            {
                ItemId = string.Join(", ", members.Take(3).Select(m => m.ItemId)),
                Layer = distinctLayers.Count == 1 ? distinctLayers[0] : (distinctLayers.Count > 1 ? string.Join(", ", distinctLayers.Take(3)) : first.Layer),
                AllLayers = distinctLayers,
                CanonicalType = members.Select(m => m.CanonicalType).Distinct().Count() == 1 ? first.CanonicalType : "mixed",
                AreaStatus = anyUnavailable ? "unavailable" : (totalArea.HasValue ? "measured" : "not_applicable"),
                Area = totalArea,
                Text = string.Join(" | ", members.Where(m => !string.IsNullOrEmpty(m.Text)).Select(m => m.Text)),
                Centroid = bbox.IsValid ? bbox.Center : first.Centroid,
                Bounds = bbox,
                RootSource = first.RootSource,
                Attributes = mergedAttrs,
            };
        }

        private static IReadOnlyList<string> GetOriginIds(DiffSideItem item)
        {
            if (item.MemberOriginRhinoIds.Count > 0)
            {
                return item.MemberOriginRhinoIds.Where(o => !string.IsNullOrEmpty(o)).ToList();
            }

            return !string.IsNullOrEmpty(item.OriginRhinoId)
                ? new[] { item.OriginRhinoId! }
                : Array.Empty<string>();
        }

        private static bool IsIgnoredOwnership(
            IEnumerable<DiffSideItem>? rhinoSide,
            IEnumerable<DiffSideItem>? cadSide,
            CadDiffOwnershipManifest? ownership)
        {
            if (ownership == null)
            {
                return false;
            }

            var rLayers = rhinoSide != null
                ? rhinoSide.SelectMany(GetEffectiveLayers).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : (IReadOnlyList<string>)Array.Empty<string>();
            var cLayers = cadSide != null
                ? cadSide.SelectMany(GetEffectiveLayers).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : (IReadOnlyList<string>)Array.Empty<string>();
            CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                rLayers,
                cLayers,
                ownership,
                out var owner,
                out _,
                out _);
            return string.Equals(owner, "ignored", StringComparison.OrdinalIgnoreCase);
        }

        private static IReadOnlyList<string> GetEffectiveLayers(DiffSideItem item) =>
            item.AllLayers.Count > 0
                ? item.AllLayers
                : (!string.IsNullOrEmpty(item.Layer) ? new[] { item.Layer! } : Array.Empty<string>());

        private static void PairExactKeys(
            List<DiffSideItem> rhinoItems,
            List<DiffSideItem> cadItems,
            Func<DiffSideItem, string?> keySelector,
            CadSceneSnapshot scene,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            bool includeMatched,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            var usedRhino = new HashSet<DiffSideItem>();
            var usedCad = new HashSet<DiffSideItem>();
            var rMap = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);
            var cMap = new Dictionary<string, List<DiffSideItem>>(StringComparer.OrdinalIgnoreCase);

            foreach (var r in rhinoItems)
            {
                var k = keySelector(r);
                if (string.IsNullOrEmpty(k))
                {
                    summary.UnkeyedRhinoCount++;
                    usedRhino.Add(r);
                    continue;
                }

                if (!rMap.TryGetValue(k!, out var list)) { list = new List<DiffSideItem>(); rMap[k!] = list; }
                list.Add(r);
            }

            foreach (var c in cadItems)
            {
                var k = keySelector(c);
                if (string.IsNullOrEmpty(k))
                {
                    summary.UnkeyedCadCount++;
                    usedCad.Add(c);
                    continue;
                }

                if (!cMap.TryGetValue(k!, out var list)) { list = new List<DiffSideItem>(); cMap[k!] = list; }
                list.Add(c);
            }

            foreach (var kv in rMap)
            {
                if (!cMap.TryGetValue(kv.Key, out var cList))
                {
                    continue;
                }

                var rList = kv.Value;
                if (rList.Count > 1 || cList.Count > 1)
                {
                    foreach (var r in rList) usedRhino.Add(r);
                    foreach (var c in cList) usedCad.Add(c);
                    if (IsIgnoredOwnership(rList, cList, ownership))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    summary.DuplicateKeyCount++;
                    findings.Add(BuildDuplicateFinding("handle", kv.Key, rList, cList));
                    continue;
                }

                usedRhino.Add(rList[0]);
                usedCad.Add(cList[0]);
                EvaluatePair(rList[0], cList[0], kv.Key, tol, ownership, includeMatched, summary, findings);
            }

            EmitUnmatchedFindings(rhinoItems, cadItems, usedRhino, usedCad, scene, ownership, summary, findings);
        }

        private static void EvaluatePair(
            DiffSideItem r,
            DiffSideItem c,
            string? key,
            CadDiffTolerances tol,
            CadDiffOwnershipManifest? ownership,
            bool includeMatched,
            CadDiffSummary summary,
            List<CadDiffFinding> findings)
        {
            CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                GetEffectiveLayers(r),
                GetEffectiveLayers(c),
                ownership,
                out var owner,
                out var hasConflict,
                out var conflictingOwners);

            if (string.Equals(owner, "ignored", StringComparison.OrdinalIgnoreCase))
            {
                summary.IgnoredCount++;
                return;
            }

            if (hasConflict)
            {
                summary.OwnershipConflictCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "ownership_conflict",
                    Authority = "conflict",
                    Key = key,
                    Owner = "conflict",
                    RhinoObjectId = r.ItemId,
                    RhinoLayer = r.Layer,
                    CadEntityKey = c.EntityKey,
                    CadLayer = c.Layer,
                    ConflictingOwners = conflictingOwners,
                    Reasons = new[] { $"Rhino layer '{r.Layer}' ({conflictingOwners![0]}) conflicts with CAD layer '{c.Layer}' ({conflictingOwners[1]})." },
                });
                return;
            }

            var reasons = new List<string>();
            if (!string.Equals(r.CanonicalType, c.CanonicalType, StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add("type_mismatch");
            }

            double? areaDelta = null;
            var measurementUnavailable = string.Equals(r.AreaStatus, "unavailable", StringComparison.Ordinal) ||
                                         string.Equals(c.AreaStatus, "unavailable", StringComparison.Ordinal);
            if (!measurementUnavailable &&
                string.Equals(r.AreaStatus, "measured", StringComparison.Ordinal) &&
                string.Equals(c.AreaStatus, "measured", StringComparison.Ordinal) &&
                r.Area.HasValue && c.Area.HasValue)
            {
                if (CadImportDiffHelpers.IsAreaMismatch(r.Area.Value, c.Area.Value, tol.AreaRelativeTolerance, tol.AreaAbsoluteTolerance, out var d))
                {
                    areaDelta = d;
                    reasons.Add("area_mismatch");
                }
                else
                {
                    areaDelta = d;
                }
            }
            else if (r.AreaStatus != c.AreaStatus && !measurementUnavailable)
            {
                reasons.Add("area_applicability_mismatch");
            }

            var effRhinoText = r.Text;
            var effCadText = c.Text;
            if ((r.Attributes.Count > 0 || c.Attributes.Count > 0) &&
                string.Equals(r.CanonicalType, "block", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.CanonicalType, "block", StringComparison.OrdinalIgnoreCase) &&
                !r.Attributes.Any(a => a.IsInvisible))
            {
                var visR = r.Attributes.Where(a => !a.IsInvisible).Select(a => $"{a.Tag}={a.Value}").ToList();
                var visC = c.Attributes.Where(a => !a.IsInvisible).Select(a => $"{a.Tag}={a.Value}").ToList();
                effRhinoText = visR.Count > 0 ? string.Join(" | ", visR) : null;
                effCadText = visC.Count > 0 ? string.Join(" | ", visC) : null;
            }

            if (!string.IsNullOrEmpty(effRhinoText) || !string.IsNullOrEmpty(effCadText))
            {
                var rt = CadImportDiffHelpers.NormalizeDiffText(effRhinoText, tol.TextCaseSensitive, tol.TextNormalizeWhitespace);
                var ct = CadImportDiffHelpers.NormalizeDiffText(effCadText, tol.TextCaseSensitive, tol.TextNormalizeWhitespace);
                if (!string.Equals(rt, ct, StringComparison.Ordinal))
                {
                    reasons.Add("text_mismatch");
                }
            }

            double? posDrift = null;
            if (tol.CheckPosition)
            {
                var maxDrift = 0.0;
                var hasAnyMeasure = false;
                if (r.Centroid.HasValue && c.Centroid.HasValue)
                {
                    maxDrift = Math.Max(maxDrift, r.Centroid.Value.DistanceTo(c.Centroid.Value));
                    hasAnyMeasure = true;
                }

                if (r.Bounds.IsValid && c.Bounds.IsValid)
                {
                    var rCorners = r.Bounds.GetCorners();
                    var cCorners = c.Bounds.GetCorners();
                    for (var ci = 0; ci < Math.Min(rCorners.Length, cCorners.Length); ci++)
                    {
                        maxDrift = Math.Max(maxDrift, rCorners[ci].DistanceTo(cCorners[ci]));
                    }

                    hasAnyMeasure = true;
                }

                if (hasAnyMeasure)
                {
                    posDrift = maxDrift;
                    if (maxDrift > tol.PositionTolerance)
                    {
                        reasons.Add("position_drift");
                    }
                }
            }

            if (measurementUnavailable)
            {
                summary.MeasurementUnavailableCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "measurement_unavailable",
                    Authority = MapOwnerToAuthority(owner),
                    Key = key,
                    Owner = owner,
                    RhinoObjectId = r.ItemId,
                    RhinoLayer = r.Layer,
                    RhinoType = r.CanonicalType,
                    CadEntityKey = c.EntityKey,
                    CadLayer = c.Layer,
                    CadType = c.CanonicalType,
                    RhinoArea = r.Area,
                    CadArea = c.Area,
                    RhinoAreaStatus = r.AreaStatus,
                    CadAreaStatus = c.AreaStatus,
                    PositionDrift = posDrift,
                    Reasons = reasons.Count > 0 ? reasons : new[] { "measurement_unavailable" },
                });
                return;
            }

            if (reasons.Count > 0)
            {
                summary.MismatchCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "mismatch",
                    Authority = MapOwnerToAuthority(owner),
                    Key = key,
                    Owner = owner,
                    RhinoObjectId = r.ItemId,
                    RhinoLayer = r.Layer,
                    RhinoType = r.CanonicalType,
                    CadEntityKey = c.EntityKey,
                    CadLayer = c.Layer,
                    CadType = c.CanonicalType,
                    RhinoArea = r.Area,
                    CadArea = c.Area,
                    AreaDelta = areaDelta,
                    RhinoAreaStatus = r.AreaStatus,
                    CadAreaStatus = c.AreaStatus,
                    RhinoText = effRhinoText,
                    CadText = effCadText,
                    PositionDrift = posDrift,
                    Reasons = reasons,
                });
                return;
            }

            summary.MatchedCount++;
            if (includeMatched)
            {
                findings.Add(new CadDiffFinding
                {
                    Kind = "matched",
                    Authority = MapOwnerToAuthority(owner),
                    Key = key,
                    Owner = owner,
                    RhinoObjectId = r.ItemId,
                    RhinoLayer = r.Layer,
                    RhinoType = r.CanonicalType,
                    CadEntityKey = c.EntityKey,
                    CadLayer = c.Layer,
                    CadType = c.CanonicalType,
                    RhinoArea = r.Area,
                    CadArea = c.Area,
                    AreaDelta = areaDelta,
                    RhinoAreaStatus = r.AreaStatus,
                    CadAreaStatus = c.AreaStatus,
                    PositionDrift = posDrift,
                });
            }
        }

        private static void EmitUnmatchedFindings(
            List<DiffSideItem> rhinoItems,
            List<DiffSideItem> cadItems,
            HashSet<DiffSideItem> usedRhino,
            HashSet<DiffSideItem> usedCad,
            CadSceneSnapshot scene,
            CadDiffOwnershipManifest? ownership,
            CadDiffSummary summary,
            List<CadDiffFinding> findings,
            CadDiffMatchingOptions? matching = null)
        {
            var unsupByOrigin = new Dictionary<Guid, CadUnsupportedEntityRef>();
            var unsupByRootKey = new Dictionary<(string Root, string Key), CadUnsupportedEntityRef>();
            var unsupByRootHandle = new Dictionary<(string Root, string Handle), CadUnsupportedEntityRef>();
            var unsupByUserKey = new Dictionary<string, List<CadUnsupportedEntityRef>>(StringComparer.OrdinalIgnoreCase);
            var effectiveXdataRegApp = !string.IsNullOrWhiteSpace(matching?.XdataRegAppName)
                ? matching!.XdataRegAppName.Trim()
                : "ROOKCAD";
            var cadKeyName = (matching?.KeyName ?? string.Empty).Trim();
            var rhinoKeyName = !string.IsNullOrWhiteSpace(matching?.RhinoKeyName) ? matching!.RhinoKeyName!.Trim() : cadKeyName;
            var keySource = (matching?.CadKeySource ?? "auto").Trim().ToLowerInvariant();
            foreach (var u in scene.UnsupportedEntityRefs)
            {
                if (!string.IsNullOrEmpty(u.RookRhinoId) && Guid.TryParse(u.RookRhinoId, out var ug))
                {
                    unsupByOrigin.TryAdd(ug, u);
                }

                if (!string.IsNullOrEmpty(u.RootSource) && !string.IsNullOrEmpty(u.EntityKey))
                {
                    unsupByRootKey.TryAdd((u.RootSource.ToLowerInvariant(), u.EntityKey.ToLowerInvariant()), u);
                }

                if (!string.IsNullOrEmpty(u.RootSource) && !string.IsNullOrEmpty(u.Handle))
                {
                    unsupByRootHandle.TryAdd((u.RootSource.ToLowerInvariant(), u.Handle.ToUpperInvariant()), u);
                }

                if (matching != null && !string.IsNullOrWhiteSpace(cadKeyName))
                {
                    var uXData = u.XDataByRegApp.TryGetValue(effectiveXdataRegApp, out var regPairs)
                        ? regPairs
                        : u.OrdinaryXDataPairs;
                    var uProbe = new DiffSideItem { UserKeyValues = uXData };
                    if (TryExtractUserKey(uProbe, cadKeyName, keySource, isRhinoSide: false, out var uKeyVal, out _) &&
                        !string.IsNullOrEmpty(uKeyVal))
                    {
                        if (!unsupByUserKey.TryGetValue(uKeyVal!, out var uList))
                        {
                            uList = new List<CadUnsupportedEntityRef>();
                            unsupByUserKey[uKeyVal!] = uList;
                        }

                        uList.Add(u);
                    }
                }
            }

            var matchedUnsupRefs = new HashSet<CadUnsupportedEntityRef>();
            foreach (var r in rhinoItems)
            {
                if (usedRhino.Contains(r))
                {
                    continue;
                }

                CadUnsupportedEntityRef? matchedUnsup = null;
                if (r.RhinoObjectGuid.HasValue && unsupByOrigin.TryGetValue(r.RhinoObjectGuid.Value, out var uById))
                {
                    matchedUnsup = uById;
                }
                else if (!string.IsNullOrEmpty(r.RootSource) && !string.IsNullOrEmpty(r.EntityKey) &&
                         unsupByRootKey.TryGetValue((r.RootSource!.ToLowerInvariant(), r.EntityKey!.ToLowerInvariant()), out var uByKey))
                {
                    matchedUnsup = uByKey;
                }
                else if (!string.IsNullOrEmpty(r.RootSource) && !string.IsNullOrEmpty(r.Handle) &&
                         unsupByRootHandle.TryGetValue((r.RootSource!.ToLowerInvariant(), r.Handle!.ToUpperInvariant()), out var uByHdl))
                {
                    matchedUnsup = uByHdl;
                }
                else if (string.IsNullOrEmpty(r.RootSource) && !string.IsNullOrEmpty(r.Handle) &&
                         unsupByRootHandle.TryGetValue((scene.RootSource.ToLowerInvariant(), r.Handle!.ToUpperInvariant()), out var uByBareHdl))
                {
                    matchedUnsup = uByBareHdl;
                }
                else if (matching != null &&
                         !string.IsNullOrWhiteSpace(rhinoKeyName) &&
                         TryExtractUserKey(r, rhinoKeyName, keySource, isRhinoSide: true, out var rUserKey, out _) &&
                         !string.IsNullOrEmpty(rUserKey) &&
                         unsupByUserKey.TryGetValue(rUserKey!, out var uKeyMatches) &&
                         uKeyMatches.Count > 0)
                {
                    matchedUnsup = uKeyMatches[0];
                }

                if (matchedUnsup != null)
                {
                    matchedUnsupRefs.Add(matchedUnsup);
                    CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                        GetEffectiveLayers(r),
                        !string.IsNullOrEmpty(matchedUnsup.CadLayer) ? new[] { matchedUnsup.CadLayer } : Array.Empty<string>(),
                        ownership,
                        out var uOwner,
                        out var uHasConflict,
                        out var uConflOwners);
                    if (string.Equals(uOwner, "ignored", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.IgnoredCount++;
                        continue;
                    }

                    if (uHasConflict)
                    {
                        summary.OwnershipConflictCount++;
                        findings.Add(new CadDiffFinding
                        {
                            Kind = "ownership_conflict",
                            Authority = "conflict",
                            Key = r.OriginRhinoId ?? r.EntityKey ?? r.ItemId,
                            Owner = "conflict",
                            RhinoObjectId = r.ItemId,
                            RhinoLayer = r.Layer,
                            CadEntityKey = matchedUnsup.EntityKey,
                            CadLayer = matchedUnsup.CadLayer,
                            ConflictingOwners = uConflOwners,
                            Reasons = new[] { $"Rhino layer '{r.Layer}' conflicts with CAD layer '{matchedUnsup.CadLayer}'." },
                        });
                        continue;
                    }

                    summary.MeasurementUnavailableCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "measurement_unavailable",
                        Authority = MapOwnerToAuthority(uOwner),
                        Key = r.OriginRhinoId ?? r.EntityKey ?? r.ItemId,
                        Owner = uOwner,
                        RhinoObjectId = r.ItemId,
                        RhinoLayer = r.Layer,
                        RhinoType = r.CanonicalType,
                        CadEntityKey = matchedUnsup.EntityKey,
                        CadLayer = matchedUnsup.CadLayer,
                        Reasons = new[] { $"cad_entity_translation_unsupported:{matchedUnsup.Reason}" },
                    });
                    continue;
                }

                CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                    GetEffectiveLayers(r),
                    Array.Empty<string?>(),
                    ownership,
                    out var owner,
                    out var hasConflict,
                    out var conflictingOwners);
                if (string.Equals(owner, "ignored", StringComparison.OrdinalIgnoreCase))
                {
                    summary.IgnoredCount++;
                    continue;
                }

                if (hasConflict)
                {
                    summary.OwnershipConflictCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "ownership_conflict",
                        Authority = "conflict",
                        Key = r.OriginRhinoId ?? r.EntityKey ?? r.ItemId,
                        Owner = "conflict",
                        RhinoObjectId = r.ItemId,
                        RhinoLayer = r.Layer,
                        ConflictingOwners = conflictingOwners,
                        Reasons = new[] { $"Rhino item spans layers with conflicting owners ({string.Join(", ", conflictingOwners ?? Array.Empty<string>())})." },
                    });
                    continue;
                }

                var isMasterWithoutCad = string.IsNullOrEmpty(r.RootSource) && string.IsNullOrEmpty(r.EntityKey);
                if (CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                    scene.ScopeComplete,
                    scene.IncompleteScopes,
                    r.RootSource,
                    r.EntityKey,
                    isMasterWithoutCad,
                    isGroupWithIncompleteMember: false))
                {
                    summary.UnverifiedIncompleteScopeCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "unverified_due_to_incomplete_scope",
                        Authority = "unknown",
                        Key = r.OriginRhinoId ?? r.EntityKey ?? r.ItemId,
                        Owner = owner,
                        RhinoObjectId = r.ItemId,
                        RhinoLayer = r.Layer,
                        RhinoType = r.CanonicalType,
                        RhinoArea = r.Area,
                        RhinoAreaStatus = r.AreaStatus,
                        Reasons = new[] { "CAD traversal reported incompleteScopes; entity existence cannot be falsified safely." },
                    });
                    continue;
                }

                summary.MissingInDwgCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "missing_in_dwg",
                    Authority = MapOwnerToAuthority(owner),
                    Key = r.OriginRhinoId ?? r.EntityKey ?? r.ItemId,
                    Owner = owner,
                    RhinoObjectId = r.ItemId,
                    RhinoLayer = r.Layer,
                    RhinoType = r.CanonicalType,
                    RhinoArea = r.Area,
                    RhinoAreaStatus = r.AreaStatus,
                    RhinoText = r.Text,
                });
            }

            foreach (var c in cadItems)
            {
                if (usedCad.Contains(c))
                {
                    continue;
                }

                CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                    Array.Empty<string?>(),
                    GetEffectiveLayers(c),
                    ownership,
                    out var owner,
                    out var hasConflict,
                    out var conflictingOwners);
                if (string.Equals(owner, "ignored", StringComparison.OrdinalIgnoreCase))
                {
                    summary.IgnoredCount++;
                    continue;
                }

                if (hasConflict)
                {
                    summary.OwnershipConflictCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "ownership_conflict",
                        Authority = "conflict",
                        Key = c.OriginRhinoId ?? c.EntityKey ?? c.ItemId,
                        Owner = "conflict",
                        CadEntityKey = c.EntityKey,
                        CadLayer = c.Layer,
                        ConflictingOwners = conflictingOwners,
                        Reasons = new[] { $"CAD item spans layers with conflicting owners ({string.Join(", ", conflictingOwners ?? Array.Empty<string>())})." },
                    });
                    continue;
                }

                summary.MissingInRhinoCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "missing_in_rhino",
                    Authority = MapOwnerToAuthority(owner),
                    Key = c.OriginRhinoId ?? c.EntityKey ?? c.ItemId,
                    Owner = owner,
                    CadEntityKey = c.EntityKey,
                    CadLayer = c.Layer,
                    CadType = c.CanonicalType,
                    CadArea = c.Area,
                    CadAreaStatus = c.AreaStatus,
                    CadText = c.Text,
                });
            }

            foreach (var u in scene.UnsupportedEntityRefs)
            {
                if (matchedUnsupRefs.Contains(u))
                {
                    continue;
                }

                CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                    Array.Empty<string?>(),
                    !string.IsNullOrEmpty(u.CadLayer) ? new[] { u.CadLayer } : Array.Empty<string>(),
                    ownership,
                    out var uOwner,
                    out var uHasConflict,
                    out var uConflOwners);
                if (string.Equals(uOwner, "ignored", StringComparison.OrdinalIgnoreCase))
                {
                    summary.IgnoredCount++;
                    continue;
                }

                if (uHasConflict)
                {
                    summary.OwnershipConflictCount++;
                    findings.Add(new CadDiffFinding
                    {
                        Kind = "ownership_conflict",
                        Authority = "conflict",
                        Key = u.RookRhinoId ?? u.EntityKey,
                        Owner = "conflict",
                        CadEntityKey = u.EntityKey,
                        CadLayer = u.CadLayer,
                        ConflictingOwners = uConflOwners,
                        Reasons = new[] { $"CAD unsupported entity layer '{u.CadLayer}' has conflicting ownership." },
                    });
                    continue;
                }

                summary.MeasurementUnavailableCount++;
                findings.Add(new CadDiffFinding
                {
                    Kind = "measurement_unavailable",
                    Authority = MapOwnerToAuthority(uOwner),
                    Key = u.RookRhinoId ?? u.EntityKey,
                    Owner = uOwner,
                    CadEntityKey = u.EntityKey,
                    CadLayer = u.CadLayer,
                    Reasons = new[] { $"cad_entity_translation_unsupported:{u.Reason}" },
                });
            }
        }

        private static CadDiffFinding BuildDuplicateFinding(
            string authority,
            string key,
            IReadOnlyList<DiffSideItem>? rList,
            IReadOnlyList<DiffSideItem>? cList)
        {
            var rCount = rList?.Count ?? 0;
            var cCount = cList?.Count ?? 0;
            return new CadDiffFinding
            {
                Kind = "duplicate_key",
                Authority = authority,
                Key = key,
                RhinoColliders = rList?.Take(MaxCollidersPerFinding).Select(i => i.ItemId).ToList(),
                CadColliders = cList?.Take(MaxCollidersPerFinding).Select(i => i.ItemId).ToList(),
                ColliderTotalCount = rCount + cCount,
                CollidersTruncated = rCount > MaxCollidersPerFinding || cCount > MaxCollidersPerFinding,
                Reasons = new[] { $"Duplicate entities sharing key '{key}' (rhino={rCount}, cad={cCount})." },
            };
        }

        private static string MapOwnerToAuthority(string? owner) =>
            (owner ?? "shared").ToLowerInvariant() switch
            {
                "rhino_owned" => "rhino_authoritative",
                "dwg_owned" => "dwg_authoritative",
                "ignored" => "ignored",
                "conflict" => "conflict",
                _ => "shared",
            };
    }
}
