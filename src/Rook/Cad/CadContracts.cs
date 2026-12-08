using System;
using System.Collections.Generic;

namespace Rook.Cad
{
    public enum CadErrorCode
    {
        None,
        RookCadUnavailable,
        NotRhinoInsideAutoCad,
        AutoCadUnavailable,
        NoActiveDocument,
        InvalidRequest,
        HostReadOnly,
        AutoCadNotIdle,
        AutoCadOperationTimeout,
        ModalDialogBlocking,
        EntityNotFound,
        LayoutNotActive,
        DocumentMismatch,
        InternalError
    }

    public enum CadOpClass
    {
        ReadOnly,
        UiSync,
        HostMutation
    }

    public enum CadWritePolicyMode
    {
        ReadOnly,
        ReadWrite
    }

    public static class CadWritePolicy
    {
        public const string AllowHostWritesEnvVar = "ROOK_CAD_ALLOW_HOST_WRITES";

        public static bool IsHostWriteAllowed(Func<string, string?>? envReader = null)
        {
            var reader = envReader ?? Environment.GetEnvironmentVariable;
            var raw = reader(AllowHostWritesEnvVar);
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            var trimmed = raw!.Trim();
            return string.Equals(trimmed, "1", StringComparison.Ordinal) ||
                   string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase);
        }

        public static string EffectiveMode(bool allowWrites)
        {
            return allowWrites ? "read_write" : "read_only";
        }
    }

    public sealed class CadDiagnosticContext
    {
        public string Operation { get; set; } = string.Empty;

        public string CorrelationId { get; set; } = Guid.NewGuid().ToString("N");

        public bool? ObservedRhinoInside { get; set; }
    }

    public sealed class CadOpenDocumentSummary
    {
        public string DocumentKey { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public bool Active { get; set; }

        public bool? Modified { get; set; }

        public bool NeverSaved { get; set; }

        public bool ReadOnly { get; set; }
    }

    public sealed class CadModalDialogInfo
    {
        public string HwndHex { get; set; } = string.Empty;

        public string ClassName { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Category { get; set; } = "unknown";
    }

    public sealed class CadModalState
    {
        public bool ModalDetected { get; set; }

        public bool Partial { get; set; }

        public IReadOnlyList<CadModalDialogInfo> Dialogs { get; set; } =
            Array.Empty<CadModalDialogInfo>();
    }

    public sealed class CadCommandState
    {
        public bool Available { get; set; }

        public int? CmdActive { get; set; }

        public string? CmdNames { get; set; }
    }

    public sealed class CadStatusResponse
    {
        public bool Available { get; set; }

        public string ModuleState { get; set; } = "not_attempted";

        public string ModuleSource { get; set; } = "core-fallback";

        public string HostProcess { get; set; } = string.Empty;

        public string ClrVersion { get; set; } = string.Empty;

        public bool RhinoInside { get; set; }

        public string? AutoCadVersion { get; set; }

        public string? RhinoInsideAutoCadVersion { get; set; }

        public string? RhinoVersion { get; set; }

        public string WritePolicy { get; set; } = "read_only";

        public bool Degraded { get; set; }

        public string? DegradedReason { get; set; }

        public string? ObservedUtc { get; set; }

        public IReadOnlyList<CadOpenDocumentSummary> OpenDocuments { get; set; } =
            Array.Empty<CadOpenDocumentSummary>();

        public CadOpenDocumentSummary? ActiveDocument { get; set; }

        public CadCommandState CommandState { get; set; } = new CadCommandState();

        public CadModalState ModalState { get; set; } = new CadModalState();

        public string? ReasonCode { get; set; }

        public string? Message { get; set; }
    }

    public sealed class CadActiveDocumentResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public int OpenDocumentCount { get; set; }

        public string WritePolicy { get; set; } = "read_only";

        public string? ObservedUtc { get; set; }
    }

    public sealed class CadXrefsRequest
    {
        public string? DocumentKey { get; set; }

        public bool IncludeGhosts { get; set; }

        public bool IncludeInsertions { get; set; } = true;

        public int Limit { get; set; } = 200;

        public int Offset { get; set; }

        public int MaxInsertionsPerXref { get; set; } = 200;
    }

    public sealed class CadXrefInsertionInfo
    {
        public string Handle { get; set; } = string.Empty;

        public string OwnerSpace { get; set; } = string.Empty;

        public string Layer { get; set; } = string.Empty;

        public double[] InsertionPoint { get; set; } = Array.Empty<double>();

        public double Rotation { get; set; }

        public double[] Scale { get; set; } = Array.Empty<double>();

        public double[] Transform { get; set; } = Array.Empty<double>();
    }

    public sealed class CadXrefNodeInfo
    {
        public string Name { get; set; } = string.Empty;

        public string Path { get; set; } = string.Empty;

        public string ResolvedPath { get; set; } = string.Empty;

        public string PathType { get; set; } = "none";

        public string ReferenceType { get; set; } = "attach";

        public string Status { get; set; } = "unknown";

        public bool IsNested { get; set; }

        public IReadOnlyList<string> ParentNames { get; set; } = Array.Empty<string>();

        public IReadOnlyList<string> ChildNames { get; set; } = Array.Empty<string>();

        public int? TotalInsertions { get; set; }

        public bool? InsertionsTruncated { get; set; }

        public IReadOnlyList<CadXrefInsertionInfo> Insertions { get; set; } =
            Array.Empty<CadXrefInsertionInfo>();
    }

    public sealed class CadXrefsResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public int XrefCount { get; set; }

        public int TotalXrefs { get; set; }

        public bool Truncated { get; set; }

        public IReadOnlyList<CadXrefNodeInfo> Xrefs { get; set; } = Array.Empty<CadXrefNodeInfo>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadEntityIdentity
    {
        public string Source { get; set; } = "autocad";

        public string DocumentKey { get; set; } = string.Empty;

        public string SourceDwgPath { get; set; } = string.Empty;

        public string Handle { get; set; } = string.Empty;

        public bool InXref { get; set; }

        public string? HostXrefName { get; set; }

        public string? HostXrefHandle { get; set; }

        public string Space { get; set; } = string.Empty;

        public string EntityKey { get; set; } = string.Empty;
    }

    public sealed class CadBoundingBox
    {
        public double[] Min { get; set; } = Array.Empty<double>();

        public double[] Max { get; set; } = Array.Empty<double>();
    }

    public sealed class CadXdataEntry
    {
        public int TypeCode { get; set; }

        public string Value { get; set; } = string.Empty;
    }

    public sealed class CadXdataAppRecord
    {
        public string AppName { get; set; } = string.Empty;

        public IReadOnlyList<CadXdataEntry> Entries { get; set; } = Array.Empty<CadXdataEntry>();
    }

    public sealed class CadEntityRecord
    {
        public CadEntityIdentity Identity { get; set; } = new CadEntityIdentity();

        public string EntityType { get; set; } = string.Empty;

        public string Layer { get; set; } = string.Empty;

        public string EffectiveLayer { get; set; } = string.Empty;

        public string Color { get; set; } = string.Empty;

        public string Linetype { get; set; } = string.Empty;

        public CadBoundingBox? Bounds { get; set; }

        public string? Text { get; set; }

        public double? Area { get; set; }

        public double? Length { get; set; }

        public bool? Closed { get; set; }

        public string? PatternName { get; set; }

        public string? BlockName { get; set; }

        public IReadOnlyDictionary<string, string>? Attributes { get; set; }

        public IReadOnlyList<CadXdataAppRecord>? Xdata { get; set; }
    }

    public sealed class CadQueryEntitiesRequest
    {
        public string? DocumentKey { get; set; }

        public IReadOnlyList<string>? Types { get; set; }

        public IReadOnlyList<string>? Layers { get; set; }

        public IReadOnlyList<string>? Spaces { get; set; }

        public bool IncludeXrefs { get; set; } = true;

        public IReadOnlyList<string>? XrefNames { get; set; }

        public string? XdataApp { get; set; }

        public string? XdataKey { get; set; }

        public bool IncludeXdata { get; set; }

        public bool IncludeGeometrySummary { get; set; } = true;

        public int Limit { get; set; } = 200;

        public int Offset { get; set; }
    }

    public sealed class CadQueryEntitiesResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public int TotalMatched { get; set; }

        public int ReturnedCount { get; set; }

        public int Offset { get; set; }

        public int Limit { get; set; }

        public bool Truncated { get; set; }

        public IReadOnlyList<string> XrefsTraversed { get; set; } = Array.Empty<string>();

        public IReadOnlyList<CadEntityRecord> Entities { get; set; } = Array.Empty<CadEntityRecord>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadEntityInfoRequest
    {
        public string Handle { get; set; } = string.Empty;

        public string? DocumentKey { get; set; }

        public string? HostXrefName { get; set; }

        public string? HostXrefHandle { get; set; }

        public string? Space { get; set; }
    }

    public sealed class CadEntityInfoResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public CadEntityRecord Entity { get; set; } = new CadEntityRecord();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadCaptureRequest
    {
        public string? DocumentKey { get; set; }

        public int Width { get; set; } = 1280;

        public int Height { get; set; } = 720;

        public string? Layout { get; set; }
    }

    public sealed class CadCaptureResponse
    {
        public string FilePath { get; set; } = string.Empty;

        public int Width { get; set; }

        public int Height { get; set; }

        public string Format { get; set; } = "png";

        public string ActiveLayout { get; set; } = string.Empty;

        public bool TileMode { get; set; }

        public string DocumentKey { get; set; } = string.Empty;

        public string DocumentName { get; set; } = string.Empty;

        public string ObservedUtc { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;
    }

    public sealed class CadSelectEntitiesRequest
    {
        public string? DocumentKey { get; set; }

        public IReadOnlyList<string> Handles { get; set; } = Array.Empty<string>();

        public bool Zoom { get; set; }

        public double PaddingFactor { get; set; } = 1.15;
    }

    public sealed class CadSelectEntitiesResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public int SelectedCount { get; set; }

        public IReadOnlyList<string> ResolvedHandles { get; set; } = Array.Empty<string>();

        public IReadOnlyList<string> UnresolvedHandles { get; set; } = Array.Empty<string>();

        public bool Zoomed { get; set; }

        public CadBoundingBox? ZoomBounds { get; set; }

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadClearSelectionRequest
    {
        public string? DocumentKey { get; set; }
    }

    public sealed class CadClearSelectionResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public bool Cleared { get; set; }

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadZoomRequest
    {
        public string? DocumentKey { get; set; }

        public string Mode { get; set; } = "extents";

        public IReadOnlyList<string>? Handles { get; set; }

        public double[]? Min { get; set; }

        public double[]? Max { get; set; }

        public double PaddingFactor { get; set; } = 1.15;
    }

    public sealed class CadZoomResponse
    {
        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public string Mode { get; set; } = "extents";

        public CadBoundingBox? Bounds { get; set; }

        public string ActiveLayout { get; set; } = string.Empty;

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadApiResponse
    {
        public bool Success { get; set; }

        public object? Data { get; set; }

        public CadErrorCode ErrorCode { get; set; }

        public string? Message { get; set; }

        public int HttpStatus { get; set; } = 200;

        public static CadApiResponse Ok(object? data, int httpStatus = 200)
        {
            return new CadApiResponse
            {
                Success = true,
                Data = data,
                ErrorCode = CadErrorCode.None,
                HttpStatus = httpStatus
            };
        }

        public static CadApiResponse Fail(
            CadErrorCode errorCode,
            string message,
            int httpStatus = 400,
            object? details = null)
        {
            return new CadApiResponse
            {
                Success = false,
                Data = details,
                ErrorCode = errorCode,
                Message = message,
                HttpStatus = httpStatus
            };
        }
    }
}
