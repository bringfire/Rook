using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Rook.Cad;
using RhinoGeom = Rhino.Geometry;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgImportService
    {
        private static readonly TimeSpan ImportTimeout = TimeSpan.FromSeconds(180);

        private static readonly JsonSerializerOptions SidecarJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;

        public AutoCadDwgImportService(
            AutoCadApiDispatcher dispatcher,
            CadOperationReceiptStore receiptStore)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
        }

        private sealed class LiveJournalEntry
        {
            public bool IsAdded { get; init; }

            public bool IsReplaced { get; init; }

            public bool IsDeleted { get; init; }

            public bool IsNewLayer { get; init; }

            public bool IsNewIdef { get; init; }

            public bool IsNewHatchPattern { get; init; }

            public Guid ObjectId { get; init; }

            public uint PriorRuntimeSerialNumber { get; init; }

            public GeometryBase? PriorGeometry { get; init; }

            public ObjectAttributes? PriorAttributes { get; init; }

            public int AddedLayerIndex { get; init; } = -1;

            public int AddedIdefIndex { get; init; } = -1;

            public int AddedHatchPatternIndex { get; init; } = -1;
        }

        private sealed class BundleSwapPlan
        {
            public string Role { get; init; } = string.Empty;

            public string DestPath { get; init; } = string.Empty;

            public string StagedPath { get; init; } = string.Empty;

            public string TempBackupPath { get; init; } = string.Empty;

            public AutoCadFileIdentity.DestinationBaselineSnapshot Baseline { get; init; }

            public string PublishState { get; set; } = "pending";

            public string? ObservedDestStatus { get; set; }

            public string? ObservedStagedStatus { get; set; }

            public string? ObservedBackupStatus { get; set; }
        }

        public CadApiResponse ImportToRhino(CadImportToRhinoRequest request)
        {
            if (request == null)
            {
                return CadApiResponse.Fail(CadErrorCode.InvalidRequest, "CAD import_to_rhino request cannot be null.", 400);
            }

            if (!string.IsNullOrWhiteSpace(request.FilePath) && !string.IsNullOrWhiteSpace(request.DocumentKey))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD import_to_rhino 'filePath' and 'documentKey' are mutually exclusive.",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            var isStandalone3dm = !string.IsNullOrWhiteSpace(request.OutputPath);

            var fingerprint = CadOperationReceiptStore.ComputeFingerprint("import_to_rhino", new
            {
                request.FilePath,
                request.DocumentKey,
                DocumentSerialNumber = isStandalone3dm ? null : request.DocumentSerialNumber,
                request.OutputPath,
                request.SidecarPath,
                request.Overwrite,
                request.SourceUnits,
                request.TargetUnits,
                request.Spaces,
                request.IncludeXrefs,
                request.EntityTypes,
                request.Layers,
                request.XdataApp,
                request.XdataKey,
                request.LayerPolicy,
                request.TargetRootLayer,
                request.OnExisting,
                request.ExplodeBlocks,
                request.IncludeInvisibleAttributes,
                request.ExcludeGeneratedHatchBoundaries,
                request.OnUnsupportedGeometry,
                request.MaxUnsupportedItems,
                request.MaxReturnedItems,
            });

            var reservation = receiptStore.ReserveOrLookup("import_to_rhino", request.OperationId, fingerprint);
            if (reservation.Status != CadOperationReceiptStore.ReservationStatus.Reserved)
            {
                return reservation.ImmediateResponse!;
            }

            var opId = reservation.OperationId;
            string? canonicalSourcePath = null;
            AutoCadFileIdentity.DestinationBaselineSnapshot? preQueueSourceBaseline = null;
            uint? pinnedPreQueueSerial = null;
            UnitSystem? pinnedPreQueueUnit = null;
            double? pinnedPreQueueMetersPerCustom = null;
            string? canonical3dmPath = null;
            AutoCadFileIdentity.DestinationBaselineSnapshot? dest3dmBaseline = null;
            string? effectiveSidecarPath = null;
            AutoCadFileIdentity.DestinationBaselineSnapshot? sidecarBaseline = null;
            string? stageRoot3dm = null;
            string? stageRootSidecar = null;
            var executionStarted = 0;

            try
            {
                // Stage 1: Validate paths, pin target Rhino doc, and freeze pre-queue baselines BEFORE dispatch.
                if (!isStandalone3dm)
                {
                    if (!TryResolveLiveRhinoDoc(request.DocumentSerialNumber, out var preQueueDoc, out pinnedPreQueueMetersPerCustom, out var docErr))
                    {
                        return FailAndRecord(opId, docErr!, "not_started");
                    }

                    pinnedPreQueueSerial = preQueueDoc!.RuntimeSerialNumber;
                    pinnedPreQueueUnit = preQueueDoc.ModelUnitSystem;
                }

                if (!string.IsNullOrWhiteSpace(request.FilePath))
                {
                    if (!AutoCadFileIdentity.TryValidateLocalDwgPath(request.FilePath, out canonicalSourcePath, out var srcPathErr, "filePath"))
                    {
                        return FailAndRecord(opId, srcPathErr!, "not_started");
                    }

                    if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(canonicalSourcePath!, out var repSrc, out var repSrcErr) || repSrcErr != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidPathPolicy,
                                repSrcErr != null
                                    ? $"Failed reparse-point safety check for CAD source path '{canonicalSourcePath}': {repSrcErr}"
                                    : $"CAD source path '{canonicalSourcePath}' traverses reparse point '{repSrc}'.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var srcParent = Path.GetDirectoryName(canonicalSourcePath) ?? string.Empty;
                    if (string.IsNullOrEmpty(srcParent) || !Directory.Exists(srcParent) || !File.Exists(canonicalSourcePath))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"CAD source file '{canonicalSourcePath}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    preQueueSourceBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(canonicalSourcePath!);
                    if (!preQueueSourceBaseline.Value.HasParentIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Parent directory identity for '{canonicalSourcePath}' could not be captured at preflight (win32:{preQueueSourceBaseline.Value.ParentIdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }
                }

                if (isStandalone3dm)
                {
                    if (!AutoCadFileIdentity.TryValidateLocalFilePath(request.OutputPath, ".3dm", out canonical3dmPath, out var outErr, "outputPath"))
                    {
                        return FailAndRecord(opId, outErr!, "not_started");
                    }

                    if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(canonical3dmPath!, out var repOut, out var repOutErr) || repOutErr != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidPathPolicy,
                                repOutErr != null
                                    ? $"Failed reparse-point safety check for output path '{canonical3dmPath}': {repOutErr}"
                                    : $"Output path '{canonical3dmPath}' traverses reparse point '{repOut}'.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var outParent = Path.GetDirectoryName(canonical3dmPath) ?? string.Empty;
                    if (string.IsNullOrEmpty(outParent) || !Directory.Exists(outParent))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"Output parent directory '{outParent}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    dest3dmBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(canonical3dmPath!);
                    if (dest3dmBaseline.Value.IsDirectoryCollision)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination .3dm path '{canonical3dmPath}' is occupied by an existing directory.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (!dest3dmBaseline.Value.HasParentIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Parent directory identity for '{canonical3dmPath}' could not be captured at preflight (win32:{dest3dmBaseline.Value.ParentIdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (dest3dmBaseline.Value.ExistedAtPreflight && !dest3dmBaseline.Value.HasIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Existing destination .3dm '{canonical3dmPath}' file identity could not be captured at preflight (win32:{dest3dmBaseline.Value.IdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (dest3dmBaseline.Value.ExistedAtPreflight && !request.Overwrite)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination .3dm '{canonical3dmPath}' already exists and overwrite is false.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var rawSidecar = !string.IsNullOrWhiteSpace(request.SidecarPath)
                        ? request.SidecarPath
                        : Path.Combine(outParent, Path.GetFileNameWithoutExtension(canonical3dmPath) + ".sidecar.json");

                    if (!AutoCadFileIdentity.TryValidateLocalFilePath(rawSidecar, ".json", out effectiveSidecarPath, out var scErr, "sidecarPath"))
                    {
                        return FailAndRecord(opId, scErr!, "not_started");
                    }

                    if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(effectiveSidecarPath!, out var repSc, out var repScErr) || repScErr != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidPathPolicy,
                                repScErr != null
                                    ? $"Failed reparse-point safety check for sidecar path '{effectiveSidecarPath}': {repScErr}"
                                    : $"Sidecar path '{effectiveSidecarPath}' traverses reparse point '{repSc}'.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var scParent = Path.GetDirectoryName(effectiveSidecarPath) ?? string.Empty;
                    if (string.IsNullOrEmpty(scParent) || !Directory.Exists(scParent))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"Sidecar parent directory '{scParent}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (string.Equals(canonical3dmPath, effectiveSidecarPath, StringComparison.OrdinalIgnoreCase))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                "outputPath and sidecarPath cannot resolve to the same file.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    sidecarBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(effectiveSidecarPath!);
                    if (sidecarBaseline.Value.IsDirectoryCollision)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination sidecar path '{effectiveSidecarPath}' is occupied by an existing directory.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (!sidecarBaseline.Value.HasParentIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Parent directory identity for '{effectiveSidecarPath}' could not be captured at preflight (win32:{sidecarBaseline.Value.ParentIdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (sidecarBaseline.Value.ExistedAtPreflight && !sidecarBaseline.Value.HasIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Existing destination sidecar '{effectiveSidecarPath}' file identity could not be captured at preflight (win32:{sidecarBaseline.Value.IdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (sidecarBaseline.Value.ExistedAtPreflight && !request.Overwrite)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination sidecar '{effectiveSidecarPath}' already exists and overwrite is false.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var uid = Guid.NewGuid().ToString("N");
                    stageRoot3dm = Path.Combine(outParent, ".rook_stage_" + uid);
                    stageRootSidecar = string.Equals(outParent, scParent, StringComparison.OrdinalIgnoreCase)
                        ? stageRoot3dm
                        : Path.Combine(scParent, ".rook_stage_" + uid);
                }
                else if (!string.IsNullOrWhiteSpace(request.SidecarPath))
                {
                    if (!AutoCadFileIdentity.TryValidateLocalFilePath(request.SidecarPath, ".json", out effectiveSidecarPath, out var scErr, "sidecarPath"))
                    {
                        return FailAndRecord(opId, scErr!, "not_started");
                    }

                    if (AutoCadFileIdentity.HasReparsePointOnExistingSegments(effectiveSidecarPath!, out var repSc, out var repScErr) || repScErr != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidPathPolicy,
                                repScErr != null
                                    ? $"Failed reparse-point safety check for sidecar path '{effectiveSidecarPath}': {repScErr}"
                                    : $"Sidecar path '{effectiveSidecarPath}' traverses reparse point '{repSc}'.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var scParent = Path.GetDirectoryName(effectiveSidecarPath) ?? string.Empty;
                    if (string.IsNullOrEmpty(scParent) || !Directory.Exists(scParent))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"Sidecar parent directory '{scParent}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    sidecarBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(effectiveSidecarPath!);
                    if (sidecarBaseline.Value.IsDirectoryCollision)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination sidecar path '{effectiveSidecarPath}' is occupied by an existing directory.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (!sidecarBaseline.Value.HasParentIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Parent directory identity for '{effectiveSidecarPath}' could not be captured at preflight (win32:{sidecarBaseline.Value.ParentIdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (sidecarBaseline.Value.ExistedAtPreflight && !sidecarBaseline.Value.HasIdentity)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileModifiedConcurrently,
                                $"Existing destination sidecar '{effectiveSidecarPath}' file identity could not be captured at preflight (win32:{sidecarBaseline.Value.IdentityError}).",
                                409,
                                retryable: true,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (sidecarBaseline.Value.ExistedAtPreflight && !request.Overwrite)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileAlreadyExists,
                                $"Destination sidecar '{effectiveSidecarPath}' already exists and overwrite is false.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    stageRootSidecar = Path.Combine(scParent, ".rook_stage_" + Guid.NewGuid().ToString("N"));
                }

                // Stage 2: Execute on single UI/ApplicationContext dispatch.
                try
                {
                    return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () =>
                        {
                            Interlocked.Exchange(ref executionStarted, 1);
                            return ExecuteImportOnUiThread(
                                opId,
                                request,
                                isStandalone3dm,
                                pinnedPreQueueSerial,
                                pinnedPreQueueUnit,
                                pinnedPreQueueMetersPerCustom,
                                canonicalSourcePath,
                                preQueueSourceBaseline,
                                canonical3dmPath,
                                dest3dmBaseline,
                                effectiveSidecarPath,
                                sidecarBaseline,
                                stageRoot3dm,
                                stageRootSidecar);
                        },
                        ImportTimeout).GetAwaiter().GetResult();
                }
                catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
                {
                    receiptStore.ReleaseNotStarted(opId);
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD import_to_rhino timed out before execution started: {ex.Message}",
                        503,
                        retryable: true,
                        outcome: "not_started",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId);
                }
                catch (CadDispatchTimeoutException ex)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.OperationInFlight,
                        $"AutoCAD import_to_rhino started and exceeded wait timeout: {ex.Message}",
                        504,
                        retryable: false,
                        outcome: "indeterminate",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId,
                        recommendedNextStep: "Do NOT retry blindly; query rookcad_operation_receipt with operationId.");
                }
                catch (TimeoutException ex)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.OperationInFlight,
                        $"AutoCAD import_to_rhino exceeded wait timeout: {ex.Message}",
                        504,
                        retryable: false,
                        outcome: "indeterminate",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId,
                        recommendedNextStep: "Query rookcad_operation_receipt with operationId to inspect the outcome.");
                }
            }
            catch (Exception ex)
            {
                var outcome = Volatile.Read(ref executionStarted) == 0 ? "not_started" : "indeterminate";
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"CAD import_to_rhino failed: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: outcome),
                    outcome);
            }
        }

        private CadApiResponse ExecuteImportOnUiThread(
            string opId,
            CadImportToRhinoRequest request,
            bool isStandalone3dm,
            uint? pinnedPreQueueSerial,
            UnitSystem? pinnedPreQueueUnit,
            double? pinnedPreQueueMetersPerCustom,
            string? canonicalSourcePath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? preQueueSourceBaseline,
            string? canonical3dmPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? dest3dmBaseline,
            string? effectiveSidecarPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? sidecarBaseline,
            string? stageRoot3dm,
            string? stageRootSidecar)
        {
            receiptStore.MarkRunning(opId);
            var preserveStages = false;

            try
            {
                RhinoDoc? pinnedDoc = null;
                uint pinnedSerial = 0;
                UnitSystem? liveUnit = null;
                double? liveMetersPerCustom = null;

                if (!isStandalone3dm)
                {
                    if (!TryResolveLiveRhinoDoc(pinnedPreQueueSerial, out pinnedDoc, out liveMetersPerCustom, out var docErr))
                    {
                        return FailAndRecord(opId, docErr!, "not_started");
                    }

                    pinnedSerial = pinnedDoc!.RuntimeSerialNumber;
                    liveUnit = pinnedDoc.ModelUnitSystem;
                    if (pinnedPreQueueUnit.HasValue && liveUnit.Value != pinnedPreQueueUnit.Value)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DocumentMismatch,
                                $"Pinned Rhino document serial {pinnedSerial} unit system changed from '{pinnedPreQueueUnit.Value}' to '{liveUnit.Value}' before execution started.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (pinnedPreQueueMetersPerCustom.HasValue &&
                        (!liveMetersPerCustom.HasValue || Math.Abs(liveMetersPerCustom.Value - pinnedPreQueueMetersPerCustom.Value) > 1e-12))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DocumentMismatch,
                                $"Pinned Rhino document serial {pinnedSerial} custom unit scale changed before execution started.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }
                }

                // Phase 1: Read & detach CAD snapshot in memory (zero Rhino mutations yet).
                var readOptions = new CadReadOptions
                {
                    FilePath = canonicalSourcePath,
                    PreQueueSourceBaseline = preQueueSourceBaseline,
                    DocumentKey = request.DocumentKey,
                    ExplicitSourceUnits = request.SourceUnits,
                    RequestedTargetUnits = request.TargetUnits,
                    IsStandalone3dm = isStandalone3dm,
                    LiveRhinoUnit = liveUnit,
                    LiveMetersPerCustomUnit = liveMetersPerCustom,
                    Spaces = request.Spaces,
                    IncludeXrefs = request.IncludeXrefs,
                    EntityTypes = request.EntityTypes,
                    Layers = request.Layers,
                    XdataRegAppName = string.IsNullOrWhiteSpace(request.XdataApp) ? "ROOKCAD" : request.XdataApp!.Trim(),
                    FilterXdataApp = request.XdataApp,
                    FilterXdataKey = request.XdataKey,
                    LayerPolicy = request.LayerPolicy,
                    TargetRootLayer = request.TargetRootLayer,
                    ExplodeBlocks = request.ExplodeBlocks,
                    IncludeInvisibleAttributes = request.IncludeInvisibleAttributes,
                    ExcludeGeneratedHatchBoundaries = request.ExcludeGeneratedHatchBoundaries,
                    ExcludeLegacyUnstampedHatchBoundaries = request.ExcludeGeneratedHatchBoundaries,
                    OnUnsupportedGeometry = request.OnUnsupportedGeometry,
                    MaxUnsupportedItems = request.MaxUnsupportedItems,
                    ConsolidateSplitHatches = true,
                };

                if (!AutoCadCadSceneReader.TryReadScene(readOptions, out var scene, out var readErr))
                {
                    return FailAndRecord(opId, readErr!, readErr!.Outcome ?? "not_committed");
                }

                if (isStandalone3dm)
                {
                    return CommitStandaloneBundle(
                        opId,
                        request,
                        scene!,
                        canonical3dmPath!,
                        dest3dmBaseline!.Value,
                        effectiveSidecarPath!,
                        sidecarBaseline!.Value,
                        stageRoot3dm!,
                        stageRootSidecar!,
                        ref preserveStages);
                }

                return CommitLiveRhino(
                    opId,
                    request,
                    scene!,
                    pinnedSerial,
                    liveUnit!.Value,
                    effectiveSidecarPath,
                    sidecarBaseline,
                    stageRootSidecar,
                    ref preserveStages);
            }
            catch (Exception ex)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"CAD import_to_rhino failed: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "indeterminate"),
                    "indeterminate");
            }
            finally
            {
                if (!preserveStages)
                {
                    if (!string.IsNullOrEmpty(stageRoot3dm))
                    {
                        AutoCadDwgHealthService.TryDeleteDirectoryQuietly(stageRoot3dm);
                    }

                    if (!string.IsNullOrEmpty(stageRootSidecar) &&
                        !string.Equals(stageRootSidecar, stageRoot3dm, StringComparison.OrdinalIgnoreCase))
                    {
                        AutoCadDwgHealthService.TryDeleteDirectoryQuietly(stageRootSidecar);
                    }
                }
            }
        }

        private CadApiResponse CommitLiveRhino(
            string opId,
            CadImportToRhinoRequest request,
            CadSceneSnapshot scene,
            uint pinnedSerial,
            UnitSystem pinnedUnitSystem,
            string? effectiveSidecarPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? sidecarBaseline,
            string? stageRootSidecar,
            ref bool preserveStages)
        {
            var doc = RhinoDoc.FromRuntimeSerialNumber(pinnedSerial);
            if (doc == null)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.NoActiveRhinoDocument,
                        $"Target Rhino document serial {pinnedSerial} is no longer open.",
                        409,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }

            if (doc.ModelUnitSystem != pinnedUnitSystem)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.DocumentMismatch,
                        $"Target Rhino document serial {pinnedSerial} unit system changed from '{pinnedUnitSystem}' to '{doc.ModelUnitSystem}' during import preparation.",
                        409,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }

            var journal = new List<LiveJournalEntry>();
            var sidecarRecords = new List<CadSidecarRecordDto>(scene.TopLevelItems.Count);
            var summaryRecords = new List<CadImportRecordSummary>(Math.Min(request.MaxReturnedItems, scene.TopLevelItems.Count));
            var warnings = new List<string>(scene.Warnings);

            var importedCount = 0;
            var replacedCount = 0;
            var skippedCount = 0;
            var duplicatedCount = 0;
            var deletedDuplicatesCount = 0;

            uint undoSn = 0;
            try
            {
                undoSn = doc.BeginUndoRecord("RookCAD Import");
                var solidPatternIdx = EnsureLiveSolidHatchPattern(doc, journal);

                // 1. Ensure target layers
                var layerIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var lyrInfo in scene.Layers.Values.OrderBy(l => l.RhinoLayer.Length))
                {
                    if (!EnsureLiveLayer(doc, lyrInfo.RhinoLayer, lyrInfo.Color, journal, out var lyrIdx, out var lyrErr))
                    {
                        throw new InvalidOperationException(lyrErr ?? $"Failed to create/find Rhino layer '{lyrInfo.RhinoLayer}'.");
                    }

                    layerIndices[lyrInfo.RhinoLayer] = lyrIdx;
                }

                // 2. Index existing Rhino objects BEFORE creating InstanceDefinitions so onExisting="skip" doesn't allocate unused definitions
                var existingByIdentity = IndexLiveObjectsByIdentity(doc);
                var isSkipExistingMode = string.Equals(request.OnExisting, "skip", StringComparison.Ordinal) ||
                                         string.Equals(request.OnExisting, "skip_existing", StringComparison.Ordinal);
                HashSet<string>? neededBlockDefs = null;
                if (!request.ExplodeBlocks && isSkipExistingMode)
                {
                    neededBlockDefs = new HashSet<string>(StringComparer.Ordinal);
                    var queue = new Queue<string>();
                    foreach (var grp in scene.TopLevelItems.GroupBy(i => (i.RootSource, i.EntityKey)))
                    {
                        var key = (grp.Key.RootSource.ToLowerInvariant(), grp.Key.EntityKey);
                        if (existingByIdentity.TryGetValue(key, out var existingRaw) && existingRaw.Count > 0)
                        {
                            continue;
                        }

                        foreach (var item in grp)
                        {
                            if (!string.IsNullOrEmpty(item.BlockCacheKey) && neededBlockDefs.Add(item.BlockCacheKey!))
                            {
                                queue.Enqueue(item.BlockCacheKey!);
                            }
                        }
                    }

                    while (queue.Count > 0)
                    {
                        var cacheKey = queue.Dequeue();
                        if (!scene.BlockDefs.TryGetValue(cacheKey, out var bdef))
                        {
                            continue;
                        }

                        foreach (var m in bdef.Members)
                        {
                            if (!string.IsNullOrEmpty(m.BlockCacheKey) && neededBlockDefs.Add(m.BlockCacheKey!))
                            {
                                queue.Enqueue(m.BlockCacheKey!);
                            }
                        }
                    }
                }

                // 3. Ensure InstanceDefinitions if blocks are preserved (children before parents for nested inserts)
                var idefIndices = new Dictionary<string, int>(StringComparer.Ordinal);
                var idefGuids = new Dictionary<string, Guid>(StringComparer.Ordinal);
                if (!request.ExplodeBlocks)
                {
                    foreach (var def in TopoSortBlockDefs(scene.BlockDefs))
                    {
                        if (neededBlockDefs != null && !neededBlockDefs.Contains(def.CacheKey))
                        {
                            continue;
                        }

                        var memberGeoms = new List<GeometryBase>(def.Members.Count);
                        var memberAttrs = new List<ObjectAttributes>(def.Members.Count);
                        foreach (var m in def.Members)
                        {
                            GeometryBase? g = null;
                            if (m.BlockCacheKey != null && idefGuids.TryGetValue(m.BlockCacheKey, out var childIdefGuid))
                            {
                                g = new InstanceReferenceGeometry(childIdefGuid, m.InsertTransform);
                            }
                            else if (m.Geometry != null)
                            {
                                g = m.Geometry.Duplicate();
                                if (g is RhinoGeom.Hatch hh)
                                {
                                    hh.PatternIndex = solidPatternIdx;
                                }
                            }

                            if (g == null)
                            {
                                continue;
                            }

                            var ma = new ObjectAttributes();
                            if (layerIndices.TryGetValue(m.RhinoLayer, out var mLyrIdx))
                            {
                                ma.LayerIndex = mLyrIdx;
                            }

                            ma.ColorSource = ObjectColorSource.ColorFromObject;
                            ma.ObjectColor = m.EffectiveColor;
                            if (m.IsHiddenDefinitionMember)
                            {
                                ma.Visible = false;
                            }

                            ApplyUserStringsToAttributes(ma, m.BuildRhinoUserStrings());
                            memberGeoms.Add(g);
                            memberAttrs.Add(ma);
                        }

                        var existingDef = doc.InstanceDefinitions.Find(def.UniqueRhinoName);
                        if (existingDef != null && !existingDef.IsDeleted)
                        {
                            var finalName = $"{def.UniqueRhinoName}_{opId.Substring(0, Math.Min(6, opId.Length))}";
                            var suffix = 1;
                            while (doc.InstanceDefinitions.Find(finalName) != null)
                            {
                                finalName = $"{def.UniqueRhinoName}_{++suffix}";
                            }

                            def.UniqueRhinoName = finalName;
                        }

                        var newDefIdx = doc.InstanceDefinitions.Add(
                            def.UniqueRhinoName,
                            $"Imported from {scene.RootSource}",
                            Point3d.Origin,
                            memberGeoms,
                            memberAttrs);
                        if (newDefIdx < 0)
                        {
                            throw new InvalidOperationException($"Failed to create Rhino InstanceDefinition '{def.UniqueRhinoName}'.");
                        }

                        journal.Add(new LiveJournalEntry { IsNewIdef = true, AddedIdefIndex = newDefIdx });
                        idefIndices[def.CacheKey] = newDefIdx;
                        idefGuids[def.CacheKey] = doc.InstanceDefinitions[newDefIdx].Id;
                    }
                }

                // 4. Group incoming items by (rootSource, entityKey) to enforce per-(rootSource, entityKey, partIndex) GUID preservation
                foreach (var grp in scene.TopLevelItems.GroupBy(i => (i.RootSource, i.EntityKey)))
                {
                    var key = (grp.Key.RootSource.ToLowerInvariant(), grp.Key.EntityKey);
                    existingByIdentity.TryGetValue(key, out var existingRaw);

                    if ((string.Equals(request.OnExisting, "skip", StringComparison.Ordinal) ||
                         string.Equals(request.OnExisting, "skip_existing", StringComparison.Ordinal)) &&
                        existingRaw != null && existingRaw.Count > 0)
                    {
                        skippedCount += grp.Count();
                        continue;
                    }

                    if (string.Equals(request.OnExisting, "replace_by_identity", StringComparison.Ordinal) &&
                        existingRaw != null && existingRaw.Count > 0)
                    {
                        var itemsByPart = grp.ToDictionary(i => i.PartIndex, i => i);
                        var existingDescriptors = existingRaw
                            .Select(r => new ReconciliationExistingObject
                            {
                                ObjectId = r.Id,
                                PartIndex = TryReadIntUserString(r, "rook_cad_part_index") ?? 0,
                                GeometryClass = GetRhinoObjectGeometryClass(r),
                            })
                            .ToList();
                        var incomingDescriptors = grp.Select(i => (i.PartIndex, i.GeometryClass)).ToList();
                        var plan = CadImportDiffHelpers.PlanIdentityReconciliation(existingDescriptors, incomingDescriptors);

                        // A. In-place replacements (preserving GUIDs, including InstanceObjects)
                        foreach (var match in plan.Matches)
                        {
                            var item = itemsByPart[match.NewPartIndex];
                            var liveObj = doc.Objects.FindId(match.ReuseObjectId);
                            if (liveObj == null || liveObj.IsDeleted)
                            {
                                throw new InvalidOperationException($"Live Rhino object '{match.ReuseObjectId:D}' vanished before Replace.");
                            }

                            var priorGeom = liveObj.Geometry?.Duplicate();
                            var priorAttrs = liveObj.Attributes.Duplicate();
                            var priorSn = liveObj.RuntimeSerialNumber;

                            journal.Add(new LiveJournalEntry
                            {
                                IsReplaced = true,
                                ObjectId = liveObj.Id,
                                PriorRuntimeSerialNumber = priorSn,
                                PriorGeometry = priorGeom,
                                PriorAttributes = priorAttrs,
                            });

                            var nextAttrs = BuildMergedLiveObjectAttributes(liveObj.Attributes, item, layerIndices);
                            GeometryBase? nextGeom = null;
                            if (item.BlockCacheKey != null && idefGuids.TryGetValue(item.BlockCacheKey, out var nextIdefGuid))
                            {
                                nextGeom = new InstanceReferenceGeometry(nextIdefGuid, item.InsertTransform);
                            }
                            else if (item.Geometry != null)
                            {
                                nextGeom = item.Geometry.Duplicate();
                                if (nextGeom is RhinoGeom.Hatch hh)
                                {
                                    hh.PatternIndex = solidPatternIdx;
                                }
                            }

                            if (nextGeom == null)
                            {
                                throw new InvalidOperationException($"Incompatible null geometry during Replace on '{match.ReuseObjectId:D}'.");
                            }

                            if (!ReplaceGeometryCompat(doc, liveObj.Id, nextGeom) ||
                                !doc.Objects.ModifyAttributes(liveObj.Id, nextAttrs, quiet: true))
                            {
                                throw new InvalidOperationException($"Rhino ObjectTable.Replace/ModifyAttributes failed for '{liveObj.Id:D}'.");
                            }

                            replacedCount++;
                            RecordImportedItem(liveObj.Id, item, sidecarRecords, summaryRecords, request.MaxReturnedItems);
                        }

                        // B. Additions
                        foreach (var addIdx in plan.Additions)
                        {
                            var item = itemsByPart[addIdx];
                            var addedId = AddItemToLiveRhino(doc, item, layerIndices, idefIndices, solidPatternIdx);
                            if (addedId == Guid.Empty)
                            {
                                throw new InvalidOperationException($"Failed to add Rhino object for '{item.EntityKey}' part {item.PartIndex}.");
                            }

                            journal.Add(new LiveJournalEntry { IsAdded = true, ObjectId = addedId });
                            importedCount++;
                            RecordImportedItem(addedId, item, sidecarRecords, summaryRecords, request.MaxReturnedItems);
                        }

                        // C. Duplicate deletions & excess old parts
                        foreach (var dupId in plan.DuplicateDeletions)
                        {
                            DeleteWithJournal(doc, dupId, journal);
                            deletedDuplicatesCount++;
                        }

                        foreach (var delId in plan.Deletions)
                        {
                            DeleteWithJournal(doc, delId, journal);
                        }

                        continue;
                    }

                    // Default add (or onExisting == "duplicate")
                    var isDup = existingRaw != null && existingRaw.Count > 0 && string.Equals(request.OnExisting, "duplicate", StringComparison.Ordinal);
                    foreach (var item in grp.OrderBy(i => i.PartIndex))
                    {
                        var addedId = AddItemToLiveRhino(doc, item, layerIndices, idefIndices, solidPatternIdx);
                        if (addedId == Guid.Empty)
                        {
                            throw new InvalidOperationException($"Failed to add Rhino object for '{item.EntityKey}' part {item.PartIndex}.");
                        }

                        journal.Add(new LiveJournalEntry { IsAdded = true, ObjectId = addedId });
                        if (isDup)
                        {
                            duplicatedCount++;
                        }
                        else
                        {
                            importedCount++;
                        }

                        RecordImportedItem(addedId, item, sidecarRecords, summaryRecords, request.MaxReturnedItems);
                    }
                }
            }
            catch (Exception ex)
            {
                if (undoSn > 0)
                {
                    try { doc.EndUndoRecord(undoSn); undoSn = 0; } catch { }
                }

                var rollbackVerified = TryVerifyAndRollbackLiveJournal(doc, journal, out var rollbackFailureReason);
                if (!rollbackVerified)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.PartialPublication,
                            $"Live Rhino Phase 2 failed ('{ex.Message}') AND rollback verification failed ('{rollbackFailureReason}'). Document serial {doc.RuntimeSerialNumber} state is indeterminate.",
                            500,
                            details: new
                            {
                                liveRhinoCommitted = false,
                                rollbackIncomplete = true,
                                documentSerialNumber = doc.RuntimeSerialNumber,
                                rollbackFailureReason,
                            },
                            retryable: false,
                            outcome: "indeterminate"),
                        "indeterminate");
                }

                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"Live Rhino import rolled back cleanly after Phase 2 error: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
            finally
            {
                if (undoSn > 0)
                {
                    try { doc.EndUndoRecord(undoSn); } catch { }
                }
            }

            // Live Rhino Phase 2 COMMITTED! Any failure from here forward must record partial_publication / indeterminate.
            string? plannedSidecarStagedPath = !string.IsNullOrWhiteSpace(effectiveSidecarPath) && !string.IsNullOrWhiteSpace(stageRootSidecar)
                ? Path.Combine(stageRootSidecar!, "sidecar.json")
                : null;
            string? plannedSidecarBackupPath = !string.IsNullOrWhiteSpace(effectiveSidecarPath)
                ? Path.Combine(
                    Path.GetDirectoryName(effectiveSidecarPath!)!,
                    $"{Path.GetFileNameWithoutExtension(effectiveSidecarPath)}.rook_bak_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N").Substring(0, 8)}.json")
                : null;
            try
            {
                doc.Views.Redraw();
                var bundleId = Guid.NewGuid().ToString("D");
                var observedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

                if (!string.IsNullOrWhiteSpace(effectiveSidecarPath))
                {
                    var sidecarDoc = BuildSidecarDocument(
                        bundleId,
                        model3dmSha256: null,
                        opId,
                        "live_rhino",
                        scene,
                        doc.RuntimeSerialNumber,
                        sidecarRecords,
                        observedUtc);

                    if (!TryPublishSidecarAfterLiveCommit(
                        effectiveSidecarPath!,
                        sidecarBaseline!.Value,
                        stageRootSidecar!,
                        plannedSidecarStagedPath!,
                        plannedSidecarBackupPath!,
                        sidecarDoc,
                        request.Overwrite,
                        out var sidecarErr,
                        out var survivingPaths,
                        ref preserveStages))
                    {
                        var partialFail = CadApiResponse.Fail(
                            CadErrorCode.PartialPublication,
                            $"Live Rhino import committed to document serial {doc.RuntimeSerialNumber}, but sidecar publication to '{effectiveSidecarPath}' failed: {sidecarErr}",
                            500,
                            details: new
                            {
                                liveRhinoCommitted = true,
                                documentSerialNumber = doc.RuntimeSerialNumber,
                                sidecarPath = effectiveSidecarPath,
                            },
                            retryable: false,
                            outcome: "indeterminate",
                            survivingPaths: survivingPaths);
                        return FailAndRecord(opId, partialFail, "indeterminate");
                    }
                }

                var responseData = BuildSuccessResponse(
                    opId,
                    "live_rhino",
                    scene,
                    doc.RuntimeSerialNumber,
                    model3dmPath: null,
                    sidecarPath: effectiveSidecarPath,
                    bundleId: string.IsNullOrWhiteSpace(effectiveSidecarPath) ? null : bundleId,
                    model3dmSha256: null,
                    importedCount,
                    replacedCount,
                    skippedCount,
                    duplicatedCount,
                    deletedDuplicatesCount,
                    summaryRecords,
                    sidecarRecords.Count,
                    warnings,
                    observedUtc);

                var ok = CadApiResponse.Ok(responseData);
                receiptStore.CompleteSuccess(
                    opId,
                    ok,
                    $"Imported {sidecarRecords.Count} object(s) into live Rhino serial {doc.RuntimeSerialNumber}.");
                return ok;
            }
            catch (Exception postEx)
            {
                preserveStages = true;
                var postSurviving = !string.IsNullOrWhiteSpace(effectiveSidecarPath)
                    ? new[]
                    {
                        BuildProbeItem(
                            "sidecarJson",
                            effectiveSidecarPath!,
                            "failed_post_commit",
                            plannedSidecarStagedPath ?? string.Empty,
                            plannedSidecarBackupPath ?? string.Empty),
                    }
                    : Array.Empty<object>();
                var partialPost = CadApiResponse.Fail(
                    CadErrorCode.PartialPublication,
                    $"Live Rhino import committed to document serial {doc.RuntimeSerialNumber}, but post-commit publication/finalization failed: {postEx.Message}",
                    500,
                    details: new
                    {
                        liveRhinoCommitted = true,
                        documentSerialNumber = doc.RuntimeSerialNumber,
                        sidecarPath = effectiveSidecarPath,
                    },
                    retryable: false,
                    outcome: "indeterminate",
                    survivingPaths: postSurviving);
                return FailAndRecord(opId, partialPost, "indeterminate");
            }
        }

        private CadApiResponse CommitStandaloneBundle(
            string opId,
            CadImportToRhinoRequest request,
            CadSceneSnapshot scene,
            string canonical3dmPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot dest3dmBaseline,
            string effectiveSidecarPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot sidecarBaseline,
            string stageRoot3dm,
            string stageRootSidecar,
            ref bool preserveStages)
        {
            if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(canonical3dmPath, dest3dmBaseline, out var preStage3dmErr))
            {
                return FailAndRecord(opId, preStage3dmErr!, "not_committed");
            }

            if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(effectiveSidecarPath, sidecarBaseline, out var preStageScErr))
            {
                return FailAndRecord(opId, preStageScErr!, "not_committed");
            }

            var manifestPath = Path.Combine(stageRoot3dm, "partial_publication_manifest.json");
            var bundleId = Guid.NewGuid().ToString("D");
            var sidecarRecords = new List<CadSidecarRecordDto>(scene.TopLevelItems.Count);
            var summaryRecords = new List<CadImportRecordSummary>(Math.Min(request.MaxReturnedItems, scene.TopLevelItems.Count));
            var warnings = new List<string>(scene.Warnings);
            var addedTopGuids = new List<Guid>(scene.TopLevelItems.Count);
            List<BundleSwapPlan> swapPlans;
            string sha256;
            string observedUtc;

            try
            {
                Directory.CreateDirectory(stageRoot3dm);
                if (!string.Equals(stageRootSidecar, stageRoot3dm, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(stageRootSidecar);
                }

                var stem3dm = Path.GetFileNameWithoutExtension(canonical3dmPath);
                var stemSc = Path.GetFileNameWithoutExtension(effectiveSidecarPath);
                var staged3dmPath = Path.Combine(stageRoot3dm, $"000_{stem3dm}.3dm");
                var stagedSidecarPath = Path.Combine(stageRootSidecar, $"001_{stemSc}.json");
                var uid8 = Guid.NewGuid().ToString("N").Substring(0, 8);
                var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

                swapPlans = new List<BundleSwapPlan>
                {
                    new BundleSwapPlan
                    {
                        Role = "model3dm",
                        DestPath = canonical3dmPath,
                        StagedPath = staged3dmPath,
                        TempBackupPath = Path.Combine(Path.GetDirectoryName(canonical3dmPath)!, $"{stem3dm}.rook_bak_{stamp}_{uid8}.3dm"),
                        Baseline = dest3dmBaseline,
                    },
                    new BundleSwapPlan
                    {
                        Role = "sidecarJson",
                        DestPath = effectiveSidecarPath,
                        StagedPath = stagedSidecarPath,
                        TempBackupPath = Path.Combine(Path.GetDirectoryName(effectiveSidecarPath)!, $"{stemSc}.rook_bak_{stamp}_{uid8}.json"),
                        Baseline = sidecarBaseline,
                    },
                };

                // 1. Build headless RhinoDoc in memory and export staged .3dm (preserves TextEntity.TextIsWrapped + FormatWidth cleanly)
                using (var doc3dm = RhinoDoc.CreateHeadless(null))
                {
                    if (doc3dm == null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InternalError,
                                "RhinoDoc.CreateHeadless returned null during standalone .3dm staging.",
                                500,
                                retryable: false,
                                outcome: "not_committed"),
                            "not_committed");
                    }

                    doc3dm.AdjustModelUnitSystem(scene.TargetRhinoUnit, false);
                    doc3dm.Strings.SetString("rook_cad_bundle_id", bundleId);

                    var headlessJournal = new List<LiveJournalEntry>();
                    var solidPatternIdx = EnsureLiveSolidHatchPattern(doc3dm, headlessJournal);

                    var layerIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (var lyrInfo in scene.Layers.Values.OrderBy(l => l.RhinoLayer.Length))
                    {
                        if (!EnsureLiveLayer(doc3dm, lyrInfo.RhinoLayer, lyrInfo.Color, headlessJournal, out var lyrIdx, out var lyrErr))
                        {
                            throw new InvalidOperationException(lyrErr ?? $"Failed to create/find Rhino layer '{lyrInfo.RhinoLayer}'.");
                        }

                        doc3dm.Layers[lyrIdx].Color = lyrInfo.Color;
                        layerIndices[lyrInfo.RhinoLayer] = lyrIdx;
                    }

                    var idefIndices = new Dictionary<string, int>(StringComparer.Ordinal);
                    var idefGuids = new Dictionary<string, Guid>(StringComparer.Ordinal);
                    if (!request.ExplodeBlocks)
                    {
                        foreach (var def in TopoSortBlockDefs(scene.BlockDefs))
                        {
                            var memberGeoms = new List<GeometryBase>(def.Members.Count);
                            var memberAttrs = new List<ObjectAttributes>(def.Members.Count);
                            foreach (var m in def.Members)
                            {
                                GeometryBase? g = null;
                                if (m.BlockCacheKey != null && idefGuids.TryGetValue(m.BlockCacheKey, out var childIdefGuid))
                                {
                                    g = new InstanceReferenceGeometry(childIdefGuid, m.InsertTransform);
                                }
                                else if (m.Geometry != null)
                                {
                                    g = m.Geometry.Duplicate();
                                    if (g is RhinoGeom.Hatch hh)
                                    {
                                        hh.PatternIndex = solidPatternIdx;
                                    }
                                }

                                if (g == null)
                                {
                                    continue;
                                }

                                var ma = new ObjectAttributes();
                                if (layerIndices.TryGetValue(m.RhinoLayer, out var mIdx))
                                {
                                    ma.LayerIndex = mIdx;
                                }

                                ma.ColorSource = ObjectColorSource.ColorFromObject;
                                ma.ObjectColor = m.EffectiveColor;
                                if (m.IsHiddenDefinitionMember)
                                {
                                    ma.Visible = false;
                                }

                                ApplyUserStringsToAttributes(ma, m.BuildRhinoUserStrings());
                                memberGeoms.Add(g);
                                memberAttrs.Add(ma);
                            }

                            var newDefIdx = doc3dm.InstanceDefinitions.Add(
                                def.UniqueRhinoName,
                                $"Imported from {scene.RootSource}",
                                Point3d.Origin,
                                memberGeoms,
                                memberAttrs);
                            if (newDefIdx < 0)
                            {
                                throw new InvalidOperationException($"Failed to create headless Rhino InstanceDefinition '{def.UniqueRhinoName}'.");
                            }

                            idefIndices[def.CacheKey] = newDefIdx;
                            idefGuids[def.CacheKey] = doc3dm.InstanceDefinitions[newDefIdx].Id;
                        }
                    }

                    foreach (var item in scene.TopLevelItems)
                    {
                        var hasBlockDef = item.BlockCacheKey != null && idefIndices.ContainsKey(item.BlockCacheKey);
                        if (!hasBlockDef && item.Geometry == null)
                        {
                            continue;
                        }

                        var addedId = AddItemToLiveRhino(doc3dm, item, layerIndices, idefIndices, solidPatternIdx);
                        if (addedId == Guid.Empty)
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.InternalError,
                                    $"Headless RhinoDoc failed to add object for '{item.EntityKey}'.",
                                    500,
                                    retryable: false,
                                    outcome: "not_committed"),
                                "not_committed");
                        }

                        addedTopGuids.Add(addedId);
                        RecordImportedItem(addedId, item, sidecarRecords, summaryRecords, request.MaxReturnedItems);
                    }

                    var writeOptions = new FileWriteOptions
                    {
                        FileVersion = 7,
                        SuppressDialogBoxes = true,
                        SuppressAllInput = true,
                        UpdateDocumentPath = false,
                        WriteGeometryOnly = false,
                        WriteUserData = true,
                    };
                    if (!doc3dm.Write3dmFile(staged3dmPath, writeOptions))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InternalError,
                                $"RhinoDoc.Write3dmFile failed for staged file '{staged3dmPath}'.",
                                500,
                                retryable: false,
                                outcome: "not_committed"),
                            "not_committed");
                    }
                }

                // 2. Compute SHA-256 and run strict File3dm.Read verification + 1:1 GUID bijection audit
                sha256 = ComputeSha256Hex(staged3dmPath);
                try
                {
                    using (var readBack = File3dm.Read(staged3dmPath))
                    {
                        if (readBack == null)
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.DwgVerificationFailed,
                                    $"File3dm.Read failed verification readback for '{staged3dmPath}'.",
                                    422,
                                    retryable: false,
                                    outcome: "not_committed"),
                                "not_committed");
                        }

                        var rbBundleId = readBack.Strings.GetValue("rook_cad_bundle_id");
                        if (!string.Equals(rbBundleId, bundleId, StringComparison.Ordinal))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.DwgVerificationFailed,
                                    $"File3dm verification bundleId mismatch: expected '{bundleId}', observed '{rbBundleId}'.",
                                    422,
                                    retryable: false,
                                    outcome: "not_committed"),
                                "not_committed");
                        }

                        var idefMemberIds = new HashSet<Guid>();
                        foreach (var idef in readBack.AllInstanceDefinitions)
                        {
                            foreach (var mid in idef.GetObjectIds())
                            {
                                idefMemberIds.Add(mid);
                            }
                        }

                        var readBackTopGuids = new HashSet<Guid>();
                        foreach (var obj in readBack.Objects)
                        {
                            if (obj.Attributes.IsInstanceDefinitionObject || idefMemberIds.Contains(obj.Attributes.ObjectId))
                            {
                                continue;
                            }

                            if (!readBackTopGuids.Add(obj.Attributes.ObjectId))
                            {
                                return FailAndRecord(
                                    opId,
                                    CadApiResponse.Fail(
                                        CadErrorCode.DwgVerificationFailed,
                                        $"File3dm verification detected duplicate top-level GUID '{obj.Attributes.ObjectId:D}'.",
                                        422,
                                        retryable: false,
                                        outcome: "not_committed"),
                                    "not_committed");
                            }
                        }

                        var sidecarGuids = new HashSet<Guid>();
                        foreach (var rec in sidecarRecords)
                        {
                            if (!Guid.TryParse(rec.RhinoObjectId, out var g) || !sidecarGuids.Add(g))
                            {
                                return FailAndRecord(
                                    opId,
                                    CadApiResponse.Fail(
                                        CadErrorCode.DwgVerificationFailed,
                                        $"Sidecar verification detected invalid/duplicate GUID '{rec.RhinoObjectId}'.",
                                        422,
                                        retryable: false,
                                        outcome: "not_committed"),
                                    "not_committed");
                            }
                        }

                        if (readBackTopGuids.Count != sidecarGuids.Count || !readBackTopGuids.SetEquals(sidecarGuids))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.DwgVerificationFailed,
                                    $"File3dm 1:1 GUID bijection audit failed: topLevel3dm={readBackTopGuids.Count}, sidecar={sidecarGuids.Count}.",
                                    422,
                                    retryable: false,
                                    outcome: "not_committed"),
                                "not_committed");
                        }
                    }
                }
                catch (Exception readBackEx) when (!(readBackEx is CadResourceLimitException))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgVerificationFailed,
                            $"File3dm.Read verification failed for '{staged3dmPath}': {readBackEx.Message}",
                            422,
                            retryable: false,
                            outcome: "not_committed"),
                        "not_committed");
                }

                // 3. Stage & parse-validate sidecar JSON on sidecar volume
                observedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var sidecarDoc = BuildSidecarDocument(
                    bundleId,
                    sha256,
                    opId,
                    "standalone_3dm",
                    scene,
                    rhinoSerial: null,
                    sidecarRecords,
                    observedUtc);

                var sidecarJson = JsonSerializer.Serialize(sidecarDoc, SidecarJsonOptions);
                File.WriteAllText(stagedSidecarPath, sidecarJson, new UTF8Encoding(false));
                try
                {
                    using (JsonDocument.Parse(File.ReadAllText(stagedSidecarPath, Encoding.UTF8)))
                    {
                    }
                }
                catch (Exception jsonVerifyEx) when (!(jsonVerifyEx is CadResourceLimitException))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgVerificationFailed,
                            $"Sidecar JSON verification failed for '{stagedSidecarPath}': {jsonVerifyEx.Message}",
                            422,
                            retryable: false,
                            outcome: "not_committed"),
                        "not_committed");
                }

            // 4. Write pre-swap recovery manifest BEFORE Swap 1 (with populated initial observations)
            RecordSwapObservations(swapPlans);
            if (!TryWriteBundleManifest(manifestPath, opId, bundleId, sha256, swapPlans, failedFile: null, out var manErr))
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"Failed to write pre-swap bundle recovery manifest '{manifestPath}': {manErr}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
            }
            catch (Exception preSwapEx) when (!(preSwapEx is CadResourceLimitException))
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"Standalone .3dm bundle staging failed before publication: {preSwapEx.Message}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }

            // 5. Publish .3dm then .sidecar.json preserving backups across both swaps
            for (var i = 0; i < swapPlans.Count; i++)
            {
                var p = swapPlans[i];
                if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(p.DestPath, p.Baseline, out var dirRaceErr))
                {
                    if (i == 0)
                    {
                        return FailAndRecord(opId, dirRaceErr!, "not_committed");
                    }

                    preserveStages = true;
                    p.PublishState = "failed_pre_swap";
                    RecordSwapObservations(swapPlans);
                    TryWriteBundleManifest(manifestPath, opId, bundleId, sha256, swapPlans, p.DestPath, out _);
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.PartialPublication,
                            $"Bundle publication stopped at swap {i} ('{p.DestPath}'): {dirRaceErr?.Message}",
                            500,
                            details: new { bundleId, model3dmSha256 = sha256, manifestPath, failedFile = p.DestPath },
                            retryable: false,
                            outcome: "indeterminate",
                            survivingPaths: BuildBundleSurvivingPaths(manifestPath, swapPlans)),
                        "indeterminate");
                }

                bool swapOk;
                CadApiResponse? swapErr;
                if (p.Baseline.ExistedAtPreflight && request.Overwrite)
                {
                    var expMtime = p.Baseline.HasIdentity ? p.Baseline.Identity.LastWriteUtc : DateTime.MinValue;
                    swapOk = AutoCadFileIdentity.TryPublishReplaceExisting(
                        p.StagedPath,
                        p.DestPath,
                        p.TempBackupPath,
                        keepBackup: true,
                        p.Baseline.Identity,
                        expMtime,
                        out _,
                        out var repWarn,
                        out swapErr);
                    if (!string.IsNullOrEmpty(repWarn))
                    {
                        warnings.Add(repWarn!);
                    }
                }
                else
                {
                    swapOk = AutoCadFileIdentity.TryPublishCreateNew(p.StagedPath, p.DestPath, out swapErr);
                }

                if (!swapOk)
                {
                    RecordSwapObservations(swapPlans);
                    if (i == 0 && swapErr != null && swapErr.ErrorCode != CadErrorCode.PartialPublication)
                    {
                        return FailAndRecord(opId, swapErr, swapErr.Outcome ?? "not_committed");
                    }

                    preserveStages = true;
                    p.PublishState = swapErr?.ErrorCode == CadErrorCode.PartialPublication ? "failed_ambiguous" : "failed_pre_swap";
                    TryWriteBundleManifest(manifestPath, opId, bundleId, sha256, swapPlans, p.DestPath, out _);
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.PartialPublication,
                            $"Standalone .3dm bundle publication failed at '{p.DestPath}': {swapErr?.Message}",
                            500,
                            details: new { bundleId, model3dmSha256 = sha256, manifestPath, failedFile = p.DestPath },
                            retryable: false,
                            outcome: "indeterminate",
                            survivingPaths: BuildBundleSurvivingPaths(manifestPath, swapPlans)),
                        "indeterminate");
                }

                p.PublishState = "published";
                RecordSwapObservations(swapPlans);
                if (!TryWriteBundleManifest(manifestPath, opId, bundleId, sha256, swapPlans, failedFile: null, out var postManErr))
                {
                    preserveStages = true;
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.PartialPublication,
                            $"Bundle publication halted at swap {i} ('{p.DestPath}') because recovery manifest update failed: {postManErr}",
                            500,
                            details: new
                            {
                                bundleId,
                                model3dmSha256 = sha256,
                                manifestPath,
                                failedFile = p.DestPath,
                                swapIndex = i,
                            },
                            retryable: false,
                            outcome: "indeterminate",
                            survivingPaths: BuildBundleSurvivingPaths(manifestPath, swapPlans)),
                        "indeterminate");
                }
            }

            // Record committed receipt FIRST before cleaning up swap backups!
            var responseData = BuildSuccessResponse(
                opId,
                "standalone_3dm",
                scene,
                rhinoSerial: null,
                canonical3dmPath,
                effectiveSidecarPath,
                bundleId,
                sha256,
                sidecarRecords.Count,
                replacedCount: 0,
                skippedCount: 0,
                duplicatedCount: 0,
                deletedDuplicatesCount: 0,
                summaryRecords,
                sidecarRecords.Count,
                warnings,
                observedUtc);

            var ok = CadApiResponse.Ok(responseData);
            receiptStore.CompleteSuccess(
                opId,
                ok,
                $"Exported standalone .3dm bundle ({sidecarRecords.Count} objects) to '{canonical3dmPath}'.");

            foreach (var p in swapPlans)
            {
                if (p.Baseline.ExistedAtPreflight && File.Exists(p.TempBackupPath))
                {
                    try { File.Delete(p.TempBackupPath); } catch { }
                }
            }

            return ok;
        }

        private static bool TryResolveLiveRhinoDoc(
            uint? requestedSerial,
            out RhinoDoc? doc,
            out double? metersPerCustomUnit,
            out CadApiResponse? error)
        {
            metersPerCustomUnit = null;
            error = null;

            doc = requestedSerial.HasValue
                ? RhinoDoc.FromRuntimeSerialNumber(requestedSerial.Value)
                : RhinoDoc.ActiveDoc;

            if (doc == null)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.NoActiveRhinoDocument,
                    requestedSerial.HasValue
                        ? $"Requested Rhino document serial {requestedSerial.Value} is not open."
                        : "No active Rhino document is currently open.",
                    409,
                    retryable: true,
                    outcome: "not_started");
                return false;
            }

            if (doc.ModelUnitSystem == UnitSystem.CustomUnits)
            {
                doc.GetCustomUnitSystem(true, out _, out var mPerCustom);
                if (double.IsNaN(mPerCustom) || double.IsInfinity(mPerCustom) || mPerCustom <= 0.0)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        "Rhino document uses CustomUnits with an invalid scale.",
                        422,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                metersPerCustomUnit = mPerCustom;
            }

            return true;
        }

        private static int EnsureLiveSolidHatchPattern(RhinoDoc doc, List<LiveJournalEntry> journal)
        {
            var found = doc.HatchPatterns.FindName("Solid");
            if (found != null)
            {
                return found.Index;
            }

            var addedIdx = doc.HatchPatterns.Add(HatchPattern.Defaults.Solid);
            if (addedIdx >= 0)
            {
                journal.Add(new LiveJournalEntry { IsNewHatchPattern = true, AddedHatchPatternIndex = addedIdx });
            }

            return addedIdx;
        }

        private static List<CadTranslatedBlockDefInfo> TopoSortBlockDefs(IReadOnlyDictionary<string, CadTranslatedBlockDefInfo> blockDefs)
        {
            var result = new List<CadTranslatedBlockDefInfo>(blockDefs.Count);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var visiting = new HashSet<string>(StringComparer.Ordinal);

            void Visit(string key)
            {
                if (visited.Contains(key) || !blockDefs.TryGetValue(key, out var def))
                {
                    return;
                }

                if (!visiting.Add(key))
                {
                    return;
                }

                foreach (var m in def.Members)
                {
                    if (!string.IsNullOrEmpty(m.BlockCacheKey))
                    {
                        Visit(m.BlockCacheKey!);
                    }
                }

                visiting.Remove(key);
                if (visited.Add(key))
                {
                    result.Add(def);
                }
            }

            foreach (var key in blockDefs.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                Visit(key);
            }

            return result;
        }

        private static bool EnsureLiveLayer(
            RhinoDoc doc,
            string fullPath,
            System.Drawing.Color color,
            List<LiveJournalEntry> journal,
            out int layerIndex,
            out string? error)
        {
            error = null;
            layerIndex = doc.Layers.FindByFullPath(fullPath, -1);
            if (layerIndex >= 0)
            {
                return true;
            }

            var segments = fullPath.Split(new[] { "::" }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
            {
                error = "Empty layer path.";
                return false;
            }

            var parentId = Guid.Empty;
            var currentFull = string.Empty;
            var currentIdx = -1;
            for (var i = 0; i < segments.Length; i++)
            {
                currentFull = i == 0 ? segments[0] : currentFull + "::" + segments[i];
                var existing = doc.Layers.FindByFullPath(currentFull, -1);
                if (existing >= 0)
                {
                    currentIdx = existing;
                    parentId = doc.Layers[existing].Id;
                    continue;
                }

                var lyr = new Layer
                {
                    Name = segments[i],
                    Color = i == segments.Length - 1 ? color : System.Drawing.Color.Black,
                };
                if (parentId != Guid.Empty)
                {
                    lyr.ParentLayerId = parentId;
                }

                var newIdx = doc.Layers.Add(lyr);
                if (newIdx < 0)
                {
                    error = $"LayerTable.Add failed for '{currentFull}'.";
                    return false;
                }

                journal.Add(new LiveJournalEntry { IsNewLayer = true, AddedLayerIndex = newIdx });
                currentIdx = newIdx;
                parentId = doc.Layers[newIdx].Id;
            }

            layerIndex = currentIdx;
            return layerIndex >= 0;
        }

        private static Dictionary<(string RootSource, string EntityKey), List<RhinoObject>> IndexLiveObjectsByIdentity(RhinoDoc doc)
        {
            var map = new Dictionary<(string, string), List<RhinoObject>>();
            var settings = new ObjectEnumeratorSettings
            {
                NormalObjects = true,
                LockedObjects = true,
                HiddenObjects = true,
                IdefObjects = false,
                DeletedObjects = false,
                ReferenceObjects = false,
            };

            foreach (var obj in doc.Objects.GetObjectList(settings))
            {
                if (obj == null || obj.IsDeleted)
                {
                    continue;
                }

                var root = obj.Attributes.GetUserString("rook_cad_root_source");
                var key = obj.Attributes.GetUserString("rook_cad_entity_key");
                if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(key))
                {
                    continue;
                }

                var tuple = (root!.ToLowerInvariant(), key!);
                if (!map.TryGetValue(tuple, out var list))
                {
                    list = new List<RhinoObject>();
                    map[tuple] = list;
                }

                list.Add(obj);
            }

            return map;
        }

        private static int? TryReadIntUserString(RhinoObject obj, string key)
        {
            var raw = obj.Attributes.GetUserString(key);
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;
        }

        private static string GetRhinoObjectGeometryClass(RhinoObject obj)
        {
            if (obj is InstanceObject)
            {
                return "InstanceObject";
            }

            return obj.Geometry switch
            {
                Curve => "Curve",
                RhinoGeom.Hatch => "Hatch",
                RhinoGeom.Point => "Point",
                TextEntity => "TextEntity",
                Mesh => "Mesh",
                Brep => "Brep",
                _ => obj.Geometry?.GetType().Name ?? "Other",
            };
        }

        private static Guid AddItemToLiveRhino(
            RhinoDoc doc,
            CadTranslatedEntityItem item,
            IReadOnlyDictionary<string, int> layerIndices,
            IReadOnlyDictionary<string, int> idefIndices,
            int solidPatternIdx)
        {
            var attrs = new ObjectAttributes();
            if (layerIndices.TryGetValue(item.RhinoLayer, out var lyrIdx))
            {
                attrs.LayerIndex = lyrIdx;
            }

            attrs.ColorSource = ObjectColorSource.ColorFromObject;
            attrs.ObjectColor = item.EffectiveColor;
            ApplyUserStringsToAttributes(attrs, item.BuildRhinoUserStrings());

            if (item.BlockCacheKey != null && idefIndices.TryGetValue(item.BlockCacheKey, out var idefIdx))
            {
                return doc.Objects.AddInstanceObject(idefIdx, item.InsertTransform, attrs);
            }

            if (item.Geometry == null)
            {
                return Guid.Empty;
            }

            var geom = item.Geometry.Duplicate();
            switch (geom)
            {
                case Curve c: return doc.Objects.AddCurve(c, attrs);
                case RhinoGeom.Hatch h:
                    h.PatternIndex = solidPatternIdx;
                    return doc.Objects.AddHatch(h, attrs);
                case RhinoGeom.Point p: return doc.Objects.AddPoint(p.Location, attrs);
                case TextEntity t: return doc.Objects.AddText(t, attrs);
                case Mesh m: return doc.Objects.AddMesh(m, attrs);
                case Brep b: return doc.Objects.AddBrep(b, attrs);
                default: return Guid.Empty;
            }
        }

        private static ObjectAttributes BuildMergedLiveObjectAttributes(
            ObjectAttributes existing,
            CadTranslatedEntityItem item,
            IReadOnlyDictionary<string, int> layerIndices)
        {
            var next = existing.Duplicate();
            var existingStrings = next.GetUserStrings();
            if (existingStrings != null && existingStrings.Count > 0)
            {
                var existingDict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var k in existingStrings.AllKeys)
                {
                    if (!string.IsNullOrEmpty(k))
                    {
                        existingDict[k!] = existingStrings[k] ?? string.Empty;
                    }
                }

                var keysToClear = CadImportDiffHelpers.ComputeKeysToClearOnReplace(existingDict);
                foreach (var k in existingStrings.AllKeys)
                {
                    if (!string.IsNullOrEmpty(k) && keysToClear.Contains(k!))
                    {
                        next.SetUserString(k, null);
                    }
                }
            }

            if (layerIndices.TryGetValue(item.RhinoLayer, out var lyrIdx))
            {
                next.LayerIndex = lyrIdx;
            }

            next.ColorSource = ObjectColorSource.ColorFromObject;
            next.ObjectColor = item.EffectiveColor;
            ApplyUserStringsToAttributes(next, item.BuildRhinoUserStrings());
            return next;
        }

        private static bool ReplaceGeometryCompat(RhinoDoc doc, Guid id, GeometryBase geom)
        {
            return geom switch
            {
                Curve c => doc.Objects.Replace(id, c),
                RhinoGeom.Hatch h => doc.Objects.Replace(id, h),
                RhinoGeom.Point p => doc.Objects.Replace(id, p),
                TextEntity t => doc.Objects.Replace(id, t),
                Mesh m => doc.Objects.Replace(id, m),
                Brep b => doc.Objects.Replace(id, b),
                _ => doc.Objects.Replace(id, geom, ignoreModes: true),
            };
        }

        private static void DeleteWithJournal(RhinoDoc doc, Guid id, List<LiveJournalEntry> journal)
        {
            var obj = doc.Objects.FindId(id);
            if (obj == null || obj.IsDeleted)
            {
                return;
            }

            var priorSn = obj.RuntimeSerialNumber;
            var priorGeom = obj.Geometry?.Duplicate();
            var priorAttrs = obj.Attributes.Duplicate();

            if (!doc.Objects.Delete(id, quiet: true))
            {
                throw new InvalidOperationException($"Failed to delete superseded Rhino object '{id:D}'.");
            }

            journal.Add(new LiveJournalEntry
            {
                IsDeleted = true,
                ObjectId = obj.Id,
                PriorRuntimeSerialNumber = priorSn,
                PriorGeometry = priorGeom,
                PriorAttributes = priorAttrs,
            });
        }

        private static bool TryVerifyAndRollbackLiveJournal(
            RhinoDoc doc,
            List<LiveJournalEntry> journal,
            out string? failureReason)
        {
            failureReason = null;
            var ok = true;
            var objectRollbackFailed = false;

            for (var i = journal.Count - 1; i >= 0; i--)
            {
                var entry = journal[i];
                try
                {
                    if (entry.IsAdded)
                    {
                        doc.Objects.Delete(entry.ObjectId, quiet: true);
                        var afterDel = doc.Objects.FindId(entry.ObjectId);
                        if (afterDel != null && !afterDel.IsDeleted)
                        {
                            ok = false;
                            objectRollbackFailed = true;
                            failureReason ??= $"Added object '{entry.ObjectId:D}' could not be deleted during rollback.";
                        }
                    }
                    else if (entry.IsDeleted)
                    {
                        if (!doc.Objects.Undelete(entry.PriorRuntimeSerialNumber))
                        {
                            ok = false;
                            objectRollbackFailed = true;
                            failureReason ??= $"Failed to Undelete object '{entry.ObjectId:D}' (serial {entry.PriorRuntimeSerialNumber}).";
                            continue;
                        }

                        var restored = doc.Objects.FindId(entry.ObjectId);
                        if (!VerifyRestoredObjectMatchesSnapshot(restored, entry.PriorGeometry, entry.PriorAttributes, out var undeleteMismatch))
                        {
                            ok = false;
                            objectRollbackFailed = true;
                            failureReason ??= $"Undeleted object '{entry.ObjectId:D}' failed rollback snapshot verification: {undeleteMismatch}";
                        }
                    }
                    else if (entry.IsReplaced)
                    {
                        if (entry.PriorGeometry == null ||
                            !ReplaceGeometryCompat(doc, entry.ObjectId, entry.PriorGeometry) ||
                            entry.PriorAttributes == null ||
                            !doc.Objects.ModifyAttributes(entry.ObjectId, entry.PriorAttributes, quiet: true))
                        {
                            ok = false;
                            objectRollbackFailed = true;
                            failureReason ??= $"Failed to restore prior geometry/attributes for '{entry.ObjectId:D}'.";
                            continue;
                        }

                        var live = doc.Objects.FindId(entry.ObjectId);
                        if (!VerifyRestoredObjectMatchesSnapshot(live, entry.PriorGeometry, entry.PriorAttributes, out var replaceMismatch))
                        {
                            ok = false;
                            objectRollbackFailed = true;
                            failureReason ??= $"Restored object '{entry.ObjectId:D}' failed rollback snapshot verification: {replaceMismatch}";
                        }
                    }
                    else if (entry.IsNewIdef)
                    {
                        if (objectRollbackFailed)
                        {
                            continue;
                        }

                        if (!doc.InstanceDefinitions.Purge(entry.AddedIdefIndex))
                        {
                            ok = false;
                            failureReason ??= $"Failed to purge newly added InstanceDefinition index {entry.AddedIdefIndex} during rollback.";
                        }
                    }
                    else if (entry.IsNewLayer)
                    {
                        if (objectRollbackFailed)
                        {
                            continue;
                        }

                        if (!doc.Layers.Purge(entry.AddedLayerIndex, quiet: true))
                        {
                            ok = false;
                            failureReason ??= $"Failed to purge newly added Layer index {entry.AddedLayerIndex} during rollback.";
                        }
                    }
                    else if (entry.IsNewHatchPattern)
                    {
                        if (objectRollbackFailed)
                        {
                            continue;
                        }

                        if (!doc.HatchPatterns.Delete(entry.AddedHatchPatternIndex, quiet: true))
                        {
                            ok = false;
                            failureReason ??= $"Failed to delete newly added HatchPattern index {entry.AddedHatchPatternIndex} during rollback.";
                        }
                    }
                }
                catch (Exception ex)
                {
                    ok = false;
                    if (entry.IsAdded || entry.IsDeleted || entry.IsReplaced)
                    {
                        objectRollbackFailed = true;
                    }

                    failureReason ??= ex.Message;
                }
            }

            try { doc.Views.Redraw(); } catch { }
            return ok;
        }

        private static bool VerifyRestoredObjectMatchesSnapshot(
            RhinoObject? live,
            GeometryBase? priorGeom,
            ObjectAttributes? priorAttrs,
            out string reason)
        {
            if (live == null || live.IsDeleted)
            {
                reason = "object is missing or deleted";
                return false;
            }

            if (priorGeom != null)
            {
                if (live.Geometry == null || live.Geometry.ObjectType != priorGeom.ObjectType)
                {
                    reason = $"geometry type mismatch (expected {priorGeom.ObjectType}, observed {live.Geometry?.ObjectType.ToString() ?? "null"})";
                    return false;
                }

                if (priorGeom is InstanceReferenceGeometry priorIref && live.Geometry is InstanceReferenceGeometry liveIref)
                {
                    if (priorIref.ParentIdefId != liveIref.ParentIdefId || priorIref.Xform != liveIref.Xform)
                    {
                        reason = "instance reference definition or transform mismatch";
                        return false;
                    }
                }
                else if (!GeometryBase.GeometryEquals(live.Geometry, priorGeom))
                {
                    reason = "restored geometry failed GeometryBase.GeometryEquals verification";
                    return false;
                }
            }

            if (priorAttrs != null)
            {
                if (live.Attributes.LayerIndex != priorAttrs.LayerIndex)
                {
                    reason = $"layer index mismatch (expected {priorAttrs.LayerIndex}, observed {live.Attributes.LayerIndex})";
                    return false;
                }

                if (!string.Equals(live.Attributes.Name ?? string.Empty, priorAttrs.Name ?? string.Empty, StringComparison.Ordinal))
                {
                    reason = "object name mismatch";
                    return false;
                }

                if (live.Attributes.ColorSource != priorAttrs.ColorSource ||
                    live.Attributes.ObjectColor != priorAttrs.ObjectColor ||
                    live.Attributes.MaterialSource != priorAttrs.MaterialSource ||
                    live.Attributes.MaterialIndex != priorAttrs.MaterialIndex ||
                    live.Attributes.LinetypeSource != priorAttrs.LinetypeSource ||
                    live.Attributes.LinetypeIndex != priorAttrs.LinetypeIndex ||
                    live.Attributes.PlotColorSource != priorAttrs.PlotColorSource ||
                    live.Attributes.PlotColor != priorAttrs.PlotColor ||
                    live.Attributes.PlotWeightSource != priorAttrs.PlotWeightSource ||
                    Math.Abs(live.Attributes.PlotWeight - priorAttrs.PlotWeight) > 1e-9 ||
                    live.Attributes.Visible != priorAttrs.Visible ||
                    live.Attributes.Mode != priorAttrs.Mode)
                {
                    reason = "object attribute metadata mismatch (color/material/linetype/plot/mode)";
                    return false;
                }

                var expectedGroups = (priorAttrs.GetGroupList() ?? Array.Empty<int>()).OrderBy(x => x).ToArray();
                var actualGroups = (live.Attributes.GetGroupList() ?? Array.Empty<int>()).OrderBy(x => x).ToArray();
                if (!expectedGroups.SequenceEqual(actualGroups))
                {
                    reason = "object group membership mismatch";
                    return false;
                }

                var expectedStrings = priorAttrs.GetUserStrings();
                var actualStrings = live.Attributes.GetUserStrings();
                var expectedCount = expectedStrings?.Count ?? 0;
                var actualCount = actualStrings?.Count ?? 0;
                if (expectedCount != actualCount)
                {
                    reason = $"user string count mismatch (expected {expectedCount}, observed {actualCount})";
                    return false;
                }

                if (expectedStrings != null && actualStrings != null)
                {
                    foreach (var k in expectedStrings.AllKeys)
                    {
                        if (!string.Equals(expectedStrings[k], actualStrings[k], StringComparison.Ordinal))
                        {
                            reason = $"user string '{k}' mismatch";
                            return false;
                        }
                    }
                }
            }

            reason = string.Empty;
            return true;
        }

        private static bool TryPublishSidecarAfterLiveCommit(
            string sidecarPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot baseline,
            string stageRoot,
            string stagedPath,
            string backupPath,
            CadSidecarDocumentDto sidecarDoc,
            bool overwrite,
            out string? errorMessage,
            out object survivingPaths,
            ref bool preserveStages)
        {
            errorMessage = null;

            try
            {
                if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(sidecarPath, baseline, out var preStageDirErr))
                {
                    errorMessage = preStageDirErr?.Message;
                    preserveStages = true;
                    survivingPaths = new[]
                    {
                        BuildProbeItem("sidecarJson", sidecarPath, "failed_pre_swap", stagedPath, backupPath),
                    };
                    return false;
                }

                Directory.CreateDirectory(stageRoot);
                var json = JsonSerializer.Serialize(sidecarDoc, SidecarJsonOptions);
                File.WriteAllText(stagedPath, json, new UTF8Encoding(false));
                using (JsonDocument.Parse(File.ReadAllText(stagedPath, Encoding.UTF8))) { }

                if (!AutoCadFileIdentity.VerifyParentDirectoryMatchesBaseline(sidecarPath, baseline, out var dirErr))
                {
                    errorMessage = dirErr?.Message;
                    preserveStages = true;
                    survivingPaths = new[]
                    {
                        BuildProbeItem("sidecarJson", sidecarPath, "failed_pre_swap", stagedPath, backupPath),
                    };
                    return false;
                }

                bool ok;
                CadApiResponse? pubErr;
                if (baseline.ExistedAtPreflight && overwrite)
                {
                    var mtime = baseline.HasIdentity ? baseline.Identity.LastWriteUtc : DateTime.MinValue;
                    ok = AutoCadFileIdentity.TryPublishReplaceExisting(
                        stagedPath, sidecarPath, backupPath, keepBackup: true, baseline.Identity, mtime, out _, out _, out pubErr);
                }
                else
                {
                    ok = AutoCadFileIdentity.TryPublishCreateNew(stagedPath, sidecarPath, out pubErr);
                }

                if (!ok)
                {
                    errorMessage = pubErr?.Message ?? "publish failed";
                    preserveStages = true;
                    survivingPaths = new[]
                    {
                        BuildProbeItem("sidecarJson", sidecarPath, pubErr?.ErrorCode == CadErrorCode.PartialPublication ? "failed_ambiguous" : "failed_pre_swap", stagedPath, backupPath),
                    };
                    return false;
                }

                if (baseline.ExistedAtPreflight && File.Exists(backupPath))
                {
                    try { File.Delete(backupPath); } catch { }
                }

                survivingPaths = Array.Empty<object>();
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                preserveStages = true;
                survivingPaths = new[]
                {
                    BuildProbeItem("sidecarJson", sidecarPath, "failed_pre_swap", stagedPath, backupPath),
                };
                return false;
            }
        }

        private static object BuildProbeItem(string role, string destPath, string state, string stagedPath, string backupPath) =>
            new
            {
                role,
                path = destPath,
                state,
                stagedPath = string.IsNullOrEmpty(stagedPath) ? null : stagedPath,
                backupPath = string.IsNullOrEmpty(backupPath) ? null : backupPath,
                destStatus = AutoCadFileIdentity.ProbePathPresence(destPath).Status,
                stagedStatus = string.IsNullOrEmpty(stagedPath) ? "absent" : AutoCadFileIdentity.ProbePathPresence(stagedPath).Status,
                backupStatus = string.IsNullOrEmpty(backupPath) ? "absent" : AutoCadFileIdentity.ProbePathPresence(backupPath).Status,
            };

        private static void RecordSwapObservations(List<BundleSwapPlan> plans)
        {
            foreach (var p in plans)
            {
                p.ObservedDestStatus = AutoCadFileIdentity.ProbePathPresence(p.DestPath).Status;
                p.ObservedStagedStatus = AutoCadFileIdentity.ProbePathPresence(p.StagedPath).Status;
                p.ObservedBackupStatus = AutoCadFileIdentity.ProbePathPresence(p.TempBackupPath).Status;
            }
        }

        private static object BuildBundleSurvivingPaths(string manifestPath, List<BundleSwapPlan> plans) =>
            plans.Select(p => new
            {
                role = p.Role,
                path = p.DestPath,
                state = p.PublishState,
                destStatus = p.ObservedDestStatus ?? AutoCadFileIdentity.ProbePathPresence(p.DestPath).Status,
                stagedStatus = p.ObservedStagedStatus ?? AutoCadFileIdentity.ProbePathPresence(p.StagedPath).Status,
                backupStatus = p.ObservedBackupStatus ?? AutoCadFileIdentity.ProbePathPresence(p.TempBackupPath).Status,
                manifestPath,
            }).ToArray();

        private static bool TryWriteBundleManifest(
            string manifestPath,
            string opId,
            string bundleId,
            string model3dmSha256,
            List<BundleSwapPlan> plans,
            string? failedFile,
            out string? errorMessage)
        {
            return AutoCadMutationPublicationHelper.TryWriteManifest(
                manifestPath,
                new
                {
                    operationId = opId,
                    bundleId,
                    model3dmSha256,
                    failedFile,
                    files = plans.Select(p => new
                    {
                        p.Role,
                        p.DestPath,
                        p.StagedPath,
                        p.TempBackupPath,
                        existedAtPreflight = p.Baseline.ExistedAtPreflight,
                        expectedIdentityKey = p.Baseline.HasIdentity ? p.Baseline.Identity.IdentityKey : null,
                        expectedLastWriteUtc = p.Baseline.HasIdentity ? p.Baseline.Identity.LastWriteUtc.ToString("O", CultureInfo.InvariantCulture) : null,
                        expectedFileSizeBytes = p.Baseline.HasIdentity ? (long?)p.Baseline.Identity.FileSizeBytes : null,
                        expectedParentIdentityKey = p.Baseline.HasParentIdentity ? p.Baseline.ParentDirectoryIdentity.IdentityKey : null,
                        p.PublishState,
                        p.ObservedDestStatus,
                        p.ObservedStagedStatus,
                        p.ObservedBackupStatus,
                    }),
                },
                out errorMessage);
        }

        private static void ApplyUserStringsToAttributes(ObjectAttributes attrs, IReadOnlyDictionary<string, string> userStrings)
        {
            foreach (var kv in userStrings)
            {
                attrs.SetUserString(kv.Key, kv.Value);
            }
        }

        private static void RecordImportedItem(
            Guid rhinoObjectId,
            CadTranslatedEntityItem item,
            List<CadSidecarRecordDto> sidecarRecords,
            List<CadImportRecordSummary> summaryRecords,
            int maxReturnedItems)
        {
            var idStr = rhinoObjectId.ToString("D");
            sidecarRecords.Add(new CadSidecarRecordDto
            {
                RhinoObjectId = idStr,
                RhinoGeometryType = item.RhinoGeometryType,
                RhinoLayer = item.RhinoLayer,
                EntityKey = item.EntityKey,
                PartIndex = item.PartIndex,
                PartCount = item.PartCount,
                RootSource = item.RootSource,
                SourceDwgPath = item.SourceDwgPath,
                Handle = item.Handle,
                CadEntityType = item.CadEntityType,
                CadLayer = item.CadLayer,
                Space = item.Space,
                InXref = item.InXref,
                HostXrefName = item.HostXrefName,
                BlockName = item.BlockName,
                AreaStatus = item.AreaStatus,
                Area = item.Area,
                Text = item.Text,
                BboxMin = item.BboxMin,
                BboxMax = item.BboxMax,
                Attributes = item.Attributes,
                UserStrings = item.BuildRhinoUserStrings(),
            });

            if (summaryRecords.Count < maxReturnedItems)
            {
                summaryRecords.Add(new CadImportRecordSummary
                {
                    RhinoObjectId = idStr,
                    RhinoGeometryType = item.RhinoGeometryType,
                    RhinoLayer = item.RhinoLayer,
                    EntityKey = item.EntityKey,
                    PartIndex = item.PartIndex,
                    PartCount = item.PartCount,
                    RootSource = item.RootSource,
                    SourceDwgPath = item.SourceDwgPath,
                    Handle = item.Handle,
                    CadEntityType = item.CadEntityType,
                    CadLayer = item.CadLayer,
                    Space = item.Space,
                    InXref = item.InXref,
                    HostXrefName = item.HostXrefName,
                    BlockName = item.BlockName,
                    AreaStatus = item.AreaStatus,
                    Area = item.Area,
                    Text = item.Text,
                    BboxMin = item.BboxMin,
                    BboxMax = item.BboxMax,
                });
            }
        }

        private CadSidecarDocumentDto BuildSidecarDocument(
            string bundleId,
            string? model3dmSha256,
            string opId,
            string mode,
            CadSceneSnapshot scene,
            uint? rhinoSerial,
            List<CadSidecarRecordDto> records,
            string observedUtc)
        {
            return new CadSidecarDocumentDto
            {
                BundleId = bundleId,
                Model3dmSha256 = model3dmSha256,
                OperationId = opId,
                HostSessionId = receiptStore.HostSessionId,
                Mode = mode,
                SourceMode = scene.SourceMode,
                SourcePath = scene.FilePath,
                DocumentKey = scene.DocumentKey,
                RhinoDocumentSerialNumber = rhinoSerial,
                SourceUnits = scene.SourceUnitsLabel,
                TargetUnits = scene.TargetUnitsLabel,
                UnitScale = scene.UnitScale,
                ScopeComplete = scene.ScopeComplete,
                IncompleteScopes = scene.IncompleteScopes,
                Records = records,
                ObservedUtc = observedUtc,
            };
        }

        private CadImportToRhinoResponse BuildSuccessResponse(
            string opId,
            string mode,
            CadSceneSnapshot scene,
            uint? rhinoSerial,
            string? model3dmPath,
            string? sidecarPath,
            string? bundleId,
            string? model3dmSha256,
            int importedCount,
            int replacedCount,
            int skippedCount,
            int duplicatedCount,
            int deletedDuplicatesCount,
            List<CadImportRecordSummary> summaryRecords,
            int totalRecordsCount,
            List<string> warnings,
            string observedUtc)
        {
            var layers = scene.Layers.Values
                .OrderBy(l => l.RhinoLayer, StringComparer.OrdinalIgnoreCase)
                .Select(l => new CadImportLayerSummary
                {
                    CadLayer = l.CadLayer,
                    RhinoLayer = l.RhinoLayer,
                    InXref = l.InXref,
                    XrefName = l.XrefName,
                    Color = new[] { (int)l.Color.R, (int)l.Color.G, (int)l.Color.B },
                })
                .ToList();

            return new CadImportToRhinoResponse
            {
                HostSessionId = receiptStore.HostSessionId,
                OperationId = opId,
                CommitState = "committed",
                Mode = mode,
                SourceMode = scene.SourceMode,
                FilePath = scene.FilePath,
                DocumentKey = scene.DocumentKey,
                RhinoDocumentSerialNumber = rhinoSerial,
                Model3dmPath = model3dmPath,
                SidecarPath = sidecarPath,
                BundleId = bundleId,
                Model3dmSha256 = model3dmSha256,
                SourceUnits = scene.SourceUnitsLabel,
                TargetUnits = scene.TargetUnitsLabel,
                UnitScale = scene.UnitScale,
                ImportedCount = importedCount,
                ReplacedCount = replacedCount,
                SkippedCount = skippedCount,
                DuplicatedCount = duplicatedCount,
                DeletedDuplicatesCount = deletedDuplicatesCount,
                GeneratedHatchBoundaryCount = scene.GeneratedHatchBoundaryCount,
                UnsupportedCount = scene.UnsupportedTotalCount,
                UnsupportedReturnedCount = scene.UnsupportedItems.Count,
                UnsupportedTruncated = scene.UnsupportedTotalCount > scene.UnsupportedItems.Count,
                TotalCount = totalRecordsCount,
                ReturnedCount = summaryRecords.Count,
                Truncated = totalRecordsCount > summaryRecords.Count,
                ScopeComplete = scene.ScopeComplete,
                HasWarnings = warnings.Count > 0,
                IncompleteScopes = scene.IncompleteScopes,
                Layers = layers,
                Records = summaryRecords,
                UnsupportedGeometry = scene.UnsupportedItems,
                Warnings = warnings,
                ObservedUtc = observedUtc,
            };
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            var hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (var b in hash)
            {
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }

        private CadApiResponse FailAndRecord(string opId, CadApiResponse failure, string outcome)
        {
            failure.OperationId ??= opId;
            failure.HostSessionId ??= receiptStore.HostSessionId;
            failure.Outcome ??= outcome;
            receiptStore.CompleteFailure(
                opId,
                failure,
                failure.ErrorCode.ToErrorCodeString(),
                failure.Outcome,
                failure.Message);
            return failure;
        }
    }
}
