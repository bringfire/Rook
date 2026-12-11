using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autodesk.AutoCAD.DatabaseServices;
using Rhino;
using Rhino.Geometry;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class CadImportAttributeEntry
    {
        public string Tag { get; set; } = string.Empty;

        public string Value { get; set; } = string.Empty;

        public bool IsConstant { get; set; }

        public bool IsInvisible { get; set; }
    }

    internal sealed class CadSidecarRecordDto
    {
        public string RhinoObjectId { get; set; } = string.Empty;

        public string? RhinoGeometryType { get; set; }

        public string? RhinoLayer { get; set; }

        public string EntityKey { get; set; } = string.Empty;

        public int PartIndex { get; set; }

        public int PartCount { get; set; } = 1;

        public string RootSource { get; set; } = string.Empty;

        public string SourceDwgPath { get; set; } = string.Empty;

        public string Handle { get; set; } = string.Empty;

        public string CadEntityType { get; set; } = string.Empty;

        public string CadLayer { get; set; } = string.Empty;

        public string Space { get; set; } = "model_space";

        public bool InXref { get; set; }

        public string? HostXrefName { get; set; }

        public string? BlockName { get; set; }

        public string AreaStatus { get; set; } = "not_applicable";

        public double? Area { get; set; }

        public string? Text { get; set; }

        public double[]? BboxMin { get; set; }

        public double[]? BboxMax { get; set; }

        public IReadOnlyList<CadImportAttributeEntry> Attributes { get; set; } =
            Array.Empty<CadImportAttributeEntry>();

        public IReadOnlyDictionary<string, string>? UserStrings { get; set; }
    }

    internal sealed class CadSidecarDocumentDto
    {
        public string Format { get; set; } = "rookcad.sidecar.v1";

        public string BundleId { get; set; } = string.Empty;

        public string? Model3dmSha256 { get; set; }

        public string OperationId { get; set; } = string.Empty;

        public string HostSessionId { get; set; } = string.Empty;

        public string Mode { get; set; } = "live_rhino";

        public string SourceMode { get; set; } = "file";

        public string? SourcePath { get; set; }

        public string? DocumentKey { get; set; }

        public uint? RhinoDocumentSerialNumber { get; set; }

        public string SourceUnits { get; set; } = string.Empty;

        public string TargetUnits { get; set; } = string.Empty;

        public double UnitScale { get; set; } = 1.0;

        public bool ScopeComplete { get; set; } = true;

        public IReadOnlyList<CadIncompleteScopeInfo> IncompleteScopes { get; set; } =
            Array.Empty<CadIncompleteScopeInfo>();

        public IReadOnlyList<CadSidecarRecordDto> Records { get; set; } =
            Array.Empty<CadSidecarRecordDto>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    internal readonly struct PeriodicNurbsSpec
    {
        public int Degree { get; init; }

        public bool IsRational { get; init; }

        public int DistinctCount { get; init; }

        public IReadOnlyList<Point3d> ControlPoints { get; init; }

        public IReadOnlyList<double> Weights { get; init; }

        public IReadOnlyList<double> UniformKnots { get; init; }
    }

    internal sealed class ClassifiedHatchLoops
    {
        public List<int> OuterLoopIndices { get; } = new List<int>();

        public Dictionary<int, List<int>> OuterToInnerLoopIndices { get; } = new Dictionary<int, List<int>>();

        public int DroppedLoopCount { get; set; }
    }

    internal sealed class ReconciliationExistingObject
    {
        public Guid ObjectId { get; init; }

        public int PartIndex { get; init; }

        public string GeometryClass { get; init; } = string.Empty;
    }

    internal sealed class ReconciliationPlan
    {
        public List<(int NewPartIndex, Guid ReuseObjectId, bool InPlaceReplace)> Matches { get; } =
            new List<(int, Guid, bool)>();

        public List<int> Additions { get; } = new List<int>();

        public List<Guid> Deletions { get; } = new List<Guid>();

        public List<Guid> DuplicateDeletions { get; } = new List<Guid>();
    }

    internal sealed class SplitHatchConsolidationItem
    {
        public string GroupKey { get; init; } = string.Empty;

        public int PartIndex { get; init; }

        public int PartCount { get; init; }

        public string ItemId { get; init; } = string.Empty;
    }

    internal sealed class SplitHatchConsolidationGroupResult
    {
        public string GroupKey { get; init; } = string.Empty;

        public bool IsValidCompleteSet { get; init; }

        public int ExpectedPartCount { get; init; }

        public string? ErrorReason { get; init; }

        public IReadOnlyList<SplitHatchConsolidationItem> Items { get; init; } =
            Array.Empty<SplitHatchConsolidationItem>();
    }

    internal enum CadHatchLoopStyle
    {
        Normal = 0,
        Outer = 1,
        Ignore = 2,
    }

    internal static class CadImportDiffHelpers
    {
        public const long MaxCumulativeXrefSnapshotBytes = 512L * 1024L * 1024L;

        private const double UsSurveyFootMeters = 1200.0 / 3937.0;

        private static readonly JsonSerializerOptions AttrJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        // --- Units & Scale ---

        public static bool TryGetMetersPerUnitTag(string? tag, out double metersPerUnit, out string label)
        {
            return TryParsePureUnitTag(tag, out _, out metersPerUnit, out label);
        }

        private static bool TryParsePureUnitTag(
            string? tag,
            out UnitSystem? directRhinoUnit,
            out double metersPerUnit,
            out string normalizedLabel)
        {
            directRhinoUnit = null;
            metersPerUnit = 0.0;
            normalizedLabel = string.Empty;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            switch (tag!.Trim().ToLowerInvariant())
            {
                case "mm":
                case "millimeter":
                case "millimeters":
                    directRhinoUnit = UnitSystem.Millimeters;
                    metersPerUnit = 0.001;
                    normalizedLabel = "millimeters";
                    return true;
                case "cm":
                case "centimeter":
                case "centimeters":
                    directRhinoUnit = UnitSystem.Centimeters;
                    metersPerUnit = 0.01;
                    normalizedLabel = "centimeters";
                    return true;
                case "m":
                case "meter":
                case "meters":
                    directRhinoUnit = UnitSystem.Meters;
                    metersPerUnit = 1.0;
                    normalizedLabel = "meters";
                    return true;
                case "km":
                case "kilometer":
                case "kilometers":
                    directRhinoUnit = UnitSystem.Kilometers;
                    metersPerUnit = 1000.0;
                    normalizedLabel = "kilometers";
                    return true;
                case "in":
                case "inch":
                case "inches":
                    directRhinoUnit = UnitSystem.Inches;
                    metersPerUnit = 0.0254;
                    normalizedLabel = "inches";
                    return true;
                case "ft":
                case "foot":
                case "feet":
                    directRhinoUnit = UnitSystem.Feet;
                    metersPerUnit = 0.3048;
                    normalizedLabel = "feet";
                    return true;
                case "yd":
                case "yard":
                case "yards":
                    directRhinoUnit = UnitSystem.Yards;
                    metersPerUnit = 0.9144;
                    normalizedLabel = "yards";
                    return true;
                case "mi":
                case "mile":
                case "miles":
                    directRhinoUnit = UnitSystem.Miles;
                    metersPerUnit = 1609.344;
                    normalizedLabel = "miles";
                    return true;
                case "us_survey_feet":
                case "ussurveyfeet":
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters;
                    normalizedLabel = "us_survey_feet";
                    return true;
                case "us_survey_inches":
                case "ussurveyinch":
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters / 12.0;
                    normalizedLabel = "us_survey_inches";
                    return true;
                case "us_survey_yards":
                case "ussurveyyard":
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters * 3.0;
                    normalizedLabel = "us_survey_yards";
                    return true;
                case "us_survey_miles":
                case "ussurveymile":
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters * 5280.0;
                    normalizedLabel = "us_survey_miles";
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryResolveImportTargetUnitsBySourceTag(
            bool isStandalone3dm,
            UnitSystem? liveRhinoUnit,
            double? liveMetersPerCustomUnit,
            string? requestedTargetUnits,
            string sourceUnitTag,
            out UnitSystem targetRhinoUnit,
            out string targetLabel,
            out double unitScale,
            out CadApiResponse? error)
        {
            if (!TryParsePureUnitTag(
                sourceUnitTag,
                out var directSourceRhino,
                out var metersPerSource,
                out _))
            {
                targetRhinoUnit = UnitSystem.None;
                targetLabel = string.Empty;
                unitScale = 1.0;
                error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, $"Unsupported unit tag '{sourceUnitTag}'.", 400);
                return false;
            }

            return TryResolveImportTargetUnitsCore(
                isStandalone3dm,
                liveRhinoUnit,
                liveMetersPerCustomUnit,
                requestedTargetUnits,
                directSourceRhino,
                metersPerSource,
                out targetRhinoUnit,
                out targetLabel,
                out unitScale,
                out error);
        }

        public static bool TryGetMetersPerAcadUnit(UnitsValue insunits, out double metersPerUnit, out string label)
        {
            switch (insunits)
            {
                case UnitsValue.Millimeters: metersPerUnit = 0.001; label = "millimeters"; return true;
                case UnitsValue.Centimeters: metersPerUnit = 0.01; label = "centimeters"; return true;
                case UnitsValue.Meters: metersPerUnit = 1.0; label = "meters"; return true;
                case UnitsValue.Kilometers: metersPerUnit = 1000.0; label = "kilometers"; return true;
                case UnitsValue.Inches: metersPerUnit = 0.0254; label = "inches"; return true;
                case UnitsValue.Feet: metersPerUnit = 0.3048; label = "feet"; return true;
                case UnitsValue.Yards: metersPerUnit = 0.9144; label = "yards"; return true;
                case UnitsValue.Miles: metersPerUnit = 1609.344; label = "miles"; return true;
                case UnitsValue.MicroInches: metersPerUnit = 0.0254e-6; label = "microinches"; return true;
                case UnitsValue.Mils: metersPerUnit = 0.0254e-3; label = "mils"; return true;
                case UnitsValue.Angstroms: metersPerUnit = 1e-10; label = "angstroms"; return true;
                case UnitsValue.Nanometers: metersPerUnit = 1e-9; label = "nanometers"; return true;
                case UnitsValue.Microns: metersPerUnit = 1e-6; label = "microns"; return true;
                case UnitsValue.Decimeters: metersPerUnit = 0.1; label = "decimeters"; return true;
                case UnitsValue.Dekameters: metersPerUnit = 10.0; label = "dekameters"; return true;
                case UnitsValue.Hectometers: metersPerUnit = 100.0; label = "hectometers"; return true;
                case UnitsValue.Gigameters: metersPerUnit = 1e9; label = "gigameters"; return true;
                case UnitsValue.Astronomical: metersPerUnit = 149597870700.0; label = "astronomical_units"; return true;
                case UnitsValue.LightYears: metersPerUnit = 9.4607304725808e15; label = "light_years"; return true;
                case UnitsValue.Parsecs: metersPerUnit = 3.085677581491367e16; label = "parsecs"; return true;
                case UnitsValue.USSurveyFeet: metersPerUnit = UsSurveyFootMeters; label = "us_survey_feet"; return true;
                case UnitsValue.USSurveyInch: metersPerUnit = UsSurveyFootMeters / 12.0; label = "us_survey_inches"; return true;
                case UnitsValue.USSurveyYard: metersPerUnit = UsSurveyFootMeters * 3.0; label = "us_survey_yards"; return true;
                case UnitsValue.USSurveyMile: metersPerUnit = UsSurveyFootMeters * 5280.0; label = "us_survey_miles"; return true;
                default:
                    metersPerUnit = 0.0;
                    label = insunits.ToString();
                    return false;
            }
        }

        public static bool TryParseExplicitUnitTag(
            string? tag,
            out UnitsValue acadInsunits,
            out UnitSystem? directRhinoUnit,
            out double metersPerUnit,
            out string normalizedLabel)
        {
            acadInsunits = UnitsValue.Undefined;
            directRhinoUnit = null;
            metersPerUnit = 0.0;
            normalizedLabel = string.Empty;
            if (string.IsNullOrWhiteSpace(tag))
            {
                return false;
            }

            switch (tag!.Trim().ToLowerInvariant())
            {
                case "mm":
                case "millimeter":
                case "millimeters":
                    acadInsunits = UnitsValue.Millimeters;
                    directRhinoUnit = UnitSystem.Millimeters;
                    metersPerUnit = 0.001;
                    normalizedLabel = "millimeters";
                    return true;
                case "cm":
                case "centimeter":
                case "centimeters":
                    acadInsunits = UnitsValue.Centimeters;
                    directRhinoUnit = UnitSystem.Centimeters;
                    metersPerUnit = 0.01;
                    normalizedLabel = "centimeters";
                    return true;
                case "m":
                case "meter":
                case "meters":
                    acadInsunits = UnitsValue.Meters;
                    directRhinoUnit = UnitSystem.Meters;
                    metersPerUnit = 1.0;
                    normalizedLabel = "meters";
                    return true;
                case "km":
                case "kilometer":
                case "kilometers":
                    acadInsunits = UnitsValue.Kilometers;
                    directRhinoUnit = UnitSystem.Kilometers;
                    metersPerUnit = 1000.0;
                    normalizedLabel = "kilometers";
                    return true;
                case "in":
                case "inch":
                case "inches":
                    acadInsunits = UnitsValue.Inches;
                    directRhinoUnit = UnitSystem.Inches;
                    metersPerUnit = 0.0254;
                    normalizedLabel = "inches";
                    return true;
                case "ft":
                case "foot":
                case "feet":
                    acadInsunits = UnitsValue.Feet;
                    directRhinoUnit = UnitSystem.Feet;
                    metersPerUnit = 0.3048;
                    normalizedLabel = "feet";
                    return true;
                case "yd":
                case "yard":
                case "yards":
                    acadInsunits = UnitsValue.Yards;
                    directRhinoUnit = UnitSystem.Yards;
                    metersPerUnit = 0.9144;
                    normalizedLabel = "yards";
                    return true;
                case "mi":
                case "mile":
                case "miles":
                    acadInsunits = UnitsValue.Miles;
                    directRhinoUnit = UnitSystem.Miles;
                    metersPerUnit = 1609.344;
                    normalizedLabel = "miles";
                    return true;
                case "us_survey_feet":
                case "ussurveyfeet":
                    acadInsunits = UnitsValue.USSurveyFeet;
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters;
                    normalizedLabel = "us_survey_feet";
                    return true;
                case "us_survey_inches":
                case "ussurveyinch":
                    acadInsunits = UnitsValue.USSurveyInch;
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters / 12.0;
                    normalizedLabel = "us_survey_inches";
                    return true;
                case "us_survey_yards":
                case "ussurveyyard":
                    acadInsunits = UnitsValue.USSurveyYard;
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters * 3.0;
                    normalizedLabel = "us_survey_yards";
                    return true;
                case "us_survey_miles":
                case "ussurveymile":
                    acadInsunits = UnitsValue.USSurveyMile;
                    directRhinoUnit = null;
                    metersPerUnit = UsSurveyFootMeters * 5280.0;
                    normalizedLabel = "us_survey_miles";
                    return true;
                default:
                    return false;
            }
        }

        public static bool TryGetMetersPerRhinoUnit(
            UnitSystem rhinoUnit,
            double? metersPerCustomUnit,
            out double metersPerUnit,
            out string label)
        {
            if (rhinoUnit == UnitSystem.CustomUnits)
            {
                if (metersPerCustomUnit.HasValue &&
                    !double.IsNaN(metersPerCustomUnit.Value) &&
                    !double.IsInfinity(metersPerCustomUnit.Value) &&
                    metersPerCustomUnit.Value > 0.0)
                {
                    metersPerUnit = metersPerCustomUnit.Value;
                    label = "custom";
                    return true;
                }

                metersPerUnit = 0.0;
                label = "custom";
                return false;
            }

            switch (rhinoUnit)
            {
                case UnitSystem.Millimeters: metersPerUnit = 0.001; label = "millimeters"; return true;
                case UnitSystem.Centimeters: metersPerUnit = 0.01; label = "centimeters"; return true;
                case UnitSystem.Meters: metersPerUnit = 1.0; label = "meters"; return true;
                case UnitSystem.Kilometers: metersPerUnit = 1000.0; label = "kilometers"; return true;
                case UnitSystem.Inches: metersPerUnit = 0.0254; label = "inches"; return true;
                case UnitSystem.Feet: metersPerUnit = 0.3048; label = "feet"; return true;
                case UnitSystem.Yards: metersPerUnit = 0.9144; label = "yards"; return true;
                case UnitSystem.Miles: metersPerUnit = 1609.344; label = "miles"; return true;
                case UnitSystem.Microns: metersPerUnit = 1e-6; label = "microns"; return true;
                case UnitSystem.Nanometers: metersPerUnit = 1e-9; label = "nanometers"; return true;
                case UnitSystem.Angstroms: metersPerUnit = 1e-10; label = "angstroms"; return true;
                case UnitSystem.Decimeters: metersPerUnit = 0.1; label = "decimeters"; return true;
                case UnitSystem.Dekameters: metersPerUnit = 10.0; label = "dekameters"; return true;
                case UnitSystem.Hectometers: metersPerUnit = 100.0; label = "hectometers"; return true;
                case UnitSystem.Gigameters: metersPerUnit = 1e9; label = "gigameters"; return true;
                case UnitSystem.Microinches: metersPerUnit = 0.0254e-6; label = "microinches"; return true;
                case UnitSystem.Mils: metersPerUnit = 0.0254e-3; label = "mils"; return true;
                case UnitSystem.AstronomicalUnits: metersPerUnit = 149597870700.0; label = "astronomical_units"; return true;
                case UnitSystem.LightYears: metersPerUnit = 9.4607304725808e15; label = "light_years"; return true;
                case UnitSystem.Parsecs: metersPerUnit = 3.085677581491367e16; label = "parsecs"; return true;
                default:
                    metersPerUnit = 0.0;
                    label = rhinoUnit.ToString();
                    return false;
            }
        }

        public static bool TryResolveSourceUnits(
            UnitsValue dbInsunits,
            string? explicitSourceUnits,
            out UnitsValue resolvedSourceInsunits,
            out double metersPerSourceUnit,
            out string sourceLabel,
            out CadApiResponse? error)
        {
            error = null;
            if (!string.IsNullOrWhiteSpace(explicitSourceUnits))
            {
                if (!TryParseExplicitUnitTag(
                    explicitSourceUnits,
                    out resolvedSourceInsunits,
                    out _,
                    out metersPerSourceUnit,
                    out sourceLabel))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Unsupported sourceUnits '{explicitSourceUnits}'.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                return true;
            }

            if (TryGetMetersPerAcadUnit(dbInsunits, out metersPerSourceUnit, out sourceLabel))
            {
                resolvedSourceInsunits = dbInsunits;
                return true;
            }

            resolvedSourceInsunits = dbInsunits;
            error = CreateMissingSourceUnitsError(dbInsunits.ToString());
            return false;
        }

        public static CadApiResponse CreateMissingSourceUnitsError(string insunitsLabel)
        {
            return CadApiResponse.Fail(
                CadErrorCode.InvalidRequest,
                $"AutoCAD drawing INSUNITS is '{insunitsLabel}'; pass explicit 'sourceUnits' (e.g., millimeters, meters, inches, feet, us_survey_feet).",
                400,
                retryable: false,
                outcome: "not_started");
        }

        public static bool TryResolveImportTargetUnits(
            bool isStandalone3dm,
            UnitSystem? liveRhinoUnit,
            double? liveMetersPerCustomUnit,
            string? requestedTargetUnits,
            UnitsValue resolvedSourceInsunits,
            double metersPerSourceUnit,
            out UnitSystem targetRhinoUnit,
            out string targetLabel,
            out double unitScale,
            out CadApiResponse? error)
        {
            UnitSystem? directSourceRhino = TryMapAcadUnitDirectToRhinoUnit(resolvedSourceInsunits, out var mappedRhino, out _)
                ? mappedRhino
                : null;
            return TryResolveImportTargetUnitsCore(
                isStandalone3dm,
                liveRhinoUnit,
                liveMetersPerCustomUnit,
                requestedTargetUnits,
                directSourceRhino,
                metersPerSourceUnit,
                out targetRhinoUnit,
                out targetLabel,
                out unitScale,
                out error);
        }

        public static bool TryResolveImportTargetUnitsCore(
            bool isStandalone3dm,
            UnitSystem? liveRhinoUnit,
            double? liveMetersPerCustomUnit,
            string? requestedTargetUnits,
            UnitSystem? directSourceRhinoUnit,
            double metersPerSourceUnit,
            out UnitSystem targetRhinoUnit,
            out string targetLabel,
            out double unitScale,
            out CadApiResponse? error)
        {
            error = null;
            unitScale = 1.0;

            if (!isStandalone3dm)
            {
                if (!liveRhinoUnit.HasValue ||
                    liveRhinoUnit.Value == UnitSystem.None ||
                    liveRhinoUnit.Value == UnitSystem.Unset)
                {
                    targetRhinoUnit = UnitSystem.None;
                    targetLabel = liveRhinoUnit?.ToString() ?? "None";
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Target live Rhino document has unit system '{targetLabel}', which cannot receive scaled CAD imports; set Rhino ModelUnitSystem first.",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                if (!TryGetMetersPerRhinoUnit(
                    liveRhinoUnit.Value,
                    liveMetersPerCustomUnit,
                    out var metersPerLiveUnit,
                    out targetLabel))
                {
                    targetRhinoUnit = liveRhinoUnit.Value;
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Target live Rhino document unit system '{liveRhinoUnit.Value}' is unsupported.",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(requestedTargetUnits))
                {
                    if (!TryParsePureUnitTag(
                        requestedTargetUnits,
                        out var requestedDirectRhino,
                        out var metersPerRequestedTarget,
                        out var requestedLabel))
                    {
                        targetRhinoUnit = liveRhinoUnit.Value;
                        error = CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"Unsupported targetUnits '{requestedTargetUnits}'.",
                            400,
                            retryable: false,
                            outcome: "not_started");
                        return false;
                    }

                    var matchesLive = (requestedDirectRhino.HasValue && requestedDirectRhino.Value == liveRhinoUnit.Value) ||
                                      Math.Abs(metersPerRequestedTarget - metersPerLiveUnit) <= 1e-12 * metersPerLiveUnit;
                    if (!matchesLive)
                    {
                        targetRhinoUnit = liveRhinoUnit.Value;
                        error = CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"Live import targetUnits '{requestedLabel}' does not match active Rhino document unit system '{targetLabel}'; omit targetUnits or target a .3dm outputPath.",
                            400,
                            retryable: false,
                            outcome: "not_started");
                        return false;
                    }
                }

                targetRhinoUnit = liveRhinoUnit.Value;
                unitScale = metersPerSourceUnit / metersPerLiveUnit;
                return true;
            }

            // Standalone .3dm mode
            if (!string.IsNullOrWhiteSpace(requestedTargetUnits))
            {
                if (!TryParsePureUnitTag(
                    requestedTargetUnits,
                    out var directRhino,
                    out var metersPerTarget,
                    out targetLabel) ||
                    !directRhino.HasValue)
                {
                    targetRhinoUnit = UnitSystem.Meters;
                    targetLabel = string.Empty;
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Unsupported .3dm targetUnits '{requestedTargetUnits}' (Rhino File3dm requires a standard Rhino UnitSystem).",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                targetRhinoUnit = directRhino.Value;
                unitScale = metersPerSourceUnit / metersPerTarget;
                return true;
            }

            // .3dm with omitted targetUnits: map non-survey directly at 1.0, or convert US survey to Meters.
            if (directSourceRhinoUnit.HasValue &&
                TryGetMetersPerRhinoUnit(directSourceRhinoUnit.Value, null, out _, out targetLabel))
            {
                targetRhinoUnit = directSourceRhinoUnit.Value;
                unitScale = 1.0;
                return true;
            }

            // US survey unit with omitted targetUnits -> File3dm Meters with exact survey-to-meter scale.
            targetRhinoUnit = UnitSystem.Meters;
            targetLabel = "meters";
            unitScale = metersPerSourceUnit;
            return true;
        }

        public static bool TryMapAcadUnitDirectToRhinoUnit(
            UnitsValue insunits,
            out UnitSystem rhinoUnit,
            out string label)
        {
            switch (insunits)
            {
                case UnitsValue.Millimeters: rhinoUnit = UnitSystem.Millimeters; label = "millimeters"; return true;
                case UnitsValue.Centimeters: rhinoUnit = UnitSystem.Centimeters; label = "centimeters"; return true;
                case UnitsValue.Meters: rhinoUnit = UnitSystem.Meters; label = "meters"; return true;
                case UnitsValue.Kilometers: rhinoUnit = UnitSystem.Kilometers; label = "kilometers"; return true;
                case UnitsValue.Inches: rhinoUnit = UnitSystem.Inches; label = "inches"; return true;
                case UnitsValue.Feet: rhinoUnit = UnitSystem.Feet; label = "feet"; return true;
                case UnitsValue.Yards: rhinoUnit = UnitSystem.Yards; label = "yards"; return true;
                case UnitsValue.Miles: rhinoUnit = UnitSystem.Miles; label = "miles"; return true;
                case UnitsValue.MicroInches: rhinoUnit = UnitSystem.Microinches; label = "microinches"; return true;
                case UnitsValue.Mils: rhinoUnit = UnitSystem.Mils; label = "mils"; return true;
                case UnitsValue.Angstroms: rhinoUnit = UnitSystem.Angstroms; label = "angstroms"; return true;
                case UnitsValue.Nanometers: rhinoUnit = UnitSystem.Nanometers; label = "nanometers"; return true;
                case UnitsValue.Microns: rhinoUnit = UnitSystem.Microns; label = "microns"; return true;
                case UnitsValue.Decimeters: rhinoUnit = UnitSystem.Decimeters; label = "decimeters"; return true;
                case UnitsValue.Dekameters: rhinoUnit = UnitSystem.Dekameters; label = "dekameters"; return true;
                case UnitsValue.Hectometers: rhinoUnit = UnitSystem.Hectometers; label = "hectometers"; return true;
                case UnitsValue.Gigameters: rhinoUnit = UnitSystem.Gigameters; label = "gigameters"; return true;
                case UnitsValue.Astronomical: rhinoUnit = UnitSystem.AstronomicalUnits; label = "astronomical_units"; return true;
                case UnitsValue.LightYears: rhinoUnit = UnitSystem.LightYears; label = "light_years"; return true;
                case UnitsValue.Parsecs: rhinoUnit = UnitSystem.Parsecs; label = "parsecs"; return true;
                default:
                    rhinoUnit = UnitSystem.None;
                    label = string.Empty;
                    return false;
            }
        }

        // --- Exact Transforms (S * M, S, S * M * S⁻¹) & Area Jacobian ---

        public static Transform CreateUniformScaleTransform(double scale)
        {
            var t = Transform.Identity;
            t.M00 = scale;
            t.M11 = scale;
            t.M22 = scale;
            return t;
        }

        public static Transform ComputeEntityDestTransform(double scale, Transform blockToWorld) =>
            CreateUniformScaleTransform(scale) * blockToWorld;

        public static Transform ComputeInsertDestTransform(double scale, Transform blockToWorld) =>
            CreateUniformScaleTransform(scale) * blockToWorld * CreateUniformScaleTransform(1.0 / scale);

        public static double ComputePlanarAreaScale(Transform destTransform, Vector3d planeNormal)
        {
            var n = NormalizeOrDefault(planeNormal, Vector3d.ZAxis);
            var refVec = Math.Abs(n.X) < 0.9 ? Vector3d.XAxis : Vector3d.YAxis;
            var u = NormalizeOrDefault(Cross(n, refVec), Vector3d.XAxis);
            var v = NormalizeOrDefault(Cross(n, u), Vector3d.YAxis);

            var au = TransformLinearVector(destTransform, u);
            var av = TransformLinearVector(destTransform, v);
            var cp = Cross(au, av);
            return Math.Sqrt((cp.X * cp.X) + (cp.Y * cp.Y) + (cp.Z * cp.Z));
        }

        private static Vector3d Cross(Vector3d a, Vector3d b) =>
            new Vector3d(
                (a.Y * b.Z) - (a.Z * b.Y),
                (a.Z * b.X) - (a.X * b.Z),
                (a.X * b.Y) - (a.Y * b.X));

        private static Vector3d NormalizeOrDefault(Vector3d v, Vector3d fallback)
        {
            var lenSq = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
            if (lenSq <= 0.0 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
            {
                return fallback;
            }

            var inv = 1.0 / Math.Sqrt(lenSq);
            return new Vector3d(v.X * inv, v.Y * inv, v.Z * inv);
        }

        public static Vector3d TransformLinearVector(Transform xf, Vector3d v)
        {
            return new Vector3d(
                xf.M00 * v.X + xf.M01 * v.Y + xf.M02 * v.Z,
                xf.M10 * v.X + xf.M11 * v.Y + xf.M12 * v.Z,
                xf.M20 * v.X + xf.M21 * v.Y + xf.M22 * v.Z);
        }

        // --- Layer Naming ---

        public static string BuildRhinoLayerPath(
            string layerPolicy,
            string targetRootLayer,
            string cadLayer,
            bool inXref,
            IReadOnlyList<string>? xrefChainNames,
            bool inPaperSpace,
            string? layoutName)
        {
            var effectiveCadLayer = AutoCadEntityQueryService.SplitXrefLayer(cadLayer);
            if (string.IsNullOrWhiteSpace(effectiveCadLayer))
            {
                effectiveCadLayer = "0";
            }

            if (string.Equals(layerPolicy, "flat", StringComparison.Ordinal))
            {
                return string.IsNullOrWhiteSpace(targetRootLayer) ? effectiveCadLayer : targetRootLayer.Trim();
            }

            var segments = new List<string>();
            if (string.Equals(layerPolicy, "prefix_root", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(targetRootLayer))
            {
                segments.Add(targetRootLayer.Trim());
            }

            if (inPaperSpace && !string.IsNullOrWhiteSpace(layoutName))
            {
                segments.Add("Layout");
                segments.Add(layoutName!.Trim());
            }

            if (inXref && xrefChainNames != null)
            {
                foreach (var xn in xrefChainNames)
                {
                    if (!string.IsNullOrWhiteSpace(xn))
                    {
                        segments.Add(xn.Trim());
                    }
                }
            }

            segments.Add(effectiveCadLayer);
            return string.Join("::", segments);
        }

        // --- Lossless Attribute Transport ---

        public static string SerializeAttributesJson(IReadOnlyList<CadImportAttributeEntry> attrs)
        {
            return JsonSerializer.Serialize(attrs ?? Array.Empty<CadImportAttributeEntry>(), AttrJsonOptions);
        }

        public static bool TryDeserializeAttributesJson(string? json, out List<CadImportAttributeEntry> attrs)
        {
            attrs = new List<CadImportAttributeEntry>();
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            try
            {
                var parsed = JsonSerializer.Deserialize<List<CadImportAttributeEntry>>(json!, AttrJsonOptions);
                if (parsed == null)
                {
                    return false;
                }

                attrs = parsed;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static Dictionary<string, string> BuildImportedUserStrings(
            IReadOnlyDictionary<string, string> systemStamps,
            IReadOnlyList<KeyValuePair<string, string>> ordinaryUserPairs,
            IReadOnlyList<CadImportAttributeEntry> blockAttributes)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var importedOrdinaryKeys = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var kv in ordinaryUserPairs)
            {
                if (!string.IsNullOrEmpty(kv.Key) &&
                    !kv.Key.StartsWith("rook_", StringComparison.OrdinalIgnoreCase))
                {
                    result[kv.Key] = kv.Value ?? string.Empty;
                    importedOrdinaryKeys.Add(kv.Key);
                }
            }

            if (importedOrdinaryKeys.Count > 0)
            {
                result["rook_cad_imported_keys"] = JsonSerializer.Serialize(importedOrdinaryKeys);
            }

            if (blockAttributes.Count > 0)
            {
                result["rook_cad_attrs_json"] = SerializeAttributesJson(blockAttributes);

                var tagCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in blockAttributes)
                {
                    if (!string.IsNullOrEmpty(a.Tag))
                    {
                        tagCounts[a.Tag] = tagCounts.TryGetValue(a.Tag, out var c) ? c + 1 : 1;
                    }
                }

                foreach (var a in blockAttributes)
                {
                    if (!string.IsNullOrEmpty(a.Tag) && tagCounts[a.Tag] == 1)
                    {
                        result["rook_cad_attr_" + a.Tag] = a.Value ?? string.Empty;
                    }
                }
            }

            foreach (var kv in systemStamps)
            {
                result[kv.Key] = kv.Value;
            }

            return result;
        }

        public static HashSet<string> ComputeKeysToClearOnReplace(IReadOnlyDictionary<string, string> existingUserStrings)
        {
            var keysToClear = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingUserStrings == null || existingUserStrings.Count == 0)
            {
                return keysToClear;
            }

            var prevImportedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingUserStrings.TryGetValue("rook_cad_imported_keys", out var prevJson) &&
                !string.IsNullOrWhiteSpace(prevJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(prevJson);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var elem in doc.RootElement.EnumerateArray())
                        {
                            if (elem.ValueKind == JsonValueKind.String)
                            {
                                var k = elem.GetString();
                                if (!string.IsNullOrEmpty(k))
                                {
                                    prevImportedKeys.Add(k!);
                                }
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }

            foreach (var k in existingUserStrings.Keys)
            {
                if (string.IsNullOrEmpty(k))
                {
                    continue;
                }

                if (k.StartsWith("rook_", StringComparison.OrdinalIgnoreCase) || prevImportedKeys.Contains(k))
                {
                    keysToClear.Add(k);
                }
            }

            return keysToClear;
        }

        public static Dictionary<string, string> MergeReplacedUserStrings(
            IReadOnlyDictionary<string, string> existingUserStrings,
            IReadOnlyDictionary<string, string> incomingUserStrings)
        {
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            var keysToClear = ComputeKeysToClearOnReplace(existingUserStrings);
            if (existingUserStrings != null)
            {
                foreach (var kv in existingUserStrings)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && !keysToClear.Contains(kv.Key))
                    {
                        merged[kv.Key] = kv.Value ?? string.Empty;
                    }
                }
            }

            if (incomingUserStrings != null)
            {
                foreach (var kv in incomingUserStrings)
                {
                    if (!string.IsNullOrEmpty(kv.Key))
                    {
                        merged[kv.Key] = kv.Value ?? string.Empty;
                    }
                }
            }

            return merged;
        }

        // --- GUID Reconciliation Planner ---

        public static ReconciliationPlan PlanIdentityReconciliation(
            IReadOnlyList<ReconciliationExistingObject> existingObjects,
            IReadOnlyList<(int PartIndex, string GeometryClass)> incomingParts)
        {
            var plan = new ReconciliationPlan();
            var byPartIndex = new Dictionary<int, List<ReconciliationExistingObject>>();
            foreach (var existing in existingObjects.OrderBy(e => e.ObjectId))
            {
                if (!byPartIndex.TryGetValue(existing.PartIndex, out var list))
                {
                    list = new List<ReconciliationExistingObject>();
                    byPartIndex[existing.PartIndex] = list;
                }

                list.Add(existing);
            }

            var incomingByPart = new Dictionary<int, string>();
            foreach (var inc in incomingParts)
            {
                incomingByPart[inc.PartIndex] = inc.GeometryClass;
            }

            var matchedOldParts = new HashSet<int>();
            foreach (var inc in incomingParts.OrderBy(p => p.PartIndex))
            {
                if (byPartIndex.TryGetValue(inc.PartIndex, out var list) && list.Count > 0)
                {
                    var keeper = list[0];
                    matchedOldParts.Add(inc.PartIndex);
                    for (var i = 1; i < list.Count; i++)
                    {
                        plan.DuplicateDeletions.Add(list[i].ObjectId);
                    }

                    var inPlace = string.Equals(keeper.GeometryClass, inc.GeometryClass, StringComparison.Ordinal);
                    if (inPlace)
                    {
                        plan.Matches.Add((inc.PartIndex, keeper.ObjectId, true));
                    }
                    else
                    {
                        plan.Deletions.Add(keeper.ObjectId);
                        plan.Additions.Add(inc.PartIndex);
                    }
                }
                else
                {
                    plan.Additions.Add(inc.PartIndex);
                }
            }

            foreach (var kv in byPartIndex.OrderBy(k => k.Key))
            {
                if (matchedOldParts.Contains(kv.Key))
                {
                    continue;
                }

                foreach (var obj in kv.Value)
                {
                    plan.Deletions.Add(obj.ObjectId);
                }
            }

            return plan;
        }

        // --- Periodic & Clamped NURBS Spec Builder ---

        public static bool TryBuildPeriodicNurbsSpec(
            int degree,
            bool isRational,
            IReadOnlyList<Point3d> rawPoints,
            IReadOnlyList<double> rawWeights,
            IReadOnlyList<double> rawKnots,
            out PeriodicNurbsSpec spec,
            out bool requiresInterpolation,
            out string? errorReason)
        {
            spec = default;
            requiresInterpolation = false;
            errorReason = null;

            if (degree < 1 || rawPoints == null || rawPoints.Count < 2)
            {
                errorReason = "invalid_periodic_spline_data";
                return false;
            }

            var distinctCount = rawPoints.Count;
            if (rawPoints.Count > degree + 1)
            {
                var wrappedMatch = true;
                for (var i = 0; i < degree; i++)
                {
                    var tailIdx = rawPoints.Count - degree + i;
                    if (rawPoints[i].DistanceTo(rawPoints[tailIdx]) > 1e-7)
                    {
                        wrappedMatch = false;
                        break;
                    }
                }

                if (wrappedMatch)
                {
                    distinctCount = rawPoints.Count - degree;
                }
            }

            if (distinctCount < 2)
            {
                errorReason = "degenerate_periodic_spline";
                return false;
            }

            // Validate weights if rational
            var cleanWeights = new List<double>(distinctCount + degree);
            if (isRational)
            {
                if (rawWeights == null || rawWeights.Count < distinctCount)
                {
                    errorReason = "missing_periodic_spline_weights";
                    return false;
                }

                for (var i = 0; i < distinctCount; i++)
                {
                    var w = rawWeights[i];
                    if (w <= 0.0 || double.IsNaN(w) || double.IsInfinity(w))
                    {
                        errorReason = "non_positive_rational_spline_weight";
                        return false;
                    }
                }
            }

            // Check uniformity of period knot steps
            if (rawKnots != null && rawKnots.Count >= 2)
            {
                int activeStart;
                int activeCount;
                if (rawKnots.Count == distinctCount + 1)
                {
                    activeStart = 0;
                    activeCount = rawKnots.Count;
                }
                else if (rawKnots.Count >= distinctCount + 2 * degree - 1)
                {
                    activeStart = degree - 1;
                    activeCount = distinctCount + 1;
                    if (rawKnots.Count == rawPoints.Count + degree + 1 ||
                        rawKnots.Count == distinctCount + 2 * degree + 1)
                    {
                        activeStart = degree;
                    }
                }
                else
                {
                    activeStart = 0;
                    activeCount = rawKnots.Count;
                }

                if (activeCount >= 3 && activeStart + activeCount <= rawKnots.Count)
                {
                    var expectedStep = rawKnots[activeStart + 1] - rawKnots[activeStart];
                    if (expectedStep <= 0.0 || double.IsNaN(expectedStep) || double.IsInfinity(expectedStep))
                    {
                        requiresInterpolation = true;
                        errorReason = "non_uniform_periodic_spline";
                        return false;
                    }

                    for (var i = 1; i < activeCount - 1; i++)
                    {
                        var step = rawKnots[activeStart + i + 1] - rawKnots[activeStart + i];
                        if (Math.Abs(step - expectedStep) > 1e-6 * Math.Max(1.0, expectedStep))
                        {
                            requiresInterpolation = true;
                            errorReason = "non_uniform_periodic_spline";
                            return false;
                        }
                    }
                }
            }

            var wrappedPoints = new List<Point3d>(distinctCount + degree);
            for (var i = 0; i < distinctCount + degree; i++)
            {
                var idx = i % distinctCount;
                wrappedPoints.Add(rawPoints[idx]);
                if (isRational)
                {
                    cleanWeights.Add(rawWeights![idx]);
                }
            }

            // Rhino openNURBS knot count = order + cv_count - 2 = (degree + 1) + (distinctCount + degree) - 2 = distinctCount + 2 * degree - 1.
            var knotCount = distinctCount + (2 * degree) - 1;
            var uniformKnots = new List<double>(knotCount);
            for (var i = 0; i < knotCount; i++)
            {
                uniformKnots.Add(i);
            }

            spec = new PeriodicNurbsSpec
            {
                Degree = degree,
                IsRational = isRational,
                DistinctCount = distinctCount,
                ControlPoints = wrappedPoints,
                Weights = cleanWeights,
                UniformKnots = uniformKnots,
            };
            return true;
        }

        public static NurbsCurve BuildRhinoPeriodicNurbsCurve(PeriodicNurbsSpec spec, Transform destTransform)
        {
            var nc = new NurbsCurve(3, spec.IsRational, spec.Degree + 1, spec.ControlPoints.Count);
            for (var i = 0; i < spec.ControlPoints.Count; i++)
            {
                var pt = spec.ControlPoints[i];
                pt.Transform(destTransform);
                if (spec.IsRational)
                {
                    nc.Points.SetPoint(i, pt, spec.Weights[i]);
                }
                else
                {
                    nc.Points.SetPoint(i, pt);
                }
            }

            for (var i = 0; i < Math.Min(nc.Knots.Count, spec.UniformKnots.Count); i++)
            {
                nc.Knots[i] = spec.UniformKnots[i];
            }

            return nc;
        }

        // --- Hatch Containment Depth & HatchStyle Classifier ---

        public static ClassifiedHatchLoops ClassifyHatchLoopsByStyle(
            IReadOnlyList<(IReadOnlyList<(double X, double Y)> Polygon, double SignedArea)> loopPolygons,
            HatchStyle style)
        {
            var mapped = style switch
            {
                HatchStyle.Ignore => CadHatchLoopStyle.Ignore,
                HatchStyle.Outer => CadHatchLoopStyle.Outer,
                _ => CadHatchLoopStyle.Normal,
            };
            return ClassifyHatchLoopsByLoopStyle(loopPolygons, mapped);
        }

        public static ClassifiedHatchLoops ClassifyHatchLoopsByLoopStyle(
            IReadOnlyList<(IReadOnlyList<(double X, double Y)> Polygon, double SignedArea)> loopPolygons,
            CadHatchLoopStyle style)
        {
            var result = new ClassifiedHatchLoops();
            var n = loopPolygons.Count;
            if (n == 0)
            {
                return result;
            }

            var absAreas = new double[n];
            var sortedIndices = Enumerable.Range(0, n).ToList();
            for (var i = 0; i < n; i++)
            {
                absAreas[i] = Math.Abs(loopPolygons[i].SignedArea);
            }

            sortedIndices.Sort((a, b) => absAreas[b].CompareTo(absAreas[a]));

            var immediateParent = new int[n];
            var depth = new int[n];
            for (var i = 0; i < n; i++)
            {
                immediateParent[i] = -1;
            }

            for (var si = 0; si < sortedIndices.Count; si++)
            {
                var child = sortedIndices[si];
                var polyChild = loopPolygons[child].Polygon;
                if (polyChild.Count == 0)
                {
                    continue;
                }

                var probe = polyChild[0];
                var bestParent = -1;
                for (var sj = si - 1; sj >= 0; sj--)
                {
                    var candParent = sortedIndices[sj];
                    if (absAreas[candParent] <= absAreas[child] + 1e-12)
                    {
                        continue;
                    }

                    if (AutoCadSlice4aHelpers.IsPointInPolygon2d(probe.X, probe.Y, loopPolygons[candParent].Polygon))
                    {
                        bestParent = candParent;
                        break;
                    }
                }

                immediateParent[child] = bestParent;
                depth[child] = bestParent >= 0 ? depth[bestParent] + 1 : 0;
            }

            foreach (var idx in sortedIndices)
            {
                var d = depth[idx];
                switch (style)
                {
                    case CadHatchLoopStyle.Ignore:
                        if (d == 0)
                        {
                            result.OuterLoopIndices.Add(idx);
                            result.OuterToInnerLoopIndices[idx] = new List<int>();
                        }
                        else
                        {
                            result.DroppedLoopCount++;
                        }

                        break;

                    case CadHatchLoopStyle.Outer:
                        if (d == 0)
                        {
                            result.OuterLoopIndices.Add(idx);
                            result.OuterToInnerLoopIndices[idx] = new List<int>();
                        }
                        else if (d == 1 && immediateParent[idx] >= 0 && result.OuterToInnerLoopIndices.TryGetValue(immediateParent[idx], out var innerListOuter))
                        {
                            innerListOuter.Add(idx);
                        }
                        else
                        {
                            result.DroppedLoopCount++;
                        }

                        break;

                    case CadHatchLoopStyle.Normal:
                    default:
                        if (d % 2 == 0)
                        {
                            result.OuterLoopIndices.Add(idx);
                            result.OuterToInnerLoopIndices[idx] = new List<int>();
                        }
                        else if (immediateParent[idx] >= 0 && result.OuterToInnerLoopIndices.TryGetValue(immediateParent[idx], out var innerListNormal))
                        {
                            innerListNormal.Add(idx);
                        }
                        else
                        {
                            result.DroppedLoopCount++;
                        }

                        break;
                }
            }

            return result;
        }

        // --- Diff Normalization, Area Tolerance, Ownership, Split-Hatch Consolidation & Incomplete Scope ---

        public static string NormalizeEntityType(string? rawType)
        {
            if (string.IsNullOrWhiteSpace(rawType))
            {
                return "other";
            }

            switch (rawType!.Trim().ToLowerInvariant())
            {
                case "curve":
                case "line":
                case "polyline":
                case "polyline2d":
                case "polyline3d":
                case "arc":
                case "circle":
                case "ellipse":
                case "spline":
                case "extrusion":
                    return "curve";
                case "hatch":
                    return "hatch";
                case "text":
                case "mtext":
                case "dbtext":
                case "annotation":
                case "textentity":
                    return "text";
                case "block":
                case "blockreference":
                case "instanceobject":
                case "instancereference":
                    return "block";
                case "point":
                case "dbpoint":
                    return "point";
                case "mesh":
                case "solid":
                case "trace":
                case "face":
                    return "mesh";
                case "brep":
                case "surface":
                    return "brep";
                default:
                    return rawType.Trim().ToLowerInvariant();
            }
        }

        public static string NormalizeDiffText(string? text, bool caseSensitive, bool normalizeWhitespace)
        {
            var s = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
            if (normalizeWhitespace)
            {
                var sb = new StringBuilder(s.Length);
                var prevWs = false;
                foreach (var ch in s)
                {
                    if (char.IsWhiteSpace(ch))
                    {
                        if (!prevWs)
                        {
                            sb.Append(' ');
                            prevWs = true;
                        }
                    }
                    else
                    {
                        sb.Append(ch);
                        prevWs = false;
                    }
                }

                s = sb.ToString().Trim();
            }

            if (!caseSensitive)
            {
                s = s.ToLowerInvariant();
            }

            return s;
        }

        public static bool IsAreaMismatch(
            double rhinoArea,
            double cadArea,
            double areaRelativeTolerance,
            double areaAbsoluteTolerance,
            out double delta)
        {
            delta = Math.Abs(cadArea - rhinoArea);
            var maxArea = Math.Max(cadArea, rhinoArea);
            var threshold = Math.Max(areaAbsoluteTolerance, areaRelativeTolerance * maxArea);
            return delta > threshold;
        }

        public static string? ResolveExplicitLayerOwner(
            string? layerName,
            IReadOnlyDictionary<string, string>? layerRules)
        {
            if (string.IsNullOrWhiteSpace(layerName) || layerRules == null || layerRules.Count == 0)
            {
                return null;
            }

            var candidates = new List<(string Pattern, string Owner, bool IsExact)>();
            foreach (var kv in layerRules)
            {
                var pat = kv.Key ?? string.Empty;
                var owner = kv.Value ?? "shared";
                if (string.Equals(pat, layerName, StringComparison.OrdinalIgnoreCase))
                {
                    candidates.Add((pat, owner, true));
                }
                else if (AutoCadEntityQueryService.MatchesGlob(layerName, pat))
                {
                    candidates.Add((pat, owner, false));
                }
            }

            if (candidates.Count == 0)
            {
                return null;
            }

            candidates.Sort((a, b) =>
            {
                var exactCmp = b.IsExact.CompareTo(a.IsExact);
                if (exactCmp != 0)
                {
                    return exactCmp;
                }

                var lenCmp = b.Pattern.Length.CompareTo(a.Pattern.Length);
                if (lenCmp != 0)
                {
                    return lenCmp;
                }

                return string.Compare(a.Pattern, b.Pattern, StringComparison.OrdinalIgnoreCase);
            });

            return candidates[0].Owner;
        }

        public static void ResolveEffectiveOwnership(
            string? rhinoLayer,
            string? cadLayer,
            CadDiffOwnershipManifest? manifest,
            out string effectiveOwner,
            out bool hasConflict,
            out IReadOnlyList<string>? conflictingOwners)
        {
            ResolveGroupEffectiveOwnership(
                rhinoLayer != null ? new[] { rhinoLayer } : Array.Empty<string>(),
                cadLayer != null ? new[] { cadLayer } : Array.Empty<string>(),
                manifest,
                out effectiveOwner,
                out hasConflict,
                out conflictingOwners);
        }

        public static void ResolveGroupEffectiveOwnership(
            IReadOnlyList<string?> rhinoLayers,
            IReadOnlyList<string?> cadLayers,
            CadDiffOwnershipManifest? manifest,
            out string effectiveOwner,
            out bool hasConflict,
            out IReadOnlyList<string>? conflictingOwners)
        {
            var rExplicit = new List<string>();
            if (rhinoLayers != null)
            {
                foreach (var rl in rhinoLayers)
                {
                    var resolved = ResolveExplicitLayerOwner(rl, manifest?.Layers);
                    if (resolved != null && !rExplicit.Any(x => string.Equals(x, resolved, StringComparison.OrdinalIgnoreCase)))
                    {
                        rExplicit.Add(resolved);
                    }
                }
            }

            var cExplicit = new List<string>();
            if (cadLayers != null)
            {
                foreach (var cl in cadLayers)
                {
                    var resolved = ResolveExplicitLayerOwner(cl, manifest?.Layers);
                    if (resolved != null && !cExplicit.Any(x => string.Equals(x, resolved, StringComparison.OrdinalIgnoreCase)))
                    {
                        cExplicit.Add(resolved);
                    }
                }
            }

            // "ignored" short-circuits findings FIRST on either side.
            if (rExplicit.Any(o => string.Equals(o, "ignored", StringComparison.OrdinalIgnoreCase)) ||
                cExplicit.Any(o => string.Equals(o, "ignored", StringComparison.OrdinalIgnoreCase)))
            {
                effectiveOwner = "ignored";
                hasConflict = false;
                conflictingOwners = null;
                return;
            }

            var allDistinct = new List<string>();
            foreach (var o in rExplicit.Concat(cExplicit))
            {
                if (!allDistinct.Any(x => string.Equals(x, o, StringComparison.OrdinalIgnoreCase)))
                {
                    allDistinct.Add(o);
                }
            }

            if (allDistinct.Count > 1)
            {
                allDistinct.Sort(StringComparer.OrdinalIgnoreCase);
                effectiveOwner = "conflict";
                hasConflict = true;
                conflictingOwners = allDistinct;
                return;
            }

            if (allDistinct.Count == 1)
            {
                effectiveOwner = allDistinct[0];
                hasConflict = false;
                conflictingOwners = null;
                return;
            }

            effectiveOwner = manifest?.DefaultOwner ?? "shared";
            hasConflict = false;
            conflictingOwners = null;
        }

        public static IReadOnlyList<SplitHatchConsolidationGroupResult> ValidateAndConsolidateSplitHatchGroups(
            IEnumerable<SplitHatchConsolidationItem> items)
        {
            var results = new List<SplitHatchConsolidationGroupResult>();
            foreach (var grp in items.GroupBy(i => i.GroupKey, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var list = grp.OrderBy(i => i.PartIndex).ToList();
                var counts = list.Select(i => i.PartCount).Distinct().ToList();
                if (counts.Count != 1 || counts[0] < 1)
                {
                    results.Add(new SplitHatchConsolidationGroupResult
                    {
                        GroupKey = grp.Key,
                        IsValidCompleteSet = false,
                        ExpectedPartCount = counts.Count > 0 ? counts.Max() : 0,
                        ErrorReason = "inconsistent_part_count",
                        Items = list,
                    });
                    continue;
                }

                var expectedK = counts[0];
                var seen = new HashSet<int>();
                var hasDup = false;
                var outOfRange = false;
                foreach (var item in list)
                {
                    if (item.PartIndex < 0 || item.PartIndex >= expectedK)
                    {
                        outOfRange = true;
                    }
                    else if (!seen.Add(item.PartIndex))
                    {
                        hasDup = true;
                    }
                }

                if (hasDup)
                {
                    results.Add(new SplitHatchConsolidationGroupResult
                    {
                        GroupKey = grp.Key,
                        IsValidCompleteSet = false,
                        ExpectedPartCount = expectedK,
                        ErrorReason = "duplicate_part_index",
                        Items = list,
                    });
                    continue;
                }

                if (outOfRange || seen.Count != expectedK)
                {
                    results.Add(new SplitHatchConsolidationGroupResult
                    {
                        GroupKey = grp.Key,
                        IsValidCompleteSet = false,
                        ExpectedPartCount = expectedK,
                        ErrorReason = "missing_split_hatch_part",
                        Items = list,
                    });
                    continue;
                }

                results.Add(new SplitHatchConsolidationGroupResult
                {
                    GroupKey = grp.Key,
                    IsValidCompleteSet = true,
                    ExpectedPartCount = expectedK,
                    Items = list,
                });
            }

            return results;
        }

        public static bool ShouldSuppressAsIncompleteScope(
            bool scopeComplete,
            IReadOnlyList<CadIncompleteScopeInfo> incompleteScopes,
            string? rhinoRootSource,
            string? rhinoEntityKey,
            bool isMasterWithoutCad,
            bool isGroupWithIncompleteMember)
        {
            if (scopeComplete || incompleteScopes == null || incompleteScopes.Count == 0)
            {
                return false;
            }

            if (isMasterWithoutCad)
            {
                return true;
            }

            foreach (var inc in incompleteScopes)
            {
                if (string.IsNullOrWhiteSpace(inc.XrefChain))
                {
                    if (string.IsNullOrWhiteSpace(rhinoRootSource) ||
                        string.IsNullOrWhiteSpace(inc.RootSource) ||
                        string.Equals(rhinoRootSource, inc.RootSource, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(rhinoRootSource) &&
                         !string.IsNullOrWhiteSpace(inc.RootSource) &&
                         string.Equals(rhinoRootSource, inc.RootSource, StringComparison.OrdinalIgnoreCase) &&
                         TryParseEntityXrefPrefix(rhinoEntityKey, out var entXrefChain, out var entHandleChain) &&
                         IsChainPrefix(entXrefChain, inc.XrefChain) &&
                         (string.IsNullOrWhiteSpace(inc.InsertionHandleChain) ||
                          IsChainPrefix(entHandleChain, inc.InsertionHandleChain)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsChainPrefix(string candidate, string prefix)
        {
            if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(prefix))
            {
                return false;
            }

            return string.Equals(candidate, prefix, StringComparison.OrdinalIgnoreCase) ||
                   candidate.StartsWith(prefix + ">", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseEntityXrefPrefix(
            string? entityKey,
            out string xrefChain,
            out string handleChain)
        {
            xrefChain = string.Empty;
            handleChain = string.Empty;
            if (string.IsNullOrWhiteSpace(entityKey) ||
                !entityKey!.StartsWith("xref:", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var rest = entityKey.Substring("xref:".Length);
            var atIdx = rest.IndexOf('@');
            if (atIdx <= 0)
            {
                return false;
            }

            xrefChain = rest.Substring(0, atIdx);
            var afterAt = rest.Substring(atIdx + 1);
            var endIdx = afterAt.IndexOfAny(new[] { '/', ':' });
            handleChain = endIdx >= 0 ? afterAt.Substring(0, endIdx) : afterAt;
            return !string.IsNullOrWhiteSpace(xrefChain);
        }
    }
}
