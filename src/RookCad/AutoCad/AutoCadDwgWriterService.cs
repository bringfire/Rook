using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Rhino.Geometry;
using Rook.Cad;
using AcadColors = Autodesk.AutoCAD.Colors;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;
using AcadGeom = Autodesk.AutoCAD.Geometry;
using AcadRuntime = Autodesk.AutoCAD.Runtime;
using RhinoGeom = Rhino.Geometry;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgWriterService
    {
        private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(180);

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;

        public AutoCadDwgWriterService(
            AutoCadApiDispatcher dispatcher,
            CadOperationReceiptStore receiptStore)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
        }

        private sealed class PlannedWriteFile
        {
            public int Index { get; init; }

            public string? ParentLayer { get; init; }

            public string DestPath { get; set; } = string.Empty;

            public AutoCadFileIdentity.DestinationBaselineSnapshot DestBaseline { get; set; }

            public string StagedBuildPath { get; set; } = string.Empty;

            public string StagedVerifyPath { get; set; } = string.Empty;

            public string VerifyAdtPath { get; set; } = string.Empty;

            public string TempBackupPath { get; set; } = string.Empty;

            public bool KeepBackup { get; set; }

            public List<RhinoObjectSnapshot> Objects { get; } = new List<RhinoObjectSnapshot>();

            public CadWriteDwgFileResult? Result { get; set; }

            public string PublishState { get; set; } = "pending";

            public string? ObservedDestStatus { get; set; }

            public string? ObservedStagedStatus { get; set; }

            public string? ObservedBackupStatus { get; set; }

            public string? LingeringTempBackupPath { get; set; }
        }

        private sealed class DrawOrderEntry
        {
            public ObjectId Id { get; init; }

            public string LayerName { get; init; } = "0";

            public string Kind { get; init; } = "curve";

            public int OrderIndex { get; init; }
        }

        private sealed class ExportedCurveRecord
        {
            public ObjectId AcadId { get; init; }

            public ObjectId OwnerBtrId { get; init; }

            public RhinoGeom.Curve ScaledRhinoCurve { get; init; } = null!;
        }

        public CadApiResponse WriteDwg(CadWriteDwgRequest request)
        {
            if (request == null)
            {
                return CadApiResponse.Fail(CadErrorCode.InvalidRequest, "CAD write_dwg request cannot be null.", 400);
            }

            if (!request.VerifyAfterWrite)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD write_dwg 'verifyAfterWrite' cannot be false (mandatory verification gate).",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            var fingerprint = CadOperationReceiptStore.ComputeFingerprint("write_dwg", new
            {
                request.DocumentSerialNumber,
                request.OutputPath,
                request.OutputDir,
                request.ParentLayers,
                request.Layers,
                request.ObjectIds,
                request.IncludeSublayers,
                request.IncludeHidden,
                request.IncludeLocked,
                request.FileNameTemplate,
                request.Overwrite,
                request.CreateBackup,
                request.TargetVersion,
                request.AllowLossyCodePageConversion,
                request.TargetUnits,
                request.TemplatePath,
                request.OnUnsupportedGeometry,
                request.VerifyAfterWrite,
                request.ReloadReferencingXrefs,
                request.SkipUnloadedXrefs,
                request.MaxUnsupportedItems,
                request.MaxAuditLines,
                request.MappingProfile,
            });

            var reservation = receiptStore.ReserveOrLookup("write_dwg", request.OperationId, fingerprint);
            if (reservation.Status != CadOperationReceiptStore.ReservationStatus.Reserved)
            {
                return reservation.ImmediateResponse!;
            }

            var opId = reservation.OperationId;
            string? stageRootDir = null;
            var executionStarted = 0;

            try
            {
                // Stage 1: Validate paths and freeze EVERY pre-queue baseline BEFORE UI dispatch.
                string? canonicalSingleDest = null;
                string? canonicalOutputDir = null;
                AutoCadFileIdentity.DestinationBaselineSnapshot? singleDestBaseline = null;
                Dictionary<string, AutoCadFileIdentity.DestinationBaselineSnapshot>? explicitParentBaselines = null;
                AutoCadFileIdentity.DirectoryBaselineSnapshot? dirBaseline = null;

                if (request.OutputPath != null)
                {
                    if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                        request.OutputPath,
                        out canonicalSingleDest,
                        out var dstErr,
                        "outputPath"))
                    {
                        return FailAndRecord(opId, dstErr!, "not_started");
                    }

                    var parentDir = Path.GetDirectoryName(canonicalSingleDest) ?? string.Empty;
                    if (string.IsNullOrEmpty(parentDir) || !Directory.Exists(parentDir))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"Destination parent directory '{parentDir}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    singleDestBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(canonicalSingleDest);
                    stageRootDir = Path.Combine(parentDir, ".rook_stage_" + Guid.NewGuid().ToString("N"));
                }
                else
                {
                    if (!AutoCadFileIdentity.TryValidateLocalDirectoryPath(
                        request.OutputDir,
                        out canonicalOutputDir,
                        out var dirErr,
                        "outputDir"))
                    {
                        return FailAndRecord(opId, dirErr!, "not_started");
                    }

                    if (request.ParentLayers != null && request.ParentLayers.Count > 0)
                    {
                        explicitParentBaselines = new Dictionary<string, AutoCadFileIdentity.DestinationBaselineSnapshot>(StringComparer.OrdinalIgnoreCase);
                        foreach (var parentLayer in request.ParentLayers)
                        {
                            if (!AutoCadSlice4aHelpers.TryRenderOutputDwgFileName(
                                request.FileNameTemplate,
                                parentLayer,
                                canonicalOutputDir,
                                out var renderedDest,
                                out var nameErr))
                            {
                                return FailAndRecord(opId, nameErr!, "not_started");
                            }

                            if (explicitParentBaselines.ContainsKey(renderedDest))
                            {
                                return FailAndRecord(
                                    opId,
                                    CadApiResponse.Fail(
                                        CadErrorCode.InvalidRequest,
                                        $"Duplicate rendered output filename '{renderedDest}' across parentLayers.",
                                        400,
                                        retryable: false,
                                        outcome: "not_started"),
                                    "not_started");
                            }

                            explicitParentBaselines[renderedDest] = AutoCadFileIdentity.CaptureDestinationBaseline(renderedDest);
                        }
                    }
                    else
                    {
                        dirBaseline = AutoCadFileIdentity.CaptureDirectoryBaseline(canonicalOutputDir);
                    }

                    stageRootDir = Path.Combine(canonicalOutputDir, ".rook_stage_" + Guid.NewGuid().ToString("N"));
                }

                string? canonicalTemplatePath = null;
                AutoCadFileIdentity.DestinationBaselineSnapshot? templateBaseline = null;
                if (request.TemplatePath != null)
                {
                    if (!AutoCadFileIdentity.TryValidateLocalTemplatePath(
                        request.TemplatePath,
                        out canonicalTemplatePath,
                        out var tplPathErr,
                        "templatePath"))
                    {
                        return FailAndRecord(opId, tplPathErr!, "not_started");
                    }

                    if (!File.Exists(canonicalTemplatePath))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.FileNotFound,
                                $"Template file '{canonicalTemplatePath}' does not exist.",
                                404,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    templateBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(canonicalTemplatePath);
                }

                if (!AutoCadFileIdentity.TryMapDwgVersionTagToEnum(request.TargetVersion, out var saveVersion))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.UnsupportedDwgVersion,
                            $"Target DWG version '{request.TargetVersion}' is not supported.",
                            422,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                // Stage 2: Single phase-tracked host UI callback.
                try
                {
                    return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () =>
                        {
                            Interlocked.Exchange(ref executionStarted, 1);
                            return ExecuteWriteOnUiThread(
                                opId,
                                request,
                                saveVersion,
                                canonicalSingleDest,
                                canonicalOutputDir,
                                singleDestBaseline,
                                explicitParentBaselines,
                                dirBaseline,
                                canonicalTemplatePath,
                                templateBaseline,
                                stageRootDir!);
                        },
                        WriteTimeout).GetAwaiter().GetResult();
                }
                catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
                {
                    receiptStore.ReleaseNotStarted(opId);
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD write_dwg timed out before execution started: {ex.Message}",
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
                        $"AutoCAD write_dwg started and exceeded wait timeout: {ex.Message}",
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
                        $"AutoCAD write_dwg exceeded wait timeout: {ex.Message}",
                        504,
                        retryable: false,
                        outcome: "indeterminate",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId,
                        recommendedNextStep: "Query rookcad_operation_receipt with operationId to inspect the outcome.");
                }
            }
            catch (System.Exception ex)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"CAD write_dwg failed: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: executionStarted == 0 ? "not_started" : "indeterminate"),
                    executionStarted == 0 ? "not_started" : "indeterminate");
            }
        }

        private CadApiResponse ExecuteWriteOnUiThread(
            string opId,
            CadWriteDwgRequest request,
            DwgVersion saveVersion,
            string? canonicalSingleDest,
            string? canonicalOutputDir,
            AutoCadFileIdentity.DestinationBaselineSnapshot? singleDestBaseline,
            Dictionary<string, AutoCadFileIdentity.DestinationBaselineSnapshot>? explicitParentBaselines,
            AutoCadFileIdentity.DirectoryBaselineSnapshot? dirBaseline,
            string? canonicalTemplatePath,
            AutoCadFileIdentity.DestinationBaselineSnapshot? templateBaseline,
            string stageRootDir)
        {
            receiptStore.MarkRunning(opId);
            var stageDirCreated = false;
            var preserveStageDir = false;
            var published = false;
            CadWriteDwgResponse? committedResponseData = null;

            try
            {
                if (!AutoCadSlice4aHelpers.TryCaptureRhinoSnapshot(request, out var snapshot, out var snapErr))
                {
                    return FailAndRecord(opId, snapErr!, "not_started");
                }

                var snap = snapshot!;
                var warnings = new List<string>(snap.Warnings);

                if (!AutoCadSlice4aHelpers.TryResolveUnitsAndScale(
                    snap.ModelUnitSystem,
                    snap.MetersPerCustomUnit,
                    request.TargetUnits,
                    out var targetInsunits,
                    out var targetMeasurement,
                    out var lengthScale,
                    out var effectiveTargetUnitsLabel,
                    out var unitErr))
                {
                    return FailAndRecord(opId, unitErr!, "not_started");
                }

                // Partition top-level objects into planned output files & preflight unsupported policy.
                var unsupportedList = new List<CadWriteUnsupportedGeometryItem>();
                var unsupportedTotal = 0;

                foreach (var obj in snap.TopLevelObjects)
                {
                    if (IsInherentlyUnsupportedTopLevel(obj, out var unsupReason))
                    {
                        unsupportedTotal++;
                        if (unsupportedList.Count < request.MaxUnsupportedItems)
                        {
                            unsupportedList.Add(new CadWriteUnsupportedGeometryItem
                            {
                                RhinoId = obj.ObjectId.ToString("D"),
                                ObjectType = obj.ObjectType,
                                RhinoLayer = obj.RhinoLayerFullPath,
                                Reason = unsupReason!,
                            });
                        }
                    }
                }

                if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal) &&
                    unsupportedTotal > 0)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.UnsupportedGeometry,
                            $"Rhino export encountered {unsupportedTotal} unsupported geometry object(s) while onUnsupportedGeometry='fail'.",
                            422,
                            details: new
                            {
                                unsupportedCount = unsupportedTotal,
                                unsupportedGeometry = unsupportedList,
                            },
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                // Clear preflight counts before building per-file DBs so skipped objects are never double-counted.
                unsupportedTotal = 0;
                unsupportedList.Clear();

                var plannedFiles = new List<PlannedWriteFile>();
                if (canonicalSingleDest != null)
                {
                    if (snap.TopLevelObjects.Count == 0)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                "No matching Rhino objects found to export.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var plan = new PlannedWriteFile
                    {
                        Index = 0,
                        ParentLayer = null,
                        DestPath = canonicalSingleDest,
                        DestBaseline = singleDestBaseline!.Value,
                        KeepBackup = request.CreateBackup,
                    };
                    plan.Objects.AddRange(snap.TopLevelObjects);
                    plannedFiles.Add(plan);
                }
                else
                {
                    var grouped = new SortedDictionary<string, List<RhinoObjectSnapshot>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var obj in snap.TopLevelObjects)
                    {
                        var key = obj.ParentRootLayerName;
                        if (!grouped.TryGetValue(key, out var list))
                        {
                            list = new List<RhinoObjectSnapshot>();
                            grouped[key] = list;
                        }

                        list.Add(obj);
                    }

                    if (grouped.Count == 0)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                "No matching Rhino parent layers/objects found to export.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (grouped.Count > AutoCadSlice4aHelpers.MaxExportFilesPerCall)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Multi-file export would produce {grouped.Count} DWGs, exceeding limit {AutoCadSlice4aHelpers.MaxExportFilesPerCall}. Pass explicit 'parentLayers'.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var idx = 0;
                    var seenDestNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in grouped)
                    {
                        if (!AutoCadSlice4aHelpers.TryRenderOutputDwgFileName(
                            request.FileNameTemplate,
                            kv.Key,
                            canonicalOutputDir!,
                            out var destPath,
                            out var renderErr))
                        {
                            return FailAndRecord(opId, renderErr!, "not_started");
                        }

                        if (!seenDestNames.Add(destPath))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.InvalidRequest,
                                    $"Rendered filename collision on '{destPath}' for parentLayer '{kv.Key}'.",
                                    400,
                                    retryable: false,
                                    outcome: "not_started"),
                                "not_started");
                        }

                        var baseline = explicitParentBaselines != null && explicitParentBaselines.TryGetValue(destPath, out var expSnap)
                            ? expSnap
                            : dirBaseline!.LookupForPlannedFile(destPath);

                        var plan = new PlannedWriteFile
                        {
                            Index = idx++,
                            ParentLayer = kv.Key,
                            DestPath = destPath,
                            DestBaseline = baseline,
                            KeepBackup = request.CreateBackup,
                        };
                        plan.Objects.AddRange(kv.Value);
                        plannedFiles.Add(plan);
                    }
                }

                // Check open-in-editor, baselines, and destination paths across ALL planned files before creating staging.
                var allDestPaths = new List<string>(plannedFiles.Count);
                foreach (var p in plannedFiles)
                {
                    if (!AutoCadFileIdentity.TryValidateLocalDwgPath(p.DestPath, out _, out var pathErr, "outputPath"))
                    {
                        return FailAndRecord(opId, pathErr!, "not_started");
                    }

                    if (AutoCadDwgHealthService.FindOpenDocumentByPathOrIdentity(p.DestPath, null, out _) != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DwgOpenInEditor,
                                $"Destination DWG '{p.DestPath}' is currently open in AutoCAD. Save/close it before exporting.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    if (!AutoCadFileIdentity.EvaluateDestinationBaseline(false, request.Overwrite, p.DestBaseline, p.DestPath, out _, out _, out _, out var baseErr))
                    {
                        return FailAndRecord(opId, baseErr!, baseErr!.Outcome ?? "not_started");
                    }

                    allDestPaths.Add(p.DestPath);
                }

                var buildDir = Path.Combine(stageRootDir, "build");
                var verifyDir = Path.Combine(stageRootDir, "verify");
                var templateDir = Path.Combine(stageRootDir, "template");
                Directory.CreateDirectory(buildDir);
                Directory.CreateDirectory(verifyDir);
                stageDirCreated = true;

                // Stage 3: Capture ONE write-denying template snapshot & check identity + destination aliasing.
                string? stagedTemplatePath = null;
                DwgHeaderProbeResult? templateHeader = null;
                if (canonicalTemplatePath != null)
                {
                    Directory.CreateDirectory(templateDir);
                    var tplExt = Path.GetExtension(canonicalTemplatePath);
                    stagedTemplatePath = Path.Combine(templateDir, "template" + tplExt);

                    if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                        canonicalTemplatePath,
                        stagedTemplatePath,
                        out var tplHandleId,
                        out var tplHdrBytes,
                        out var tplSnapErr))
                    {
                        return FailAndRecord(opId, tplSnapErr!, "not_started");
                    }

                    if (!AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(
                        templateBaseline!.Value,
                        tplHandleId,
                        canonicalTemplatePath,
                        out var tplModErr))
                    {
                        return FailAndRecord(opId, tplModErr!, "not_started");
                    }

                    foreach (var p in plannedFiles)
                    {
                        if (string.Equals(p.DestPath, canonicalTemplatePath, StringComparison.OrdinalIgnoreCase))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.InvalidRequest,
                                    $"templatePath '{canonicalTemplatePath}' cannot match destination path '{p.DestPath}'.",
                                    400,
                                    retryable: false,
                                    outcome: "not_started"),
                                "not_started");
                        }

                        if (p.DestBaseline.ExistedAtPreflight &&
                            p.DestBaseline.HasIdentity &&
                            tplHandleId.SameFileAs(p.DestBaseline.Identity))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.InvalidRequest,
                                    $"templatePath '{canonicalTemplatePath}' resolves to same file identity as planned destination '{p.DestPath}'.",
                                    400,
                                    retryable: false,
                                    outcome: "not_started"),
                                "not_started");
                        }
                    }

                    templateHeader = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(tplHdrBytes);
                    if (!AutoCadFileIdentity.ValidateCodePageGate(templateHeader, request.AllowLossyCodePageConversion, out var tplCpErr))
                    {
                        return FailAndRecord(opId, tplCpErr!, "not_started");
                    }
                }

                // Stage 4 + Stage 5: Build AND Verify ALL files in staging BEFORE publishing ANY file.
                foreach (var p in plannedFiles)
                {
                    var stem = Path.GetFileNameWithoutExtension(p.DestPath);
                    p.StagedBuildPath = Path.Combine(buildDir, $"{p.Index:D3}_{stem}.dwg");
                    p.StagedVerifyPath = Path.Combine(verifyDir, $"{p.Index:D3}_{stem}.dwg");
                    p.VerifyAdtPath = Path.Combine(verifyDir, $"{p.Index:D3}_{stem}.adt");

                    var backupStamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    var uid8 = Guid.NewGuid().ToString("N").Substring(0, 8);
                    var destDir = Path.GetDirectoryName(p.DestPath) ?? string.Empty;
                    p.TempBackupPath = Path.Combine(destDir, $"{stem}.rook_bak_{backupStamp}_{uid8}.dwg");

                    if (!TryBuildSingleStagedDwg(
                        request,
                        snap,
                        p,
                        saveVersion,
                        targetInsunits,
                        targetMeasurement,
                        lengthScale,
                        stagedTemplatePath,
                        canonicalTemplatePath != null ? Path.GetDirectoryName(canonicalTemplatePath) : null,
                        allDestPaths,
                        templateHeader,
                        warnings,
                        unsupportedList,
                        ref unsupportedTotal,
                        out var expectedCodePageId,
                        out var buildErr))
                    {
                        return FailAndRecord(opId, buildErr!, "not_committed");
                    }

                    if (!AutoCadMutationPublicationHelper.TryRunMandatoryVerificationGate(
                        p.StagedBuildPath,
                        p.StagedVerifyPath,
                        p.VerifyAdtPath,
                        saveVersion,
                        expectedCodePageId,
                        request.MaxAuditLines,
                        out var verInfo,
                        out var verErr))
                    {
                        return FailAndRecord(opId, verErr!, "not_committed");
                    }

                    if (p.Result != null)
                    {
                        p.Result.Verification = verInfo;
                    }
                }

                // Stage 6 pre-swap: Check whether full per-file survivingPaths fits inside 768 KiB complete error/receipt envelopes;
                // if not, create manifest file BEFORE swap 0 and use bounded manifest locator in survivingPaths.
                var manifestPath = Path.Combine(stageRootDir, "partial_publication_manifest.json");
                var useManifestLocator = ShouldUseManifestLocator(plannedFiles, stageRootDir, manifestPath);
                if (useManifestLocator &&
                    !TryWriteManifestSnapshot(manifestPath, opId, stageRootDir, plannedFiles, failedIndex: null, out var manifestWriteErr))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.InternalError,
                            $"Failed to persist pre-swap partial-publication manifest '{manifestPath}': {manifestWriteErr}",
                            500,
                            retryable: false,
                            outcome: "not_committed"),
                        "not_committed");
                }

                // Publish ALL files in order.
                for (var i = 0; i < plannedFiles.Count; i++)
                {
                    var p = plannedFiles[i];

                    if (!AutoCadFileIdentity.TryValidateLocalDwgPath(p.DestPath, out _, out var pointPathErr, "outputPath"))
                    {
                        if (i == 0)
                        {
                            return FailAndRecord(opId, pointPathErr!, "not_committed");
                        }

                        preserveStageDir = true;
                        p.PublishState = "failed_pre_swap";
                        p.ObservedDestStatus = AutoCadFileIdentity.ProbePathPresence(p.DestPath).Status;
                        p.ObservedStagedStatus = AutoCadFileIdentity.ProbePathPresence(p.StagedBuildPath).Status;
                        var manifestUpdated = !useManifestLocator || TryWriteManifestSnapshot(manifestPath, opId, stageRootDir, plannedFiles, failedIndex: i, out _);
                        var sp = BuildSurvivingPathsDescriptor(useManifestLocator, manifestPath, stageRootDir, plannedFiles, i, manifestStale: useManifestLocator && !manifestUpdated);
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.PartialPublication,
                                $"Point-of-publication validation failed at file {i} ('{p.DestPath}'): {pointPathErr?.Message}",
                                500,
                                retryable: false,
                                outcome: "indeterminate",
                                survivingPaths: sp),
                            "indeterminate");
                    }

                    // For existing targets that existed pre-queue, replace atomically WITHOUT immediate backup deletion (deferred!).
                    bool swapOk;
                    CadApiResponse? swapErr;
                    if (p.DestBaseline.ExistedAtPreflight && request.Overwrite)
                    {
                        var expectedMtime = p.DestBaseline.HasIdentity ? p.DestBaseline.Identity.LastWriteUtc : DateTime.MinValue;
                        swapOk = AutoCadFileIdentity.TryPublishReplaceExisting(
                            p.StagedBuildPath,
                            p.DestPath,
                            p.TempBackupPath,
                            keepBackup: true, // Always retain until ALL files in batch swap cleanly!
                            p.DestBaseline.Identity,
                            expectedMtime,
                            out _,
                            out var replaceWarn,
                            out swapErr);
                        if (!string.IsNullOrEmpty(replaceWarn))
                        {
                            warnings.Add(replaceWarn!);
                        }
                    }
                    else
                    {
                        swapOk = AutoCadFileIdentity.TryPublishCreateNew(p.StagedBuildPath, p.DestPath, out swapErr);
                    }

                    if (!swapOk)
                    {
                        p.ObservedDestStatus = AutoCadFileIdentity.ProbePathPresence(p.DestPath).Status;
                        p.ObservedStagedStatus = AutoCadFileIdentity.ProbePathPresence(p.StagedBuildPath).Status;
                        p.ObservedBackupStatus = AutoCadFileIdentity.ProbePathPresence(p.TempBackupPath).Status;

                        // At index 0 ONLY, clean non-ambiguous pre-swap errors (FileLocked / FileAlreadyExists) return their clean status.
                        if (i == 0 && swapErr != null && swapErr.ErrorCode != CadErrorCode.PartialPublication)
                        {
                            return FailAndRecord(opId, swapErr, swapErr.Outcome ?? "not_committed");
                        }

                        // Ambiguous swap 0 OR ANY failure at i > 0 is non-retryable PartialPublication preserving staging & backups.
                        preserveStageDir = true;
                        p.PublishState = swapErr?.ErrorCode == CadErrorCode.PartialPublication ? "failed_ambiguous" : "failed_pre_swap";
                        var manifestUpdated = !useManifestLocator || TryWriteManifestSnapshot(manifestPath, opId, stageRootDir, plannedFiles, failedIndex: i, out _);
                        var sp = BuildSurvivingPathsDescriptor(useManifestLocator, manifestPath, stageRootDir, plannedFiles, i, manifestStale: useManifestLocator && !manifestUpdated);
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.PartialPublication,
                                $"Multi-file publication stopped at file {i} ('{p.DestPath}'): {swapErr?.Message}",
                                500,
                                retryable: false,
                                outcome: "indeterminate",
                                survivingPaths: sp),
                            "indeterminate");
                    }

                    p.PublishState = "published";
                    p.ObservedDestStatus = "present";
                    p.ObservedStagedStatus = "absent";
                    if (p.Result != null)
                    {
                        var replacedExisting = p.DestBaseline.ExistedAtPreflight && request.Overwrite;
                        p.Result.BackupCreated = replacedExisting && p.KeepBackup && File.Exists(p.TempBackupPath);
                        p.Result.BackupPath = p.Result.BackupCreated ? p.TempBackupPath : null;
                    }

                    if (useManifestLocator)
                    {
                        if (!TryWriteManifestSnapshot(manifestPath, opId, stageRootDir, plannedFiles, failedIndex: null, out var progManifestErr))
                        {
                            if (i + 1 < plannedFiles.Count)
                            {
                                preserveStageDir = true;
                                var haltSp = BuildSurvivingPathsDescriptor(useManifestLocator, manifestPath, stageRootDir, plannedFiles, i + 1, manifestStale: true);
                                return FailAndRecord(
                                    opId,
                                    CadApiResponse.Fail(
                                        CadErrorCode.PartialPublication,
                                        $"Multi-file publication halted after file {i} ('{p.DestPath}') because recovery manifest '{manifestPath}' could not be updated before file {i + 1}: {progManifestErr}",
                                        500,
                                        retryable: false,
                                        outcome: "indeterminate",
                                        survivingPaths: haltSp),
                                    "indeterminate");
                            }

                            warnings.Add($"All files published, but final recovery manifest update failed: {progManifestErr}");
                        }
                    }
                }

                // ALL swaps succeeded! Freeze immutable committed snapshot & receipt BEFORE deferred temp cleanup & xref reload.
                published = true;
                var totalEntities = plannedFiles.Sum(f => f.Result?.ExportedEntityCount ?? 0);
                var modeStr = canonicalSingleDest != null ? "single_file" : "per_parent_layer";
                var targetVerStr = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion);

                committedResponseData = BuildWriteResponseSnapshot(
                    receiptStore.HostSessionId,
                    opId,
                    modeStr,
                    snap.DocumentSerialNumber,
                    targetVerStr,
                    effectiveTargetUnitsLabel,
                    snap.ModelUnitSystem.ToString(),
                    totalEntities,
                    unsupportedTotal,
                    unsupportedList,
                    plannedFiles,
                    new CadRecoverXrefReloadInfo { Requested = request.ReloadReferencingXrefs },
                    warnings,
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                receiptStore.CompleteSuccess(
                    opId,
                    CadApiResponse.Ok(BuildWriteResponseSnapshot(committedResponseData, committedResponseData.XrefReload, warnings, committedResponseData.ObservedUtc)),
                    $"Exported {plannedFiles.Count} DWG(s) ({totalEntities} entities) from Rhino serial {snap.DocumentSerialNumber}.");

                // Deferred temporary backup cleanup when createBackup == false.
                if (!request.CreateBackup)
                {
                    foreach (var p in plannedFiles)
                    {
                        if (p.DestBaseline.ExistedAtPreflight && File.Exists(p.TempBackupPath))
                        {
                            try
                            {
                                File.Delete(p.TempBackupPath);
                            }
                            catch (Exception ex)
                            {
                                p.LingeringTempBackupPath = p.TempBackupPath;
                                if (p.Result != null)
                                {
                                    p.Result.LingeringTempBackupPath = p.TempBackupPath;
                                }

                                warnings.Add($"Export succeeded, but cleanup of temporary swap backup '{p.TempBackupPath}' failed: {ex.Message}");
                            }
                        }
                    }
                }

                // One batched host xref reload AFTER WorkingDatabase was restored and swaps completed.
                CadRecoverXrefReloadInfo xrefReload;
                if (request.ReloadReferencingXrefs)
                {
                    try
                    {
                        xrefReload = AutoCadXrefReloadHelper.TryReloadReferencingXrefs(
                            allDestPaths,
                            request.SkipUnloadedXrefs,
                            warnings);
                    }
                    catch (Exception ex)
                    {
                        warnings.Add($"Post-export xref reload raised an unexpected error: {ex.Message}");
                        xrefReload = new CadRecoverXrefReloadInfo { Requested = true, FailedCount = 1 };
                    }
                }
                else
                {
                    xrefReload = new CadRecoverXrefReloadInfo { Requested = false };
                }

                committedResponseData = BuildWriteResponseSnapshot(
                    receiptStore.HostSessionId,
                    opId,
                    modeStr,
                    snap.DocumentSerialNumber,
                    targetVerStr,
                    effectiveTargetUnitsLabel,
                    snap.ModelUnitSystem.ToString(),
                    totalEntities,
                    unsupportedTotal,
                    unsupportedList,
                    plannedFiles,
                    xrefReload,
                    warnings,
                    DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

                var okResponse = CadApiResponse.Ok(BuildWriteResponseSnapshot(committedResponseData, xrefReload, warnings, committedResponseData.ObservedUtc));
                receiptStore.CompleteSuccess(
                    opId,
                    okResponse,
                    $"Exported {plannedFiles.Count} DWG(s) ({totalEntities} entities) from Rhino serial {snap.DocumentSerialNumber}.");
                return okResponse;
            }
            catch (System.Exception ex)
            {
                if (published && committedResponseData != null)
                {
                    var updatedWarnings = new List<string>(committedResponseData.Warnings)
                    {
                        $"Post-publication processing raised a non-fatal warning: {ex.Message}",
                    };
                    var warnSnapshot = BuildWriteResponseSnapshot(
                        committedResponseData,
                        committedResponseData.XrefReload,
                        updatedWarnings,
                        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                    var okWithWarning = CadApiResponse.Ok(warnSnapshot);
                    receiptStore.CompleteSuccess(opId, okWithWarning, $"Exported {warnSnapshot.TotalExportedFiles} DWG(s) with post-publication warning.");
                    return okWithWarning;
                }

                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"DWG export failed on host thread: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
            finally
            {
                if (stageDirCreated && !preserveStageDir)
                {
                    AutoCadDwgHealthService.TryDeleteDirectoryQuietly(stageRootDir);
                }
            }
        }

        private static bool IsInherentlyUnsupportedTopLevel(RhinoObjectSnapshot obj, out string? reason)
        {
            reason = null;
            if (obj.InstanceDefinitionId.HasValue)
            {
                return false;
            }

            switch (obj.ClonedGeometry)
            {
                case RhinoGeom.LineCurve:
                case RhinoGeom.ArcCurve:
                case RhinoGeom.PolylineCurve:
                case RhinoGeom.PolyCurve:
                case RhinoGeom.NurbsCurve:
                case RhinoGeom.Point:
                case RhinoGeom.Hatch:
                case RhinoGeom.TextEntity:
                    return false;
                default:
                    reason = $"unsupported_geometry_type_{obj.ObjectType.ToLowerInvariant()}";
                    return true;
            }
        }

        private static bool TryBuildSingleStagedDwg(
            CadWriteDwgRequest request,
            RhinoExportSnapshot snap,
            PlannedWriteFile plan,
            DwgVersion saveVersion,
            UnitsValue targetInsunits,
            MeasurementValue targetMeasurement,
            double lengthScale,
            string? stagedTemplatePath,
            string? templateOriginalDir,
            IReadOnlyCollection<string> allDestPaths,
            DwgHeaderProbeResult? templateHeader,
            List<string> warnings,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            ref int unsupportedTotal,
            out int? expectedCodePageId,
            out CadApiResponse? error)
        {
            expectedCodePageId = null;
            error = null;
            var profile = request.MappingProfile ?? new CadWriteMappingProfile();

            using var db = stagedTemplatePath != null
                ? new Database(buildDefaultDrawing: false, noDocument: true)
                : new Database(buildDefaultDrawing: true, noDocument: true);

            if (stagedTemplatePath != null)
            {
                db.ReadDwgFile(stagedTemplatePath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                db.CloseInput(true);
            }

            using (new AutoCadMutationPublicationHelper.WorkingDatabaseScope(db))
            {
                if (stagedTemplatePath != null)
                {
                    if (db.Insunits != UnitsValue.Undefined && db.Insunits != targetInsunits)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"Template Insunits ({db.Insunits}) conflicts with target export Insunits ({targetInsunits}).",
                            400,
                            retryable: false,
                            outcome: "not_committed");
                        return false;
                    }

                    if (db.Insunits == UnitsValue.Undefined &&
                        !AutoCadMutationPublicationHelper.ValidateTemplateEmptyIfUndefinedUnits(db, out error))
                    {
                        return false;
                    }

                    var destDir = Path.GetDirectoryName(plan.DestPath) ?? string.Empty;
                    if (!AutoCadMutationPublicationHelper.TryValidateAndRebaseXrefs(
                        db,
                        templateOriginalDir ?? destDir,
                        destDir,
                        allDestPaths,
                        out error))
                    {
                        return false;
                    }
                }

                db.Insunits = targetInsunits;
                db.Measurement = targetMeasurement;

                if (!AutoCadFileIdentity.TryResolveLegacyOutputCodePage(
                    saveVersion,
                    templateHeader,
                    out var windowsCodePage,
                    out expectedCodePageId,
                    out error))
                {
                    return false;
                }

                var targetEncoding = AutoCadFileIdentity.IsLegacyVersion(saveVersion)
                    ? Encoding.GetEncoding(windowsCodePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback)
                    : new UTF8Encoding(false);

                var drawEntries = new List<DrawOrderEntry>();
                var exportedEntities = 0;
                var exportedBlocks = 0;
                var emittedBoundaries = 0;
                var blockIdMap = new Dictionary<Guid, ObjectId>();
                var buildingBlockStack = new HashSet<Guid>();
                var boundaryCurveLookup = new Dictionary<(ObjectId OwnerBtr, Guid RhinoId), ExportedCurveRecord>();

                using (var tr = db.TransactionManager.StartTransaction())
                {
                    if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable bt ||
                        tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForWrite) is not BlockTableRecord modelSpace)
                    {
                        error = CadApiResponse.Fail(CadErrorCode.DwgUnreadable, "Target ModelSpace BlockTableRecord unavailable.", 500, outcome: "not_committed");
                        return false;
                    }

                    // 1. Pre-create/merge mapped CAD layers with deterministic collision handling.
                    var mmToDrawingUnit = AutoCadSlice4aHelpers.GetMmToDrawingUnitFactor(targetInsunits, targetMeasurement);
                    if (!TryEnsureMappedLayers(
                        db,
                        tr,
                        snap,
                        plan,
                        profile,
                        mmToDrawingUnit,
                        out var rhinoFullPathToCadLayer,
                        out var cadLayerIds,
                        warnings,
                        out error))
                    {
                        tr.Abort();
                        return false;
                    }

                    // Ensure boundaryLayer exists if hatchPolicy specifies one.
                    var hatchPolicy = profile.HatchPolicy ?? new CadWriteHatchPolicy();
                    if (!string.IsNullOrWhiteSpace(hatchPolicy.BoundaryLayer) &&
                        !cadLayerIds.ContainsKey(hatchPolicy.BoundaryLayer!))
                    {
                        var blName = AutoCadSlice4aHelpers.SanitizeAutoCadSymbolName(hatchPolicy.BoundaryLayer!, "0");
                        if (!TryGetOrCreateLayer(db, tr, blName, null, null, mmToDrawingUnit, out var blId, out var blErr))
                        {
                            tr.Abort();
                            error = blErr;
                            return false;
                        }

                        cadLayerIds[hatchPolicy.BoundaryLayer!] = blId;
                    }

                    // 2. Ensure TextStyles (never mutating existing template styles).
                    if (!TryEnsureTextStyles(db, tr, profile.TextStyleMap, out var resolvedTextStyles, warnings, out error))
                    {
                        tr.Abort();
                        return false;
                    }

                    // 3. Collect all objects needing non-hatch emission first so Tier-1 Hatch references resolve in ModelSpace/Blocks,
                    // then emit Hatches, blocks, XData, and DrawOrderTable.
                    var topHatches = new List<RhinoObjectSnapshot>();
                    foreach (var obj in plan.Objects.OrderBy(o => o.OrderIndex))
                    {
                        if (obj.InstanceDefinitionId.HasValue)
                        {
                            if (!TryEmitBlockInsert(
                                db, tr, snap, modelSpace, obj, plan.ParentLayer, profile, lengthScale,
                                rhinoFullPathToCadLayer, cadLayerIds, resolvedTextStyles, blockIdMap,
                                buildingBlockStack, boundaryCurveLookup, targetEncoding, request,
                                ref exportedBlocks, ref emittedBoundaries, ref unsupportedTotal, unsupportedList, warnings,
                                out var insId, out error))
                            {
                                tr.Abort();
                                return false;
                            }

                            if (!insId.IsNull)
                            {
                                exportedEntities++;
                                drawEntries.Add(new DrawOrderEntry
                                {
                                    Id = insId,
                                    LayerName = rhinoFullPathToCadLayer.GetValueOrDefault(obj.RhinoLayerFullPath, "0"),
                                    Kind = "block",
                                    OrderIndex = obj.OrderIndex,
                                });
                            }
                        }
                        else if (obj.ClonedGeometry is RhinoGeom.Hatch)
                        {
                            topHatches.Add(obj);
                        }
                        else
                        {
                            if (!TryEmitNonHatchObject(
                                db, tr, modelSpace, obj, rhinoFullPathToCadLayer.GetValueOrDefault(obj.RhinoLayerFullPath, "0"),
                                cadLayerIds, resolvedTextStyles, lengthScale, profile.XDataPolicy, targetEncoding,
                                request, boundaryCurveLookup, drawEntries, ref exportedEntities, ref unsupportedTotal,
                                unsupportedList, warnings, out error))
                            {
                                tr.Abort();
                                return false;
                            }
                        }
                    }

                    // Emit top-level Hatches after candidate boundary curves exist in ModelSpace.
                    foreach (var hatchObj in topHatches)
                    {
                        var targetLayer = rhinoFullPathToCadLayer.GetValueOrDefault(hatchObj.RhinoLayerFullPath, "0");
                        if (!TryEmitHatchObject(
                            db, tr, modelSpace, hatchObj, targetLayer, cadLayerIds, lengthScale,
                            hatchPolicy, profile.XDataPolicy, targetEncoding, request,
                            boundaryCurveLookup, drawEntries, ref exportedEntities, ref emittedBoundaries,
                            ref unsupportedTotal, unsupportedList, warnings, out error))
                        {
                            tr.Abort();
                            return false;
                        }
                    }

                    // 4. DrawOrderTable: MoveToTop FIRST, then SetRelativeDrawOrder!
                    var drawOrderCfg = profile.DrawOrder ?? new CadWriteDrawOrderConfig();
                    if (drawOrderCfg.Enabled && drawEntries.Count > 0)
                    {
                        ApplyDrawOrder(tr, modelSpace, drawEntries, drawOrderCfg);
                    }

                    tr.Commit();
                }

                // Stage 4 legacy string verification across ALL persisted DB contents (template + authored).
                if (!AutoCadMutationPublicationHelper.ValidateDatabaseStringsForLegacyOutput(
                    db,
                    saveVersion,
                    templateHeader,
                    request.AllowLossyCodePageConversion,
                    warnings,
                    out _,
                    out _,
                    out error))
                {
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(plan.StagedBuildPath)!);
                db.SaveAs(plan.StagedBuildPath, saveVersion);

                plan.Result = new CadWriteDwgFileResult
                {
                    ParentLayer = plan.ParentLayer,
                    OutputPath = plan.DestPath,
                    BackupCreated = false,
                    WrittenVersion = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion),
                    ExportedEntityCount = exportedEntities,
                    ExportedBlockCount = exportedBlocks,
                    EmittedBoundaryCount = emittedBoundaries,
                };
            }

            return true;
        }

        private static bool TryEnsureMappedLayers(
            Database db,
            Transaction tr,
            RhinoExportSnapshot snap,
            PlannedWriteFile plan,
            CadWriteMappingProfile profile,
            double mmToDrawingUnit,
            out Dictionary<string, string> rhinoFullPathToCadLayer,
            out Dictionary<string, ObjectId> cadLayerIds,
            List<string> warnings,
            out CadApiResponse? error)
        {
            rhinoFullPathToCadLayer = new Dictionary<string, string>(StringComparer.Ordinal);
            cadLayerIds = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
            error = null;

            var neededLayerFullPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var obj in plan.Objects)
            {
                neededLayerFullPaths.Add(obj.RhinoLayerFullPath);
                if (obj.InstanceDefinitionId.HasValue)
                {
                    CollectBlockMemberLayers(snap, obj.InstanceDefinitionId.Value, neededLayerFullPaths, new HashSet<Guid>());
                }
            }

            // Group colliding source layers ordinally by Rhino FullPath.
            var byCadName = new SortedDictionary<string, List<(string RhinoFullPath, RhinoLayerSnapshot? LayerSnap, CadWriteLayerOverride? Override)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var fullPath in neededLayerFullPaths.OrderBy(p => p, StringComparer.Ordinal))
            {
                snap.LayersByFullPath.TryGetValue(fullPath, out var lyrSnap);
                var cadName = AutoCadSlice4aHelpers.ComputeTargetLayerName(fullPath, plan.ParentLayer, profile.LayerNamePolicy);
                var ov = AutoCadSlice4aHelpers.ResolveLayerOverrideWithPrecedence(cadName, fullPath, profile.LayerOverrides);
                rhinoFullPathToCadLayer[fullPath] = cadName;

                if (!byCadName.TryGetValue(cadName, out var list))
                {
                    list = new List<(string, RhinoLayerSnapshot?, CadWriteLayerOverride?)>();
                    byCadName[cadName] = list;
                }

                list.Add((fullPath, lyrSnap, ov));
            }

            foreach (var kv in byCadName)
            {
                var cadName = kv.Key;
                var entries = kv.Value;
                if (entries.Count > 1)
                {
                    var distinctOverrides = new List<CadWriteLayerOverride>();
                    foreach (var e in entries)
                    {
                        if (e.Override != null && !distinctOverrides.Any(x => AutoCadSlice4aHelpers.AreLayerOverridesEquivalent(x, e.Override)))
                        {
                            distinctOverrides.Add(e.Override);
                        }
                    }

                    if (distinctOverrides.Count > 1)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"Multiple Rhino layers collapsed onto CAD layer '{cadName}' with conflicting explicit layerOverrides.",
                            400,
                            retryable: false,
                            outcome: "not_committed");
                        return false;
                    }

                    warnings.Add($"Collapsed {entries.Count} Rhino layers ({string.Join(", ", entries.Select(e => e.RhinoFullPath))}) onto CAD layer '{cadName}'.");
                }

                var primary = entries[0];
                var effectiveOverride = primary.Override ?? entries.FirstOrDefault(e => e.Override != null).Override;
                if (!TryGetOrCreateLayer(
                    db,
                    tr,
                    cadName,
                    primary.LayerSnap,
                    effectiveOverride,
                    mmToDrawingUnit,
                    out var layerId,
                    out error,
                    warnings))
                {
                    return false;
                }

                cadLayerIds[cadName] = layerId;
            }

            return true;
        }

        private static void CollectBlockMemberLayers(
            RhinoExportSnapshot snap,
            Guid idefId,
            HashSet<string> layers,
            HashSet<Guid> visited)
        {
            if (!visited.Add(idefId) || !snap.BlockDefinitions.TryGetValue(idefId, out var def))
            {
                return;
            }

            foreach (var member in def.Members)
            {
                layers.Add(member.RhinoLayerFullPath);
                if (member.InstanceDefinitionId.HasValue)
                {
                    CollectBlockMemberLayers(snap, member.InstanceDefinitionId.Value, layers, visited);
                }
            }
        }

        private static bool TryGetOrCreateLayer(
            Database db,
            Transaction tr,
            string cadLayerName,
            RhinoLayerSnapshot? rhinoLayer,
            CadWriteLayerOverride? ov,
            double mmToDrawingUnit,
            out ObjectId layerId,
            out CadApiResponse? error,
            List<string>? warnings = null)
        {
            layerId = ObjectId.Null;
            error = null;

            try
            {
                SymbolUtilityServices.ValidateSymbolName(cadLayerName, false);
            }
            catch (AcadRuntime.Exception ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    $"Invalid CAD layer name '{cadLayerName}': {ex.Message}",
                    400,
                    retryable: false,
                    outcome: "not_committed");
                return false;
            }

            if (tr.GetObject(db.LayerTableId, OpenMode.ForRead) is not LayerTable lt)
            {
                error = CadApiResponse.Fail(CadErrorCode.DwgUnreadable, "LayerTable unavailable.", 500, outcome: "not_committed");
                return false;
            }

            LayerTableRecord ltr;
            if (lt.Has(cadLayerName))
            {
                layerId = lt[cadLayerName];
                ltr = (LayerTableRecord)tr.GetObject(layerId, OpenMode.ForWrite);
            }
            else
            {
                lt.UpgradeOpen();
                ltr = new LayerTableRecord { Name = cadLayerName };
                layerId = lt.Add(ltr);
                tr.AddNewlyCreatedDBObject(ltr, true);
            }

            if (rhinoLayer != null)
            {
                ltr.Color = Color.FromRgb(rhinoLayer.Color.R, rhinoLayer.Color.G, rhinoLayer.Color.B);
                AutoCadSlice4aHelpers.MapRhinoPlotWeightSentinel(rhinoLayer.PlotWeight, out var lw, out var plottable);
                ltr.LineWeight = lw;
                ltr.IsPlottable = plottable;
                if ((ov == null || string.IsNullOrWhiteSpace(ov.Linetype)) &&
                    !string.IsNullOrWhiteSpace(rhinoLayer.LinetypeName))
                {
                    if (TryResolveOrSynthesizeLinetype(db, tr, rhinoLayer.LinetypeName!, mmToDrawingUnit, strictMissingError: false, out var ltId, out _))
                    {
                        ltr.LinetypeObjectId = ltId;
                    }
                    else
                    {
                        warnings?.Add($"Linetype '{rhinoLayer.LinetypeName}' for layer '{cadLayerName}' was not found; falling back to 'Continuous'.");
                    }
                }
            }

            if (ov != null)
            {
                if (ov.ColorAci.HasValue)
                {
                    ltr.Color = Color.FromColorIndex(ColorMethod.ByAci, (short)ov.ColorAci.Value);
                }
                else if (ov.ColorRgb != null)
                {
                    ltr.Color = Color.FromRgb((byte)ov.ColorRgb[0], (byte)ov.ColorRgb[1], (byte)ov.ColorRgb[2]);
                }

                if (ov.LineweightMm.HasValue)
                {
                    ltr.LineWeight = AutoCadSlice4aHelpers.SnapMmToAutoCadLineWeight(ov.LineweightMm.Value);
                }

                if (ov.TransparencyPercent.HasValue)
                {
                    ltr.Transparency = new AcadColors.Transparency(
                        AutoCadSlice4aHelpers.ComputeAutoCadTransparencyAlpha(ov.TransparencyPercent.Value));
                }

                if (ov.IsPlottable.HasValue)
                {
                    ltr.IsPlottable = ov.IsPlottable.Value;
                }

                if (!string.IsNullOrWhiteSpace(ov.Linetype))
                {
                    if (!TryResolveOrSynthesizeLinetype(db, tr, ov.Linetype!, mmToDrawingUnit, strictMissingError: true, out var ltId, out error))
                    {
                        return false;
                    }

                    ltr.LinetypeObjectId = ltId;
                }
            }

            return true;
        }

        private static bool TryResolveOrSynthesizeLinetype(
            Database db,
            Transaction tr,
            string linetypeName,
            double mmToDrawingUnit,
            bool strictMissingError,
            out ObjectId ltId,
            out CadApiResponse? error)
        {
            ltId = ObjectId.Null;
            error = null;

            if (tr.GetObject(db.LinetypeTableId, OpenMode.ForRead) is not LinetypeTable ltt)
            {
                error = CadApiResponse.Fail(CadErrorCode.DwgUnreadable, "LinetypeTable unavailable.", 500, outcome: "not_committed");
                return false;
            }

            if (ltt.Has(linetypeName))
            {
                ltId = ltt[linetypeName];
                return true;
            }

            var upper = linetypeName.Trim().ToUpperInvariant();
            double[]? nominalMm = upper switch
            {
                "DASHED" => new[] { 6.0, -3.0 },
                "HIDDEN" => new[] { 3.0, -1.5 },
                "CENTER" => new[] { 12.0, -2.5, 2.5, -2.5 },
                "DOT" => new[] { 0.0, -2.5 },
                _ => null,
            };

            if (nominalMm == null)
            {
                if (strictMissingError)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Linetype '{linetypeName}' is not present in template and is not a standard synthesizable pattern (Continuous, DASHED, CENTER, HIDDEN, DOT).",
                        400,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                ltId = ltt.Has("Continuous") ? ltt["Continuous"] : ObjectId.Null;
                return !ltId.IsNull;
            }

            ltt.UpgradeOpen();
            var rec = new LinetypeTableRecord
            {
                Name = upper,
                NumDashes = nominalMm.Length,
            };
            var totalLen = 0.0;
            for (var i = 0; i < nominalMm.Length; i++)
            {
                var dashLen = nominalMm[i] * mmToDrawingUnit;
                rec.SetDashLengthAt(i, dashLen);
                totalLen += Math.Abs(dashLen);
            }

            rec.PatternLength = totalLen;
            ltId = ltt.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
            return true;
        }

        private static bool TryEnsureTextStyles(
            Database db,
            Transaction tr,
            IReadOnlyDictionary<string, CadWriteTextStyleConfig>? styleMap,
            out Dictionary<string, ObjectId> resolvedStyles,
            List<string> warnings,
            out CadApiResponse? error)
        {
            resolvedStyles = new Dictionary<string, ObjectId>(StringComparer.OrdinalIgnoreCase);
            error = null;

            if (tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) is not TextStyleTable tst)
            {
                error = CadApiResponse.Fail(CadErrorCode.DwgUnreadable, "TextStyleTable unavailable.", 500, outcome: "not_committed");
                return false;
            }

            foreach (ObjectId existingId in tst)
            {
                if (tr.GetObject(existingId, OpenMode.ForRead) is TextStyleTableRecord rec && !string.IsNullOrEmpty(rec.Name))
                {
                    resolvedStyles[rec.Name] = existingId;
                }
            }

            if (styleMap == null)
            {
                return true;
            }

            foreach (var kv in styleMap)
            {
                var cfg = kv.Value;
                var styleName = AutoCadSlice4aHelpers.SanitizeAutoCadSymbolName(cfg.StyleName, "Standard");
                if (tst.Has(styleName))
                {
                    var existingId = tst[styleName];
                    if (tr.GetObject(existingId, OpenMode.ForRead) is TextStyleTableRecord existing)
                    {
                        var fontDiffers =
                            (!string.IsNullOrEmpty(cfg.FontFile) && !string.Equals(existing.FileName, cfg.FontFile, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(cfg.TypeFace) && !string.Equals(existing.Font.TypeFace, cfg.TypeFace, StringComparison.OrdinalIgnoreCase)) ||
                            Math.Abs(existing.XScale - cfg.WidthFactor) > 1e-4;
                        if (fontDiffers)
                        {
                            warnings.Add($"Preserved existing template TextStyle '{styleName}' untouched instead of overwriting requested font/widthFactor overrides.");
                        }
                    }

                    resolvedStyles[kv.Key] = existingId;
                    resolvedStyles[styleName] = existingId;
                    continue;
                }

                try
                {
                    SymbolUtilityServices.ValidateSymbolName(styleName, false);
                }
                catch (AcadRuntime.Exception ex)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Invalid TextStyle name '{cfg.StyleName}': {ex.Message}",
                        400,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                tst.UpgradeOpen();
                var tsr = new TextStyleTableRecord
                {
                    Name = styleName,
                    XScale = cfg.WidthFactor,
                };

                if (!string.IsNullOrEmpty(cfg.FontFile))
                {
                    tsr.FileName = cfg.FontFile!;
                    try
                    {
                        var found = HostApplicationServices.Current.FindFile(cfg.FontFile!, db, FindFileHint.FontFile);
                        if (string.IsNullOrWhiteSpace(found))
                        {
                            warnings.Add($"TextStyle '{styleName}' font file '{cfg.FontFile}' was not found on host; AutoCAD FONTALT substitution will apply.");
                        }
                    }
                    catch
                    {
                        warnings.Add($"TextStyle '{styleName}' font file '{cfg.FontFile}' could not be verified on host.");
                    }
                }
                else if (!string.IsNullOrEmpty(cfg.TypeFace))
                {
                    tsr.Font = new Autodesk.AutoCAD.GraphicsInterface.FontDescriptor(cfg.TypeFace!, false, false, 0, 0);
                }

                var addedId = tst.Add(tsr);
                tr.AddNewlyCreatedDBObject(tsr, true);
                resolvedStyles[kv.Key] = addedId;
                resolvedStyles[styleName] = addedId;
            }

            return true;
        }

        private static bool TryEmitBlockInsert(
            Database db,
            Transaction tr,
            RhinoExportSnapshot snap,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot insertSnap,
            string? parentRootLayer,
            CadWriteMappingProfile profile,
            double lengthScale,
            Dictionary<string, string> rhinoFullPathToCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            Dictionary<string, ObjectId> resolvedTextStyles,
            Dictionary<Guid, ObjectId> blockIdMap,
            HashSet<Guid> buildingStack,
            Dictionary<(ObjectId OwnerBtr, Guid RhinoId), ExportedCurveRecord> boundaryCurveLookup,
            Encoding targetEncoding,
            CadWriteDwgRequest request,
            ref int exportedBlocks,
            ref int emittedBoundaries,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out ObjectId insertId,
            out CadApiResponse? error)
        {
            insertId = ObjectId.Null;
            error = null;
            var idefId = insertSnap.InstanceDefinitionId!.Value;

            if (buildingStack.Contains(idefId) || buildingStack.Count >= 16)
            {
                return RecordOrFailUnsupported(
                    insertSnap,
                    buildingStack.Contains(idefId) ? "circular_block_reference" : "block_nesting_depth_exceeded_16",
                    request,
                    ref unsupportedTotal,
                    unsupportedList,
                    out error);
            }

            if (!AutoCadSlice4aHelpers.TryBuildBlockInsertMatrix(
                insertSnap.InstanceXform,
                lengthScale,
                out var acadTransform,
                out var isNonUniformScale,
                out var xformRejectReason))
            {
                return RecordOrFailUnsupported(
                    insertSnap,
                    xformRejectReason ?? "unsupported_block_transform",
                    request,
                    ref unsupportedTotal,
                    unsupportedList,
                    out error);
            }

            if (!blockIdMap.TryGetValue(idefId, out var btrId))
            {
                if (!snap.BlockDefinitions.TryGetValue(idefId, out var defSnap))
                {
                    return RecordOrFailUnsupported(
                        insertSnap,
                        "missing_instance_definition",
                        request,
                        ref unsupportedTotal,
                        unsupportedList,
                        out error);
                }

                if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable bt)
                {
                    error = CadApiResponse.Fail(CadErrorCode.DwgUnreadable, "BlockTable unavailable.", 500, outcome: "not_committed");
                    return false;
                }

                var candidateName = AutoCadSlice4aHelpers.SanitizeAutoCadSymbolName(defSnap.Name, "RookBlock");
                if (bt.Has(candidateName))
                {
                    var renamed = candidateName + "_" + idefId.ToString("N").Substring(0, 8);
                    warnings.Add($"Block definition '{candidateName}' collided with an existing template/export block; renamed cleanly to '{renamed}'.");
                    candidateName = renamed;
                }

                bt.UpgradeOpen();
                var newBtr = new BlockTableRecord
                {
                    Name = candidateName,
                    Origin = AcadGeom.Point3d.Origin,
                    BlockScaling = BlockScaling.Any,
                    Explodable = true,
                };
                btrId = bt.Add(newBtr);
                tr.AddNewlyCreatedDBObject(newBtr, true);
                blockIdMap[idefId] = btrId;
                exportedBlocks++;

                buildingStack.Add(idefId);
                try
                {
                    var localDraws = new List<DrawOrderEntry>();
                    var dummyEntCount = 0;
                    var nestedHatches = new List<RhinoObjectSnapshot>();
                    foreach (var member in defSnap.Members.OrderBy(m => m.OrderIndex))
                    {
                        if (member.InstanceDefinitionId.HasValue)
                        {
                            if (!TryEmitBlockInsert(
                                db, tr, snap, newBtr, member, parentRootLayer, profile, lengthScale,
                                rhinoFullPathToCadLayer, cadLayerIds, resolvedTextStyles, blockIdMap,
                                buildingStack, boundaryCurveLookup, targetEncoding, request,
                                ref exportedBlocks, ref emittedBoundaries, ref unsupportedTotal, unsupportedList, warnings,
                                out _, out error))
                            {
                                return false;
                            }
                        }
                        else if (member.ClonedGeometry is RhinoGeom.Hatch)
                        {
                            nestedHatches.Add(member);
                        }
                        else
                        {
                            var memberLayer = rhinoFullPathToCadLayer.GetValueOrDefault(member.RhinoLayerFullPath, "0");
                            if (!TryEmitAttributeDefinitionIfMarked(
                                db, tr, newBtr, member, memberLayer, cadLayerIds, resolvedTextStyles,
                                lengthScale, profile.XDataPolicy, targetEncoding, localDraws, warnings, out error))
                            {
                                return false;
                            }

                            if (!IsAttributeDefinitionMarker(member) && !TryEmitNonHatchObject(
                                db, tr, newBtr, member, memberLayer, cadLayerIds, resolvedTextStyles,
                                lengthScale, profile.XDataPolicy, targetEncoding, request,
                                boundaryCurveLookup, localDraws, ref dummyEntCount, ref unsupportedTotal,
                                unsupportedList, warnings, out error))
                            {
                                return false;
                            }
                        }
                    }

                    var hatchPolicy = profile.HatchPolicy ?? new CadWriteHatchPolicy();
                    foreach (var nh in nestedHatches)
                    {
                        var nhLayer = rhinoFullPathToCadLayer.GetValueOrDefault(nh.RhinoLayerFullPath, "0");
                        if (!TryEmitHatchObject(
                            db, tr, newBtr, nh, nhLayer, cadLayerIds, lengthScale,
                            hatchPolicy, profile.XDataPolicy, targetEncoding, request,
                            boundaryCurveLookup, localDraws, ref dummyEntCount, ref emittedBoundaries,
                            ref unsupportedTotal, unsupportedList, warnings, out error))
                        {
                            return false;
                        }
                    }
                }
                finally
                {
                    buildingStack.Remove(idefId);
                }
            }

            if (tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord targetBtr &&
                targetBtr.BlockScaling == BlockScaling.Uniform &&
                isNonUniformScale)
            {
                return RecordOrFailUnsupported(
                    insertSnap,
                    "non_uniform_scale_on_uniform_only_block",
                    request,
                    ref unsupportedTotal,
                    unsupportedList,
                    out error);
            }

            var br = new BlockReference(AcadGeom.Point3d.Origin, btrId)
            {
                BlockTransform = acadTransform,
            };
            var insertLayer = rhinoFullPathToCadLayer.GetValueOrDefault(insertSnap.RhinoLayerFullPath, "0");
            ConfigureEntityCommon(br, insertSnap, insertLayer, cadLayerIds);

            insertId = ownerBtr.AppendEntity(br);
            tr.AddNewlyCreatedDBObject(br, true);

            // Populate native AttributeReferences when target BTR defines non-constant tags matching exported attributes.
            var exportAttrs = ExtractRookCadAttributeEntriesForExport(insertSnap.UserStrings);
            if (exportAttrs.Count > 0 && tr.GetObject(btrId, OpenMode.ForRead) is BlockTableRecord attrDefBtr)
            {
                var defsByTag = new Dictionary<string, List<AttributeDefinition>>(StringComparer.OrdinalIgnoreCase);
                foreach (ObjectId defObjId in attrDefBtr)
                {
                    if (tr.GetObject(defObjId, OpenMode.ForRead) is AttributeDefinition attDef &&
                        !attDef.IsErased &&
                        !attDef.Constant &&
                        !string.IsNullOrEmpty(attDef.Tag))
                    {
                        if (!defsByTag.TryGetValue(attDef.Tag, out var dl))
                        {
                            dl = new List<AttributeDefinition>();
                            defsByTag[attDef.Tag] = dl;
                        }

                        dl.Add(attDef);
                    }
                }

                var consumedDefs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in exportAttrs)
                {
                    if (entry.IsConstant || string.IsNullOrEmpty(entry.Tag) || !defsByTag.TryGetValue(entry.Tag, out var candidates))
                    {
                        continue;
                    }

                    var occIdx = consumedDefs.TryGetValue(entry.Tag, out var used) ? used : 0;
                    var attDef = candidates[Math.Min(occIdx, candidates.Count - 1)];
                    consumedDefs[entry.Tag] = occIdx + 1;

                    var attRef = new AttributeReference();
                    attRef.SetAttributeFromBlock(attDef, br.BlockTransform);
                    attRef.TextString = entry.Value ?? string.Empty;
                    attRef.Invisible = entry.IsInvisible;
                    br.AttributeCollection.AppendAttribute(attRef);
                    tr.AddNewlyCreatedDBObject(attRef, true);
                }
            }

            if (!TryStampObjectXData(db, tr, br, insertSnap, profile.XDataPolicy, targetEncoding, warnings, out var xdErr))
            {
                error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, xdErr!, 422, retryable: false, outcome: "not_committed");
                return false;
            }

            return true;
        }

        private static bool IsAttributeDefinitionMarker(RhinoObjectSnapshot snap) =>
            snap.UserStrings.Any(kv =>
                string.Equals(kv.Key, "rook_cad_is_attdef", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(kv.Value, "1", StringComparison.Ordinal));

        private static bool TryEmitAttributeDefinitionIfMarked(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot snap,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            Dictionary<string, ObjectId> resolvedTextStyles,
            double lengthScale,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            List<DrawOrderEntry> drawEntries,
            List<string> warnings,
            out CadApiResponse? error)
        {
            error = null;
            if (!IsAttributeDefinitionMarker(snap) || snap.ClonedGeometry is not RhinoGeom.TextEntity te)
            {
                return true;
            }

            string? tag = null;
            string? prompt = null;
            var isConstant = false;
            var isInvisible = false;
            foreach (var kv in snap.UserStrings)
            {
                if (string.Equals(kv.Key, "rook_cad_attdef_tag", StringComparison.OrdinalIgnoreCase)) tag = kv.Value;
                else if (string.Equals(kv.Key, "rook_cad_attdef_prompt", StringComparison.OrdinalIgnoreCase)) prompt = kv.Value;
                else if (string.Equals(kv.Key, "rook_cad_attdef_constant", StringComparison.OrdinalIgnoreCase)) isConstant = string.Equals(kv.Value, "1", StringComparison.Ordinal);
                else if (string.Equals(kv.Key, "rook_cad_attdef_invisible", StringComparison.OrdinalIgnoreCase)) isInvisible = string.Equals(kv.Value, "1", StringComparison.Ordinal);
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                return true;
            }

            var pl = te.Plane;
            var nrm = pl.ZAxis;
            if (!nrm.Unitize()) nrm = RhinoGeom.Vector3d.ZAxis;
            var xDir = pl.XAxis;
            if (!xDir.Unitize()) xDir = RhinoGeom.Vector3d.XAxis;
            var acadNormal = new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z);
            var wcsToOcs = AcadGeom.Matrix3d.WorldToPlane(acadNormal);
            var ocsX = new AcadGeom.Vector3d(xDir.X, xDir.Y, xDir.Z).TransformBy(wcsToOcs);
            var effScale = te.DimensionScale > 0.0 ? te.DimensionScale : 1.0;

            var attDef = new AttributeDefinition
            {
                Position = ScalePt(pl.Origin, lengthScale),
                Normal = acadNormal,
                Rotation = Math.Atan2(ocsX.Y, ocsX.X),
                Height = Math.Max(1e-6, te.TextHeight * effScale * lengthScale),
                Tag = tag!,
                Prompt = !string.IsNullOrEmpty(prompt) ? prompt! : tag!,
                TextString = te.PlainText ?? string.Empty,
                Constant = isConstant,
                Invisible = isInvisible,
            };
            var faceName = te.Font?.FamilyName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(faceName) && resolvedTextStyles.TryGetValue(faceName, out var stId))
            {
                attDef.TextStyleId = stId;
            }
            else if (resolvedTextStyles.TryGetValue("*", out var wildcardId))
            {
                attDef.TextStyleId = wildcardId;
            }
            else
            {
                attDef.TextStyleId = db.Textstyle;
            }

            ConfigureEntityCommon(attDef, snap, targetCadLayer, cadLayerIds);
            var attDefId = ownerBtr.AppendEntity(attDef);
            tr.AddNewlyCreatedDBObject(attDef, true);
            if (!TryStampObjectXData(db, tr, attDef, snap, xdataPolicy, targetEncoding, warnings, out var xdErr))
            {
                error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, xdErr!, 422, retryable: false, outcome: "not_committed");
                return false;
            }

            drawEntries.Add(new DrawOrderEntry
            {
                Id = attDefId,
                LayerName = targetCadLayer,
                Kind = "text",
                OrderIndex = snap.OrderIndex,
            });
            return true;
        }

        private static bool TryEmitNonHatchObject(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot obj,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            Dictionary<string, ObjectId> resolvedTextStyles,
            double lengthScale,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            CadWriteDwgRequest request,
            Dictionary<(ObjectId OwnerBtr, Guid RhinoId), ExportedCurveRecord> boundaryCurveLookup,
            List<DrawOrderEntry> drawEntries,
            ref int exportedEntities,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out CadApiResponse? error)
        {
            error = null;
            var geom = obj.ClonedGeometry;
            if (geom == null)
            {
                return true;
            }

            var emitted = new List<(Entity Ent, string Kind, bool TrackForHatch)>();
            switch (geom)
            {
                case RhinoGeom.LineCurve lineCurve:
                {
                    var line = new AcadDb.Line(
                        ScalePt(lineCurve.PointAtStart, lengthScale),
                        ScalePt(lineCurve.PointAtEnd, lengthScale));
                    emitted.Add((line, "curve", true));
                    break;
                }
                case RhinoGeom.ArcCurve arcCurve when arcCurve.IsCircle():
                {
                    var arc = arcCurve.Arc;
                    var nrm = arc.Plane.ZAxis;
                    if (!nrm.Unitize()) nrm = RhinoGeom.Vector3d.ZAxis;
                    var circle = new AcadDb.Circle(
                        ScalePt(arc.Center, lengthScale),
                        new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z),
                        arc.Radius * lengthScale);
                    emitted.Add((circle, "curve", true));
                    break;
                }
                case RhinoGeom.ArcCurve arcCurve:
                {
                    var arcSpec = AutoCadSlice4aHelpers.BuildArcOcsSpec(arcCurve.Arc, lengthScale);
                    var acadArc = new AcadDb.Arc(
                        arcSpec.WcsCenter,
                        arcSpec.UnitNormal,
                        arcSpec.Radius,
                        arcSpec.StartAngle,
                        arcSpec.EndAngle);
                    emitted.Add((acadArc, "curve", true));
                    break;
                }
                case RhinoGeom.PolylineCurve or RhinoGeom.PolyCurve:
                {
                    var curve = (RhinoGeom.Curve)geom;
                    if (AutoCadSlice4aHelpers.TryBuildLwPolylineSpec(curve, lengthScale, out var lwSpec))
                    {
                        var pl = new AcadDb.Polyline(lwSpec.Vertices.Count)
                        {
                            Normal = lwSpec.UnitNormal,
                            Elevation = lwSpec.Elevation,
                            Closed = lwSpec.Closed,
                        };
                        for (var i = 0; i < lwSpec.Vertices.Count; i++)
                        {
                            var v = lwSpec.Vertices[i];
                            pl.AddVertexAt(i, new AcadGeom.Point2d(v.X, v.Y), v.Bulge, 0.0, 0.0);
                        }

                        emitted.Add((pl, "curve", true));
                    }
                    else
                    {
                        var segments = AutoCadSlice4aHelpers.ExplodeIntoAtomicSegments(curve);
                        var allLines = segments.Count > 0 && segments.All(s => s is RhinoGeom.LineCurve);
                        if (allLines)
                        {
                            var pts = new AcadGeom.Point3dCollection();
                            foreach (var s in segments)
                            {
                                pts.Add(ScalePt(s.PointAtStart, lengthScale));
                            }

                            if (!curve.IsClosed && segments.Count > 0)
                            {
                                pts.Add(ScalePt(segments[segments.Count - 1].PointAtEnd, lengthScale));
                            }

                            var pl3d = new AcadDb.Polyline3d(Poly3dType.SimplePoly, pts, curve.IsClosed);
                            emitted.Add((pl3d, "curve", false));
                        }
                        else
                        {
                            foreach (var seg in segments)
                            {
                                if (!TryTranslatePrimitiveCurve(seg, lengthScale, out var segEnt, out var segUnsupReason))
                                {
                                    foreach (var item in emitted) item.Ent.Dispose();
                                    return RecordOrFailUnsupported(obj, segUnsupReason!, request, ref unsupportedTotal, unsupportedList, out error);
                                }

                                emitted.Add((segEnt!, "curve", false));
                            }
                        }
                    }
                    break;
                }
                case RhinoGeom.NurbsCurve nurbs:
                {
                    if (!TryTranslatePrimitiveCurve(nurbs, lengthScale, out var curveEnt, out var curveUnsupReason))
                    {
                        return RecordOrFailUnsupported(obj, curveUnsupReason!, request, ref unsupportedTotal, unsupportedList, out error);
                    }

                    emitted.Add((curveEnt!, "curve", true));
                    break;
                }
                case RhinoGeom.Point pt:
                {
                    emitted.Add((new DBPoint(ScalePt(pt.Location, lengthScale)), "point", false));
                    break;
                }
                case RhinoGeom.TextEntity textEnt:
                {
                    var mtext = BuildMTextEntity(textEnt, lengthScale, db, resolvedTextStyles);
                    emitted.Add((mtext, "text", false));
                    break;
                }
                default:
                    return RecordOrFailUnsupported(obj, $"unsupported_geometry_type_{obj.ObjectType.ToLowerInvariant()}", request, ref unsupportedTotal, unsupportedList, out error);
            }

            foreach (var (ent, kind, trackForHatch) in emitted)
            {
                ConfigureEntityCommon(ent, obj, targetCadLayer, cadLayerIds);
                var entId = ownerBtr.AppendEntity(ent);
                tr.AddNewlyCreatedDBObject(ent, true);

                if (!TryStampObjectXData(db, tr, ent, obj, xdataPolicy, targetEncoding, warnings, out var xdErr))
                {
                    error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, xdErr!, 422, retryable: false, outcome: "not_committed");
                    return false;
                }

                exportedEntities++;
                drawEntries.Add(new DrawOrderEntry
                {
                    Id = entId,
                    LayerName = targetCadLayer,
                    Kind = kind,
                    OrderIndex = obj.OrderIndex,
                });

                if (trackForHatch && geom is RhinoGeom.Curve srcCurve)
                {
                    boundaryCurveLookup[(ownerBtr.ObjectId, obj.ObjectId)] = new ExportedCurveRecord
                    {
                        AcadId = entId,
                        OwnerBtrId = ownerBtr.ObjectId,
                        ScaledRhinoCurve = srcCurve,
                    };
                }
            }

            return true;
        }

        private static bool TryTranslatePrimitiveCurve(
            RhinoGeom.Curve curve,
            double lengthScale,
            out Entity? entity,
            out string? unsupportedReason)
        {
            entity = null;
            unsupportedReason = null;

            switch (curve)
            {
                case RhinoGeom.LineCurve lc:
                    entity = new AcadDb.Line(ScalePt(lc.PointAtStart, lengthScale), ScalePt(lc.PointAtEnd, lengthScale));
                    return true;
                case RhinoGeom.ArcCurve ac when ac.IsCircle():
                    var nrm = ac.Arc.Plane.ZAxis;
                    if (!nrm.Unitize()) nrm = RhinoGeom.Vector3d.ZAxis;
                    entity = new AcadDb.Circle(ScalePt(ac.Arc.Center, lengthScale), new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z), ac.Arc.Radius * lengthScale);
                    return true;
                case RhinoGeom.ArcCurve ac:
                    var arcSpec = AutoCadSlice4aHelpers.BuildArcOcsSpec(ac.Arc, lengthScale);
                    entity = new AcadDb.Arc(arcSpec.WcsCenter, arcSpec.UnitNormal, arcSpec.Radius, arcSpec.StartAngle, arcSpec.EndAngle);
                    return true;
                default:
                {
                    if (curve.TryGetEllipse(out var rhinoEllipse) &&
                        AutoCadSlice4aHelpers.TryBuildEllipseSpec(
                            rhinoEllipse,
                            curve.IsClosed ? null : curve.PointAtStart,
                            curve.IsClosed ? null : curve.PointAtEnd,
                            curve.IsClosed ? null : curve.PointAtNormalizedLength(0.5),
                            curve.IsClosed,
                            lengthScale,
                            out var ellSpec))
                    {
                        try
                        {
                            var ell = new AcadDb.Ellipse(
                                ellSpec.WcsCenter,
                                ellSpec.UnitNormal,
                                ellSpec.MajorAxis,
                                ellSpec.RadiusRatio,
                                0.0,
                                2.0 * Math.PI);
                            if (ellSpec.IsTrimmed)
                            {
                                var startAngle = ell.GetAngleAtParameter(ellSpec.StartParam);
                                var endAngle = ell.GetAngleAtParameter(ellSpec.EndParam);
                                if (endAngle <= startAngle)
                                {
                                    endAngle += 2.0 * Math.PI;
                                }

                                var trimmedEll = new AcadDb.Ellipse(
                                    ellSpec.WcsCenter,
                                    ellSpec.UnitNormal,
                                    ellSpec.MajorAxis,
                                    ellSpec.RadiusRatio,
                                    startAngle,
                                    endAngle);
                                ell.Dispose();
                                ell = trimmedEll;
                            }

                            if (!ell.IsNull)
                            {
                                entity = ell;
                                return true;
                            }

                            ell.Dispose();
                        }
                        catch
                        {
                            // Fall through cleanly to exact Spline fallback.
                        }
                    }

                    using var nurbs = curve.ToNurbsCurve();
                    if (nurbs == null)
                    {
                        unsupportedReason = "curve_to_nurbs_failed";
                        return false;
                    }

                    if (!AutoCadSlice4aHelpers.TryBuildSplineSpec(nurbs, lengthScale, out var spSpec, out unsupportedReason))
                    {
                        return false;
                    }

                    var ctrlTol = 1e-6;
                    var spline = CreateAcadSpline(spSpec, ctrlTol, 1e-9);
                    if (spline != null && !spSpec.Closed && spline.Closed)
                    {
                        spline.Dispose();
                        var endDist = spSpec.ControlPoints[0].DistanceTo(spSpec.ControlPoints[spSpec.ControlPoints.Count - 1]);
                        var tighterTol = Math.Clamp(endDist * 0.25, 1e-12, 1e-6);
                        spline = CreateAcadSpline(spSpec, tighterTol, 1e-9);
                    }

                    if (spline == null || spline.IsNull || spline.Closed != spSpec.Closed)
                    {
                        spline?.Dispose();
                        unsupportedReason = "autocad_spline_construction_or_topology_mismatch";
                        return false;
                    }

                    entity = spline;
                    return true;
                }
            }
        }

        private static AcadDb.Spline? CreateAcadSpline(SplineBuildSpec spec, double ctrlTol, double knotTol)
        {
            var pts = new AcadGeom.Point3dCollection();
            foreach (var p in spec.ControlPoints) pts.Add(p);

            var knots = new AcadGeom.DoubleCollection();
            foreach (var k in spec.Knots) knots.Add(k);

            var weights = new AcadGeom.DoubleCollection();
            foreach (var w in spec.Weights) weights.Add(w);

            return new AcadDb.Spline(
                spec.Degree,
                spec.Rational,
                spec.Closed,
                spec.Periodic,
                pts,
                knots,
                weights,
                ctrlTol,
                knotTol);
        }

        private static MText BuildMTextEntity(
            RhinoGeom.TextEntity textEnt,
            double lengthScale,
            Database db,
            Dictionary<string, ObjectId> resolvedTextStyles)
        {
            var pl = textEnt.Plane;
            var nrm = pl.ZAxis;
            if (!nrm.Unitize()) nrm = RhinoGeom.Vector3d.ZAxis;
            var xDir = pl.XAxis;
            if (!xDir.Unitize()) xDir = RhinoGeom.Vector3d.XAxis;

            var effScale = textEnt.DimensionScale > 0.0 ? textEnt.DimensionScale : 1.0;
            var mtext = new MText
            {
                Location = ScalePt(pl.Origin, lengthScale),
                Normal = new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z),
                Direction = new AcadGeom.Vector3d(xDir.X, xDir.Y, xDir.Z),
                Attachment = AutoCadSlice4aHelpers.MapRhinoTextJustification(textEnt.Justification),
                TextHeight = Math.Max(1e-6, textEnt.TextHeight * effScale * lengthScale),
                Width = (textEnt.TextIsWrapped && textEnt.FormatWidth > 0.0) ? textEnt.FormatWidth * effScale * lengthScale : 0.0,
                Contents = AutoCadSlice4aHelpers.EncodeLiteralMTextContents(textEnt.PlainText),
            };

            var faceName = textEnt.Font?.FamilyName ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(faceName) && resolvedTextStyles.TryGetValue(faceName, out var stId))
            {
                mtext.TextStyleId = stId;
            }
            else if (resolvedTextStyles.TryGetValue("*", out var wildcardId))
            {
                mtext.TextStyleId = wildcardId;
            }
            else
            {
                mtext.TextStyleId = db.Textstyle;
            }

            return mtext;
        }

        private static bool TryEmitHatchObject(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot obj,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            double lengthScale,
            CadWriteHatchPolicy policy,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            CadWriteDwgRequest request,
            Dictionary<(ObjectId OwnerBtr, Guid RhinoId), ExportedCurveRecord> boundaryCurveLookup,
            List<DrawOrderEntry> drawEntries,
            ref int exportedEntities,
            ref int emittedBoundaries,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out CadApiResponse? error)
        {
            error = null;
            if (obj.ClonedGeometry is not RhinoGeom.Hatch rHatch)
            {
                return true;
            }

            var outerLoops = rHatch.Get3dCurves(true) ?? Array.Empty<RhinoGeom.Curve>();
            var innerLoops = rHatch.Get3dCurves(false) ?? Array.Empty<RhinoGeom.Curve>();
            if (outerLoops.Length == 0)
            {
                return RecordOrFailUnsupported(obj, "degenerate_hatch_no_outer_loops", request, ref unsupportedTotal, unsupportedList, out error);
            }

            var plane = rHatch.Plane;
            var nrm = plane.ZAxis;
            if (!nrm.Unitize()) nrm = RhinoGeom.Vector3d.ZAxis;
            var acadNormal = new AcadGeom.Vector3d(nrm.X, nrm.Y, nrm.Z);
            var wcsToOcs = AcadGeom.Matrix3d.WorldToPlane(acadNormal);
            var scaledOrigin = ScalePt(plane.Origin, lengthScale);
            var elevation = scaledOrigin.TransformBy(wcsToOcs).Z;

            var boundaryTargetLayer = !string.IsNullOrWhiteSpace(policy.BoundaryLayer)
                ? policy.BoundaryLayer!
                : targetCadLayer;

            // Direct non-associative construction when policy.Associative == false (never enters Associative=true sequence).
            var regions = AutoCadSlice4aHelpers.PartitionHatchOuterAndInnerLoops(plane, outerLoops, innerLoops);
            if (!policy.Associative)
            {
                return TryEmitNonAssociativeHatch(
                    db, tr, ownerBtr, obj, rHatch, targetCadLayer, cadLayerIds, lengthScale,
                    policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                    regions, request, drawEntries, ref exportedEntities, ref unsupportedTotal,
                    unsupportedList, warnings, out error);
            }

            // Tier 1 lookup: comma/semicolon-separated GUIDs resolved in same owner BTR and geometrically matched to loops.
            var tier1Matches = ResolveTier1LoopObjectIds(
                tr,
                obj,
                policy.BoundaryReferenceKey,
                ownerBtr.ObjectId,
                plane,
                outerLoops,
                innerLoops,
                boundaryCurveLookup,
                out var explicitTier1Failed,
                out var explicitTier1Reason);

            if (explicitTier1Failed)
            {
                if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal))
                {
                    return RecordOrFailUnsupported(
                        obj,
                        explicitTier1Reason ?? $"Hatch '{obj.ObjectId:D}' explicit Tier-1 boundary reference failed validation.",
                        request,
                        ref unsupportedTotal,
                        unsupportedList,
                        out error);
                }

                warnings.Add($"{explicitTier1Reason} Falling back to Tier 2.");
            }

            var splitPartCount = regions.Count;
            var splitPartIndex = 0;
            foreach (var (regionOuter, regionInners) in regions)
            {
                var partProv = splitPartCount > 1
                    ? new[]
                    {
                        new KeyValuePair<string, string>("rook_part_index", splitPartIndex.ToString(CultureInfo.InvariantCulture)),
                        new KeyValuePair<string, string>("rook_part_count", splitPartCount.ToString(CultureInfo.InvariantCulture)),
                    }
                    : null;
                if (!TryEmitSingleRegionAssociativeHatch(
                    db, tr, ownerBtr, obj, rHatch, targetCadLayer, boundaryTargetLayer, cadLayerIds,
                    lengthScale, policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                    regionOuter, regionInners, tier1Matches, request, drawEntries,
                    ref exportedEntities, ref emittedBoundaries, ref unsupportedTotal, unsupportedList, warnings, out error, partProv))
                {
                    return false;
                }

                splitPartIndex++;
            }

            return true;
        }

        private static bool TryEmitSingleRegionAssociativeHatch(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot obj,
            RhinoGeom.Hatch rHatch,
            string targetCadLayer,
            string boundaryTargetLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            double lengthScale,
            CadWriteHatchPolicy policy,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            AcadGeom.Vector3d acadNormal,
            AcadGeom.Matrix3d wcsToOcs,
            double elevation,
            RhinoGeom.Curve regionOuter,
            RhinoGeom.Curve[] regionInners,
            List<(RhinoGeom.Curve LoopCurve, List<ObjectId> Ids)>? tier1Matches,
            CadWriteDwgRequest request,
            List<DrawOrderEntry> drawEntries,
            ref int exportedEntities,
            ref int emittedBoundaries,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out CadApiResponse? error,
            IReadOnlyList<KeyValuePair<string, string>>? partProvenance = null)
        {
            error = null;
            var createdBoundaryIds = new List<ObjectId>();
            var createdBoundaryDrawEntries = new List<DrawOrderEntry>();
            var perLoopIds = new List<(HatchLoopTypes LoopType, ObjectIdCollection Ids)>();

            var usedTier1 = false;
            if (tier1Matches != null)
            {
                var outerMatch = tier1Matches.FirstOrDefault(m => ReferenceEquals(m.LoopCurve, regionOuter));
                if (outerMatch.Ids != null && outerMatch.Ids.Count > 0)
                {
                    var oCol = new ObjectIdCollection();
                    foreach (var id in outerMatch.Ids) oCol.Add(id);
                    perLoopIds.Add((HatchLoopTypes.Outermost, oCol));
                    usedTier1 = true;

                    foreach (var inner in regionInners)
                    {
                        var innerMatch = tier1Matches.FirstOrDefault(m => ReferenceEquals(m.LoopCurve, inner));
                        if (innerMatch.Ids == null || innerMatch.Ids.Count == 0)
                        {
                            perLoopIds.Clear();
                            usedTier1 = false;
                            break;
                        }

                        var iCol = new ObjectIdCollection();
                        foreach (var id in innerMatch.Ids) iCol.Add(id);
                        perLoopIds.Add((HatchLoopTypes.Default, iCol));
                    }
                }
            }

            if (!usedTier1)
            {
                // Tier 2: emit closed polyline/circle boundary curves for this region in actual owner BTR (bookkeeping deferred until EvaluateHatch succeeds!).
                if (!TryEmitTier2BoundaryCurve(
                    db, tr, ownerBtr, regionOuter, obj, boundaryTargetLayer, cadLayerIds,
                    lengthScale, xdataPolicy, targetEncoding, out var bId, out var bDrawEntry))
                {
                    EraseCreatedObjects(tr, createdBoundaryIds);
                    if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal))
                    {
                        return RecordOrFailUnsupported(obj, "associative_hatch_tier2_boundary_failed", request, ref unsupportedTotal, unsupportedList, out error);
                    }

                    return TryEmitSingleRegionNonAssociativeHatch(
                        db, tr, ownerBtr, obj, rHatch, targetCadLayer, cadLayerIds, lengthScale,
                        policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                        regionOuter, regionInners, request, drawEntries, ref exportedEntities, ref unsupportedTotal,
                        unsupportedList, warnings, out error, partProvenance);
                }

                createdBoundaryIds.Add(bId);
                createdBoundaryDrawEntries.Add(bDrawEntry!);
                var oCol = new ObjectIdCollection();
                oCol.Add(bId);
                perLoopIds.Add((HatchLoopTypes.Outermost, oCol));

                for (var i = 0; i < regionInners.Length; i++)
                {
                    if (!TryEmitTier2BoundaryCurve(
                        db, tr, ownerBtr, regionInners[i], obj, boundaryTargetLayer, cadLayerIds,
                        lengthScale, xdataPolicy, targetEncoding, out var hId, out var hDrawEntry))
                    {
                        EraseCreatedObjects(tr, createdBoundaryIds);
                        if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal))
                        {
                            return RecordOrFailUnsupported(obj, "associative_hatch_tier2_boundary_failed", request, ref unsupportedTotal, unsupportedList, out error);
                        }

                        return TryEmitSingleRegionNonAssociativeHatch(
                            db, tr, ownerBtr, obj, rHatch, targetCadLayer, cadLayerIds, lengthScale,
                            policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                            regionOuter, regionInners, request, drawEntries, ref exportedEntities, ref unsupportedTotal,
                            unsupportedList, warnings, out error, partProvenance);
                    }

                    createdBoundaryIds.Add(hId);
                    createdBoundaryDrawEntries.Add(hDrawEntry!);
                    var col = new ObjectIdCollection();
                    col.Add(hId);
                    perLoopIds.Add((HatchLoopTypes.Default, col));
                }
            }

            var hatch = new AcadDb.Hatch
            {
                Normal = acadNormal,
                Elevation = elevation,
                HatchStyle = HatchStyle.Normal,
            };
            ConfigureEntityCommon(hatch, obj, targetCadLayer, cadLayerIds);
            hatch.SetHatchPattern(HatchPatternType.PreDefined, policy.DefaultPattern);
            if (!string.Equals(policy.DefaultPattern, "SOLID", StringComparison.OrdinalIgnoreCase))
            {
                hatch.PatternScale = Math.Max(1e-6, (rHatch.PatternScale > 0 ? rHatch.PatternScale : 1.0) * lengthScale * policy.PatternScale);
                hatch.PatternAngle = rHatch.PatternRotation + (policy.PatternAngleDeg * Math.PI / 180.0);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, policy.DefaultPattern);
            }

            var hatchId = ownerBtr.AppendEntity(hatch);
            tr.AddNewlyCreatedDBObject(hatch, true);

            try
            {
                // MANDATORY AutoCAD sequence: Associative = true AFTER BTR append and BEFORE first AppendLoop!
                hatch.Associative = true;
                foreach (var (loopType, ids) in perLoopIds)
                {
                    hatch.AppendLoop(loopType, ids);
                }

                hatch.EvaluateHatch(true);
            }
            catch (Exception ex)
            {
                // Reversible downgrade: cleanly erase partial hatch AND any Tier 2 boundaries created solely for it.
                if (!hatchId.IsNull && tr.GetObject(hatchId, OpenMode.ForWrite) is Entity partialH && !partialH.IsErased)
                {
                    partialH.Erase(true);
                }

                EraseCreatedObjects(tr, createdBoundaryIds);
                if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal))
                {
                    return RecordOrFailUnsupported(obj, $"associative_hatch_failed:{ex.Message}", request, ref unsupportedTotal, unsupportedList, out error);
                }

                warnings.Add($"Associative hatch '{obj.ObjectId:D}' downgraded to non-associative Curve2d hatch ({ex.Message}).");

                return TryEmitSingleRegionNonAssociativeHatch(
                    db, tr, ownerBtr, obj, rHatch, targetCadLayer, cadLayerIds, lengthScale,
                    policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                    regionOuter, regionInners, request, drawEntries, ref exportedEntities, ref unsupportedTotal,
                    unsupportedList, warnings, out error, partProvenance);
            }

            if (!TryStampObjectXData(db, tr, hatch, obj, xdataPolicy, targetEncoding, warnings, out var xdErr, policy.BoundaryReferenceKey, partProvenance))
            {
                error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, xdErr!, 422, retryable: false, outcome: "not_committed");
                return false;
            }

            if (createdBoundaryIds.Count > 0)
            {
                exportedEntities += createdBoundaryIds.Count;
                emittedBoundaries += createdBoundaryIds.Count;
                drawEntries.AddRange(createdBoundaryDrawEntries);
            }

            exportedEntities++;
            drawEntries.Add(new DrawOrderEntry
            {
                Id = hatchId,
                LayerName = targetCadLayer,
                Kind = "hatch",
                OrderIndex = obj.OrderIndex,
            });
            return true;
        }

        private static List<(RhinoGeom.Curve LoopCurve, List<ObjectId> Ids)>? ResolveTier1LoopObjectIds(
            Transaction tr,
            RhinoObjectSnapshot hatchSnap,
            string refKey,
            ObjectId ownerBtrId,
            RhinoGeom.Plane hatchPlane,
            RhinoGeom.Curve[] outerLoops,
            RhinoGeom.Curve[] innerLoops,
            Dictionary<(ObjectId OwnerBtr, Guid RhinoId), ExportedCurveRecord> lookup,
            out bool explicitReferenceFailed,
            out string? explicitFailureReason)
        {
            explicitReferenceFailed = false;
            explicitFailureReason = null;

            var rawVal = hatchSnap.UserStrings.FirstOrDefault(kv => string.Equals(kv.Key, refKey, StringComparison.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(rawVal))
            {
                return null;
            }

            var tokens = rawVal.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
            {
                explicitReferenceFailed = true;
                explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference '{refKey}' contained no valid GUID tokens.";
                return null;
            }

            var resolved = new List<ExportedCurveRecord>();
            var seenGuids = new HashSet<Guid>();
            foreach (var rawTok in tokens)
            {
                var trimmedTok = rawTok.Trim();
                if (trimmedTok.Length == 0)
                {
                    continue;
                }

                if (!Guid.TryParse(trimmedTok, out var gid))
                {
                    explicitReferenceFailed = true;
                    explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference token '{trimmedTok}' is not a valid GUID.";
                    return null;
                }

                if (!seenGuids.Add(gid))
                {
                    continue;
                }

                if (!lookup.TryGetValue((ownerBtrId, gid), out var rec))
                {
                    explicitReferenceFailed = true;
                    explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference '{gid:D}' was not found in same owner scope.";
                    return null;
                }

                // Multi-point unsigned coplanarity check against hatch plane.
                var curve = rec.ScaledRhinoCurve;
                if (Math.Abs(hatchPlane.DistanceTo(curve.PointAtStart)) > 1e-4 ||
                    Math.Abs(hatchPlane.DistanceTo(curve.PointAt(curve.Domain.Mid))) > 1e-4 ||
                    Math.Abs(hatchPlane.DistanceTo(curve.PointAtEnd)) > 1e-4)
                {
                    explicitReferenceFailed = true;
                    explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference '{gid:D}' is non-coplanar.";
                    return null;
                }

                resolved.Add(rec);
            }

            if (resolved.Count == 0)
            {
                explicitReferenceFailed = true;
                explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference '{refKey}' resolved zero boundary curves.";
                return null;
            }

            // Group curves into connected closed cycles using strict <= 1e-6 endpoint connectivity.
            const double endpointTol = 1e-6;
            var cycles = new List<(List<ObjectId> Ids, List<RhinoGeom.Curve> Curves)>();
            var closedSingles = resolved.Where(r => r.ScaledRhinoCurve.IsClosed).ToList();
            var openCurves = resolved.Where(r => !r.ScaledRhinoCurve.IsClosed).ToList();

            foreach (var cs in closedSingles)
            {
                cycles.Add((new List<ObjectId> { cs.AcadId }, new List<RhinoGeom.Curve> { cs.ScaledRhinoCurve }));
            }

            if (openCurves.Count > 0)
            {
                var used = new bool[openCurves.Count];
                for (var start = 0; start < openCurves.Count; start++)
                {
                    if (used[start]) continue;
                    used[start] = true;
                    var cycleIds = new List<ObjectId> { openCurves[start].AcadId };
                    var cycleCurves = new List<RhinoGeom.Curve> { openCurves[start].ScaledRhinoCurve };
                    var cycleStartPt = openCurves[start].ScaledRhinoCurve.PointAtStart;
                    var tailPt = openCurves[start].ScaledRhinoCurve.PointAtEnd;

                    while (tailPt.DistanceTo(cycleStartPt) > endpointTol)
                    {
                        var foundNext = -1;
                        var flipNext = false;
                        for (var k = 0; k < openCurves.Count; k++)
                        {
                            if (used[k]) continue;
                            if (openCurves[k].ScaledRhinoCurve.PointAtStart.DistanceTo(tailPt) <= endpointTol)
                            {
                                foundNext = k;
                                flipNext = false;
                                break;
                            }

                            if (openCurves[k].ScaledRhinoCurve.PointAtEnd.DistanceTo(tailPt) <= endpointTol)
                            {
                                foundNext = k;
                                flipNext = true;
                                break;
                            }
                        }

                        if (foundNext < 0)
                        {
                            explicitReferenceFailed = true;
                            explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 open boundary curves did not form a closed cycle within {endpointTol:E1}.";
                            return null;
                        }

                        used[foundNext] = true;
                        cycleIds.Add(openCurves[foundNext].AcadId);
                        cycleCurves.Add(openCurves[foundNext].ScaledRhinoCurve);
                        tailPt = flipNext ? openCurves[foundNext].ScaledRhinoCurve.PointAtStart : openCurves[foundNext].ScaledRhinoCurve.PointAtEnd;
                    }

                    cycles.Add((cycleIds, cycleCurves));
                }
            }

            var expectedTotalLoops = outerLoops.Length + innerLoops.Length;
            if (cycles.Count != expectedTotalLoops)
            {
                explicitReferenceFailed = true;
                explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary reference produced {cycles.Count} cycle(s) vs {expectedTotalLoops} Rhino hatch loop(s).";
                return null;
            }

            var matchedOuter = new bool[outerLoops.Length];
            var matchedInner = new bool[innerLoops.Length];
            var matchedEntries = new List<(RhinoGeom.Curve LoopCurve, List<ObjectId> Ids)>(cycles.Count);

            foreach (var cyc in cycles)
            {
                var foundMatch = false;
                for (var oi = 0; oi < outerLoops.Length; oi++)
                {
                    if (!matchedOuter[oi] && AutoCadSlice4aHelpers.DoesCycleMatchRhinoHatchLoop(cyc.Curves, outerLoops[oi]))
                    {
                        matchedOuter[oi] = true;
                        matchedEntries.Add((outerLoops[oi], cyc.Ids));
                        foundMatch = true;
                        break;
                    }
                }

                if (foundMatch)
                {
                    continue;
                }

                for (var ii = 0; ii < innerLoops.Length; ii++)
                {
                    if (!matchedInner[ii] && AutoCadSlice4aHelpers.DoesCycleMatchRhinoHatchLoop(cyc.Curves, innerLoops[ii]))
                    {
                        matchedInner[ii] = true;
                        matchedEntries.Add((innerLoops[ii], cyc.Ids));
                        foundMatch = true;
                        break;
                    }
                }

                if (!foundMatch)
                {
                    explicitReferenceFailed = true;
                    explicitFailureReason = $"Hatch '{hatchSnap.ObjectId:D}' Tier-1 boundary curve(s) did not match Rhino hatch loop geometry.";
                    return null;
                }
            }

            return matchedEntries;
        }

        private static bool TryEmitTier2BoundaryCurve(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoGeom.Curve boundaryCurve,
            RhinoObjectSnapshot parentHatchSnap,
            string boundaryLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            double lengthScale,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            out ObjectId boundaryId,
            out DrawOrderEntry? drawEntry)
        {
            boundaryId = ObjectId.Null;
            drawEntry = null;
            Entity? bEnt = null;
            if (boundaryCurve is RhinoGeom.ArcCurve ac && ac.IsCircle() &&
                TryTranslatePrimitiveCurve(ac, lengthScale, out var circleEnt, out _))
            {
                bEnt = circleEnt;
            }
            else if (AutoCadSlice4aHelpers.TryBuildLwPolylineSpec(boundaryCurve, lengthScale, out var lwSpec) && lwSpec.Closed)
            {
                var pl = new AcadDb.Polyline(lwSpec.Vertices.Count)
                {
                    Normal = lwSpec.UnitNormal,
                    Elevation = lwSpec.Elevation,
                    Closed = true,
                };
                for (var i = 0; i < lwSpec.Vertices.Count; i++)
                {
                    var v = lwSpec.Vertices[i];
                    pl.AddVertexAt(i, new AcadGeom.Point2d(v.X, v.Y), v.Bulge, 0.0, 0.0);
                }

                bEnt = pl;
            }
            else if (TryTranslatePrimitiveCurve(boundaryCurve, lengthScale, out var prim, out _))
            {
                bEnt = prim;
            }

            if (bEnt == null)
            {
                return false;
            }

            ConfigureEntityCommon(bEnt, parentHatchSnap, boundaryLayer, cadLayerIds);
            boundaryId = ownerBtr.AppendEntity(bEnt);
            tr.AddNewlyCreatedDBObject(bEnt, true);
            TryStampObjectXData(
                db,
                tr,
                bEnt,
                parentHatchSnap,
                xdataPolicy,
                targetEncoding,
                new List<string>(),
                out _,
                isGeneratedBoundary: true);
            drawEntry = new DrawOrderEntry
            {
                Id = boundaryId,
                LayerName = boundaryLayer,
                Kind = "curve",
                OrderIndex = parentHatchSnap.OrderIndex,
            };
            return true;
        }

        private static bool TryEmitNonAssociativeHatch(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot obj,
            RhinoGeom.Hatch rHatch,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            double lengthScale,
            CadWriteHatchPolicy policy,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            AcadGeom.Vector3d acadNormal,
            AcadGeom.Matrix3d wcsToOcs,
            double elevation,
            IReadOnlyList<(RhinoGeom.Curve Outer, RhinoGeom.Curve[] Inners)> regions,
            CadWriteDwgRequest request,
            List<DrawOrderEntry> drawEntries,
            ref int exportedEntities,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out CadApiResponse? error)
        {
            error = null;
            var splitPartCount = regions.Count;
            var splitPartIndex = 0;
            foreach (var (regionOuter, regionInners) in regions)
            {
                var partProv = splitPartCount > 1
                    ? new[]
                    {
                        new KeyValuePair<string, string>("rook_part_index", splitPartIndex.ToString(CultureInfo.InvariantCulture)),
                        new KeyValuePair<string, string>("rook_part_count", splitPartCount.ToString(CultureInfo.InvariantCulture)),
                    }
                    : null;
                if (!TryEmitSingleRegionNonAssociativeHatch(
                    db, tr, ownerBtr, obj, rHatch, targetCadLayer, cadLayerIds, lengthScale,
                    policy, xdataPolicy, targetEncoding, acadNormal, wcsToOcs, elevation,
                    regionOuter, regionInners, request, drawEntries, ref exportedEntities, ref unsupportedTotal,
                    unsupportedList, warnings, out error, partProv))
                {
                    return false;
                }

                splitPartIndex++;
            }

            return true;
        }

        private static bool TryEmitSingleRegionNonAssociativeHatch(
            Database db,
            Transaction tr,
            BlockTableRecord ownerBtr,
            RhinoObjectSnapshot obj,
            RhinoGeom.Hatch rHatch,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds,
            double lengthScale,
            CadWriteHatchPolicy policy,
            CadWriteXDataPolicy? xdataPolicy,
            Encoding targetEncoding,
            AcadGeom.Vector3d acadNormal,
            AcadGeom.Matrix3d wcsToOcs,
            double elevation,
            RhinoGeom.Curve regionOuter,
            RhinoGeom.Curve[] regionInners,
            CadWriteDwgRequest request,
            List<DrawOrderEntry> drawEntries,
            ref int exportedEntities,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            List<string> warnings,
            out CadApiResponse? error,
            IReadOnlyList<KeyValuePair<string, string>>? partProvenance = null)
        {
            error = null;
            var hatch = new AcadDb.Hatch
            {
                Normal = acadNormal,
                Elevation = elevation,
                HatchStyle = HatchStyle.Normal,
                Associative = false,
            };
            ConfigureEntityCommon(hatch, obj, targetCadLayer, cadLayerIds);
            hatch.SetHatchPattern(HatchPatternType.PreDefined, policy.DefaultPattern);
            if (!string.Equals(policy.DefaultPattern, "SOLID", StringComparison.OrdinalIgnoreCase))
            {
                hatch.PatternScale = Math.Max(1e-6, (rHatch.PatternScale > 0 ? rHatch.PatternScale : 1.0) * lengthScale * policy.PatternScale);
                hatch.PatternAngle = rHatch.PatternRotation + (policy.PatternAngleDeg * Math.PI / 180.0);
                hatch.SetHatchPattern(HatchPatternType.PreDefined, policy.DefaultPattern);
            }

            var hatchId = ownerBtr.AppendEntity(hatch);
            tr.AddNewlyCreatedDBObject(hatch, true);

            try
            {
                AppendCurve2dLoop(hatch, HatchLoopTypes.Outermost, regionOuter, wcsToOcs, lengthScale);

                foreach (var loop in regionInners)
                {
                    AppendCurve2dLoop(hatch, HatchLoopTypes.Default, loop, wcsToOcs, lengthScale);
                }

                hatch.EvaluateHatch(true);
            }
            catch (Exception ex)
            {
                if (!hatchId.IsNull && tr.GetObject(hatchId, OpenMode.ForWrite) is Entity partial && !partial.IsErased)
                {
                    partial.Erase(true);
                }

                return RecordOrFailUnsupported(obj, $"hatch_evaluation_failed:{ex.Message}", request, ref unsupportedTotal, unsupportedList, out error);
            }

            if (!TryStampObjectXData(db, tr, hatch, obj, xdataPolicy, targetEncoding, warnings, out var xdErr, policy.BoundaryReferenceKey, partProvenance))
            {
                error = CadApiResponse.Fail(CadErrorCode.InvalidRequest, xdErr!, 422, retryable: false, outcome: "not_committed");
                return false;
            }

            exportedEntities++;
            drawEntries.Add(new DrawOrderEntry
            {
                Id = hatchId,
                LayerName = targetCadLayer,
                Kind = "hatch",
                OrderIndex = obj.OrderIndex,
            });
            return true;
        }

        private static void AppendCurve2dLoop(
            AcadDb.Hatch hatch,
            HatchLoopTypes loopType,
            RhinoGeom.Curve loopCurve,
            AcadGeom.Matrix3d wcsToOcs,
            double lengthScale)
        {
            var edges = new AcadGeom.Curve2dCollection();
            var edgeTypes = new AcadGeom.IntegerCollection();
            var segments = AutoCadSlice4aHelpers.ExplodeIntoAtomicSegments(loopCurve);

            AcadGeom.Point2d ToOcs2d(RhinoGeom.Point3d p)
            {
                var pt = ScalePt(p, lengthScale).TransformBy(wcsToOcs);
                return new AcadGeom.Point2d(pt.X, pt.Y);
            }

            foreach (var seg in segments)
            {
                switch (seg)
                {
                    case RhinoGeom.LineCurve lc:
                        edges.Add(new AcadGeom.LineSegment2d(ToOcs2d(lc.PointAtStart), ToOcs2d(lc.PointAtEnd)));
                        edgeTypes.Add((int)HatchEdgeType.Line);
                        break;
                    case RhinoGeom.ArcCurve ac:
                        if (ac.IsCircle())
                        {
                            var center2d = ToOcs2d(ac.Arc.Center);
                            edges.Add(new AcadGeom.CircularArc2d(center2d, ac.Arc.Radius * lengthScale));
                        }
                        else
                        {
                            edges.Add(new AcadGeom.CircularArc2d(
                                ToOcs2d(ac.PointAtStart),
                                ToOcs2d(ac.Arc.MidPoint),
                                ToOcs2d(ac.PointAtEnd)));
                        }
                        edgeTypes.Add((int)HatchEdgeType.CircularArc);
                        break;
                    default:
                    {
                        using var nurbs = seg.ToNurbsCurve();
                        var ctrls = new AcadGeom.Point2dCollection();
                        var weights = new AcadGeom.DoubleCollection();
                        var knots = new AcadGeom.KnotCollection();
                        foreach (var cp in nurbs.Points)
                        {
                            ctrls.Add(ToOcs2d(cp.Location));
                            if (nurbs.IsRational) weights.Add(cp.Weight);
                        }

                        knots.Add(nurbs.Knots.SuperfluousKnot(true));
                        for (var i = 0; i < nurbs.Knots.Count; i++) knots.Add(nurbs.Knots[i]);
                        knots.Add(nurbs.Knots.SuperfluousKnot(false));

                        edges.Add(new AcadGeom.NurbCurve2d(nurbs.Degree, knots, ctrls, weights, nurbs.IsPeriodic));
                        edgeTypes.Add((int)HatchEdgeType.Spline);
                        break;
                    }
                }
            }

            hatch.AppendLoop(loopType, edges, edgeTypes);
        }

        private static void EraseCreatedObjects(Transaction tr, IReadOnlyList<ObjectId> ids)
        {
            foreach (var id in ids)
            {
                if (!id.IsNull && tr.GetObject(id, OpenMode.ForWrite) is Entity ent && !ent.IsErased)
                {
                    ent.Erase(true);
                }
            }
        }

        private static void ApplyDrawOrder(
            Transaction tr,
            BlockTableRecord modelSpace,
            List<DrawOrderEntry> entries,
            CadWriteDrawOrderConfig cfg)
        {
            var layerRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (cfg.LayerOrder != null)
            {
                for (var i = 0; i < cfg.LayerOrder.Count; i++)
                {
                    layerRanks[cfg.LayerOrder[i]] = i;
                }
            }

            var kindRanks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (cfg.EntityKindOrder != null)
            {
                for (var i = 0; i < cfg.EntityKindOrder.Count; i++)
                {
                    kindRanks[cfg.EntityKindOrder[i]] = i;
                }
            }

            var defaultLayerRank = cfg.LayerOrder?.Count ?? 0;
            var defaultKindRank = cfg.EntityKindOrder?.Count ?? 5;

            var ordered = entries
                .OrderBy(e => layerRanks.TryGetValue(e.LayerName, out var lr) ? lr : defaultLayerRank)
                .ThenBy(e => e.LayerName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(e => kindRanks.TryGetValue(e.Kind, out var kr) ? kr : defaultKindRank)
                .ThenBy(e => e.OrderIndex)
                .Select(e => e.Id)
                .ToList();

            using var ids = new ObjectIdCollection();
            foreach (var id in ordered) ids.Add(id);
            if (ids.Count == 0)
            {
                return;
            }

            if (tr.GetObject(modelSpace.DrawOrderTableId, OpenMode.ForWrite) is DrawOrderTable dot)
            {
                // Move exported batch ABOVE pre-existing template entities FIRST, then set relative order.
                dot.MoveToTop(ids);
                dot.SetRelativeDrawOrder(ids);
            }
        }

        private static void ConfigureEntityCommon(
            Entity ent,
            RhinoObjectSnapshot snap,
            string targetCadLayer,
            Dictionary<string, ObjectId> cadLayerIds)
        {
            if (cadLayerIds.TryGetValue(targetCadLayer, out var layerId))
            {
                ent.LayerId = layerId;
            }

            ent.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);
        }

        private static bool TryStampObjectXData(
            Database db,
            Transaction tr,
            Entity ent,
            RhinoObjectSnapshot snap,
            CadWriteXDataPolicy? policy,
            Encoding targetEncoding,
            List<string> warnings,
            out string? errorMessage,
            string? internalHatchKey = null,
            IReadOnlyList<KeyValuePair<string, string>>? extraProvenance = null,
            bool isGeneratedBoundary = false)
        {
            errorMessage = null;
            var effPolicy = policy ?? new CadWriteXDataPolicy();
            if (!effPolicy.Enabled)
            {
                return true;
            }

            var provenanceList = new List<KeyValuePair<string, string>>();
            if (effPolicy.StampProvenance && !isGeneratedBoundary)
            {
                provenanceList.Add(new KeyValuePair<string, string>("rook_rhino_id", snap.ObjectId.ToString("D")));
                provenanceList.Add(new KeyValuePair<string, string>("rook_rhino_layer", snap.RhinoLayerFullPath));
            }

            if (isGeneratedBoundary)
            {
                provenanceList.Add(new KeyValuePair<string, string>("rook_generated_boundary", "1"));
            }

            var attrsJson = ExtractRookCadAttributesJsonForExport(snap.UserStrings);
            if (!string.IsNullOrEmpty(attrsJson))
            {
                var enc = targetEncoding ?? Encoding.UTF8;
                const int maxAttrChunkBytes = 180;
                if (enc.GetByteCount(attrsJson!) <= maxAttrChunkBytes)
                {
                    provenanceList.Add(new KeyValuePair<string, string>("rook_attrs_json", attrsJson!));
                }
                else
                {
                    var chunks = ChunkStringByMaxBytes(attrsJson!, maxAttrChunkBytes, enc);
                    provenanceList.Add(new KeyValuePair<string, string>("rook_attrs_json_count", chunks.Count.ToString(CultureInfo.InvariantCulture)));
                    for (var ci = 0; ci < chunks.Count; ci++)
                    {
                        provenanceList.Add(new KeyValuePair<string, string>($"rook_attrs_json_{ci}", chunks[ci]));
                    }
                }
            }

            if (extraProvenance != null && extraProvenance.Count > 0)
            {
                provenanceList.AddRange(extraProvenance);
            }
            else if (effPolicy.StampProvenance && !isGeneratedBoundary)
            {
                TryAppendSplitGroupProvenanceFromUserStrings(snap.UserStrings, provenanceList);
            }

            var provenance = provenanceList.Count > 0 ? provenanceList : null;

            var userPairs = effPolicy.IncludeUserText && !isGeneratedBoundary
                ? AutoCadSlice4aHelpers.FilterUserXDataPairs(snap.UserStrings, internalHatchKey)
                : null;
            var failOnOversized = string.Equals(effPolicy.OnOversizedValue, "fail", StringComparison.Ordinal);

            return AutoCadMutationPublicationHelper.TryApplyXDataToEntity(
                db,
                tr,
                ent,
                effPolicy.RegAppName,
                provenance,
                userPairs,
                removeOnly: false,
                failOnOversized: failOnOversized,
                targetEncoding: targetEncoding,
                warnings: warnings,
                out errorMessage);
        }

        private static void TryAppendSplitGroupProvenanceFromUserStrings(
            IReadOnlyList<KeyValuePair<string, string>>? userStrings,
            List<KeyValuePair<string, string>> provenanceList)
        {
            if (userStrings == null || userStrings.Count == 0)
            {
                return;
            }

            string? rootSource = null;
            string? entityKey = null;
            string? splitGroup = null;
            string? rhinoOriginId = null;
            int? partIdx = null;
            int? partCnt = null;

            foreach (var kv in userStrings)
            {
                if (string.Equals(kv.Key, "rook_cad_root_source", StringComparison.OrdinalIgnoreCase))
                {
                    rootSource = kv.Value;
                }
                else if (string.Equals(kv.Key, "rook_cad_entity_key", StringComparison.OrdinalIgnoreCase))
                {
                    entityKey = kv.Value;
                }
                else if (string.Equals(kv.Key, "rook_cad_split_group", StringComparison.OrdinalIgnoreCase))
                {
                    splitGroup = kv.Value;
                }
                else if (string.Equals(kv.Key, "rook_cad_rhino_origin_id", StringComparison.OrdinalIgnoreCase))
                {
                    rhinoOriginId = kv.Value;
                }
                else if (string.Equals(kv.Key, "rook_cad_part_index", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx))
                {
                    partIdx = parsedIdx;
                }
                else if (string.Equals(kv.Key, "rook_cad_part_count", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(kv.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCnt))
                {
                    partCnt = parsedCnt;
                }
            }

            if (string.IsNullOrEmpty(rootSource) ||
                string.IsNullOrEmpty(entityKey) ||
                !partIdx.HasValue ||
                !partCnt.HasValue ||
                partCnt.Value <= 1 ||
                partIdx.Value < 0 ||
                partIdx.Value >= partCnt.Value)
            {
                return;
            }

            var lastColon = entityKey!.LastIndexOf(':');
            var occPrefix = lastColon > 0 ? entityKey.Substring(0, lastColon).ToLowerInvariant() : "host";

            string effectiveGroup;
            if (!string.IsNullOrEmpty(splitGroup) && string.Equals(occPrefix, "host", StringComparison.OrdinalIgnoreCase))
            {
                effectiveGroup = splitGroup!;
            }
            else
            {
                string seed;
                if (!string.IsNullOrEmpty(splitGroup))
                {
                    seed = $"sg:{splitGroup}|occ:{occPrefix}";
                }
                else if (!string.IsNullOrEmpty(rhinoOriginId))
                {
                    seed = $"{rootSource!.ToLowerInvariant()}|occ:{occPrefix}|origin:{rhinoOriginId!.ToLowerInvariant()}";
                }
                else
                {
                    seed = $"{rootSource!.ToLowerInvariant()}|entity:{entityKey}";
                }

                using var sha = SHA256.Create();
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                var sb = new StringBuilder(24);
                for (var i = 0; i < 12; i++)
                {
                    sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                effectiveGroup = sb.ToString();
            }

            provenanceList.Add(new KeyValuePair<string, string>("rook_split_group", effectiveGroup));
            provenanceList.Add(new KeyValuePair<string, string>("rook_part_index", partIdx.Value.ToString(CultureInfo.InvariantCulture)));
            provenanceList.Add(new KeyValuePair<string, string>("rook_part_count", partCnt.Value.ToString(CultureInfo.InvariantCulture)));
        }

        private static List<string> ChunkStringByMaxBytes(string value, int maxBytes, Encoding enc)
        {
            var chunks = new List<string>();
            var offset = 0;
            while (offset < value.Length)
            {
                var slice = AutoCadSlice4aHelpers.TruncateToUtf16ScalarBoundaryByBytes(value.Substring(offset), maxBytes, enc);
                if (string.IsNullOrEmpty(slice))
                {
                    // Guard against non-representable/single oversized scalar on strict ANSI fallback
                    slice = value.Substring(offset, char.IsHighSurrogate(value[offset]) && offset + 1 < value.Length ? 2 : 1);
                }

                chunks.Add(slice);
                offset += slice.Length;
            }

            return chunks;
        }

        private static List<CadImportAttributeEntry> ExtractRookCadAttributeEntriesForExport(IReadOnlyList<KeyValuePair<string, string>>? userStrings)
        {
            if (userStrings == null || userStrings.Count == 0)
            {
                return new List<CadImportAttributeEntry>();
            }

            foreach (var kv in userStrings)
            {
                if (string.Equals(kv.Key, "rook_cad_attrs_json", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kv.Value) &&
                    CadImportDiffHelpers.TryDeserializeAttributesJson(kv.Value, out var parsed) &&
                    parsed.Count > 0)
                {
                    return parsed;
                }
            }

            var items = new List<CadImportAttributeEntry>();
            foreach (var kv in userStrings)
            {
                if (kv.Key != null && kv.Key.StartsWith("rook_cad_attr_", StringComparison.OrdinalIgnoreCase))
                {
                    var tag = kv.Key.Substring("rook_cad_attr_".Length);
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        items.Add(new CadImportAttributeEntry
                        {
                            Tag = tag,
                            Value = kv.Value ?? string.Empty,
                            IsConstant = false,
                            IsInvisible = false,
                        });
                    }
                }
            }

            return items;
        }

        private static string? ExtractRookCadAttributesJsonForExport(IReadOnlyList<KeyValuePair<string, string>>? userStrings)
        {
            var entries = ExtractRookCadAttributeEntriesForExport(userStrings);
            return entries.Count > 0 ? CadImportDiffHelpers.SerializeAttributesJson(entries) : null;
        }

        private static bool RecordOrFailUnsupported(
            RhinoObjectSnapshot obj,
            string reason,
            CadWriteDwgRequest request,
            ref int unsupportedTotal,
            List<CadWriteUnsupportedGeometryItem> unsupportedList,
            out CadApiResponse? error)
        {
            error = null;
            unsupportedTotal++;
            var item = new CadWriteUnsupportedGeometryItem
            {
                RhinoId = obj.ObjectId.ToString("D"),
                ObjectType = obj.ObjectType,
                RhinoLayer = obj.RhinoLayerFullPath,
                Reason = reason,
            };
            if (unsupportedList.Count < request.MaxUnsupportedItems)
            {
                unsupportedList.Add(item);
            }

            if (string.Equals(request.OnUnsupportedGeometry, "fail", StringComparison.Ordinal))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.UnsupportedGeometry,
                    $"Rhino object '{obj.ObjectId:D}' ({obj.ObjectType}) failed translation ({reason}) while onUnsupportedGeometry='fail'.",
                    422,
                    details: item,
                    retryable: false,
                    outcome: "not_committed");
                return false;
            }

            return true;
        }

        private static AcadGeom.Point3d ScalePt(RhinoGeom.Point3d pt, double lengthScale) =>
            new AcadGeom.Point3d(pt.X * lengthScale, pt.Y * lengthScale, pt.Z * lengthScale);

        private static bool ShouldUseManifestLocator(
            IReadOnlyList<PlannedWriteFile> planned,
            string stageRootDir,
            string manifestPath)
        {
            var inline = BuildInlineSurvivingPaths(planned);
            var worstErrorEnvelope = new
            {
                success = false,
                data = new
                {
                    errorCode = "partial_publication",
                    message = new string('x', 256),
                    retryable = false,
                    outcome = "indeterminate",
                    operationId = new string('a', 64),
                    hostSessionId = new string('b', 64),
                    recommendedNextStep = new string('r', 512),
                    survivingPaths = inline,
                },
                diagnostic = new
                {
                    schemaVersion = 1,
                    domainId = "cad.rhino_inside_autocad",
                    recommendedNextStep = new string('d', 512),
                },
            };

            var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(worstErrorEnvelope));
            // Reserve wide headroom below 768 KiB so direct, replay, and receipt lookup envelopes ALL stay under budget.
            return bytes > (650 * 1024);
        }

        private static object BuildSingleSurvivingPathEntry(PlannedWriteFile p)
        {
            return new
            {
                index = p.Index,
                parentLayer = p.ParentLayer,
                outputPath = p.DestPath,
                state = p.PublishState,
                dest = p.ObservedDestStatus ?? AutoCadFileIdentity.ProbePathPresence(p.DestPath).Status,
                staged = p.ObservedStagedStatus ?? AutoCadFileIdentity.ProbePathPresence(p.StagedBuildPath).Status,
                stagedPath = p.StagedBuildPath,
                backup = p.ObservedBackupStatus ?? AutoCadFileIdentity.ProbePathPresence(p.TempBackupPath).Status,
                tempBackupPath = p.TempBackupPath,
                lingeringTempBackupPath = p.LingeringTempBackupPath,
            };
        }

        private static object BuildInlineSurvivingPaths(IReadOnlyList<PlannedWriteFile> planned)
        {
            return planned.Select(BuildSingleSurvivingPathEntry).ToList();
        }

        private static object BuildSurvivingPathsDescriptor(
            bool useManifestLocator,
            string manifestPath,
            string stageRootDir,
            IReadOnlyList<PlannedWriteFile> planned,
            int failedIndex,
            bool manifestStale = false)
        {
            if (useManifestLocator)
            {
                return new
                {
                    manifestPath,
                    stageRoot = stageRootDir,
                    totalPlanned = planned.Count,
                    publishedCount = planned.Count(p => string.Equals(p.PublishState, "published", StringComparison.Ordinal)),
                    failedIndex,
                    manifestStale,
                    failedFile = failedIndex >= 0 && failedIndex < planned.Count
                        ? BuildSingleSurvivingPathEntry(planned[failedIndex])
                        : null,
                };
            }

            return BuildInlineSurvivingPaths(planned);
        }

        private static CadWriteDwgResponse BuildWriteResponseSnapshot(
            string hostSessionId,
            string opId,
            string mode,
            uint rhinoDocSerial,
            string targetVersion,
            string targetUnits,
            string rhinoSourceUnits,
            int totalEntities,
            int unsupportedTotal,
            IReadOnlyList<CadWriteUnsupportedGeometryItem> unsupportedList,
            IReadOnlyList<PlannedWriteFile> plannedFiles,
            CadRecoverXrefReloadInfo xrefReload,
            IReadOnlyList<string> warnings,
            string observedUtc)
        {
            var fileResults = new List<CadWriteDwgFileResult>(plannedFiles.Count);
            foreach (var pf in plannedFiles)
            {
                if (pf.Result != null)
                {
                    fileResults.Add(new CadWriteDwgFileResult
                    {
                        ParentLayer = pf.Result.ParentLayer,
                        OutputPath = pf.Result.OutputPath,
                        BackupCreated = pf.Result.BackupCreated,
                        BackupPath = pf.Result.BackupPath,
                        LingeringTempBackupPath = pf.Result.LingeringTempBackupPath,
                        WrittenVersion = pf.Result.WrittenVersion,
                        ExportedEntityCount = pf.Result.ExportedEntityCount,
                        ExportedBlockCount = pf.Result.ExportedBlockCount,
                        EmittedBoundaryCount = pf.Result.EmittedBoundaryCount,
                        Verification = pf.Result.Verification,
                    });
                }
            }

            return new CadWriteDwgResponse
            {
                HostSessionId = hostSessionId,
                OperationId = opId,
                CommitState = "committed",
                Mode = mode,
                RhinoDocumentSerialNumber = rhinoDocSerial,
                TargetVersion = targetVersion,
                TargetUnits = targetUnits,
                RhinoSourceUnits = rhinoSourceUnits,
                TotalExportedFiles = fileResults.Count,
                FilesReturnedCount = fileResults.Count,
                FilesTruncated = false,
                TotalExportedEntities = totalEntities,
                UnsupportedCount = unsupportedTotal,
                UnsupportedReturnedCount = unsupportedList.Count,
                UnsupportedTruncated = unsupportedTotal > unsupportedList.Count,
                UnsupportedGeometry = new List<CadWriteUnsupportedGeometryItem>(unsupportedList),
                Files = fileResults,
                XrefReload = xrefReload,
                HasWarnings = warnings.Count > 0,
                Warnings = new List<string>(warnings),
                ObservedUtc = observedUtc,
            };
        }

        private static CadWriteDwgResponse BuildWriteResponseSnapshot(
            CadWriteDwgResponse src,
            CadRecoverXrefReloadInfo xrefReload,
            IReadOnlyList<string> warnings,
            string observedUtc)
        {
            var filesCopy = new List<CadWriteDwgFileResult>(src.Files.Count);
            foreach (var f in src.Files)
            {
                filesCopy.Add(new CadWriteDwgFileResult
                {
                    ParentLayer = f.ParentLayer,
                    OutputPath = f.OutputPath,
                    BackupCreated = f.BackupCreated,
                    BackupPath = f.BackupPath,
                    LingeringTempBackupPath = f.LingeringTempBackupPath,
                    WrittenVersion = f.WrittenVersion,
                    ExportedEntityCount = f.ExportedEntityCount,
                    ExportedBlockCount = f.ExportedBlockCount,
                    EmittedBoundaryCount = f.EmittedBoundaryCount,
                    Verification = f.Verification,
                });
            }

            return new CadWriteDwgResponse
            {
                HostSessionId = src.HostSessionId,
                OperationId = src.OperationId,
                CommitState = src.CommitState,
                Mode = src.Mode,
                RhinoDocumentSerialNumber = src.RhinoDocumentSerialNumber,
                TargetVersion = src.TargetVersion,
                TargetUnits = src.TargetUnits,
                RhinoSourceUnits = src.RhinoSourceUnits,
                TotalExportedFiles = src.TotalExportedFiles,
                FilesReturnedCount = src.FilesReturnedCount,
                FilesTruncated = src.FilesTruncated,
                TotalExportedEntities = src.TotalExportedEntities,
                UnsupportedCount = src.UnsupportedCount,
                UnsupportedReturnedCount = src.UnsupportedReturnedCount,
                UnsupportedTruncated = src.UnsupportedTruncated,
                UnsupportedGeometry = new List<CadWriteUnsupportedGeometryItem>(src.UnsupportedGeometry),
                Files = filesCopy,
                XrefReload = xrefReload,
                HasWarnings = warnings.Count > 0,
                Warnings = new List<string>(warnings),
                ObservedUtc = observedUtc,
            };
        }

        private static bool TryWriteManifestSnapshot(
            string manifestPath,
            string opId,
            string stageRootDir,
            IReadOnlyList<PlannedWriteFile> planned,
            int? failedIndex,
            out string? errorMessage)
        {
            return AutoCadMutationPublicationHelper.TryWriteManifest(
                manifestPath,
                new
                {
                    operationId = opId,
                    stageRoot = stageRootDir,
                    failedIndex,
                    totalPlanned = planned.Count,
                    files = BuildInlineSurvivingPaths(planned),
                },
                out errorMessage);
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

