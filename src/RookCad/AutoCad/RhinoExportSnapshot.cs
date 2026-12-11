using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using Rook.Cad;
using AcadGeom = Autodesk.AutoCAD.Geometry;

namespace RookCad.AutoCad
{
    internal sealed class RhinoLayerSnapshot
    {
        public Guid Id { get; init; }

        public Guid ParentLayerId { get; init; }

        public string Name { get; init; } = string.Empty;

        public string FullPath { get; init; } = string.Empty;

        public string RootName { get; init; } = string.Empty;

        public System.Drawing.Color Color { get; init; }

        public double PlotWeight { get; init; }

        public string? LinetypeName { get; init; }

        public bool EffectiveVisible { get; init; } = true;

        public bool EffectiveLocked { get; init; }
    }

    internal sealed class RhinoObjectSnapshot
    {
        public Guid ObjectId { get; init; }

        public int OrderIndex { get; init; }

        public string ObjectType { get; init; } = string.Empty;

        public string RhinoLayerFullPath { get; init; } = string.Empty;

        public string ParentRootLayerName { get; init; } = string.Empty;

        public System.Drawing.Color EffectiveColor { get; init; }

        public string? ObjectLinetype { get; init; }

        public IReadOnlyList<KeyValuePair<string, string>> UserStrings { get; init; } =
            Array.Empty<KeyValuePair<string, string>>();

        public GeometryBase? ClonedGeometry { get; init; }

        public Guid? InstanceDefinitionId { get; init; }

        public Transform InstanceXform { get; init; }
    }

    internal sealed class RhinoBlockDefSnapshot
    {
        public Guid Id { get; init; }

        public string Name { get; init; } = string.Empty;

        public IReadOnlyList<RhinoObjectSnapshot> Members { get; init; } = Array.Empty<RhinoObjectSnapshot>();
    }

    internal sealed class RhinoExportSnapshot
    {
        public uint DocumentSerialNumber { get; init; }

        public UnitSystem ModelUnitSystem { get; init; }

        public double? MetersPerCustomUnit { get; init; }

        public IReadOnlyDictionary<string, RhinoLayerSnapshot> LayersByFullPath { get; init; } =
            new Dictionary<string, RhinoLayerSnapshot>(StringComparer.Ordinal);

        public IReadOnlyList<RhinoObjectSnapshot> TopLevelObjects { get; init; } =
            Array.Empty<RhinoObjectSnapshot>();

        public IReadOnlyDictionary<Guid, RhinoBlockDefSnapshot> BlockDefinitions { get; init; } =
            new Dictionary<Guid, RhinoBlockDefSnapshot>();

        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    }

    internal readonly struct SplineBuildSpec
    {
        public int Degree { get; init; }

        public bool Rational { get; init; }

        public bool Closed { get; init; }

        public bool Periodic { get; init; }

        public IReadOnlyList<AcadGeom.Point3d> ControlPoints { get; init; }

        public IReadOnlyList<double> Knots { get; init; }

        public IReadOnlyList<double> Weights { get; init; }
    }

    internal readonly struct ArcOcsSpec
    {
        public AcadGeom.Point3d WcsCenter { get; init; }

        public AcadGeom.Vector3d UnitNormal { get; init; }

        public double Radius { get; init; }

        public double StartAngle { get; init; }

        public double EndAngle { get; init; }
    }

    internal readonly struct LwPolylineVertexSpec
    {
        public double X { get; init; }

        public double Y { get; init; }

        public double Bulge { get; init; }
    }

    internal readonly struct LwPolylineSpec
    {
        public AcadGeom.Vector3d UnitNormal { get; init; }

        public double Elevation { get; init; }

        public bool Closed { get; init; }

        public IReadOnlyList<LwPolylineVertexSpec> Vertices { get; init; }
    }

    internal readonly struct EllipseBuildSpec
    {
        public AcadGeom.Point3d WcsCenter { get; init; }

        public AcadGeom.Vector3d UnitNormal { get; init; }

        public AcadGeom.Vector3d MajorAxis { get; init; }

        public double RadiusRatio { get; init; }

        public bool IsTrimmed { get; init; }

        public double StartParam { get; init; }

        public double EndParam { get; init; }
    }

    internal static class AutoCadSlice4aHelpers
    {
        public const int MaxExportFilesPerCall = 200;
        public const int MaxSnapshotObjects = 50_000;
        public const int MaxXDataAsciiItemBytes = 255;
        public const int MaxEntityXDataTotalBytes = 16_383;
        public const double CoplanarTolerance = 1e-6;

        public static bool TryCaptureRhinoSnapshot(
            CadWriteDwgRequest request,
            out RhinoExportSnapshot? snapshot,
            out CadApiResponse? error)
        {
            snapshot = null;
            error = null;

            RhinoDoc? doc;
            if (request.DocumentSerialNumber.HasValue)
            {
                doc = RhinoDoc.FromRuntimeSerialNumber(request.DocumentSerialNumber.Value);
                if (doc == null)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.NoActiveRhinoDocument,
                        $"Requested Rhino document serial {request.DocumentSerialNumber.Value} is not open.",
                        409,
                        retryable: true,
                        outcome: "not_started");
                    return false;
                }
            }
            else
            {
                doc = RhinoDoc.ActiveDoc;
                if (doc == null)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.NoActiveRhinoDocument,
                        "No active Rhino document is currently open.",
                        409,
                        retryable: true,
                        outcome: "not_started");
                    return false;
                }
            }

            double? metersPerCustomUnit = null;
            if (doc.ModelUnitSystem == UnitSystem.CustomUnits)
            {
                doc.GetCustomUnitSystem(true, out _, out var mPerCustom);
                if (double.IsNaN(mPerCustom) || double.IsInfinity(mPerCustom) || mPerCustom <= 0.0)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        "Rhino document uses CustomUnits with an invalid custom unit scale.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                metersPerCustomUnit = mPerCustom;
            }

            var layersById = new Dictionary<Guid, Layer>();
            foreach (var lyr in doc.Layers)
            {
                if (lyr != null && !lyr.IsDeleted)
                {
                    layersById[lyr.Id] = lyr;
                }
            }

            var layerSnaps = new Dictionary<string, RhinoLayerSnapshot>(StringComparer.Ordinal);
            var layerSnapsByIndex = new Dictionary<int, RhinoLayerSnapshot>();
            var linetypes = doc.Linetypes;

            foreach (var lyr in doc.Layers)
            {
                if (lyr == null || lyr.IsDeleted || string.IsNullOrWhiteSpace(lyr.FullPath))
                {
                    continue;
                }

                ResolveEffectiveLayerFlags(lyr, layersById, out var effVisible, out var effLocked);
                var ltName = ResolveRhinoLinetypeName(linetypes, lyr.LinetypeIndex);
                var fullPath = lyr.FullPath;
                var sepIdx = fullPath.IndexOf("::", StringComparison.Ordinal);
                var rootName = sepIdx >= 0 ? fullPath.Substring(0, sepIdx) : fullPath;

                var snap = new RhinoLayerSnapshot
                {
                    Id = lyr.Id,
                    ParentLayerId = lyr.ParentLayerId,
                    Name = lyr.Name ?? string.Empty,
                    FullPath = fullPath,
                    RootName = rootName,
                    Color = lyr.Color,
                    PlotWeight = lyr.PlotWeight,
                    LinetypeName = ltName,
                    EffectiveVisible = effVisible,
                    EffectiveLocked = effLocked,
                };
                layerSnaps[fullPath] = snap;
                layerSnapsByIndex[lyr.Index] = snap;
            }

            var requestedParents = request.ParentLayers;
            var requestedLayers = request.Layers;

            if (requestedParents != null)
            {
                foreach (var p in requestedParents)
                {
                    if (!layerSnaps.Keys.Any(k => string.Equals(k, p, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.LayerNotFound,
                            $"Requested Rhino parentLayer '{p}' was not found in document serial {doc.RuntimeSerialNumber}.",
                            404,
                            retryable: false,
                            outcome: "not_started");
                        return false;
                    }
                }

                // Reject overlapping ancestor/descendant parentLayers.
                for (var i = 0; i < requestedParents.Count; i++)
                {
                    for (var j = i + 1; j < requestedParents.Count; j++)
                    {
                        if (IsAncestorOrDescendantLayerPath(requestedParents[i], requestedParents[j]))
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Overlapping parentLayers '{requestedParents[i]}' and '{requestedParents[j]}' would assign objects to multiple files.",
                                400,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }
                    }
                }
            }

            if (requestedLayers != null)
            {
                foreach (var l in requestedLayers)
                {
                    if (!layerSnaps.Keys.Any(k => string.Equals(k, l, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.LayerNotFound,
                            $"Requested Rhino layer '{l}' was not found in document serial {doc.RuntimeSerialNumber}.",
                            404,
                            retryable: false,
                            outcome: "not_started");
                        return false;
                    }
                }
            }

            var requestedIdSet = request.ObjectIds != null
                ? new HashSet<Guid>(request.ObjectIds.Select(Guid.Parse))
                : null;
            var matchedIds = new HashSet<Guid>();
            var warnings = new List<string>();

            var settings = new ObjectEnumeratorSettings
            {
                NormalObjects = true,
                LockedObjects = request.IncludeLocked,
                HiddenObjects = request.IncludeHidden,
                IdefObjects = false,
                DeletedObjects = false,
                ReferenceObjects = false,
                IncludeLights = true,
            };

            var topObjects = new List<RhinoObjectSnapshot>();
            var blockDefs = new Dictionary<Guid, RhinoBlockDefSnapshot>();
            var orderIndex = 0;

            foreach (var obj in doc.Objects.GetObjectList(settings))
            {
                if (obj == null || obj.IsDeleted || obj.IsReference)
                {
                    continue;
                }

                if (obj.Attributes.Space != ActiveSpace.ModelSpace)
                {
                    continue;
                }

                if (!layerSnapsByIndex.TryGetValue(obj.Attributes.LayerIndex, out var layerSnap))
                {
                    continue;
                }

                if (!request.IncludeHidden && (!obj.Visible || !layerSnap.EffectiveVisible))
                {
                    continue;
                }

                if (!request.IncludeLocked && (obj.IsLocked || layerSnap.EffectiveLocked))
                {
                    continue;
                }

                if (requestedIdSet != null && !requestedIdSet.Contains(obj.Id))
                {
                    continue;
                }

                if (!MatchesLayerFilters(layerSnap, requestedLayers, requestedParents, request.IncludeSublayers, out var matchedParentRoot))
                {
                    continue;
                }

                if (requestedIdSet != null)
                {
                    matchedIds.Add(obj.Id);
                }

                orderIndex++;
                if (orderIndex > MaxSnapshotObjects)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Rhino export selection exceeds maximum snapshot object limit ({MaxSnapshotObjects}). Narrow layers/objectIds.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                var snapObj = CaptureSingleObject(doc, obj, orderIndex, layerSnap, matchedParentRoot);
                topObjects.Add(snapObj);

                if (snapObj.InstanceDefinitionId.HasValue)
                {
                    CaptureInstanceDefinitionRecursive(
                        doc,
                        snapObj.InstanceDefinitionId.Value,
                        layerSnapsByIndex,
                        blockDefs,
                        0);
                }
            }

            if (requestedIdSet != null)
            {
                foreach (var reqId in requestedIdSet)
                {
                    if (!matchedIds.Contains(reqId))
                    {
                        var foundObj = doc.Objects.FindId(reqId);
                        if (foundObj == null || foundObj.IsDeleted)
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.EntityNotFound,
                                $"Requested Rhino objectId '{reqId:D}' was not found in document serial {doc.RuntimeSerialNumber}.",
                                404,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }

                        warnings.Add($"Requested Rhino objectId '{reqId:D}' exists in the document but was excluded by space/visibility/lock/layer filters.");
                    }
                }
            }

            snapshot = new RhinoExportSnapshot
            {
                DocumentSerialNumber = doc.RuntimeSerialNumber,
                ModelUnitSystem = doc.ModelUnitSystem,
                MetersPerCustomUnit = metersPerCustomUnit,
                LayersByFullPath = layerSnaps,
                TopLevelObjects = topObjects,
                BlockDefinitions = blockDefs,
                Warnings = warnings,
            };
            return true;
        }

        private static RhinoObjectSnapshot CaptureSingleObject(
            RhinoDoc doc,
            RhinoObject obj,
            int orderIndex,
            RhinoLayerSnapshot layerSnap,
            string matchedParentRoot)
        {
            var userStrings = new List<KeyValuePair<string, string>>();
            var rawStrings = obj.Attributes.GetUserStrings();
            if (rawStrings != null)
            {
                foreach (var key in rawStrings.AllKeys)
                {
                    if (!string.IsNullOrEmpty(key))
                    {
                        userStrings.Add(new KeyValuePair<string, string>(key, rawStrings[key] ?? string.Empty));
                    }
                }
            }

            Guid? idefId = null;
            var xform = Transform.Identity;
            GeometryBase? geom = null;
            if (obj is InstanceObject inst)
            {
                idefId = inst.InstanceDefinition?.Id;
                xform = inst.InstanceXform;
            }
            else if (obj.Geometry != null)
            {
                geom = obj.Geometry.Duplicate();
            }

            return new RhinoObjectSnapshot
            {
                ObjectId = obj.Id,
                OrderIndex = orderIndex,
                ObjectType = obj.ObjectType.ToString(),
                RhinoLayerFullPath = layerSnap.FullPath,
                ParentRootLayerName = matchedParentRoot,
                EffectiveColor = obj.Attributes.DrawColor(doc),
                ObjectLinetype = obj.Attributes.LinetypeSource == ObjectLinetypeSource.LinetypeFromObject
                    ? ResolveRhinoLinetypeName(doc.Linetypes, obj.Attributes.LinetypeIndex)
                    : null,
                UserStrings = userStrings,
                ClonedGeometry = geom,
                InstanceDefinitionId = idefId,
                InstanceXform = xform,
            };
        }

        private static void CaptureInstanceDefinitionRecursive(
            RhinoDoc doc,
            Guid idefId,
            IReadOnlyDictionary<int, RhinoLayerSnapshot> layerSnapsByIndex,
            Dictionary<Guid, RhinoBlockDefSnapshot> blockDefs,
            int depth)
        {
            if (blockDefs.ContainsKey(idefId) || depth > 20)
            {
                return;
            }

            var idef = doc.InstanceDefinitions.FindId(idefId);
            if (idef == null || idef.IsDeleted)
            {
                return;
            }

            var members = new List<RhinoObjectSnapshot>();
            var childIdefs = new List<Guid>();
            var objs = idef.GetObjects();
            if (objs != null)
            {
                var idx = 0;
                foreach (var child in objs)
                {
                    if (child == null || child.IsDeleted)
                    {
                        continue;
                    }

                    layerSnapsByIndex.TryGetValue(child.Attributes.LayerIndex, out var childLayer);
                    var fallbackLayer = childLayer ?? new RhinoLayerSnapshot
                    {
                        FullPath = "Default",
                        RootName = "Default",
                        Name = "Default",
                    };
                    idx++;
                    var snap = CaptureSingleObject(doc, child, idx, fallbackLayer, fallbackLayer.RootName);
                    members.Add(snap);
                    if (snap.InstanceDefinitionId.HasValue)
                    {
                        childIdefs.Add(snap.InstanceDefinitionId.Value);
                    }
                }
            }

            blockDefs[idefId] = new RhinoBlockDefSnapshot
            {
                Id = idef.Id,
                Name = idef.Name ?? $"Block_{idef.Id:N}".Substring(0, 14),
                Members = members,
            };

            foreach (var childId in childIdefs)
            {
                CaptureInstanceDefinitionRecursive(doc, childId, layerSnapsByIndex, blockDefs, depth + 1);
            }
        }

        private static void ResolveEffectiveLayerFlags(
            Layer layer,
            IReadOnlyDictionary<Guid, Layer> layersById,
            out bool visible,
            out bool locked)
        {
            visible = layer.IsVisible;
            locked = layer.IsLocked;
            var currentParent = layer.ParentLayerId;
            var safety = 0;
            while (currentParent != Guid.Empty && safety++ < 64 && layersById.TryGetValue(currentParent, out var parent))
            {
                visible &= parent.IsVisible;
                locked |= parent.IsLocked;
                currentParent = parent.ParentLayerId;
            }
        }

        private static string? ResolveRhinoLinetypeName(
            Rhino.DocObjects.Tables.LinetypeTable linetypes,
            int index)
        {
            if (linetypes == null || index < 0 || index >= linetypes.Count)
            {
                return null;
            }

            return linetypes[index]?.Name;
        }

        internal static bool IsAncestorOrDescendantLayerPath(string a, string b)
        {
            var na = a.Trim();
            var nb = b.Trim();
            return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase) ||
                   na.StartsWith(nb + "::", StringComparison.OrdinalIgnoreCase) ||
                   nb.StartsWith(na + "::", StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesLayerFilters(
            RhinoLayerSnapshot layer,
            IReadOnlyList<string>? requestedLayers,
            IReadOnlyList<string>? requestedParents,
            bool includeSublayers,
            out string matchedParentRoot)
        {
            matchedParentRoot = layer.RootName;
            if (requestedParents != null)
            {
                foreach (var p in requestedParents)
                {
                    if (string.Equals(layer.FullPath, p, StringComparison.OrdinalIgnoreCase) ||
                        (includeSublayers && layer.FullPath.StartsWith(p + "::", StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedParentRoot = p;
                        return true;
                    }
                }

                return false;
            }

            if (requestedLayers != null)
            {
                foreach (var l in requestedLayers)
                {
                    if (string.Equals(layer.FullPath, l, StringComparison.OrdinalIgnoreCase) ||
                        (includeSublayers && layer.FullPath.StartsWith(l + "::", StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }

                return false;
            }

            return true;
        }

        // --- Unit System & Length Scaling ---

        public static bool TryResolveUnitsAndScale(
            UnitSystem sourceUnits,
            double? metersPerCustomUnit,
            string? targetUnitsTag,
            out UnitsValue acadInsunits,
            out MeasurementValue measurement,
            out double lengthScale,
            out string effectiveTargetUnitsLabel,
            out CadApiResponse? error)
        {
            acadInsunits = UnitsValue.Undefined;
            measurement = MeasurementValue.Metric;
            lengthScale = 1.0;
            effectiveTargetUnitsLabel = string.Empty;
            error = null;

            if (sourceUnits == UnitSystem.None || sourceUnits == UnitSystem.Unset)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "Unitless Rhino documents (UnitSystem.None) cannot be exported to DWG; set ModelUnitSystem on the Rhino document first.",
                    400,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            if (string.IsNullOrWhiteSpace(targetUnitsTag))
            {
                if (!TryMapRhinoUnitDirectToAutoCad(sourceUnits, out acadInsunits, out measurement, out effectiveTargetUnitsLabel))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Rhino unit system '{sourceUnits}' has no direct AutoCAD Insunits equivalent; pass explicit 'targetUnits' (millimeters, centimeters, meters, inches, or feet).",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                lengthScale = 1.0;
                return true;
            }

            var normalizedTarget = targetUnitsTag!.Trim().ToLowerInvariant();
            UnitSystem targetRhinoUnit;
            switch (normalizedTarget)
            {
                case "millimeters":
                    acadInsunits = UnitsValue.Millimeters;
                    measurement = MeasurementValue.Metric;
                    targetRhinoUnit = UnitSystem.Millimeters;
                    break;
                case "centimeters":
                    acadInsunits = UnitsValue.Centimeters;
                    measurement = MeasurementValue.Metric;
                    targetRhinoUnit = UnitSystem.Centimeters;
                    break;
                case "meters":
                    acadInsunits = UnitsValue.Meters;
                    measurement = MeasurementValue.Metric;
                    targetRhinoUnit = UnitSystem.Meters;
                    break;
                case "inches":
                    acadInsunits = UnitsValue.Inches;
                    measurement = MeasurementValue.English;
                    targetRhinoUnit = UnitSystem.Inches;
                    break;
                case "feet":
                    acadInsunits = UnitsValue.Feet;
                    measurement = MeasurementValue.English;
                    targetRhinoUnit = UnitSystem.Feet;
                    break;
                default:
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Unsupported targetUnits '{targetUnitsTag}'.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
            }

            effectiveTargetUnitsLabel = normalizedTarget;
            if (sourceUnits == UnitSystem.CustomUnits)
            {
                if (!metersPerCustomUnit.HasValue || metersPerCustomUnit.Value <= 0.0)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        "CustomUnits requires a positive custom meters-per-unit scale.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                var metersToTarget = RhinoMath.UnitScale(UnitSystem.Meters, targetRhinoUnit);
                lengthScale = metersPerCustomUnit.Value * metersToTarget;
                return true;
            }

            lengthScale = RhinoMath.UnitScale(sourceUnits, targetRhinoUnit);
            return true;
        }

        public static bool TryMapRhinoUnitDirectToAutoCad(
            UnitSystem sourceUnits,
            out UnitsValue insunits,
            out MeasurementValue measurement,
            out string label)
        {
            measurement = MeasurementValue.Metric;
            switch (sourceUnits)
            {
                case UnitSystem.Millimeters: insunits = UnitsValue.Millimeters; label = "millimeters"; return true;
                case UnitSystem.Centimeters: insunits = UnitsValue.Centimeters; label = "centimeters"; return true;
                case UnitSystem.Meters: insunits = UnitsValue.Meters; label = "meters"; return true;
                case UnitSystem.Kilometers: insunits = UnitsValue.Kilometers; label = "kilometers"; return true;
                case UnitSystem.Microns: insunits = UnitsValue.Microns; label = "microns"; return true;
                case UnitSystem.Decimeters: insunits = UnitsValue.Decimeters; label = "decimeters"; return true;
                case UnitSystem.Dekameters: insunits = UnitsValue.Dekameters; label = "dekameters"; return true;
                case UnitSystem.Hectometers: insunits = UnitsValue.Hectometers; label = "hectometers"; return true;
                case UnitSystem.Gigameters: insunits = UnitsValue.Gigameters; label = "gigameters"; return true;
                case UnitSystem.Nanometers: insunits = UnitsValue.Nanometers; label = "nanometers"; return true;
                case UnitSystem.Angstroms: insunits = UnitsValue.Angstroms; label = "angstroms"; return true;
                case UnitSystem.AstronomicalUnits: insunits = UnitsValue.Astronomical; label = "astronomical"; return true;
                case UnitSystem.LightYears: insunits = UnitsValue.LightYears; label = "light_years"; return true;
                case UnitSystem.Parsecs: insunits = UnitsValue.Parsecs; label = "parsecs"; return true;
                case UnitSystem.Inches: insunits = UnitsValue.Inches; measurement = MeasurementValue.English; label = "inches"; return true;
                case UnitSystem.Feet: insunits = UnitsValue.Feet; measurement = MeasurementValue.English; label = "feet"; return true;
                case UnitSystem.Yards: insunits = UnitsValue.Yards; measurement = MeasurementValue.English; label = "yards"; return true;
                case UnitSystem.Miles: insunits = UnitsValue.Miles; measurement = MeasurementValue.English; label = "miles"; return true;
                case UnitSystem.Microinches: insunits = UnitsValue.MicroInches; measurement = MeasurementValue.English; label = "microinches"; return true;
                case UnitSystem.Mils: insunits = UnitsValue.Mils; measurement = MeasurementValue.English; label = "mils"; return true;
                default:
                    insunits = UnitsValue.Undefined;
                    label = string.Empty;
                    return false;
            }
        }

        public static double GetMmToDrawingUnitFactor(UnitsValue insunits, MeasurementValue measurement)
        {
            return insunits switch
            {
                UnitsValue.Millimeters => 1.0,
                UnitsValue.Centimeters => 0.1,
                UnitsValue.Decimeters => 0.01,
                UnitsValue.Meters => 0.001,
                UnitsValue.Kilometers => 1e-6,
                UnitsValue.Microns => 1000.0,
                UnitsValue.Nanometers => 1_000_000.0,
                UnitsValue.Angstroms => 10_000_000.0,
                UnitsValue.Dekameters => 0.0001,
                UnitsValue.Hectometers => 0.00001,
                UnitsValue.Gigameters => 1e-12,
                UnitsValue.Inches => 1.0 / 25.4,
                UnitsValue.Feet => 1.0 / 304.8,
                UnitsValue.Yards => 1.0 / 914.4,
                UnitsValue.Miles => 1.0 / 1_609_344.0,
                UnitsValue.MicroInches => 1_000_000.0 / 25.4,
                UnitsValue.Mils => 1_000.0 / 25.4,
                _ => measurement == MeasurementValue.English ? 1.0 / 25.4 : 1.0,
            };
        }

        // --- Layer Name Policy, PlotWeight & Overrides ---

        public static string ComputeTargetLayerName(
            string rhinoFullPath,
            string? parentRoot,
            string policy)
        {
            var raw = rhinoFullPath ?? string.Empty;
            string mapped;
            switch (policy)
            {
                case "leaf":
                {
                    var lastIdx = raw.LastIndexOf("::", StringComparison.Ordinal);
                    mapped = lastIdx >= 0 ? raw.Substring(lastIdx + 2) : raw;
                    break;
                }
                case "strip_parent_root":
                {
                    if (!string.IsNullOrEmpty(parentRoot) &&
                        raw.StartsWith(parentRoot + "::", StringComparison.OrdinalIgnoreCase))
                    {
                        mapped = raw.Substring(parentRoot!.Length + 2).Replace("::", "-");
                    }
                    else if (!string.IsNullOrEmpty(parentRoot) &&
                             string.Equals(raw, parentRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        mapped = parentRoot!.Replace("::", "-");
                    }
                    else
                    {
                        var firstIdx = raw.IndexOf("::", StringComparison.Ordinal);
                        mapped = firstIdx >= 0
                            ? raw.Substring(firstIdx + 2).Replace("::", "-")
                            : raw;
                    }
                    break;
                }
                default: // flatten_dash
                    mapped = raw.Replace("::", "-");
                    break;
            }

            return SanitizeAutoCadSymbolName(mapped, fallback: "0");
        }

        public static string SanitizeAutoCadSymbolName(string raw, string fallback = "Symbol")
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return fallback;
            }

            var invalid = new HashSet<char> { '<', '>', '/', '\\', '"', ':', ';', '?', '*', '|', ',', '=', '`' };
            var sb = new StringBuilder(raw.Length);
            foreach (var c in raw.Trim())
            {
                sb.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
            }

            var result = sb.ToString().Trim();
            return string.IsNullOrEmpty(result) ? fallback : result;
        }

        public static CadWriteLayerOverride? ResolveLayerOverrideWithPrecedence(
            string targetCadLayerName,
            string rhinoFullPath,
            IReadOnlyDictionary<string, CadWriteLayerOverride>? overrides)
        {
            if (overrides == null || overrides.Count == 0)
            {
                return null;
            }

            if (overrides.TryGetValue(targetCadLayerName, out var exactTarget))
            {
                return exactTarget;
            }

            foreach (var kv in overrides)
            {
                if (string.Equals(kv.Key, targetCadLayerName, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }

            if (overrides.TryGetValue(rhinoFullPath, out var exactFullPath))
            {
                return exactFullPath;
            }

            foreach (var kv in overrides)
            {
                if (string.Equals(kv.Key, rhinoFullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return kv.Value;
                }
            }

            return null;
        }

        public static bool AreLayerOverridesEquivalent(CadWriteLayerOverride? a, CadWriteLayerOverride? b)
        {
            if (a == null && b == null) return true;
            if (a == null || b == null) return false;
            var rgbEqual = (a.ColorRgb == null && b.ColorRgb == null) ||
                           (a.ColorRgb != null && b.ColorRgb != null && a.ColorRgb.SequenceEqual(b.ColorRgb));
            return a.ColorAci == b.ColorAci &&
                   rgbEqual &&
                   Nullable.Equals(a.LineweightMm, b.LineweightMm) &&
                   a.TransparencyPercent == b.TransparencyPercent &&
                   string.Equals(a.Linetype, b.Linetype, StringComparison.OrdinalIgnoreCase) &&
                   a.IsPlottable == b.IsPlottable;
        }

        public static void MapRhinoPlotWeightSentinel(
            double plotWeightMm,
            out LineWeight lineWeight,
            out bool isPlottable)
        {
            if (plotWeightMm < 0.0)
            {
                lineWeight = LineWeight.ByLineWeightDefault;
                isPlottable = false;
                return;
            }

            if (Math.Abs(plotWeightMm) < 1e-9)
            {
                lineWeight = LineWeight.ByLineWeightDefault;
                isPlottable = true;
                return;
            }

            lineWeight = SnapMmToAutoCadLineWeight(plotWeightMm);
            isPlottable = true;
        }

        public static LineWeight SnapMmToAutoCadLineWeight(double mm)
        {
            var table = new (double Mm, LineWeight Lw)[]
            {
                (0.00, LineWeight.LineWeight000), (0.05, LineWeight.LineWeight005),
                (0.09, LineWeight.LineWeight009), (0.13, LineWeight.LineWeight013),
                (0.15, LineWeight.LineWeight015), (0.18, LineWeight.LineWeight018),
                (0.20, LineWeight.LineWeight020), (0.25, LineWeight.LineWeight025),
                (0.30, LineWeight.LineWeight030), (0.35, LineWeight.LineWeight035),
                (0.40, LineWeight.LineWeight040), (0.50, LineWeight.LineWeight050),
                (0.53, LineWeight.LineWeight053), (0.60, LineWeight.LineWeight060),
                (0.70, LineWeight.LineWeight070), (0.80, LineWeight.LineWeight080),
                (0.90, LineWeight.LineWeight090), (1.00, LineWeight.LineWeight100),
                (1.06, LineWeight.LineWeight106), (1.20, LineWeight.LineWeight120),
                (1.40, LineWeight.LineWeight140), (1.58, LineWeight.LineWeight158),
                (2.00, LineWeight.LineWeight200), (2.11, LineWeight.LineWeight211),
            };

            var best = LineWeight.LineWeight025;
            var bestDist = double.MaxValue;
            foreach (var entry in table)
            {
                var d = Math.Abs(entry.Mm - mm);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = entry.Lw;
                }
            }

            return best;
        }

        public static byte ComputeAutoCadTransparencyAlpha(int transparencyPercent)
        {
            var clamped = Math.Clamp(transparencyPercent, 0, 90);
            return (byte)Math.Round(255.0 * (100 - clamped) / 100.0);
        }

        public static bool TryRenderOutputDwgFileName(
            string template,
            string parentLayer,
            string canonicalOutputDir,
            out string fullPath,
            out CadApiResponse? error)
        {
            fullPath = string.Empty;
            error = null;

            var sanitizedParent = SanitizeFileNameSegment(parentLayer);
            var rendered = template.Replace("{parentLayer}", sanitizedParent, StringComparison.Ordinal).Trim();
            if (string.IsNullOrWhiteSpace(rendered) ||
                rendered.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
                !rendered.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) ||
                rendered.TrimEnd().EndsWith(".", StringComparison.Ordinal) ||
                AutoCadFileIdentity.IsReservedDosDeviceName(rendered))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"Rendered output DWG filename '{rendered}' from template '{template}' and parentLayer '{parentLayer}' violates Windows filename/containment rules.",
                    400,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            var candidate = Path.GetFullPath(Path.Combine(canonicalOutputDir, rendered));
            var dirWithSep = canonicalOutputDir.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            if (!candidate.StartsWith(dirWithSep, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(candidate), canonicalOutputDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"Rendered path '{candidate}' escapes outputDir '{canonicalOutputDir}'.",
                    400,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            fullPath = candidate;
            return true;
        }

        private static string SanitizeFileNameSegment(string segment)
        {
            var invalid = new HashSet<char> { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
            var sb = new StringBuilder(segment.Length);
            foreach (var c in segment)
            {
                sb.Append(invalid.Contains(c) || char.IsControl(c) ? '_' : c);
            }

            var clean = sb.ToString().Trim().TrimEnd('.', ' ');
            return string.IsNullOrEmpty(clean) ? "layer" : clean;
        }

        // --- Geometry Helpers (Pure Offline Math) ---

        public static bool TryBuildSplineSpec(
            NurbsCurve nurbs,
            double lengthScale,
            out SplineBuildSpec spec,
            out string? unsupportedReason)
        {
            spec = default;
            unsupportedReason = null;

            if (nurbs == null || nurbs.Points.Count < 2 || nurbs.Degree < 1)
            {
                unsupportedReason = "invalid_or_degenerate_spline";
                return false;
            }

            var degree = nurbs.Degree;
            var rational = nurbs.IsRational;
            var n = nurbs.Points.Count;

            if (nurbs.IsPeriodic)
            {
                // AutoCAD periodic Spline expects distinct non-repeated controls (m = n - degree)
                // and m + 1 uniform periodic knots.
                var distinctCount = n - degree;
                if (distinctCount < 2)
                {
                    unsupportedReason = "periodic_spline_too_few_distinct_controls";
                    return false;
                }

                // Verify uniform periodic knot spacing across the active knot interval.
                if (nurbs.Knots.Count < n + degree - 1)
                {
                    unsupportedReason = "periodic_spline_invalid_knot_count";
                    return false;
                }

                var knotStartIdx = degree - 1;
                var periodStep = nurbs.Knots[knotStartIdx + 1] - nurbs.Knots[knotStartIdx];
                if (periodStep <= 1e-12)
                {
                    unsupportedReason = "periodic_spline_zero_knot_step";
                    return false;
                }

                for (var i = 1; i < distinctCount; i++)
                {
                    var step = nurbs.Knots[knotStartIdx + i + 1] - nurbs.Knots[knotStartIdx + i];
                    if (Math.Abs(step - periodStep) > 1e-6 * Math.Max(1.0, periodStep))
                    {
                        unsupportedReason = "non_uniform_periodic_spline_unsupported";
                        return false;
                    }
                }

                var periodicCtrls = new List<AcadGeom.Point3d>(distinctCount);
                var periodicWeights = new List<double>(rational ? distinctCount : 0);
                for (var i = 0; i < distinctCount; i++)
                {
                    var cp = nurbs.Points[i];
                    var loc = cp.Location;
                    periodicCtrls.Add(new AcadGeom.Point3d(loc.X * lengthScale, loc.Y * lengthScale, loc.Z * lengthScale));
                    if (rational)
                    {
                        var w = cp.Weight;
                        if (w <= 0.0 || double.IsNaN(w) || double.IsInfinity(w))
                        {
                            unsupportedReason = "non_positive_rational_spline_weight";
                            return false;
                        }

                        periodicWeights.Add(w);
                    }
                }

                var periodicKnots = new List<double>(distinctCount + 1);
                for (var i = 0; i <= distinctCount; i++)
                {
                    periodicKnots.Add(nurbs.Knots[knotStartIdx + i]);
                }

                spec = new SplineBuildSpec
                {
                    Degree = degree,
                    Rational = rational,
                    Closed = true,
                    Periodic = true,
                    ControlPoints = periodicCtrls,
                    Knots = periodicKnots,
                    Weights = periodicWeights,
                };
                return true;
            }

            // Cases 1-3: Clamped non-periodic, Unclamped non-periodic, Closed non-periodic.
            var ctrls = new List<AcadGeom.Point3d>(n);
            var weights = new List<double>(rational ? n : 0);
            for (var i = 0; i < n; i++)
            {
                var cp = nurbs.Points[i];
                var loc = cp.Location;
                ctrls.Add(new AcadGeom.Point3d(loc.X * lengthScale, loc.Y * lengthScale, loc.Z * lengthScale));
                if (rational)
                {
                    var w = cp.Weight;
                    if (w <= 0.0 || double.IsNaN(w) || double.IsInfinity(w))
                    {
                        unsupportedReason = "non_positive_rational_spline_weight";
                        return false;
                    }

                    weights.Add(w);
                }
            }

            var knots = new List<double>(n + degree + 1);
            knots.Add(nurbs.Knots.SuperfluousKnot(true));
            for (var i = 0; i < nurbs.Knots.Count; i++)
            {
                knots.Add(nurbs.Knots[i]);
            }
            knots.Add(nurbs.Knots.SuperfluousKnot(false));

            spec = new SplineBuildSpec
            {
                Degree = degree,
                Rational = rational,
                Closed = nurbs.IsClosed,
                Periodic = false,
                ControlPoints = ctrls,
                Knots = knots,
                Weights = weights,
            };
            return true;
        }

        public static ArcOcsSpec BuildArcOcsSpec(Rhino.Geometry.Arc arc, double lengthScale)
        {
            var plane = arc.Plane;
            var nrm = plane.ZAxis;
            if (!nrm.Unitize())
            {
                nrm = Rhino.Geometry.Vector3d.ZAxis;
            }

            var acadNormal = new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z);
            var wcsCenter = new AcadGeom.Point3d(
                arc.Center.X * lengthScale,
                arc.Center.Y * lengthScale,
                arc.Center.Z * lengthScale);

            var wcsToOcs = AcadGeom.Matrix3d.WorldToPlane(acadNormal);
            var rhinoStartDir = arc.StartPoint - arc.Center;
            var acadStartOcs = new AcadGeom.Vector3d(rhinoStartDir.X, rhinoStartDir.Y, rhinoStartDir.Z).TransformBy(wcsToOcs);
            var startAngle = Math.Atan2(acadStartOcs.Y, acadStartOcs.X);
            if (startAngle < 0.0)
            {
                startAngle += 2.0 * Math.PI;
            }

            var sweep = arc.AngleDomain.Length;
            // Ensure sweep matches CCW around acadNormal: check plane handedness (X x Y · N > 0).
            var cross = Rhino.Geometry.Vector3d.CrossProduct(plane.XAxis, plane.YAxis);
            if (Rhino.Geometry.Vector3d.Multiply(cross, nrm) < 0.0)
            {
                // Swap to end->start so AutoCAD CCW arc spans identical locus.
                var rhinoEndDir = arc.EndPoint - arc.Center;
                var acadEndOcs = new AcadGeom.Vector3d(rhinoEndDir.X, rhinoEndDir.Y, rhinoEndDir.Z).TransformBy(wcsToOcs);
                startAngle = Math.Atan2(acadEndOcs.Y, acadEndOcs.X);
                if (startAngle < 0.0) startAngle += 2.0 * Math.PI;
            }

            var endAngle = startAngle + sweep;
            return new ArcOcsSpec
            {
                WcsCenter = wcsCenter,
                UnitNormal = acadNormal,
                Radius = arc.Radius * lengthScale,
                StartAngle = startAngle,
                EndAngle = endAngle,
            };
        }

        public static bool TryBuildLwPolylineSpec(
            Rhino.Geometry.Curve planarCurve,
            double lengthScale,
            out LwPolylineSpec spec)
        {
            spec = default;

            if (!planarCurve.TryGetPlane(out var plane))
            {
                return false;
            }

            var segments = ExplodeIntoAtomicSegments(planarCurve);
            if (segments.Count == 0)
            {
                return false;
            }

            // Strictly allow LineCurve and ArcCurve ONLY (no spline/elliptical segments in LWPolyline).
            foreach (var seg in segments)
            {
                if (seg is not LineCurve && seg is not ArcCurve)
                {
                    return false;
                }
            }

            var nrm = plane.ZAxis;
            if (!nrm.Unitize())
            {
                return false;
            }

            var acadNormal = new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z);
            var wcsToOcs = AcadGeom.Matrix3d.WorldToPlane(acadNormal);
            var closed = planarCurve.IsClosed;

            // Elevation from plane origin projected into OCS Z.
            var origPt = new AcadGeom.Point3d(plane.Origin.X * lengthScale, plane.Origin.Y * lengthScale, plane.Origin.Z * lengthScale);
            var elevation = origPt.TransformBy(wcsToOcs).Z;

            var vertices = new List<LwPolylineVertexSpec>(segments.Count + 1);
            for (var i = 0; i < segments.Count; i++)
            {
                var seg = segments[i];
                var startWcs = new AcadGeom.Point3d(seg.PointAtStart.X * lengthScale, seg.PointAtStart.Y * lengthScale, seg.PointAtStart.Z * lengthScale);
                var startOcs = startWcs.TransformBy(wcsToOcs);

                var bulge = 0.0;
                if (seg is ArcCurve arcSeg)
                {
                    var arc = arcSeg.Arc;
                    var segNormal = Rhino.Geometry.Vector3d.CrossProduct(
                        arc.StartPoint - arc.Center,
                        arc.MidPoint - arc.Center);
                    // Signed sweep around acadNormal (+ CCW, - CW).
                    var sign = Rhino.Geometry.Vector3d.Multiply(segNormal, nrm) >= 0.0 ? 1.0 : -1.0;
                    var signedSweep = sign * arc.AngleDomain.Length;
                    bulge = Math.Tan(signedSweep / 4.0);
                }

                vertices.Add(new LwPolylineVertexSpec
                {
                    X = startOcs.X,
                    Y = startOcs.Y,
                    Bulge = bulge,
                });
            }

            if (!closed)
            {
                var last = segments[segments.Count - 1];
                var endWcs = new AcadGeom.Point3d(last.PointAtEnd.X * lengthScale, last.PointAtEnd.Y * lengthScale, last.PointAtEnd.Z * lengthScale);
                var endOcs = endWcs.TransformBy(wcsToOcs);
                vertices.Add(new LwPolylineVertexSpec
                {
                    X = endOcs.X,
                    Y = endOcs.Y,
                    Bulge = 0.0,
                });
            }

            spec = new LwPolylineSpec
            {
                UnitNormal = acadNormal,
                Elevation = elevation,
                Closed = closed,
                Vertices = vertices,
            };
            return true;
        }

        public static List<Rhino.Geometry.Curve> ExplodeIntoAtomicSegments(Rhino.Geometry.Curve curve)
        {
            var result = new List<Rhino.Geometry.Curve>();
            if (curve is PolyCurve poly)
            {
                for (var i = 0; i < poly.SegmentCount; i++)
                {
                    var seg = poly.SegmentCurve(i);
                    if (seg != null)
                    {
                        result.AddRange(ExplodeIntoAtomicSegments(seg));
                    }
                }
            }
            else if (curve is PolylineCurve plCurve)
            {
                var pl = plCurve.ToPolyline();
                if (pl != null)
                {
                    for (var i = 0; i < pl.SegmentCount; i++)
                    {
                        var seg = pl.SegmentAt(i);
                        result.Add(new LineCurve(seg.From, seg.To));
                    }
                }
            }
            else
            {
                result.Add(curve);
            }

            return result;
        }

        public static bool TryBuildEllipseSpec(
            Rhino.Geometry.Ellipse rhinoEllipse,
            Rhino.Geometry.Point3d? trimStartWcs,
            Rhino.Geometry.Point3d? trimEndWcs,
            Rhino.Geometry.Point3d? trimMidWcs,
            bool isClosed,
            double lengthScale,
            out EllipseBuildSpec spec)
        {
            spec = default;

            var r1 = rhinoEllipse.Radius1 * lengthScale;
            var r2 = rhinoEllipse.Radius2 * lengthScale;
            if (r1 <= 1e-12 || r2 <= 1e-12)
            {
                return false;
            }

            var plane = rhinoEllipse.Plane;
            var majorRadius = Math.Max(r1, r2);
            var minorRadius = Math.Min(r1, r2);
            var radiusRatio = minorRadius / majorRadius;
            if (radiusRatio < 1e-6 || radiusRatio > 1.0)
            {
                return false;
            }

            var majorDir = r1 >= r2 ? plane.XAxis : plane.YAxis;
            var minorDir = r1 >= r2 ? plane.YAxis : -plane.XAxis;
            majorDir.Unitize();
            minorDir.Unitize();

            // Right-handed frame normal = majorDir x minorDir.
            var normal = Rhino.Geometry.Vector3d.CrossProduct(majorDir, minorDir);
            if (!normal.Unitize())
            {
                return false;
            }

            var wcsCenter = new AcadGeom.Point3d(
                plane.Origin.X * lengthScale,
                plane.Origin.Y * lengthScale,
                plane.Origin.Z * lengthScale);
            var majorAxis = new AcadGeom.Vector3d(majorDir.X * majorRadius, majorDir.Y * majorRadius, majorDir.Z * majorRadius);
            var unitNormal = new AcadGeom.Vector3d(normal.X, normal.Y, normal.Z);

            if (isClosed || !trimStartWcs.HasValue || !trimEndWcs.HasValue)
            {
                spec = new EllipseBuildSpec
                {
                    WcsCenter = wcsCenter,
                    UnitNormal = unitNormal,
                    MajorAxis = majorAxis,
                    RadiusRatio = radiusRatio,
                    IsTrimmed = false,
                    StartParam = 0.0,
                    EndParam = 2.0 * Math.PI,
                };
                return true;
            }

            // Compute true ellipse parameters t = atan2(y/b, x/a) in final (majorDir, minorDir) frame.
            double ParamAt(Rhino.Geometry.Point3d p)
            {
                var rel = new Rhino.Geometry.Vector3d(
                    p.X * lengthScale - wcsCenter.X,
                    p.Y * lengthScale - wcsCenter.Y,
                    p.Z * lengthScale - wcsCenter.Z);
                var xLocal = Rhino.Geometry.Vector3d.Multiply(rel, majorDir);
                var yLocal = Rhino.Geometry.Vector3d.Multiply(rel, minorDir);
                var t = Math.Atan2(yLocal / minorRadius, xLocal / majorRadius);
                return t < 0.0 ? t + 2.0 * Math.PI : t;
            }

            var tStart = ParamAt(trimStartWcs.Value);
            var tEnd = ParamAt(trimEndWcs.Value);
            if (tEnd <= tStart)
            {
                tEnd += 2.0 * Math.PI;
            }

            if (trimMidWcs.HasValue)
            {
                var tMid = ParamAt(trimMidWcs.Value);
                if (tMid < tStart) tMid += 2.0 * Math.PI;
                if (tMid > tEnd + 1e-4)
                {
                    // Reverse traversal around normal; swap start/end around CCW traversal if needed.
                    var tmpStart = ParamAt(trimEndWcs.Value);
                    var tmpEnd = ParamAt(trimStartWcs.Value);
                    if (tmpEnd <= tmpStart) tmpEnd += 2.0 * Math.PI;
                    var midCheck = ParamAt(trimMidWcs.Value);
                    if (midCheck < tmpStart) midCheck += 2.0 * Math.PI;
                    if (midCheck > tmpEnd + 1e-4)
                    {
                        return false;
                    }

                    tStart = tmpStart;
                    tEnd = tmpEnd;
                }
            }

            spec = new EllipseBuildSpec
            {
                WcsCenter = wcsCenter,
                UnitNormal = unitNormal,
                MajorAxis = majorAxis,
                RadiusRatio = radiusRatio,
                IsTrimmed = true,
                StartParam = tStart,
                EndParam = tEnd,
            };
            return true;
        }

        public static bool TryBuildBlockInsertMatrix(
            Transform rhinoLocalXform,
            double lengthScale,
            out AcadGeom.Matrix3d acadMatrix,
            out bool isNonUniformScale,
            out string? rejectionReason)
        {
            acadMatrix = AcadGeom.Matrix3d.Identity;
            isNonUniformScale = false;
            rejectionReason = null;

            // Change-of-units similarity transform: S * T * S^-1 leaves 3x3 linear submatrix untouched
            // and scales ONLY translation column by lengthScale (no double scaling of definitions + inserts).
            var m = rhinoLocalXform;
            var colX = new Rhino.Geometry.Vector3d(m.M00, m.M10, m.M20);
            var colY = new Rhino.Geometry.Vector3d(m.M01, m.M11, m.M21);
            var colZ = new Rhino.Geometry.Vector3d(m.M02, m.M12, m.M22);

            var sx = colX.Length;
            var sy = colY.Length;
            var sz = colZ.Length;
            if (sx <= 1e-9 || sy <= 1e-9 || sz <= 1e-9)
            {
                rejectionReason = "degenerate_zero_scale_block_insert";
                return false;
            }

            var uX = colX / sx;
            var uY = colY / sy;
            var uZ = colZ / sz;
            if (Math.Abs(Rhino.Geometry.Vector3d.Multiply(uX, uY)) > 1e-4 ||
                Math.Abs(Rhino.Geometry.Vector3d.Multiply(uY, uZ)) > 1e-4 ||
                Math.Abs(Rhino.Geometry.Vector3d.Multiply(uZ, uX)) > 1e-4)
            {
                rejectionReason = "non_orthogonal_shear_block_transform";
                return false;
            }

            isNonUniformScale = Math.Abs(sx - sy) > 1e-6 || Math.Abs(sy - sz) > 1e-6;

            var data = new double[16]
            {
                m.M00, m.M01, m.M02, m.M03 * lengthScale,
                m.M10, m.M11, m.M12, m.M13 * lengthScale,
                m.M20, m.M21, m.M22, m.M23 * lengthScale,
                0.0,   0.0,   0.0,   1.0,
            };
            acadMatrix = new AcadGeom.Matrix3d(data);
            return true;
        }

        // --- Text & XData Encoders ---

        public static string EncodeLiteralMTextContents(string? plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return string.Empty;
            }

            // Normalize CRLF -> LF, then escape AutoCAD MText control delimiters and %% sequences.
            var norm = plainText!.Replace("\r\n", "\n").Replace("\r", "\n");
            var sb = new StringBuilder(norm.Length + 16);
            for (var i = 0; i < norm.Length; i++)
            {
                var ch = norm[i];
                switch (ch)
                {
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '{':
                        sb.Append("\\{");
                        break;
                    case '}':
                        sb.Append("\\}");
                        break;
                    case '\n':
                        sb.Append("\\P");
                        break;
                    case '%' when i + 1 < norm.Length && norm[i + 1] == '%':
                        sb.Append("\\U+0025%");
                        i++;
                        break;
                    default:
                        sb.Append(ch);
                        break;
                }
            }

            return sb.ToString();
        }

        public static bool ContainsAutoCadPercentControlSequence(string? text)
        {
            return !string.IsNullOrEmpty(text) && text!.IndexOf("%%", StringComparison.Ordinal) >= 0;
        }

        public static AttachmentPoint MapRhinoTextJustification(TextJustification justification)
        {
            return justification switch
            {
                TextJustification.TopLeft => AttachmentPoint.TopLeft,
                TextJustification.TopCenter => AttachmentPoint.TopCenter,
                TextJustification.TopRight => AttachmentPoint.TopRight,
                TextJustification.MiddleLeft => AttachmentPoint.MiddleLeft,
                TextJustification.MiddleCenter => AttachmentPoint.MiddleCenter,
                TextJustification.MiddleRight => AttachmentPoint.MiddleRight,
                TextJustification.BottomLeft => AttachmentPoint.BottomLeft,
                TextJustification.BottomCenter => AttachmentPoint.BottomCenter,
                TextJustification.BottomRight => AttachmentPoint.BottomRight,
                _ => AttachmentPoint.TopLeft,
            };
        }

        public static bool TryBuildRookXDataPayloads(
            string regAppName,
            IReadOnlyList<KeyValuePair<string, string>>? mandatoryProvenance,
            IReadOnlyList<KeyValuePair<string, string>>? userPairs,
            int existingOtherRegAppsBytes,
            bool failOnOversized,
            Encoding? targetEncoding,
            out IReadOnlyList<string> encodedItems,
            out List<string> warnings,
            out string? errorMessage)
        {
            encodedItems = Array.Empty<string>();
            warnings = new List<string>();
            errorMessage = null;

            var enc = targetEncoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var appHeaderBytes = ComputeXDataRegAppOverheadBytes(regAppName, enc);
            var usedBudget = existingOtherRegAppsBytes + appHeaderBytes;
            if (usedBudget >= MaxEntityXDataTotalBytes)
            {
                errorMessage = $"Entity already uses {existingOtherRegAppsBytes} XData bytes across sibling RegApps; no budget remains for '{regAppName}'.";
                return false;
            }

            var output = new List<string>();

            // Mandatory provenance comes FIRST and cannot be truncated or dropped.
            if (mandatoryProvenance != null)
            {
                foreach (var kv in mandatoryProvenance)
                {
                    if (!TryValidateXDataKey(kv.Key, allowReservedPrefix: true, out var keyErr))
                    {
                        errorMessage = keyErr;
                        return false;
                    }

                    var item = kv.Key + "=" + (kv.Value ?? string.Empty);
                    var itemStrBytes = enc.GetByteCount(item);
                    if (itemStrBytes > MaxXDataAsciiItemBytes)
                    {
                        errorMessage = $"Mandatory XData provenance '{kv.Key}' exceeds single-item {MaxXDataAsciiItemBytes}-byte limit ({itemStrBytes} bytes).";
                        return false;
                    }

                    var framedBytes = ComputeXDataAsciiItemTotalBytes(itemStrBytes);
                    if (usedBudget + framedBytes > MaxEntityXDataTotalBytes)
                    {
                        errorMessage = $"Mandatory XData provenance '{kv.Key}' exceeds remaining entity {MaxEntityXDataTotalBytes}-byte XData budget.";
                        return false;
                    }

                    usedBudget += framedBytes;
                    output.Add(item);
                }
            }

            if (userPairs != null)
            {
                var ordered = userPairs
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .ToList();

                foreach (var kv in ordered)
                {
                    if (!TryValidateXDataKey(kv.Key, allowReservedPrefix: false, out var keyErr))
                    {
                        errorMessage = keyErr;
                        return false;
                    }

                    var prefix = kv.Key + "=";
                    var prefixBytes = enc.GetByteCount(prefix);
                    if (prefixBytes > MaxXDataAsciiItemBytes)
                    {
                        errorMessage = $"XData key prefix '{prefix}' exceeds single-item {MaxXDataAsciiItemBytes}-byte limit ({prefixBytes} bytes).";
                        return false;
                    }

                    var rawVal = kv.Value ?? string.Empty;
                    var fullItem = prefix + rawVal;
                    var fullBytes = enc.GetByteCount(fullItem);
                    string chosenItem = fullItem;

                    if (fullBytes > MaxXDataAsciiItemBytes)
                    {
                        if (failOnOversized)
                        {
                            errorMessage = $"XData entry '{kv.Key}' ({fullBytes} bytes) exceeds AutoCAD's {MaxXDataAsciiItemBytes}-byte 1000-group limit.";
                            return false;
                        }

                        var maxValBytes = MaxXDataAsciiItemBytes - prefixBytes;
                        chosenItem = prefix + TruncateToUtf16ScalarBoundaryByBytes(rawVal, maxValBytes, enc);
                        warnings.Add($"Truncated XData value for key '{kv.Key}' to fit {MaxXDataAsciiItemBytes}-byte AutoCAD 1000-group limit.");
                    }

                    var itemFramedBytes = ComputeXDataAsciiItemTotalBytes(enc.GetByteCount(chosenItem));
                    if (usedBudget + itemFramedBytes > MaxEntityXDataTotalBytes)
                    {
                        if (failOnOversized)
                        {
                            errorMessage = $"XData entry '{kv.Key}' exceeds AutoCAD's {MaxEntityXDataTotalBytes}-byte entity XData limit.";
                            return false;
                        }

                        warnings.Add($"Stopped packing optional XData starting at key '{kv.Key}' to stay within AutoCAD's {MaxEntityXDataTotalBytes}-byte entity XData limit.");
                        break;
                    }

                    usedBudget += itemFramedBytes;
                    output.Add(chosenItem);
                }
            }

            encodedItems = output;
            return true;
        }

        public static bool TryValidateXDataKey(string? key, bool allowReservedPrefix, out string? error)
        {
            error = null;
            if (string.IsNullOrEmpty(key))
            {
                error = "XData key must not be empty.";
                return false;
            }

            if (key!.IndexOf('=') >= 0 || key.IndexOf('\0') >= 0 || key.IndexOf('\r') >= 0 || key.IndexOf('\n') >= 0)
            {
                error = $"XData key '{key}' contains forbidden character ('=', NUL, CR, or LF).";
                return false;
            }

            if (!allowReservedPrefix && key.StartsWith("rook_", StringComparison.OrdinalIgnoreCase))
            {
                error = $"XData user key '{key}' cannot use reserved 'rook_' prefix.";
                return false;
            }

            return true;
        }

        public static IReadOnlyList<KeyValuePair<string, string>>? FilterUserXDataPairs(
            IReadOnlyList<KeyValuePair<string, string>>? userStrings,
            string? internalReservedKeyToSkip)
        {
            if (userStrings == null || userStrings.Count == 0)
            {
                return userStrings;
            }

            var trimmedSkip = !string.IsNullOrWhiteSpace(internalReservedKeyToSkip) &&
                              internalReservedKeyToSkip!.Trim().StartsWith("rook_", StringComparison.OrdinalIgnoreCase)
                ? internalReservedKeyToSkip.Trim()
                : null;

            var anyFiltered = false;
            var filtered = new List<KeyValuePair<string, string>>(userStrings.Count);
            foreach (var kv in userStrings)
            {
                var kTrim = kv.Key?.Trim() ?? string.Empty;
                if (kTrim.StartsWith("rook_cad_", StringComparison.OrdinalIgnoreCase) ||
                    (trimmedSkip != null && string.Equals(kTrim, trimmedSkip, StringComparison.OrdinalIgnoreCase)))
                {
                    anyFiltered = true;
                    continue;
                }

                filtered.Add(kv);
            }

            return anyFiltered ? filtered : userStrings;
        }

        public static int ComputeXDataRegAppOverheadBytes(string regAppName, Encoding enc)
        {
            // Group code (2 bytes) + ANSI/UTF-8 string bytes + NUL (1 byte)
            return 2 + enc.GetByteCount(regAppName) + 1;
        }

        public static int ComputeXDataAsciiItemTotalBytes(int stringPayloadBytes)
        {
            // Group code (2 bytes) + length byte (1) + string bytes + safety framing
            return 2 + 1 + stringPayloadBytes + 1;
        }

        public static string TruncateToUtf16ScalarBoundaryByBytes(string value, int maxBytes, Encoding enc)
        {
            if (string.IsNullOrEmpty(value) || maxBytes <= 0)
            {
                return string.Empty;
            }

            if (enc.GetByteCount(value) <= maxBytes)
            {
                return value;
            }

            var len = 0;
            while (len < value.Length)
            {
                var nextLen = char.IsHighSurrogate(value[len]) && len + 1 < value.Length && char.IsLowSurrogate(value[len + 1])
                    ? len + 2
                    : len + 1;

                if (enc.GetByteCount(value.Substring(0, nextLen)) > maxBytes)
                {
                    break;
                }

                len = nextLen;
            }

            return value.Substring(0, len);
        }

        public static int EstimateResultBufferXDataBytes(ResultBuffer? buffer, string? excludeRegAppName = null)
        {
            if (buffer == null)
            {
                return 0;
            }

            var total = 0;
            var currentRegApp = string.Empty;
            foreach (TypedValue tv in buffer)
            {
                if (tv.TypeCode == (int)DxfCode.ExtendedDataRegAppName)
                {
                    currentRegApp = tv.Value as string ?? string.Empty;
                }

                if (!string.IsNullOrEmpty(excludeRegAppName) &&
                    string.Equals(currentRegApp, excludeRegAppName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                total += EstimateTypedValueBytes(tv);
            }

            return total;
        }

        private static int EstimateTypedValueBytes(TypedValue tv)
        {
            return tv.TypeCode switch
            {
                (int)DxfCode.ExtendedDataRegAppName => 3 + Encoding.UTF8.GetByteCount(tv.Value as string ?? string.Empty),
                (int)DxfCode.ExtendedDataAsciiString => 4 + Encoding.UTF8.GetByteCount(tv.Value as string ?? string.Empty),
                (int)DxfCode.ExtendedDataBinaryChunk => 4 + ((tv.Value as byte[])?.Length ?? 0),
                (int)DxfCode.ExtendedDataInteger16 => 4,
                (int)DxfCode.ExtendedDataInteger32 => 6,
                (int)DxfCode.ExtendedDataReal or (int)DxfCode.ExtendedDataDist or (int)DxfCode.ExtendedDataScale => 10,
                (int)DxfCode.ExtendedDataXCoordinate or (int)DxfCode.ExtendedDataWorldXCoordinate or
                (int)DxfCode.ExtendedDataWorldXDisp or (int)DxfCode.ExtendedDataWorldXDir => 26,
                _ => 12,
            };
        }

        // --- Edit Helpers ---

        public static bool TryComputePlanarMoveVertex2d(
            AcadGeom.Point2d currentOcs,
            AcadGeom.Vector3d unitNormal,
            double elevation,
            double[]? position,
            double[]? delta,
            out AcadGeom.Point2d nextOcs,
            out string? errorReason)
        {
            nextOcs = currentOcs;
            errorReason = null;

            if ((position == null) == (delta == null))
            {
                errorReason = "move_vertex requires strictly one of 'position' or 'delta'.";
                return false;
            }

            var wcsToOcs = AcadGeom.Matrix3d.WorldToPlane(unitNormal);

            if (position != null)
            {
                if (position.Length == 2)
                {
                    nextOcs = new AcadGeom.Point2d(position[0], position[1]);
                    return true;
                }

                if (position.Length == 3)
                {
                    var ocsPt = new AcadGeom.Point3d(position[0], position[1], position[2]).TransformBy(wcsToOcs);
                    if (Math.Abs(ocsPt.Z - elevation) > CoplanarTolerance)
                    {
                        errorReason = $"3D WCS position is off the polyline plane by {Math.Abs(ocsPt.Z - elevation):G4} (tolerance {CoplanarTolerance}).";
                        return false;
                    }

                    nextOcs = new AcadGeom.Point2d(ocsPt.X, ocsPt.Y);
                    return true;
                }

                errorReason = "Planar polyline 'position' must have 2 (OCS) or 3 (WCS) finite coordinates.";
                return false;
            }

            if (delta!.Length == 2)
            {
                nextOcs = new AcadGeom.Point2d(currentOcs.X + delta[0], currentOcs.Y + delta[1]);
                return true;
            }

            if (delta.Length == 3)
            {
                var ocsDelta = new AcadGeom.Vector3d(delta[0], delta[1], delta[2]).TransformBy(wcsToOcs);
                if (Math.Abs(ocsDelta.Z) > CoplanarTolerance)
                {
                    errorReason = $"3D WCS delta has out-of-plane component {Math.Abs(ocsDelta.Z):G4} (tolerance {CoplanarTolerance}).";
                    return false;
                }

                nextOcs = new AcadGeom.Point2d(currentOcs.X + ocsDelta.X, currentOcs.Y + ocsDelta.Y);
                return true;
            }

            errorReason = "Planar polyline 'delta' must have 2 (OCS) or 3 (WCS) finite coordinates.";
            return false;
        }

        public static bool TryComputeWcsMoveVertex3d(
            AcadGeom.Point3d currentWcs,
            double[]? position,
            double[]? delta,
            out AcadGeom.Point3d nextWcs,
            out string? errorReason)
        {
            nextWcs = currentWcs;
            errorReason = null;

            if ((position == null) == (delta == null))
            {
                errorReason = "move_vertex requires strictly one of 'position' or 'delta'.";
                return false;
            }

            var arr = position ?? delta!;
            if (arr.Length != 3)
            {
                errorReason = "3D entity (Line / Polyline3d) vertex edit requires 3-element WCS [x, y, z] coordinates.";
                return false;
            }

            nextWcs = position != null
                ? new AcadGeom.Point3d(arr[0], arr[1], arr[2])
                : new AcadGeom.Point3d(currentWcs.X + arr[0], currentWcs.Y + arr[1], currentWcs.Z + arr[2]);
            return true;
        }

        public static AcadGeom.Matrix3d BuildWcsTransformMatrix(
            double[]? translation,
            double? rotationDeg,
            double[]? rotationOrigin,
            double? scale,
            double[]? scaleOrigin)
        {
            var mat = AcadGeom.Matrix3d.Identity;
            if (scale.HasValue)
            {
                var sOrg = scaleOrigin != null
                    ? new AcadGeom.Point3d(scaleOrigin[0], scaleOrigin[1], scaleOrigin[2])
                    : AcadGeom.Point3d.Origin;
                mat = AcadGeom.Matrix3d.Scaling(scale.Value, sOrg) * mat;
            }

            if (rotationDeg.HasValue)
            {
                var rOrg = rotationOrigin != null
                    ? new AcadGeom.Point3d(rotationOrigin[0], rotationOrigin[1], rotationOrigin[2])
                    : AcadGeom.Point3d.Origin;
                var rad = rotationDeg.Value * Math.PI / 180.0;
                mat = AcadGeom.Matrix3d.Rotation(rad, AcadGeom.Vector3d.ZAxis, rOrg) * mat;
            }

            if (translation != null)
            {
                var disp = new AcadGeom.Vector3d(translation[0], translation[1], translation[2]);
                mat = AcadGeom.Matrix3d.Displacement(disp) * mat;
            }

            return mat;
        }

        public static bool DoesCycleMatchRhinoHatchLoop(
            IReadOnlyList<Rhino.Geometry.Curve> cycleCurves,
            Rhino.Geometry.Curve expectedLoop)
        {
            if (cycleCurves == null || cycleCurves.Count == 0 || expectedLoop == null)
            {
                return false;
            }

            var expBox = expectedLoop.GetBoundingBox(accurate: true);
            if (!expBox.IsValid)
            {
                return false;
            }

            var diag = Math.Max(1.0, expBox.Diagonal.Length);
            var tol = Math.Clamp(diag * 1e-6, 1e-4, 1e-2);

            var cycBox = Rhino.Geometry.BoundingBox.Empty;
            foreach (var seg in cycleCurves)
            {
                if (seg == null)
                {
                    return false;
                }

                var sb = seg.GetBoundingBox(accurate: true);
                if (!sb.IsValid)
                {
                    return false;
                }

                cycBox.Union(sb);

                const int segSamples = 8;
                var d = seg.Domain;
                for (var s = 0; s <= segSamples; s++)
                {
                    var u = segSamples == 0 ? d.T0 : d.T0 + (d.Length * s / segSamples);
                    var pt = seg.PointAt(u);
                    if (!expectedLoop.ClosestPoint(pt, out var tClosest, tol))
                    {
                        return false;
                    }

                    if (pt.DistanceTo(expectedLoop.PointAt(tClosest)) > tol)
                    {
                        return false;
                    }
                }
            }

            if (!cycBox.IsValid ||
                cycBox.Min.DistanceTo(expBox.Min) > tol * 2.0 ||
                cycBox.Max.DistanceTo(expBox.Max) > tol * 2.0)
            {
                return false;
            }

            const int loopSamples = 16;
            var ld = expectedLoop.Domain;
            for (var s = 0; s < loopSamples; s++)
            {
                var u = ld.T0 + (ld.Length * s / loopSamples);
                var q = expectedLoop.PointAt(u);
                var matchedSeg = false;
                foreach (var seg in cycleCurves)
                {
                    if (seg.ClosestPoint(q, out var tSeg, tol) &&
                        q.DistanceTo(seg.PointAt(tSeg)) <= tol)
                    {
                        matchedSeg = true;
                        break;
                    }
                }

                if (!matchedSeg)
                {
                    return false;
                }
            }

            return true;
        }

        public static IReadOnlyList<(double X, double Y)> SampleBulgeArcInteriorPoints2d(
            double x0,
            double y0,
            double x1,
            double y1,
            double bulge,
            int sampleCount = 3)
        {
            if (Math.Abs(bulge) <= 1e-6 || sampleCount <= 0)
            {
                return Array.Empty<(double X, double Y)>();
            }

            var dx = x1 - x0;
            var dy = y1 - y0;
            var chord = Math.Sqrt((dx * dx) + (dy * dy));
            if (chord <= 1e-9)
            {
                return Array.Empty<(double X, double Y)>();
            }

            var mx = (x0 + x1) * 0.5;
            var my = (y0 + y1) * 0.5;
            // Unit vector perpendicular 90 degrees CCW (left) of chord P0 -> P1.
            var nx = -dy / chord;
            var ny = dx / chord;

            var cotHalfTheta = (1.0 - (bulge * bulge)) / (2.0 * bulge);
            var offset = (chord * 0.5) * cotHalfTheta;
            var cx = mx + (nx * offset);
            var cy = my + (ny * offset);

            var radius = Math.Sqrt(((x0 - cx) * (x0 - cx)) + ((y0 - cy) * (y0 - cy)));
            if (radius <= 1e-9)
            {
                return Array.Empty<(double X, double Y)>();
            }

            var startAngle = Math.Atan2(y0 - cy, x0 - cx);
            var sweep = 4.0 * Math.Atan(bulge);
            var endAngle = startAngle + sweep;
            var pts = new List<(double X, double Y)>(sampleCount + 4);
            for (var i = 1; i <= sampleCount; i++)
            {
                var frac = (double)i / (sampleCount + 1);
                var ang = startAngle + (sweep * frac);
                pts.Add((cx + (radius * Math.Cos(ang)), cy + (radius * Math.Sin(ang))));
            }

            // Include exact cardinal circle extrema (0, pi/2, pi, 3*pi/2 mod 2*pi) that fall inside the swept arc
            // so curved-boundary extent verification never under-samples oblique or large-radius arcs.
            var minAng = Math.Min(startAngle, endAngle);
            var maxAng = Math.Max(startAngle, endAngle);
            const double twoPi = 2.0 * Math.PI;
            for (var q = 0; q < 4; q++)
            {
                var baseAng = q * (Math.PI * 0.5);
                var kStart = (int)Math.Ceiling((minAng - baseAng) / twoPi);
                var kEnd = (int)Math.Floor((maxAng - baseAng) / twoPi);
                for (var k = kStart; k <= kEnd; k++)
                {
                    var ang = baseAng + (k * twoPi);
                    if (ang > minAng + 1e-9 && ang < maxAng - 1e-9)
                    {
                        pts.Add((cx + (radius * Math.Cos(ang)), cy + (radius * Math.Sin(ang))));
                    }
                }
            }

            return pts;
        }

        public static double DistanceToBulgeSegment2d(
            double px,
            double py,
            double x0,
            double y0,
            double x1,
            double y1,
            double bulge)
        {
            var dx = x1 - x0;
            var dy = y1 - y0;
            var chordLenSq = (dx * dx) + (dy * dy);
            if (chordLenSq <= 1e-18)
            {
                var dpx = px - x0;
                var dpy = py - y0;
                return Math.Sqrt((dpx * dpx) + (dpy * dpy));
            }

            if (Math.Abs(bulge) <= 1e-9)
            {
                var t = Math.Clamp((((px - x0) * dx) + ((py - y0) * dy)) / chordLenSq, 0.0, 1.0);
                var projX = x0 + (t * dx);
                var projY = y0 + (t * dy);
                var rx = px - projX;
                var ry = py - projY;
                return Math.Sqrt((rx * rx) + (ry * ry));
            }

            var chord = Math.Sqrt(chordLenSq);
            var mx = (x0 + x1) * 0.5;
            var my = (y0 + y1) * 0.5;
            var nx = -dy / chord;
            var ny = dx / chord;
            var cotHalfTheta = (1.0 - (bulge * bulge)) / (2.0 * bulge);
            var offset = (chord * 0.5) * cotHalfTheta;
            var cx = mx + (nx * offset);
            var cy = my + (ny * offset);

            var radius = Math.Sqrt(((x0 - cx) * (x0 - cx)) + ((y0 - cy) * (y0 - cy)));
            if (radius <= 1e-12)
            {
                var dpx = px - x0;
                var dpy = py - y0;
                return Math.Sqrt((dpx * dpx) + (dpy * dpy));
            }

            var distFromCenter = Math.Sqrt(((px - cx) * (px - cx)) + ((py - cy) * (py - cy)));
            if (distFromCenter <= 1e-12)
            {
                return radius;
            }

            var sweep = 4.0 * Math.Atan(bulge);
            var a0 = Math.Atan2(y0 - cy, x0 - cx);
            var aP = Math.Atan2(py - cy, px - cx);
            const double twoPi = 2.0 * Math.PI;
            bool inArc;
            if (sweep > 0.0)
            {
                var delta = ((aP - a0) % twoPi + twoPi) % twoPi;
                inArc = delta <= sweep + 1e-9;
            }
            else
            {
                var delta = ((a0 - aP) % twoPi + twoPi) % twoPi;
                inArc = delta <= (-sweep) + 1e-9;
            }

            if (inArc)
            {
                return Math.Abs(distFromCenter - radius);
            }

            var d0 = Math.Sqrt(((px - x0) * (px - x0)) + ((py - y0) * (py - y0)));
            var d1 = Math.Sqrt(((px - x1) * (px - x1)) + ((py - y1) * (py - y1)));
            return Math.Min(d0, d1);
        }

        public static double DistanceToPolylineLoop2d(
            double px,
            double py,
            IReadOnlyList<(double X, double Y, double Bulge)> vertices,
            bool closed = true)
        {
            if (vertices == null || vertices.Count == 0)
            {
                return double.PositiveInfinity;
            }

            if (vertices.Count == 1)
            {
                var dx = px - vertices[0].X;
                var dy = py - vertices[0].Y;
                return Math.Sqrt((dx * dx) + (dy * dy));
            }

            var segCount = closed ? vertices.Count : vertices.Count - 1;
            var best = double.PositiveInfinity;
            for (var i = 0; i < segCount; i++)
            {
                var a = vertices[i];
                var b = vertices[(i + 1) % vertices.Count];
                var d = DistanceToBulgeSegment2d(px, py, a.X, a.Y, b.X, b.Y, a.Bulge);
                if (d < best)
                {
                    best = d;
                }
            }

            return best;
        }

        public static bool IsPointInPolygon2d(double px, double py, IReadOnlyList<(double X, double Y)> polygon)
        {
            if (polygon == null || polygon.Count < 3)
            {
                return false;
            }

            var inside = false;
            var count = polygon.Count;
            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                var xi = polygon[i].X;
                var yi = polygon[i].Y;
                var xj = polygon[j].X;
                var yj = polygon[j].Y;

                var intersects = ((yi > py) != (yj > py)) &&
                                 (px < ((xj - xi) * (py - yi) / (yj - yi)) + xi);
                if (intersects)
                {
                    inside = !inside;
                }
            }

            return inside;
        }

        public static List<(Rhino.Geometry.Curve Outer, Rhino.Geometry.Curve[] Inners)> PartitionHatchOuterAndInnerLoops(
            Plane plane,
            Rhino.Geometry.Curve[] outerLoops,
            Rhino.Geometry.Curve[] innerLoops)
        {
            if (outerLoops == null || outerLoops.Length == 0)
            {
                return new List<(Rhino.Geometry.Curve Outer, Rhino.Geometry.Curve[] Inners)>();
            }

            if (outerLoops.Length == 1)
            {
                return new List<(Rhino.Geometry.Curve Outer, Rhino.Geometry.Curve[] Inners)>
                {
                    (outerLoops[0], innerLoops ?? Array.Empty<Rhino.Geometry.Curve>()),
                };
            }

            var perOuterInners = new List<Rhino.Geometry.Curve>[outerLoops.Length];
            var outerPolys = new List<(double X, double Y)>[outerLoops.Length];
            var outerAreas = new double[outerLoops.Length];
            var outerCentroids = new (double X, double Y)[outerLoops.Length];
            for (var i = 0; i < outerLoops.Length; i++)
            {
                perOuterInners[i] = new List<Rhino.Geometry.Curve>();
                var poly = new List<(double X, double Y)>(64);
                var dom = outerLoops[i].Domain;
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
                double sumX = 0.0, sumY = 0.0;
                for (var s = 0; s < 64; s++)
                {
                    var u = dom.T0 + (dom.Length * s / 64.0);
                    plane.ClosestParameter(outerLoops[i].PointAt(u), out var pu, out var pv);
                    poly.Add((pu, pv));
                    sumX += pu;
                    sumY += pv;
                    if (pu < minX) minX = pu;
                    if (pv < minY) minY = pv;
                    if (pu > maxX) maxX = pu;
                    if (pv > maxY) maxY = pv;
                }

                outerPolys[i] = poly;
                outerAreas[i] = Math.Max(0.0, (maxX - minX) * (maxY - minY));
                outerCentroids[i] = (sumX / 64.0, sumY / 64.0);
            }

            if (innerLoops != null)
            {
                foreach (var inner in innerLoops)
                {
                    var testPt = inner.PointAtStart;
                    plane.ClosestParameter(testPt, out var tu, out var tv);
                    var bestIdx = -1;
                    var bestArea = double.MaxValue;
                    for (var i = 0; i < outerLoops.Length; i++)
                    {
                        if (IsPointInPolygon2d(tu, tv, outerPolys[i]) && outerAreas[i] < bestArea)
                        {
                            bestArea = outerAreas[i];
                            bestIdx = i;
                        }
                    }

                    if (bestIdx < 0)
                    {
                        var bestDistSq = double.MaxValue;
                        bestIdx = 0;
                        for (var i = 0; i < outerLoops.Length; i++)
                        {
                            var du = tu - outerCentroids[i].X;
                            var dv = tv - outerCentroids[i].Y;
                            var dSq = (du * du) + (dv * dv);
                            if (dSq < bestDistSq)
                            {
                                bestDistSq = dSq;
                                bestIdx = i;
                            }
                        }
                    }

                    perOuterInners[bestIdx].Add(inner);
                }
            }

            var result = new List<(Rhino.Geometry.Curve Outer, Rhino.Geometry.Curve[] Inners)>(outerLoops.Length);
            for (var i = 0; i < outerLoops.Length; i++)
            {
                result.Add((outerLoops[i], perOuterInners[i].ToArray()));
            }

            return result;
        }
    }
}
