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
        DocumentNotActive,
        InvalidPathPolicy,
        SameFileRequiresInPlace,
        FileNotFound,
        FileAlreadyExists,
        FileLocked,
        FileModifiedConcurrently,
        DwgOpenInEditor,
        CodePageConversionUnavailable,
        UnsupportedDwgVersion,
        DwgUnreadable,
        PartialPublication,
        OperationIdConflict,
        OperationReceiptNotFound,
        XrefNotFound,
        XrefFileNotFound,
        NestedXrefNotMutable,
        RelativePathUnavailable,
        XrefNameConflict,
        XrefCycleDetected,
        XrefPathResolutionMismatch,
        OperationInFlight,
        NoActiveRhinoDocument,
        UnsupportedGeometry,
        DwgVerificationFailed,
        EditOperationFailed,
        LayerNotFound,
        AttributeNotFound,
        ResourceLimitExceeded,
        InternalError
    }

    public readonly struct CadErrorPolicyInfo
    {
        public CadErrorPolicyInfo(bool retryable, string outcome, string recommendedNextStep)
        {
            Retryable = retryable;
            Outcome = outcome;
            RecommendedNextStep = recommendedNextStep;
        }

        public bool Retryable { get; }

        public string Outcome { get; }

        public string RecommendedNextStep { get; }
    }

    public static class CadErrorCodeExtensions
    {
        public static CadErrorPolicyInfo GetErrorPolicy(this CadErrorCode code)
        {
            return code switch
            {
                CadErrorCode.HostReadOnly => new CadErrorPolicyInfo(false, "not_started", $"Host write policy is read_only. Set {CadWritePolicy.AllowHostWritesEnvVar}=1 to opt in."),
                CadErrorCode.DocumentMismatch => new CadErrorPolicyInfo(false, "not_started", "Call GET /cad/status to inspect open documentKey values and retry with an open drawing."),
                CadErrorCode.DocumentNotActive => new CadErrorPolicyInfo(false, "not_started", "Activate the target AutoCAD drawing tab or omit documentKey to act on the active drawing."),
                CadErrorCode.InvalidPathPolicy => new CadErrorPolicyInfo(false, "not_started", "Provide a rooted local path without UNC shares, mapped network drives, device prefixes, alternate data streams, or symlinks/junctions."),
                CadErrorCode.InvalidRequest => new CadErrorPolicyInfo(false, "not_started", "Check request parameters against the schema and retry."),
                CadErrorCode.SameFileRequiresInPlace => new CadErrorPolicyInfo(false, "not_started", "Pass inPlace=true without outputPath to recover a file in place."),
                CadErrorCode.FileNotFound => new CadErrorPolicyInfo(false, "not_started", "Verify the source .dwg file and output parent directory exist."),
                CadErrorCode.FileAlreadyExists => new CadErrorPolicyInfo(false, "not_started", "Choose a new outputPath or set overwrite=true."),
                CadErrorCode.FileLocked => new CadErrorPolicyInfo(true, "not_committed", "Close or release external writers/readers holding the DWG file and retry."),
                CadErrorCode.FileModifiedConcurrently => new CadErrorPolicyInfo(true, "not_committed", "Re-run rookcad_dwg_health and retry once concurrent writers finish."),
                CadErrorCode.DwgOpenInEditor => new CadErrorPolicyInfo(false, "not_started", "Save/close the target DWG in AutoCAD or recover to a separate outputPath."),
                CadErrorCode.CodePageConversionUnavailable => new CadErrorPolicyInfo(false, "not_started", "Install the required Windows code page NLS tables or explicitly pass allowLossyCodePageConversion=true."),
                CadErrorCode.UnsupportedDwgVersion => new CadErrorPolicyInfo(false, "not_started", "Specify a writable targetVersion (e.g. ac1032) instead of preserve."),
                CadErrorCode.DwgUnreadable => new CadErrorPolicyInfo(false, "not_committed", "Inspect the file header or open interactively in AutoCAD RECOVER if severely damaged."),
                CadErrorCode.PartialPublication => new CadErrorPolicyInfo(false, "indeterminate", "Inspect survivingPaths immediately before issuing any further writes."),
                CadErrorCode.OperationIdConflict => new CadErrorPolicyInfo(false, "not_started", "Reuse the exact original request parameters or supply a fresh operationId."),
                CadErrorCode.OperationReceiptNotFound => new CadErrorPolicyInfo(false, "unknown_or_expired", "Call rookcad_dwg_health or rookcad_xrefs to inspect host state before issuing a new operation."),
                CadErrorCode.XrefNotFound => new CadErrorPolicyInfo(false, "not_started", "Call rookcad_xrefs to inspect exact top-level xref names."),
                CadErrorCode.XrefFileNotFound => new CadErrorPolicyInfo(false, "not_started", "Verify the target .dwg file exists at the specified path."),
                CadErrorCode.NestedXrefNotMutable => new CadErrorPolicyInfo(false, "not_started", "Modify the nested xref inside its immediate parent DWG instead of the root host."),
                CadErrorCode.RelativePathUnavailable => new CadErrorPolicyInfo(false, "not_started", "Save the host drawing on the same drive volume or use pathType='full'."),
                CadErrorCode.XrefNameConflict => new CadErrorPolicyInfo(false, "not_started", "Specify a unique 'name' that does not already exist in the host BlockTable."),
                CadErrorCode.XrefCycleDetected => new CadErrorPolicyInfo(false, "not_started", "Break the circular or overly deep (>16 levels) external reference chain before attaching or repathing."),
                CadErrorCode.XrefPathResolutionMismatch => new CadErrorPolicyInfo(false, "not_committed", "Remove shadowing files from AutoCAD support search paths or pass a unique filename."),
                CadErrorCode.AutoCadOperationTimeout => new CadErrorPolicyInfo(true, "not_started", "Retry once AutoCAD is responsive; the queued operation did not start."),
                CadErrorCode.OperationInFlight => new CadErrorPolicyInfo(false, "indeterminate", "Do NOT retry immediately; poll rookcad_operation_receipt with operationId to inspect the outcome."),
                CadErrorCode.NoActiveRhinoDocument => new CadErrorPolicyInfo(true, "not_started", "Open or activate the target Rhino document, then retry."),
                CadErrorCode.UnsupportedGeometry => new CadErrorPolicyInfo(false, "not_started", "Filter out unsupported 3D entities or set onUnsupportedGeometry='skip_and_report'."),
                CadErrorCode.DwgVerificationFailed => new CadErrorPolicyInfo(false, "not_committed", "Inspect the verification failure details; no destination file was modified."),
                CadErrorCode.EditOperationFailed => new CadErrorPolicyInfo(false, "not_committed", "Inspect details.operationIndex, details.handle, and details.targetErrorCode; transaction was rolled back cleanly."),
                CadErrorCode.LayerNotFound => new CadErrorPolicyInfo(false, "not_started", "Verify the requested Rhino layer names exist in the bound Rhino document."),
                CadErrorCode.AttributeNotFound => new CadErrorPolicyInfo(false, "not_committed", "Verify the block reference attribute tag name before retrying."),
                CadErrorCode.ResourceLimitExceeded => new CadErrorPolicyInfo(false, "not_committed", "Narrow the requested spaces, layers, or xref scope to stay within traversal resource limits."),
                CadErrorCode.AutoCadNotIdle => new CadErrorPolicyInfo(true, "not_started", "Finish or cancel the active AutoCAD command, then retry."),
                CadErrorCode.NoActiveDocument => new CadErrorPolicyInfo(true, "not_started", "Open an active AutoCAD drawing, then retry."),
                CadErrorCode.LayoutNotActive => new CadErrorPolicyInfo(false, "not_started", "Activate the target AutoCAD layout or omit 'layout' to capture the active view."),
                CadErrorCode.EntityNotFound => new CadErrorPolicyInfo(false, "not_started", "Verify the entity handle (and xref host reference if nested) via /cad/query-entities."),
                _ => new CadErrorPolicyInfo(false, "not_started", "Inspect the error message and /cad/status diagnostics."),
            };
        }

        public static string ToErrorCodeString(this CadErrorCode code)
        {
            return code switch
            {
                CadErrorCode.RookCadUnavailable => "rookcad_unavailable",
                CadErrorCode.NotRhinoInsideAutoCad => "not_rhino_inside_autocad",
                CadErrorCode.AutoCadUnavailable => "autocad_unavailable",
                CadErrorCode.NoActiveDocument => "no_active_document",
                CadErrorCode.InvalidRequest => "invalid_request",
                CadErrorCode.HostReadOnly => "host_read_only",
                CadErrorCode.AutoCadNotIdle => "autocad_not_idle",
                CadErrorCode.AutoCadOperationTimeout => "autocad_operation_timeout",
                CadErrorCode.ModalDialogBlocking => "modal_dialog_blocking",
                CadErrorCode.EntityNotFound => "entity_not_found",
                CadErrorCode.LayoutNotActive => "layout_not_active",
                CadErrorCode.DocumentMismatch => "document_mismatch",
                CadErrorCode.DocumentNotActive => "document_not_active",
                CadErrorCode.InvalidPathPolicy => "invalid_path_policy",
                CadErrorCode.SameFileRequiresInPlace => "same_file_requires_in_place",
                CadErrorCode.FileNotFound => "file_not_found",
                CadErrorCode.FileAlreadyExists => "file_already_exists",
                CadErrorCode.FileLocked => "file_locked",
                CadErrorCode.FileModifiedConcurrently => "file_modified_concurrently",
                CadErrorCode.DwgOpenInEditor => "dwg_open_in_editor",
                CadErrorCode.CodePageConversionUnavailable => "code_page_conversion_unavailable",
                CadErrorCode.UnsupportedDwgVersion => "unsupported_dwg_version",
                CadErrorCode.DwgUnreadable => "dwg_unreadable",
                CadErrorCode.PartialPublication => "partial_publication",
                CadErrorCode.OperationIdConflict => "operation_id_conflict",
                CadErrorCode.OperationReceiptNotFound => "operation_receipt_not_found",
                CadErrorCode.XrefNotFound => "xref_not_found",
                CadErrorCode.XrefFileNotFound => "xref_file_not_found",
                CadErrorCode.NestedXrefNotMutable => "nested_xref_not_mutable",
                CadErrorCode.RelativePathUnavailable => "relative_path_unavailable",
                CadErrorCode.XrefNameConflict => "xref_name_conflict",
                CadErrorCode.XrefCycleDetected => "xref_cycle_detected",
                CadErrorCode.XrefPathResolutionMismatch => "xref_path_resolution_mismatch",
                CadErrorCode.OperationInFlight => "cad_operation_in_flight",
                CadErrorCode.NoActiveRhinoDocument => "no_active_rhino_document",
                CadErrorCode.UnsupportedGeometry => "unsupported_geometry",
                CadErrorCode.DwgVerificationFailed => "dwg_verification_failed",
                CadErrorCode.EditOperationFailed => "edit_operation_failed",
                CadErrorCode.LayerNotFound => "layer_not_found",
                CadErrorCode.AttributeNotFound => "attribute_not_found",
                CadErrorCode.ResourceLimitExceeded => "resource_limit_exceeded",
                CadErrorCode.InternalError => "internal_error",
                CadErrorCode.None => "internal_error",
                _ => "internal_error",
            };
        }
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
            return string.Equals(trimmed, "1", StringComparison.Ordinal);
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

    public sealed class CadDwgHealthRequest
    {
        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public bool IncludeAudit { get; set; } = true;

        public bool IncludeFonts { get; set; } = true;

        public bool IncludeProxies { get; set; } = true;

        public bool IncludeXrefs { get; set; } = true;

        public bool AllowLossyCodePageConversion { get; set; }

        public int MaxAuditLines { get; set; } = 100;

        public int MaxFonts { get; set; } = 100;

        public int MaxProxies { get; set; } = 100;

        public int MaxXrefs { get; set; } = 100;
    }

    public sealed class CadDwgHealthTargetInfo
    {
        public string Mode { get; set; } = "file";

        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public string DocumentName { get; set; } = string.Empty;

        public bool IsNamedDrawing { get; set; }

        public bool OpenInEditor { get; set; }

        public bool? EditorModifiedState { get; set; }

        public bool DiskBytesInspectedOnly { get; set; }

        public long? FileSizeBytes { get; set; }

        public string? ModifiedUtc { get; set; }

        public string? FileIdentity { get; set; }
    }

    public sealed class CadDwgVersionsInfo
    {
        public string? RawHeaderTag { get; set; }

        public string? RawHeaderHex { get; set; }

        public string? RawHeaderFamily { get; set; }

        public string OriginalFileVersion { get; set; } = string.Empty;

        public string LastSavedAsVersion { get; set; } = string.Empty;

        public int? HeaderCodePageId { get; set; }

        public int? WindowsCodePage { get; set; }

        public int ApproxNumObjects { get; set; }
    }

    public sealed class CadDwgAuditInfo
    {
        public bool Checked { get; set; }

        public bool FixErrors { get; set; }

        public bool ReportAvailable { get; set; }

        public string ReportStatus { get; set; } = "skipped";

        public int? TotalObjectsAudited { get; set; }

        public int? TotalErrorsFound { get; set; }

        public int? TotalErrorsFixed { get; set; }

        public int? ErasedObjects { get; set; }

        public int FindingsTotalCount { get; set; }

        public int FindingsReturnedCount { get; set; }

        public IReadOnlyList<string> Findings { get; set; } = Array.Empty<string>();

        public bool Truncated { get; set; }
    }

    public sealed class CadDwgFontIssueInfo
    {
        public string StyleName { get; set; } = string.Empty;

        public string FontKind { get; set; } = "unknown";

        public string RequestedFont { get; set; } = string.Empty;

        public string IssueStatus { get; set; } = "missing";

        public string? ResolvedPath { get; set; }

        public string? Detail { get; set; }
    }

    public sealed class CadDwgFontsInfo
    {
        public bool Checked { get; set; }

        public int? TextStyleCount { get; set; }

        public int? MissingCount { get; set; }

        public int? SubstitutedCount { get; set; }

        public int? IndeterminateCount { get; set; }

        public int ReturnedCount { get; set; }

        public IReadOnlyList<CadDwgFontIssueInfo> Issues { get; set; } = Array.Empty<CadDwgFontIssueInfo>();

        public bool Truncated { get; set; }
    }

    public sealed class CadDwgProxyGroupInfo
    {
        public string ProxyKind { get; set; } = "entity";

        public string OriginalClassName { get; set; } = string.Empty;

        public string OriginalDxfName { get; set; } = string.Empty;

        public string ApplicationDescription { get; set; } = string.Empty;

        public int Count { get; set; }
    }

    public sealed class CadDwgProxiesInfo
    {
        public bool Checked { get; set; }

        public string Coverage { get; set; } = "skipped";

        public bool TotalsComplete { get; set; }

        public int? ObservedEntityCount { get; set; }

        public int? ObservedObjectCount { get; set; }

        public int? ObservedGroupCount { get; set; }

        public int ReturnedGroupCount { get; set; }

        public IReadOnlyList<CadDwgProxyGroupInfo> Groups { get; set; } = Array.Empty<CadDwgProxyGroupInfo>();

        public bool Truncated { get; set; }

        public bool ScanBudgetExhausted { get; set; }
    }

    public sealed class CadDwgUnresolvedXrefInfo
    {
        public string Name { get; set; } = string.Empty;

        public string Status { get; set; } = "unresolved";

        public string SavedPath { get; set; } = string.Empty;
    }

    public sealed class CadDwgHealthXrefsInfo
    {
        public bool Checked { get; set; }

        public string ResolutionMode { get; set; } = "skipped";

        public int? TotalCount { get; set; }

        public int? ResolvedCount { get; set; }

        public int? UnloadedCount { get; set; }

        public int? UnresolvedCount { get; set; }

        public int ReturnedUnresolvedCount { get; set; }

        public IReadOnlyList<CadDwgUnresolvedXrefInfo> Unresolved { get; set; } =
            Array.Empty<CadDwgUnresolvedXrefInfo>();

        public bool Truncated { get; set; }
    }

    public sealed class CadDwgHealthResponse
    {
        public string Healthy { get; set; } = "unknown";

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public CadDwgHealthTargetInfo Target { get; set; } = new CadDwgHealthTargetInfo();

        public bool NeedsRecovery { get; set; }

        public CadDwgVersionsInfo Versions { get; set; } = new CadDwgVersionsInfo();

        public CadDwgAuditInfo Audit { get; set; } = new CadDwgAuditInfo();

        public CadDwgFontsInfo Fonts { get; set; } = new CadDwgFontsInfo();

        public CadDwgProxiesInfo Proxies { get; set; } = new CadDwgProxiesInfo();

        public CadDwgHealthXrefsInfo Xrefs { get; set; } = new CadDwgHealthXrefsInfo();

        public IReadOnlyList<string> RecommendedActions { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadOperationReceiptRequest
    {
        public string? OperationId { get; set; }
    }

    public sealed class CadOperationReceiptSummaryItem
    {
        public string OperationId { get; set; } = string.Empty;

        public string Op { get; set; } = string.Empty;

        public string State { get; set; } = string.Empty;

        public string Outcome { get; set; } = string.Empty;

        public string? ErrorCode { get; set; }

        public string UpdatedUtc { get; set; } = string.Empty;

        public string? ResultSummary { get; set; }
    }

    public sealed class CadOperationReceiptListResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public int Kept { get; set; }

        public int RetainedTtlSeconds { get; set; }

        public int ActiveCount { get; set; }

        public int CompletedCount { get; set; }

        public IReadOnlyList<CadOperationReceiptSummaryItem> Receipts { get; set; } =
            Array.Empty<CadOperationReceiptSummaryItem>();
    }

    public sealed class CadOperationReceiptResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string Op { get; set; } = string.Empty;

        public string State { get; set; } = string.Empty;

        public string Outcome { get; set; } = string.Empty;

        public bool Retryable { get; set; }

        public int HttpStatus { get; set; }

        public string? ErrorCode { get; set; }

        public string? Message { get; set; }

        public string StartedUtc { get; set; } = string.Empty;

        public string UpdatedUtc { get; set; } = string.Empty;

        public string? CompletedUtc { get; set; }

        public string? ExpiresUtc { get; set; }

        public string? RecommendedNextStep { get; set; }

        public string? AutocadErrorStatus { get; set; }

        public object? Details { get; set; }

        public object? SurvivingPaths { get; set; }

        public object? ResultData { get; set; }
    }

    public sealed class CadRecoverDwgRequest
    {
        public string FilePath { get; set; } = string.Empty;

        public string? OutputPath { get; set; }

        public bool InPlace { get; set; }

        public bool Overwrite { get; set; }

        public bool CreateBackup { get; set; } = true;

        public string TargetVersion { get; set; } = "preserve";

        public bool AllowLossyCodePageConversion { get; set; }

        public bool ReloadReferencingXrefs { get; set; }

        public bool SkipUnloadedXrefs { get; set; } = true;

        public bool VerifyAfterWrite { get; set; } = true;

        public int MaxAuditLines { get; set; } = 100;

        public string? OperationId { get; set; }
    }

    public sealed class CadRecoverVerificationInfo
    {
        public bool Requested { get; set; }

        public bool Verified { get; set; }

        public bool? NeedsRecovery { get; set; }

        public string? RawHeaderTag { get; set; }

        public string? RawHeaderHex { get; set; }

        public int? TotalErrorsFound { get; set; }

        public string ReportStatus { get; set; } = "skipped";
    }

    public sealed class CadRecoverXrefReloadDocResult
    {
        public string DocumentKey { get; set; } = string.Empty;

        public string DocumentName { get; set; } = string.Empty;

        public string Status { get; set; } = string.Empty;

        public IReadOnlyList<string> ReloadedXrefs { get; set; } = Array.Empty<string>();

        public string? Reason { get; set; }
    }

    public sealed class CadRecoverXrefReloadInfo
    {
        public bool Requested { get; set; }

        public int ReloadedDocumentCount { get; set; }

        public int SkippedCount { get; set; }

        public int FailedCount { get; set; }

        public IReadOnlyList<CadRecoverXrefReloadDocResult> Documents { get; set; } =
            Array.Empty<CadRecoverXrefReloadDocResult>();
    }

    public sealed class CadRecoverDwgResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string CommitState { get; set; } = "committed";

        public string Mode { get; set; } = "copy";

        public string SourcePath { get; set; } = string.Empty;

        public string OutputPath { get; set; } = string.Empty;

        public bool BackupCreated { get; set; }

        public string? BackupPath { get; set; }

        public string? LingeringTempBackupPath { get; set; }

        public string SourceOriginalFileVersion { get; set; } = string.Empty;

        public string WrittenVersion { get; set; } = string.Empty;

        public CadDwgAuditInfo FixAudit { get; set; } = new CadDwgAuditInfo();

        public CadRecoverVerificationInfo Verification { get; set; } = new CadRecoverVerificationInfo();

        public CadRecoverXrefReloadInfo XrefReload { get; set; } = new CadRecoverXrefReloadInfo();

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadManageXrefRequest
    {
        public string Action { get; set; } = string.Empty;

        public string? DocumentKey { get; set; }

        public IReadOnlyList<string>? XrefNames { get; set; }

        public bool All { get; set; }

        public string? Name { get; set; }

        public string? FilePath { get; set; }

        public string XrefType { get; set; } = "overlay";

        public string PathType { get; set; } = "relative";

        public bool ReloadAfterRepath { get; set; } = true;

        public string Space { get; set; } = "model_space";

        public string? Layer { get; set; }

        public double[] InsertionPoint { get; set; } = new[] { 0.0, 0.0, 0.0 };

        public double[] Scale { get; set; } = new[] { 1.0, 1.0, 1.0 };

        public double RotationDeg { get; set; }

        public string? OperationId { get; set; }
    }

    public sealed class CadManageXrefItemResult
    {
        public string Name { get; set; } = string.Empty;

        public string? Handle { get; set; }

        public string XrefType { get; set; } = "overlay";

        public bool Changed { get; set; }

        public string PreviousStatus { get; set; } = string.Empty;

        public string CurrentStatus { get; set; } = string.Empty;

        public string? PreviousPath { get; set; }

        public string? CurrentPath { get; set; }

        public string? ResolvedPath { get; set; }

        public bool? TargetIdentityVerified { get; set; }

        public string VerificationStatus { get; set; } = "not_applicable";
    }

    public sealed class CadManageXrefResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string CommitState { get; set; } = "committed";

        public string Action { get; set; } = string.Empty;

        public CadOpenDocumentSummary Document { get; set; } = new CadOpenDocumentSummary();

        public bool DocumentSaved { get; set; }

        public int AffectedCount { get; set; }

        public int ReturnedCount { get; set; }

        public bool Truncated { get; set; }

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public IReadOnlyList<CadManageXrefItemResult> Results { get; set; } =
            Array.Empty<CadManageXrefItemResult>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadWriteLayerOverride
    {
        public int? ColorAci { get; set; }

        public int[]? ColorRgb { get; set; }

        public double? LineweightMm { get; set; }

        public int? TransparencyPercent { get; set; }

        public string? Linetype { get; set; }

        public bool? IsPlottable { get; set; }
    }

    public sealed class CadWriteTextStyleConfig
    {
        public string StyleName { get; set; } = string.Empty;

        public string? FontFile { get; set; }

        public string? TypeFace { get; set; }

        public double WidthFactor { get; set; } = 1.0;
    }

    public sealed class CadWriteHatchPolicy
    {
        public bool Associative { get; set; } = true;

        public string BoundaryReferenceKey { get; set; } = "hatchBoundaryId";

        public string? BoundaryLayer { get; set; }

        public string DefaultPattern { get; set; } = "SOLID";

        public double PatternScale { get; set; } = 1.0;

        public double PatternAngleDeg { get; set; }
    }

    public sealed class CadWriteXDataPolicy
    {
        public bool Enabled { get; set; } = true;

        public string RegAppName { get; set; } = "ROOKCAD";

        public bool IncludeUserText { get; set; } = true;

        public bool StampProvenance { get; set; } = true;

        public string OnOversizedValue { get; set; } = "truncate_and_warn";
    }

    public sealed class CadWriteDrawOrderConfig
    {
        public bool Enabled { get; set; } = true;

        public IReadOnlyList<string>? LayerOrder { get; set; }

        public IReadOnlyList<string> EntityKindOrder { get; set; } =
            new[] { "hatch", "curve", "block", "text", "point" };
    }

    public sealed class CadWriteMappingProfile
    {
        public string LayerNamePolicy { get; set; } = "flatten_dash";

        public IReadOnlyDictionary<string, CadWriteLayerOverride>? LayerOverrides { get; set; }

        public IReadOnlyDictionary<string, CadWriteTextStyleConfig>? TextStyleMap { get; set; }

        public CadWriteHatchPolicy? HatchPolicy { get; set; }

        public CadWriteXDataPolicy? XDataPolicy { get; set; }

        public CadWriteDrawOrderConfig? DrawOrder { get; set; }
    }

    public sealed class CadWriteDwgRequest
    {
        public uint? DocumentSerialNumber { get; set; }

        public string? OutputPath { get; set; }

        public string? OutputDir { get; set; }

        public IReadOnlyList<string>? ParentLayers { get; set; }

        public IReadOnlyList<string>? Layers { get; set; }

        public IReadOnlyList<string>? ObjectIds { get; set; }

        public bool IncludeSublayers { get; set; } = true;

        public bool IncludeHidden { get; set; }

        public bool IncludeLocked { get; set; } = true;

        public string FileNameTemplate { get; set; } = "{parentLayer}.dwg";

        public bool Overwrite { get; set; }

        public bool CreateBackup { get; set; } = true;

        public string TargetVersion { get; set; } = "ac1032";

        public bool AllowLossyCodePageConversion { get; set; }

        public string? TargetUnits { get; set; }

        public string? TemplatePath { get; set; }

        public string OnUnsupportedGeometry { get; set; } = "skip_and_report";

        public bool VerifyAfterWrite { get; set; } = true;

        public bool ReloadReferencingXrefs { get; set; }

        public bool SkipUnloadedXrefs { get; set; } = true;

        public int MaxUnsupportedItems { get; set; } = 100;

        public int MaxAuditLines { get; set; } = 100;

        public CadWriteMappingProfile? MappingProfile { get; set; }

        public string? OperationId { get; set; }
    }

    public sealed class CadWriteUnsupportedGeometryItem
    {
        public string RhinoId { get; set; } = string.Empty;

        public string ObjectType { get; set; } = string.Empty;

        public string RhinoLayer { get; set; } = string.Empty;

        public string Reason { get; set; } = string.Empty;
    }

    public sealed class CadWriteDwgFileResult
    {
        public string? ParentLayer { get; set; }

        public string OutputPath { get; set; } = string.Empty;

        public bool BackupCreated { get; set; }

        public string? BackupPath { get; set; }

        public string? LingeringTempBackupPath { get; set; }

        public string WrittenVersion { get; set; } = string.Empty;

        public int ExportedEntityCount { get; set; }

        public int ExportedBlockCount { get; set; }

        public int EmittedBoundaryCount { get; set; }

        public CadRecoverVerificationInfo Verification { get; set; } = new CadRecoverVerificationInfo();
    }

    public sealed class CadWriteDwgResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string CommitState { get; set; } = "committed";

        public string Mode { get; set; } = "single_file";

        public uint RhinoDocumentSerialNumber { get; set; }

        public string TargetVersion { get; set; } = string.Empty;

        public string TargetUnits { get; set; } = string.Empty;

        public string RhinoSourceUnits { get; set; } = string.Empty;

        public int TotalExportedFiles { get; set; }

        public int FilesReturnedCount { get; set; }

        public bool FilesTruncated { get; set; }

        public int TotalExportedEntities { get; set; }

        public int UnsupportedCount { get; set; }

        public int UnsupportedReturnedCount { get; set; }

        public bool UnsupportedTruncated { get; set; }

        public IReadOnlyList<CadWriteUnsupportedGeometryItem> UnsupportedGeometry { get; set; } =
            Array.Empty<CadWriteUnsupportedGeometryItem>();

        public IReadOnlyList<CadWriteDwgFileResult> Files { get; set; } =
            Array.Empty<CadWriteDwgFileResult>();

        public CadRecoverXrefReloadInfo XrefReload { get; set; } = new CadRecoverXrefReloadInfo();

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadEditOperation
    {
        public string Op { get; set; } = string.Empty;

        public string Handle { get; set; } = string.Empty;

        public string? Layer { get; set; }

        public bool? CreateLayerIfMissing { get; set; }

        public string? Text { get; set; }

        public string? TextStyle { get; set; }

        public double? Height { get; set; }

        public string? RegAppName { get; set; }

        public IReadOnlyDictionary<string, string>? Values { get; set; }

        public bool Remove { get; set; }

        public int? VertexIndex { get; set; }

        public double[]? Position { get; set; }

        public double[]? Delta { get; set; }

        public string? Tag { get; set; }

        public string? Value { get; set; }

        public double[]? Translation { get; set; }

        public double? RotationDeg { get; set; }

        public double[]? RotationOrigin { get; set; }

        public double? Scale { get; set; }

        public double[]? ScaleOrigin { get; set; }
    }

    public sealed class CadEditDwgRequest
    {
        public string FilePath { get; set; } = string.Empty;

        public bool? InPlace { get; set; }

        public bool EffectiveInPlace { get; set; } = true;

        public string? OutputPath { get; set; }

        public bool Overwrite { get; set; }

        public bool CreateBackup { get; set; } = true;

        public string TargetVersion { get; set; } = "preserve";

        public bool AllowLossyCodePageConversion { get; set; }

        public bool CreateLayerIfMissing { get; set; }

        public bool VerifyAfterWrite { get; set; } = true;

        public bool ReloadReferencingXrefs { get; set; } = true;

        public bool SkipUnloadedXrefs { get; set; } = true;

        public int MaxAuditLines { get; set; } = 100;

        public string? OperationId { get; set; }

        public IReadOnlyList<CadEditOperation> Operations { get; set; } = Array.Empty<CadEditOperation>();
    }

    public sealed class CadEditOperationResult
    {
        public int OperationIndex { get; set; }

        public string Op { get; set; } = string.Empty;

        public string Handle { get; set; } = string.Empty;

        public bool Applied { get; set; }

        public string Detail { get; set; } = string.Empty;
    }

    public sealed class CadEditDwgResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string CommitState { get; set; } = "committed";

        public string Mode { get; set; } = "in_place";

        public string FilePath { get; set; } = string.Empty;

        public string OutputPath { get; set; } = string.Empty;

        public bool BackupCreated { get; set; }

        public string? BackupPath { get; set; }

        public string? LingeringTempBackupPath { get; set; }

        public string SourceOriginalFileVersion { get; set; } = string.Empty;

        public string WrittenVersion { get; set; } = string.Empty;

        public int AppliedCount { get; set; }

        public int ReturnedCount { get; set; }

        public bool Truncated { get; set; }

        public IReadOnlyList<CadEditOperationResult> Results { get; set; } =
            Array.Empty<CadEditOperationResult>();

        public CadRecoverVerificationInfo Verification { get; set; } = new CadRecoverVerificationInfo();

        public CadRecoverXrefReloadInfo XrefReload { get; set; } = new CadRecoverXrefReloadInfo();

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    // --- Slice 4B DTOs (import_to_rhino + diff) ---

    public sealed class CadImportToRhinoRequest
    {
        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public uint? DocumentSerialNumber { get; set; }

        public string? OutputPath { get; set; }

        public string? SidecarPath { get; set; }

        public bool Overwrite { get; set; }

        public string? SourceUnits { get; set; }

        public string? TargetUnits { get; set; }

        public IReadOnlyList<string>? Spaces { get; set; }

        public bool IncludeXrefs { get; set; } = true;

        public IReadOnlyList<string>? EntityTypes { get; set; }

        public IReadOnlyList<string>? Layers { get; set; }

        public string? XdataApp { get; set; }

        public string? XdataKey { get; set; }

        public string LayerPolicy { get; set; } = "prefix_root";

        public string TargetRootLayer { get; set; } = "RookCad";

        public string OnExisting { get; set; } = "replace_by_identity";

        public bool ExplodeBlocks { get; set; }

        public bool IncludeInvisibleAttributes { get; set; }

        public bool ExcludeGeneratedHatchBoundaries { get; set; } = true;

        public string OnUnsupportedGeometry { get; set; } = "skip_and_report";

        public string? OperationId { get; set; }

        public int MaxUnsupportedItems { get; set; } = 100;

        public int MaxReturnedItems { get; set; } = 200;
    }

    public sealed class CadIncompleteScopeInfo
    {
        public string RootSource { get; set; } = string.Empty;

        public string XrefChain { get; set; } = string.Empty;

        public string InsertionHandleChain { get; set; } = string.Empty;

        public string ReasonCode { get; set; } = string.Empty;

        public string? Path { get; set; }
    }

    public sealed class CadImportUnsupportedItem
    {
        public string EntityKey { get; set; } = string.Empty;

        public string EntityType { get; set; } = string.Empty;

        public string Layer { get; set; } = string.Empty;

        public string Reason { get; set; } = string.Empty;
    }

    public sealed class CadImportLayerSummary
    {
        public string CadLayer { get; set; } = string.Empty;

        public string RhinoLayer { get; set; } = string.Empty;

        public bool InXref { get; set; }

        public string? XrefName { get; set; }

        public int[]? Color { get; set; }
    }

    public sealed class CadImportRecordSummary
    {
        public string RhinoObjectId { get; set; } = string.Empty;

        public string RhinoGeometryType { get; set; } = string.Empty;

        public string RhinoLayer { get; set; } = string.Empty;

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
    }

    public sealed class CadImportToRhinoResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public string OperationId { get; set; } = string.Empty;

        public string CommitState { get; set; } = "committed";

        public string Mode { get; set; } = "live_rhino";

        public string SourceMode { get; set; } = "file";

        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public uint? RhinoDocumentSerialNumber { get; set; }

        public string? Model3dmPath { get; set; }

        public string? SidecarPath { get; set; }

        public string? BundleId { get; set; }

        public string? Model3dmSha256 { get; set; }

        public string SourceUnits { get; set; } = string.Empty;

        public string TargetUnits { get; set; } = string.Empty;

        public double UnitScale { get; set; } = 1.0;

        public int ImportedCount { get; set; }

        public int ReplacedCount { get; set; }

        public int SkippedCount { get; set; }

        public int DuplicatedCount { get; set; }

        public int DeletedDuplicatesCount { get; set; }

        public int GeneratedHatchBoundaryCount { get; set; }

        public int UnsupportedCount { get; set; }

        public int UnsupportedReturnedCount { get; set; }

        public bool UnsupportedTruncated { get; set; }

        public int TotalCount { get; set; }

        public int ReturnedCount { get; set; }

        public bool Truncated { get; set; }

        public bool ScopeComplete { get; set; } = true;

        public bool HasWarnings { get; set; }

        public IReadOnlyList<CadIncompleteScopeInfo> IncompleteScopes { get; set; } =
            Array.Empty<CadIncompleteScopeInfo>();

        public IReadOnlyList<CadImportLayerSummary> Layers { get; set; } =
            Array.Empty<CadImportLayerSummary>();

        public IReadOnlyList<CadImportRecordSummary> Records { get; set; } =
            Array.Empty<CadImportRecordSummary>();

        public IReadOnlyList<CadImportUnsupportedItem> UnsupportedGeometry { get; set; } =
            Array.Empty<CadImportUnsupportedItem>();

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadDiffRhinoSelector
    {
        public IReadOnlyList<string>? ParentLayers { get; set; }

        public IReadOnlyList<string>? Layers { get; set; }

        public IReadOnlyList<string>? ObjectIds { get; set; }

        public bool IncludeSublayers { get; set; } = true;

        public bool IncludeHidden { get; set; }

        public bool IncludeLocked { get; set; } = true;
    }

    public sealed class CadDiffCadSelector
    {
        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public IReadOnlyList<string>? Spaces { get; set; }

        public bool IncludeXrefs { get; set; } = true;

        public IReadOnlyList<string>? Layers { get; set; }

        public IReadOnlyList<string>? EntityTypes { get; set; }

        public string? SourceUnits { get; set; }
    }

    public sealed class CadDiffMatchingOptions
    {
        public string MatchBy { get; set; } = "provenance";

        public string? KeyName { get; set; }

        public string? RhinoKeyName { get; set; }

        public string CadKeySource { get; set; } = "auto";

        public string XdataRegAppName { get; set; } = "ROOKCAD";

        public bool GroupByKey { get; set; }

        public bool ExcludeLegacyUnstampedHatchBoundaries { get; set; } = true;
    }

    public sealed class CadDiffTolerances
    {
        public double AreaRelativeTolerance { get; set; } = 0.001;

        public double AreaAbsoluteTolerance { get; set; } = 0.0001;

        public double PositionTolerance { get; set; } = 0.01;

        public bool CheckPosition { get; set; } = true;

        public bool TextCaseSensitive { get; set; }

        public bool TextNormalizeWhitespace { get; set; } = true;
    }

    public sealed class CadDiffOwnershipManifest
    {
        public IReadOnlyDictionary<string, string>? Layers { get; set; }

        public string DefaultOwner { get; set; } = "shared";
    }

    public sealed class CadDiffRequest
    {
        public uint? DocumentSerialNumber { get; set; }

        public CadDiffRhinoSelector? Rhino { get; set; }

        public CadDiffCadSelector? Cad { get; set; }

        public CadDiffMatchingOptions? Matching { get; set; }

        public CadDiffTolerances? Tolerances { get; set; }

        public CadDiffOwnershipManifest? OwnershipManifest { get; set; }

        public bool IncludeMatched { get; set; }

        public int MaxFindings { get; set; } = 200;
    }

    public sealed class CadDiffSummary
    {
        public int RhinoEvaluatedCount { get; set; }

        public int CadEvaluatedCount { get; set; }

        public int MatchedCount { get; set; }

        public int MismatchCount { get; set; }

        public int MissingInDwgCount { get; set; }

        public int MissingInRhinoCount { get; set; }

        public int DuplicateKeyCount { get; set; }

        public int AmbiguousKeyCount { get; set; }

        public int CoexistenceConflictCount { get; set; }

        public int OwnershipConflictCount { get; set; }

        public int IncompleteSplitHatchCount { get; set; }

        public int MeasurementUnavailableCount { get; set; }

        public int UnverifiedIncompleteScopeCount { get; set; }

        public int UnkeyedRhinoCount { get; set; }

        public int UnkeyedCadCount { get; set; }

        public int IgnoredCount { get; set; }

        public int GeneratedHatchBoundaryCount { get; set; }

        public bool ScopeComplete { get; set; } = true;
    }

    public sealed class CadDiffFinding
    {
        public string Kind { get; set; } = string.Empty;

        public string Authority { get; set; } = string.Empty;

        public string? Key { get; set; }

        public string? Owner { get; set; }

        public string? RhinoObjectId { get; set; }

        public string? RhinoLayer { get; set; }

        public string? RhinoType { get; set; }

        public string? CadEntityKey { get; set; }

        public string? CadLayer { get; set; }

        public string? CadType { get; set; }

        public double? RhinoArea { get; set; }

        public double? CadArea { get; set; }

        public double? AreaDelta { get; set; }

        public string? RhinoAreaStatus { get; set; }

        public string? CadAreaStatus { get; set; }

        public string? RhinoText { get; set; }

        public string? CadText { get; set; }

        public double? PositionDrift { get; set; }

        public IReadOnlyList<string>? Reasons { get; set; }

        public IReadOnlyList<string>? ConflictingOwners { get; set; }

        public IReadOnlyList<string>? RhinoColliders { get; set; }

        public IReadOnlyList<string>? CadColliders { get; set; }

        public int ColliderTotalCount { get; set; }

        public bool CollidersTruncated { get; set; }
    }

    public sealed class CadDiffResponse
    {
        public string HostSessionId { get; set; } = string.Empty;

        public uint RhinoDocumentSerialNumber { get; set; }

        public string SourceMode { get; set; } = "file";

        public string? FilePath { get; set; }

        public string? DocumentKey { get; set; }

        public string MatchBy { get; set; } = "provenance";

        public bool GroupByKey { get; set; }

        public string SourceUnits { get; set; } = string.Empty;

        public string TargetUnits { get; set; } = string.Empty;

        public double UnitScale { get; set; } = 1.0;

        public CadDiffSummary Summary { get; set; } = new CadDiffSummary();

        public int TotalCount { get; set; }

        public int ReturnedCount { get; set; }

        public bool Truncated { get; set; }

        public IReadOnlyList<CadDiffFinding> Findings { get; set; } =
            Array.Empty<CadDiffFinding>();

        public IReadOnlyList<CadIncompleteScopeInfo> IncompleteScopes { get; set; } =
            Array.Empty<CadIncompleteScopeInfo>();

        public bool HasWarnings { get; set; }

        public IReadOnlyList<string> Warnings { get; set; } = Array.Empty<string>();

        public string ObservedUtc { get; set; } = string.Empty;
    }

    public sealed class CadApiResponse
    {
        public bool Success { get; set; }

        public object? Data { get; set; }

        public CadErrorCode ErrorCode { get; set; }

        public string? Message { get; set; }

        public int HttpStatus { get; set; } = 200;

        public bool? Retryable { get; set; }

        public string? Outcome { get; set; }

        public string? OperationId { get; set; }

        public string? HostSessionId { get; set; }

        public string? RecommendedNextStep { get; set; }

        public string? AutocadErrorStatus { get; set; }

        public object? SurvivingPaths { get; set; }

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
            object? details = null,
            bool? retryable = null,
            string? outcome = null,
            string? operationId = null,
            string? hostSessionId = null,
            string? recommendedNextStep = null,
            string? autocadErrorStatus = null,
            object? survivingPaths = null)
        {
            return new CadApiResponse
            {
                Success = false,
                Data = details,
                ErrorCode = errorCode,
                Message = message,
                HttpStatus = httpStatus,
                Retryable = retryable,
                Outcome = outcome,
                OperationId = operationId,
                HostSessionId = hostSessionId,
                RecommendedNextStep = recommendedNextStep,
                AutocadErrorStatus = autocadErrorStatus,
                SurvivingPaths = survivingPaths
            };
        }
    }
}
