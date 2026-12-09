using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;
using AcadDb = Autodesk.AutoCAD.DatabaseServices;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;
using AcadGeom = Autodesk.AutoCAD.Geometry;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgEditService
    {
        private static readonly TimeSpan EditTimeout = TimeSpan.FromMinutes(3);
        private const int MaxOperationsPerCall = 500;
        private const int MaxReturnedResults = 200;

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;

        public AutoCadDwgEditService(
            AutoCadApiDispatcher dispatcher,
            CadOperationReceiptStore receiptStore)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
        }

        private sealed class AssociativeHatchSnapshot
        {
            public ObjectId HatchId { get; init; }

            public string Handle { get; init; } = string.Empty;

            public List<ObjectId[]> LoopBoundaries { get; } = new List<ObjectId[]>();
        }

        private readonly struct ModifyingOpAttribution
        {
            public int OperationIndex { get; init; }

            public string Op { get; init; }

            public string Handle { get; init; }
        }

        public CadApiResponse EditDwg(CadEditDwgRequest request)
        {
            if (request == null)
            {
                return CadApiResponse.Fail(CadErrorCode.InvalidRequest, "CAD edit_dwg request cannot be null.", 400);
            }

            if (!request.VerifyAfterWrite)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD edit_dwg 'verifyAfterWrite' cannot be false (mandatory verification gate).",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(request.FilePath, out var sourcePath, out var srcPathErr, "filePath"))
            {
                return srcPathErr!;
            }

            var isInPlace = request.EffectiveInPlace;
            string destPath;
            if (isInPlace)
            {
                destPath = sourcePath;
            }
            else
            {
                if (!AutoCadFileIdentity.TryValidateLocalDwgPath(request.OutputPath, out destPath, out var outPathErr, "outputPath"))
                {
                    return outPathErr!;
                }

                if (string.Equals(sourcePath, destPath, StringComparison.OrdinalIgnoreCase) ||
                    AutoCadFileIdentity.AreSameFile(sourcePath, destPath))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.SameFileRequiresInPlace,
                        "CAD edit_dwg with inPlace=false cannot specify outputPath pointing to the same file as filePath; omit outputPath or pass inPlace=true.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                }
            }

            if (request.Operations == null || request.Operations.Count == 0)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    "CAD edit_dwg requires at least one operation in 'operations'.",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            if (request.Operations.Count > MaxOperationsPerCall)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    $"CAD edit_dwg exceeds maximum {MaxOperationsPerCall} operations per call.",
                    400,
                    retryable: false,
                    outcome: "not_started");
            }

            if (!TryPrevalidateOperations(request.Operations, out var prevalError))
            {
                return prevalError!;
            }

            var fingerprint = CadOperationReceiptStore.ComputeFingerprint("edit_dwg", new
            {
                filePath = sourcePath,
                inPlace = isInPlace,
                outputPath = isInPlace ? null : destPath,
                request.Overwrite,
                request.CreateBackup,
                request.TargetVersion,
                request.AllowLossyCodePageConversion,
                request.CreateLayerIfMissing,
                request.VerifyAfterWrite,
                request.ReloadReferencingXrefs,
                request.SkipUnloadedXrefs,
                request.MaxAuditLines,
                request.Operations,
            });

            var reservation = receiptStore.ReserveOrLookup("edit_dwg", request.OperationId, fingerprint);
            if (reservation.Status != CadOperationReceiptStore.ReservationStatus.Reserved)
            {
                return reservation.ImmediateResponse!;
            }

            var opId = reservation.OperationId;
            string? stageRootDir = null;
            var executionStarted = 0;

            try
            {
                // Freeze pre-queue file identity/mtime baselines for BOTH source and destination BEFORE dispatcher queueing.
                var sourceBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(sourcePath);
                var destBaseline = isInPlace
                    ? sourceBaseline
                    : AutoCadFileIdentity.CaptureDestinationBaseline(destPath);

                var destDir = Path.GetDirectoryName(destPath) ?? string.Empty;
                var sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
                if (string.IsNullOrEmpty(destDir) || !Directory.Exists(destDir))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.FileNotFound,
                            $"Destination directory does not exist for '{destPath}'.",
                            404,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                var prefixChars = new List<char>(16);
                foreach (var ch in opId)
                {
                    if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
                    {
                        prefixChars.Add(ch);
                        if (prefixChars.Count == 16)
                        {
                            break;
                        }
                    }
                }

                var safeOpPrefix = prefixChars.Count > 0 ? new string(prefixChars.ToArray()) : "op";
                var rand16 = Guid.NewGuid().ToString("N").Substring(0, 16);
                stageRootDir = Path.Combine(destDir, $".rook_edit_{safeOpPrefix}_{rand16}");

                try
                {
                    return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () =>
                        {
                            Interlocked.Exchange(ref executionStarted, 1);
                            return ExecuteEditOnUiThread(
                                opId,
                                request,
                                isInPlace,
                                sourcePath,
                                sourceDir,
                                destPath,
                                destDir,
                                stageRootDir,
                                sourceBaseline,
                                destBaseline);
                        },
                        EditTimeout).GetAwaiter().GetResult();
                }
                catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
                {
                    receiptStore.ReleaseNotStarted(opId);
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD edit_dwg timed out before execution started: {ex.Message}",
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
                        $"AutoCAD edit_dwg started and exceeded wait timeout: {ex.Message}",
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
                        $"AutoCAD edit_dwg exceeded wait timeout: {ex.Message}",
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
                if (executionStarted == 0)
                {
                    var notStarted = CadApiResponse.Fail(
                        CadErrorCode.EditOperationFailed,
                        $"CAD edit_dwg failed before starting: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "not_started");
                    return FailAndRecord(opId, notStarted, "not_started");
                }

                var indeterminate = CadApiResponse.Fail(
                    CadErrorCode.InternalError,
                    $"CAD edit_dwg failed with indeterminate outcome: {ex.Message}",
                    500,
                    retryable: false,
                    outcome: "indeterminate");
                return FailAndRecord(opId, indeterminate, "indeterminate");
            }
        }

        private CadApiResponse ExecuteEditOnUiThread(
            string opId,
            CadEditDwgRequest request,
            bool isInPlace,
            string sourcePath,
            string sourceDir,
            string destPath,
            string destDir,
            string stageRootDir,
            AutoCadFileIdentity.DestinationBaselineSnapshot sourceBaseline,
            AutoCadFileIdentity.DestinationBaselineSnapshot destBaseline)
        {
            receiptStore.MarkRunning(opId);
            var stageDirCreated = false;
            var preserveStageDir = false;
            var published = false;
            string? lingeringTempBackup = null;
            CadEditDwgResponse? committedResponseData = null;
            var warnings = new List<string>();
            var maxAuditLines = Math.Clamp(request.MaxAuditLines, 1, 500);

            try
            {
                // 1. Check open-editor conflicts BEFORE baseline/staging checks so open files return clean 409 dwg_open_in_editor.
                if (isInPlace)
                {
                    if (AutoCadDwgHealthService.FindOpenDocumentByPathOrIdentity(sourcePath, null, out _) != null)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DwgOpenInEditor,
                                $"Cannot edit '{sourcePath}' in-place while it is open in AutoCAD.",
                                409,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }
                }
                else if (AutoCadDwgHealthService.FindOpenDocumentByPathOrIdentity(destPath, null, out _) != null)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgOpenInEditor,
                            $"Cannot overwrite '{destPath}' while it is open in AutoCAD.",
                            409,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                // 2. Validate source existence and destination baseline.
                if (!sourceBaseline.ExistedAtPreflight)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.FileNotFound,
                            $"Source DWG '{sourcePath}' does not exist.",
                            404,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                var effectiveOverwrite = isInPlace || request.Overwrite;
                if (!AutoCadFileIdentity.EvaluateDestinationBaseline(
                    isInPlace,
                    effectiveOverwrite,
                    destBaseline,
                    destPath,
                    out var publishReplace,
                    out var expectedDestIdentity,
                    out var expectedDestMtimeUtc,
                    out var baselineErr))
                {
                    return FailAndRecord(opId, baselineErr!, baselineErr!.Outcome ?? "not_started");
                }

                // 3. Create staging directories and capture write-denying source snapshot.
                if (Directory.Exists(stageRootDir))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.InternalError,
                            $"Staging directory '{stageRootDir}' already exists; refusing to overwrite retained recovery state.",
                            500,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                Directory.CreateDirectory(stageRootDir);
                stageDirCreated = true;
                var stagedInputPath = Path.Combine(stageRootDir, "edit_input.dwg");
                var stagedOutPath = Path.Combine(stageRootDir, "edit_out.dwg");
                var verifyCopyPath = Path.Combine(stageRootDir, "verify_open.dwg");
                var verifyAdtPath = Path.Combine(stageRootDir, "verify_open.adt");

                if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                    sourcePath,
                    stagedInputPath,
                    out var sourceIdentity,
                    out var sourceHeaderBytes,
                    out var snapErr))
                {
                    return FailAndRecord(opId, snapErr!, "not_started");
                }

                // Enforce pre-queue baseline unchanged check in BOTH in-place and copy modes BEFORE DB open or handle resolution.
                if (!AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(
                    sourceBaseline,
                    sourceIdentity,
                    sourcePath,
                    out var baselineMismatchErr))
                {
                    return FailAndRecord(opId, baselineMismatchErr!, baselineMismatchErr!.Outcome ?? "not_started");
                }

                if (isInPlace)
                {
                    expectedDestIdentity = sourceIdentity;
                    expectedDestMtimeUtc = sourceIdentity.LastWriteUtc;
                }

                var sourceHeader = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(sourceHeaderBytes);
                if (!AutoCadFileIdentity.ValidateCodePageGate(sourceHeader, request.AllowLossyCodePageConversion, out var srcCpErr))
                {
                    return FailAndRecord(opId, srcCpErr!, srcCpErr!.Outcome ?? "not_started");
                }

                DwgVersion saveVersion;
                if (string.Equals(request.TargetVersion, "preserve", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(sourceHeader.RawHeaderTag) ||
                        !AutoCadFileIdentity.TryMapDwgVersionTagToEnum(sourceHeader.RawHeaderTag!, out saveVersion))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.UnsupportedDwgVersion,
                                $"Source DWG version '{sourceHeader.RawHeaderTag ?? "unknown"}' is not writable with targetVersion='preserve'. Specify an explicit writable targetVersion.",
                                422,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }
                }
                else if (!AutoCadFileIdentity.TryMapDwgVersionTagToEnum(request.TargetVersion, out saveVersion))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.UnsupportedDwgVersion,
                            $"Unsupported targetVersion '{request.TargetVersion}'.",
                            400,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                var expectedTargetTag = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion);

                // Resolve legacy code page encoding (if targeting legacy version) upfront so XDATA validation matches output encoding.
                if (!AutoCadFileIdentity.TryResolveLegacyOutputCodePage(
                    saveVersion,
                    sourceHeader,
                    out var resolvedWinCp,
                    out var expectedLegacyCpId,
                    out var legacyCpInitErr))
                {
                    return FailAndRecord(opId, legacyCpInitErr!, "not_committed");
                }

                Encoding? targetXDataEncoding = AutoCadFileIdentity.IsLegacyVersion(saveVersion)
                    ? Encoding.GetEncoding(resolvedWinCp)
                    : null;

                // 4. Open staged input DWG in isolated side Database and execute sequential operations atomically.
                string origVersionStr;
                var opResults = new List<CadEditOperationResult>(request.Operations.Count);

                using (var db = new Database(buildDefaultDrawing: false, noDocument: true))
                {
                    db.ReadDwgFile(stagedInputPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                    db.CloseInput(true);
                    origVersionStr = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(db.OriginalFileVersion);

                    if (db.NeedsRecovery)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DwgUnreadable,
                                $"Source DWG '{sourcePath}' has integrity issues (NeedsRecovery=true); run rookcad_recover_dwg before editing.",
                                422,
                                retryable: false,
                                outcome: "not_committed"),
                            "not_committed");
                    }

                    using (new AutoCadMutationPublicationHelper.WorkingDatabaseScope(db))
                    {
                        using (var tr = db.TransactionManager.StartTransaction())
                        {
                            // Pre-capture associative Hatch baseline across ALL layout BTRs BEFORE operation 0.
                            if (!TryCaptureAssociativeHatchBaseline(
                                db,
                                tr,
                                out var hatchSnapshots,
                                out var boundaryToHatches,
                                out var hatchBaselineErr))
                            {
                                tr.Abort();
                                return FailAndRecord(opId, hatchBaselineErr!, "not_committed");
                            }

                            var firstModifyingOpByHatch = new Dictionary<ObjectId, ModifyingOpAttribution>();
                            var erasedHatchIds = new HashSet<ObjectId>();
                            var erasedBoundaryIds = new HashSet<(ObjectId BoundaryId, ModifyingOpAttribution Attribution)>();

                            for (var i = 0; i < request.Operations.Count; i++)
                            {
                                var op = request.Operations[i];
                                bool opOk;
                                CadApiResponse? opErr;
                                CadEditOperationResult? opResult;
                                try
                                {
                                    opOk = TryExecuteSingleOperation(
                                        db,
                                        tr,
                                        i,
                                        op,
                                        request.CreateLayerIfMissing,
                                        targetXDataEncoding,
                                        warnings,
                                        boundaryToHatches,
                                        firstModifyingOpByHatch,
                                        erasedHatchIds,
                                        erasedBoundaryIds,
                                        out opResult,
                                        out opErr);
                                }
                                catch (AcadException ex)
                                {
                                    opOk = false;
                                    opResult = null;
                                    opErr = BuildOpFailure(
                                        CadErrorCode.EditOperationFailed,
                                        422,
                                        i,
                                        op?.Op ?? string.Empty,
                                        op?.Handle ?? string.Empty,
                                        "autocad_exception",
                                        $"Operation {i} ({op?.Op}): AutoCAD rejected operation on '{op?.Handle}': {ex.Message}");
                                }

                                if (!opOk)
                                {
                                    tr.Abort();
                                    return FailAndRecord(opId, opErr!, "not_committed");
                                }

                                opResults.Add(opResult!);
                            }

                            // Revalidate surviving associative hatches before commit!
                            if (!TryValidateAssociativeHatchesPostEdits(
                                db,
                                tr,
                                hatchSnapshots,
                                firstModifyingOpByHatch,
                                erasedHatchIds,
                                erasedBoundaryIds,
                                out var hatchErr))
                            {
                                tr.Abort();
                                return FailAndRecord(opId, hatchErr!, "not_committed");
                            }

                            // Validate legacy DB strings across ALL persistable symbol tables & text before SaveAs.
                            if (!AutoCadMutationPublicationHelper.ValidateDatabaseStringsForLegacyOutput(
                                db,
                                saveVersion,
                                sourceHeader,
                                request.AllowLossyCodePageConversion,
                                warnings,
                                out _,
                                out expectedLegacyCpId,
                                out var dbCpErr))
                            {
                                tr.Abort();
                                return FailAndRecord(opId, dbCpErr!, "not_committed");
                            }

                            // Validate and rebase relative XREFs if destination directory changed (and ensure no XREF self-targets destPath).
                            if (!AutoCadMutationPublicationHelper.TryValidateAndRebaseXrefs(
                                db,
                                sourceDir,
                                destDir,
                                new[] { destPath },
                                out var xrefErr))
                            {
                                tr.Abort();
                                return FailAndRecord(opId, xrefErr!, xrefErr!.Outcome ?? "not_committed");
                            }

                            tr.Commit();
                        }

                        db.SaveAs(stagedOutPath, saveVersion);
                    }
                }

                // 5. Mandatory isolated verification gate on staged output BEFORE publication.
                if (!AutoCadMutationPublicationHelper.TryRunMandatoryVerificationGate(
                    stagedOutPath,
                    verifyCopyPath,
                    verifyAdtPath,
                    saveVersion,
                    expectedLegacyCpId,
                    maxAuditLines,
                    out var verificationInfo,
                    out var verifyErr))
                {
                    return FailAndRecord(opId, verifyErr!, "not_committed");
                }

                // 6. Atomic publication.
                if (!AutoCadFileIdentity.TryValidateLocalDwgPath(destPath, out _, out var pointPathErr, "outputPath"))
                {
                    return FailAndRecord(opId, pointPathErr!, "not_committed");
                }

                var backupCreated = false;
                string? backupPath = null;

                string? tempBackupToDelete = null;
                if (!publishReplace)
                {
                    if (!AutoCadFileIdentity.TryPublishCreateNew(stagedOutPath, destPath, out var pubError))
                    {
                        if (pubError!.ErrorCode == CadErrorCode.PartialPublication)
                        {
                            preserveStageDir = true;
                        }

                        return FailAndRecord(opId, pubError, pubError.Outcome ?? "not_committed");
                    }
                }
                else
                {
                    var destStem = Path.GetFileNameWithoutExtension(destPath);
                    var ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    var uid8 = Guid.NewGuid().ToString("N").Substring(0, 8);
                    var replaceBackupCandidate = request.CreateBackup
                        ? Path.Combine(destDir, $"{destStem}.rook_bak_{ts}_{uid8}.dwg")
                        : Path.Combine(destDir, $".{destStem}.rook_tmp_bak_{uid8}.dwg");

                    if (!AutoCadFileIdentity.TryPublishReplaceExisting(
                        stagedOutPath,
                        destPath,
                        replaceBackupCandidate,
                        keepBackup: true, // Always retain displaced backup until committed receipt is recorded!
                        expectedDestIdentity,
                        expectedDestMtimeUtc,
                        out _,
                        out var replaceWarn,
                        out var pubError))
                    {
                        if (pubError!.ErrorCode == CadErrorCode.PartialPublication)
                        {
                            preserveStageDir = true;
                        }

                        return FailAndRecord(opId, pubError, pubError.Outcome ?? "indeterminate");
                    }

                    if (!string.IsNullOrEmpty(replaceWarn))
                    {
                        warnings.Add(replaceWarn!);
                    }

                    if (request.CreateBackup)
                    {
                        backupCreated = true;
                        backupPath = replaceBackupCandidate;
                    }
                    else
                    {
                        tempBackupToDelete = replaceBackupCandidate;
                    }
                }

                // Destination swap succeeded! Freeze immutable committed snapshot & receipt BEFORE temp backup cleanup or xref reload.
                published = true;
                var truncated = opResults.Count > MaxReturnedResults;
                var returnedResults = truncated
                    ? opResults.GetRange(0, MaxReturnedResults)
                    : opResults;

                committedResponseData = new CadEditDwgResponse
                {
                    HostSessionId = receiptStore.HostSessionId,
                    OperationId = opId,
                    CommitState = "committed",
                    Mode = isInPlace ? "in_place" : "copy",
                    FilePath = sourcePath,
                    OutputPath = destPath,
                    BackupCreated = backupCreated,
                    BackupPath = backupCreated ? backupPath : null,
                    LingeringTempBackupPath = null,
                    SourceOriginalFileVersion = string.IsNullOrEmpty(origVersionStr) ? (sourceHeader.RawHeaderTag ?? string.Empty) : origVersionStr,
                    WrittenVersion = expectedTargetTag,
                    AppliedCount = opResults.Count,
                    ReturnedCount = returnedResults.Count,
                    Truncated = truncated,
                    Results = new List<CadEditOperationResult>(returnedResults),
                    Verification = verificationInfo,
                    XrefReload = new CadRecoverXrefReloadInfo { Requested = request.ReloadReferencingXrefs },
                    HasWarnings = warnings.Count > 0,
                    Warnings = new List<string>(warnings),
                    ObservedUtc = DateTime.UtcNow.ToString("O"),
                };
                receiptStore.CompleteSuccess(
                    opId,
                    CadApiResponse.Ok(CloneEditResponse(
                        committedResponseData,
                        lingeringTempBackup: null,
                        committedResponseData.XrefReload,
                        warnings,
                        committedResponseData.ObservedUtc)),
                    $"Applied {opResults.Count} edit(s) to '{destPath}'.");

                // Deferred temporary backup cleanup AFTER committed receipt exists.
                if (!string.IsNullOrEmpty(tempBackupToDelete) && File.Exists(tempBackupToDelete))
                {
                    try
                    {
                        File.Delete(tempBackupToDelete);
                    }
                    catch (Exception cleanupEx)
                    {
                        lingeringTempBackup = tempBackupToDelete;
                        warnings.Add($"Edit succeeded, but cleanup of temporary swap backup '{tempBackupToDelete}' failed: {cleanupEx.Message}");
                    }
                }

                // 7. Post-publish XREF reload (best-effort; never turns a committed edit into failure).
                CadRecoverXrefReloadInfo xrefReload;
                if (request.ReloadReferencingXrefs)
                {
                    try
                    {
                        xrefReload = AutoCadXrefReloadHelper.TryReloadReferencingXrefs(destPath, request.SkipUnloadedXrefs, warnings);
                    }
                    catch (Exception reloadEx)
                    {
                        warnings.Add($"Post-edit xref reload raised an unexpected error: {reloadEx.Message}");
                        xrefReload = new CadRecoverXrefReloadInfo { Requested = true, FailedCount = 1 };
                    }
                }
                else
                {
                    xrefReload = new CadRecoverXrefReloadInfo { Requested = false };
                }

                var finalSnapshot = CloneEditResponse(
                    committedResponseData,
                    lingeringTempBackup,
                    xrefReload,
                    warnings,
                    DateTime.UtcNow.ToString("O"));
                var okResponse = CadApiResponse.Ok(finalSnapshot);
                receiptStore.CompleteSuccess(opId, okResponse, $"Applied {opResults.Count} edit(s) to '{destPath}'.");
                return okResponse;
            }
            catch (Exception ex)
            {
                if (published && committedResponseData != null)
                {
                    var updatedWarnings = new List<string>(warnings)
                    {
                        $"Post-publication processing raised a non-fatal warning: {ex.Message}",
                    };
                    var warnSnapshot = CloneEditResponse(
                        committedResponseData,
                        lingeringTempBackup,
                        committedResponseData.XrefReload,
                        updatedWarnings,
                        DateTime.UtcNow.ToString("O"));
                    var okWithWarning = CadApiResponse.Ok(warnSnapshot);
                    receiptStore.CompleteSuccess(opId, okWithWarning, $"Applied {warnSnapshot.AppliedCount} edit(s) to '{destPath}' with post-publication warning.");
                    return okWithWarning;
                }

                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.EditOperationFailed,
                        $"CAD edit_dwg failed cleanly before publication: {ex.Message}",
                        422,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
            finally
            {
                if (stageDirCreated && !preserveStageDir && !string.IsNullOrEmpty(stageRootDir))
                {
                    AutoCadDwgHealthService.TryDeleteDirectoryQuietly(stageRootDir);
                }
            }
        }

        private static bool TryPrevalidateOperations(
            IReadOnlyList<CadEditOperation> operations,
            out CadApiResponse? error)
        {
            error = null;
            for (var i = 0; i < operations.Count; i++)
            {
                var op = operations[i];
                if (op == null || string.IsNullOrWhiteSpace(op.Op))
                {
                    error = BuildOpInvalidRequest(i, string.Empty, string.Empty, "Each edit operation must specify a non-empty 'op'.");
                    return false;
                }

                if (!AutoCadDocumentResolver.TryParseHexHandle(op.Handle, out _))
                {
                    error = BuildOpInvalidRequest(i, op.Op, op.Handle ?? string.Empty, "Each edit operation requires a valid hexadecimal entity 'handle'.");
                    return false;
                }

                switch (op.Op.Trim().ToLowerInvariant())
                {
                    case "set_layer":
                        if (string.IsNullOrWhiteSpace(op.Layer))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_layer requires a non-empty 'layer' name.");
                            return false;
                        }
                        break;

                    case "set_text":
                        if (op.Text == null)
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_text requires a non-null 'text' string.");
                            return false;
                        }
                        if (op.Height.HasValue && (!double.IsFinite(op.Height.Value) || op.Height.Value <= 0.0))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_text 'height' must be a finite number > 0.");
                            return false;
                        }
                        break;

                    case "set_xdata":
                        if (string.IsNullOrWhiteSpace(op.RegAppName))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_xdata requires a non-empty 'regAppName'.");
                            return false;
                        }
                        if (op.Remove && op.Values != null)
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_xdata 'values' is forbidden when remove=true.");
                            return false;
                        }
                        if (!op.Remove && (op.Values == null || op.Values.Count == 0))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_xdata requires non-empty 'values' unless remove=true.");
                            return false;
                        }
                        break;

                    case "move_vertex":
                        if (!op.VertexIndex.HasValue || op.VertexIndex.Value < 0)
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "move_vertex requires a non-negative integer 'vertexIndex'.");
                            return false;
                        }
                        if ((op.Position == null) == (op.Delta == null))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "move_vertex requires strictly one of 'position' or 'delta'.");
                            return false;
                        }
                        if (op.Position != null && !AreAllFiniteNumbers(op.Position, 2, 3))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "move_vertex 'position' must contain 2 or 3 finite numbers.");
                            return false;
                        }
                        if (op.Delta != null && !AreAllFiniteNumbers(op.Delta, 2, 3))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "move_vertex 'delta' must contain 2 or 3 finite numbers.");
                            return false;
                        }
                        break;

                    case "set_attribute":
                        if (string.IsNullOrWhiteSpace(op.Tag) || op.Value == null)
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "set_attribute requires non-empty 'tag' and non-null 'value'.");
                            return false;
                        }
                        break;

                    case "transform":
                        if (op.Translation == null && !op.RotationDeg.HasValue && !op.Scale.HasValue)
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform requires at least one of 'translation', 'rotationDeg', or 'scale'.");
                            return false;
                        }
                        if (op.Translation != null && !AreAllFiniteNumbers(op.Translation, 3, 3))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform 'translation' must contain 3 finite numbers.");
                            return false;
                        }
                        if (op.RotationDeg.HasValue && !double.IsFinite(op.RotationDeg.Value))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform 'rotationDeg' must be finite.");
                            return false;
                        }
                        if (op.RotationOrigin != null && !AreAllFiniteNumbers(op.RotationOrigin, 3, 3))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform 'rotationOrigin' must contain 3 finite numbers.");
                            return false;
                        }
                        if (op.Scale.HasValue && (!double.IsFinite(op.Scale.Value) || op.Scale.Value <= 0.0))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform 'scale' must be finite and > 0.");
                            return false;
                        }
                        if (op.ScaleOrigin != null && !AreAllFiniteNumbers(op.ScaleOrigin, 3, 3))
                        {
                            error = BuildOpInvalidRequest(i, op.Op, op.Handle, "transform 'scaleOrigin' must contain 3 finite numbers.");
                            return false;
                        }
                        break;

                    case "erase":
                        break;

                    default:
                        error = BuildOpInvalidRequest(i, op.Op, op.Handle, $"Unsupported edit operation '{op.Op}'.");
                        return false;
                }
            }

            return true;
        }

        private static bool AreAllFiniteNumbers(double[]? values, int minLen, int maxLen)
        {
            if (values == null || values.Length < minLen || values.Length > maxLen)
            {
                return false;
            }

            foreach (var v in values)
            {
                if (!double.IsFinite(v))
                {
                    return false;
                }
            }

            return true;
        }

        private static CadEditDwgResponse CloneEditResponse(
            CadEditDwgResponse src,
            string? lingeringTempBackup,
            CadRecoverXrefReloadInfo xrefReload,
            IReadOnlyList<string> warnings,
            string observedUtc)
        {
            return new CadEditDwgResponse
            {
                HostSessionId = src.HostSessionId,
                OperationId = src.OperationId,
                CommitState = src.CommitState,
                Mode = src.Mode,
                FilePath = src.FilePath,
                OutputPath = src.OutputPath,
                BackupCreated = src.BackupCreated,
                BackupPath = src.BackupPath,
                LingeringTempBackupPath = lingeringTempBackup,
                SourceOriginalFileVersion = src.SourceOriginalFileVersion,
                WrittenVersion = src.WrittenVersion,
                AppliedCount = src.AppliedCount,
                ReturnedCount = src.ReturnedCount,
                Truncated = src.Truncated,
                Results = src.Results != null ? new List<CadEditOperationResult>(src.Results) : new List<CadEditOperationResult>(),
                Verification = src.Verification,
                XrefReload = xrefReload,
                HasWarnings = warnings.Count > 0,
                Warnings = new List<string>(warnings),
                ObservedUtc = observedUtc,
            };
        }

        private static bool TryCaptureAssociativeHatchBaseline(
            Database db,
            Transaction tr,
            out List<AssociativeHatchSnapshot> hatchSnapshots,
            out Dictionary<ObjectId, List<ObjectId>> boundaryToHatches,
            out CadApiResponse? error)
        {
            hatchSnapshots = new List<AssociativeHatchSnapshot>();
            boundaryToHatches = new Dictionary<ObjectId, List<ObjectId>>();
            error = null;

            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable bt)
            {
                return true;
            }

            foreach (ObjectId btrId in bt)
            {
                if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr || !btr.IsLayout)
                {
                    continue;
                }

                foreach (ObjectId entId in btr)
                {
                    if (entId.IsNull || entId.IsErased)
                    {
                        continue;
                    }

                    if (tr.GetObject(entId, OpenMode.ForRead) is not AcadDb.Hatch hatch || !hatch.Associative)
                    {
                        continue;
                    }

                    var snap = new AssociativeHatchSnapshot
                    {
                        HatchId = entId,
                        Handle = AutoCadDocumentResolver.FormatHandle(hatch.Handle),
                    };

                    for (var loopIdx = 0; loopIdx < hatch.NumberOfLoops; loopIdx++)
                    {
                        ObjectIdCollection? assocIds;
                        try
                        {
                            assocIds = hatch.GetAssociatedObjectIdsAt(loopIdx);
                        }
                        catch (Exception ex)
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.EditOperationFailed,
                                $"Failed to read associative boundary bindings on existing Hatch '{snap.Handle}' loop {loopIdx}: {ex.Message}",
                                422,
                                retryable: false,
                                outcome: "not_committed");
                            return false;
                        }

                        if (assocIds == null || assocIds.Count == 0)
                        {
                            snap.LoopBoundaries.Add(Array.Empty<ObjectId>());
                            continue;
                        }

                        var loopArr = new ObjectId[assocIds.Count];
                        for (var k = 0; k < assocIds.Count; k++)
                        {
                            var bId = assocIds[k];
                            loopArr[k] = bId;
                            if (!bId.IsNull)
                            {
                                if (!boundaryToHatches.TryGetValue(bId, out var hatchList))
                                {
                                    hatchList = new List<ObjectId>();
                                    boundaryToHatches[bId] = hatchList;
                                }

                                if (!hatchList.Contains(entId))
                                {
                                    hatchList.Add(entId);
                                }
                            }
                        }

                        snap.LoopBoundaries.Add(loopArr);
                    }

                    hatchSnapshots.Add(snap);
                }
            }

            return true;
        }

        private static bool TryExecuteSingleOperation(
            Database db,
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            bool requestCreateLayerIfMissing,
            Encoding? targetXDataEncoding,
            List<string> warnings,
            Dictionary<ObjectId, List<ObjectId>> boundaryToHatches,
            Dictionary<ObjectId, ModifyingOpAttribution> firstModifyingOpByHatch,
            HashSet<ObjectId> erasedHatchIds,
            HashSet<(ObjectId BoundaryId, ModifyingOpAttribution Attribution)> erasedBoundaryIds,
            out CadEditOperationResult? result,
            out CadApiResponse? error)
        {
            result = null;
            error = null;

            var normalizedOp = op.Op.Trim().ToLowerInvariant();
            if (!AutoCadDocumentResolver.TryResolveHostEntityId(db, op.Handle, out var targetId))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    normalizedOp,
                    op.Handle,
                    "handle_not_found",
                    $"Operation {opIndex} ({normalizedOp}): handle '{op.Handle}' does not exist or is erased.");
                return false;
            }

            var targetObj = tr.GetObject(targetId, OpenMode.ForRead);
            if (targetObj is not Entity ent)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    normalizedOp,
                    op.Handle,
                    "handle_not_entity",
                    $"Operation {opIndex} ({normalizedOp}): handle '{op.Handle}' is not a database Entity (SymbolTable/SymbolTableRecord/DBDictionary targets are rejected).");
                return false;
            }

            var resolvedHandle = AutoCadDocumentResolver.FormatHandle(ent.Handle);

            // Enforce editable-handle ownership rules: layout Entity or layout-BlockReference AttributeReference (for set_text only).
            var isAttributeRef = ent is AttributeReference;
            BlockReference? ownerBlockRefForAttr = null;

            if (isAttributeRef)
            {
                if (!string.Equals(normalizedOp, "set_text", StringComparison.Ordinal))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        normalizedOp,
                        resolvedHandle,
                        "attribute_only_supports_set_text",
                        $"Operation {opIndex} ({normalizedOp}): AttributeReference '{resolvedHandle}' only supports 'set_text' (or target owner BlockReference with 'set_attribute').");
                    return false;
                }

                if (ent.OwnerId.IsNull ||
                    ent.OwnerId.IsErased ||
                    tr.GetObject(ent.OwnerId, OpenMode.ForRead) is not BlockReference ownerBref)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        normalizedOp,
                        resolvedHandle,
                        "handle_not_layout_entity",
                        $"Operation {opIndex} ({normalizedOp}): AttributeReference '{resolvedHandle}' has no non-erased BlockReference owner.");
                    return false;
                }

                ownerBlockRefForAttr = ownerBref;
                if (!IsOwnedByLayoutBtr(tr, ownerBref, out var xrefReasonAttr))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        normalizedOp,
                        resolvedHandle,
                        xrefReasonAttr ?? "handle_not_layout_entity",
                        $"Operation {opIndex} ({normalizedOp}): owning BlockReference of AttributeReference '{resolvedHandle}' is not on a layout space.");
                    return false;
                }
            }
            else
            {
                if (ent is Vertex2d || ent is PolylineVertex3d)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        normalizedOp,
                        resolvedHandle,
                        "subentity_not_directly_editable",
                        $"Operation {opIndex} ({normalizedOp}): polyline sub-entity '{resolvedHandle}' cannot be targeted directly; target the owning Polyline2d/Polyline3d with move_vertex.");
                    return false;
                }

                string? layoutErrCode = null;
                if (!IsOwnedByLayoutBtr(tr, ent, out layoutErrCode))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        normalizedOp,
                        resolvedHandle,
                        layoutErrCode ?? "handle_not_layout_entity",
                        $"Operation {opIndex} ({normalizedOp}): entity '{resolvedHandle}' is not a non-erased layout-space entity.");
                    return false;
                }
            }

            // Locked source layer check (plus owner BlockReference layer check for AttributeReference).
            if (IsLayerLocked(tr, ent.LayerId))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    normalizedOp,
                    resolvedHandle,
                    "layer_locked",
                    $"Operation {opIndex} ({normalizedOp}): entity '{resolvedHandle}' resides on locked layer '{ent.Layer}'.");
                return false;
            }

            if (ownerBlockRefForAttr != null && IsLayerLocked(tr, ownerBlockRefForAttr.LayerId))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    normalizedOp,
                    resolvedHandle,
                    "layer_locked",
                    $"Operation {opIndex} ({normalizedOp}): owning BlockReference '{AutoCadDocumentResolver.FormatHandle(ownerBlockRefForAttr.Handle)}' resides on locked layer '{ownerBlockRefForAttr.Layer}'.");
                return false;
            }

            string detailSummary;
            var touchesGeometry = false;
            var isErasing = false;

            switch (normalizedOp)
            {
                case "set_layer":
                    if (!TryApplySetLayer(db, tr, opIndex, op, resolvedHandle, ent, requestCreateLayerIfMissing, out detailSummary, out error))
                    {
                        return false;
                    }
                    break;

                case "set_text":
                    if (!TryApplySetText(db, tr, opIndex, op, resolvedHandle, ent, warnings, out detailSummary, out error))
                    {
                        return false;
                    }
                    break;

                case "set_xdata":
                    if (!TryApplySetXData(db, tr, opIndex, op, resolvedHandle, ent, targetXDataEncoding, warnings, out detailSummary, out error))
                    {
                        return false;
                    }
                    break;

                case "move_vertex":
                    if (!TryApplyMoveVertex(tr, opIndex, op, resolvedHandle, ent, out detailSummary, out error))
                    {
                        return false;
                    }
                    touchesGeometry = true;
                    break;

                case "set_attribute":
                    if (!TryApplySetAttribute(db, tr, opIndex, op, resolvedHandle, ent, warnings, out detailSummary, out error))
                    {
                        return false;
                    }
                    break;

                case "transform":
                    if (!TryApplyTransform(tr, opIndex, op, resolvedHandle, ent, out detailSummary, out error))
                    {
                        return false;
                    }
                    touchesGeometry = true;
                    break;

                case "erase":
                    if (AutoCadMutationPublicationHelper.IsPaperSpaceOverallViewport(tr, ent))
                    {
                        error = BuildOpFailure(
                            CadErrorCode.EditOperationFailed,
                            422,
                            opIndex,
                            normalizedOp,
                            resolvedHandle,
                            "paperspace_viewport_protected",
                            $"Operation {opIndex} (erase): PaperSpace overall viewport cannot be erased.");
                        return false;
                    }

                    ent.UpgradeOpen();
                    ent.Erase(true);
                    isErasing = true;
                    detailSummary = $"Erased entity '{resolvedHandle}'.";
                    break;

                default:
                    error = BuildOpInvalidRequest(opIndex, normalizedOp, resolvedHandle, $"Unsupported operation '{normalizedOp}'.");
                    return false;
            }

            // Track associative hatch boundary attributions!
            var attrRecord = new ModifyingOpAttribution
            {
                OperationIndex = opIndex,
                Op = normalizedOp,
                Handle = resolvedHandle,
            };

            if (ent is AcadDb.Hatch)
            {
                if (isErasing)
                {
                    erasedHatchIds.Add(targetId);
                }
                else if (touchesGeometry && !firstModifyingOpByHatch.ContainsKey(targetId))
                {
                    firstModifyingOpByHatch[targetId] = attrRecord;
                }
            }

            if (boundaryToHatches.TryGetValue(targetId, out var affectedHatches))
            {
                if (isErasing)
                {
                    erasedBoundaryIds.Add((targetId, attrRecord));
                }

                if (touchesGeometry || isErasing)
                {
                    foreach (var hatchId in affectedHatches)
                    {
                        if (!firstModifyingOpByHatch.ContainsKey(hatchId))
                        {
                            firstModifyingOpByHatch[hatchId] = attrRecord;
                        }
                    }
                }
            }

            result = new CadEditOperationResult
            {
                OperationIndex = opIndex,
                Op = normalizedOp,
                Handle = resolvedHandle,
                Applied = true,
                Detail = detailSummary,
            };
            return true;
        }

        private static bool IsOwnedByLayoutBtr(Transaction tr, Entity ent, out string? failureCode)
        {
            failureCode = null;
            if (ent.OwnerId.IsNull || ent.OwnerId.IsErased)
            {
                failureCode = "handle_no_owner";
                return false;
            }

            if (tr.GetObject(ent.OwnerId, OpenMode.ForRead) is not BlockTableRecord btr)
            {
                failureCode = "handle_not_layout_entity";
                return false;
            }

            if (btr.IsFromExternalReference || btr.IsFromOverlayReference || btr.IsDependent)
            {
                failureCode = "xref_dependent_immutable";
                return false;
            }

            if (!btr.IsLayout)
            {
                failureCode = "block_definition_immutable";
                return false;
            }

            return true;
        }

        private static bool IsLayerLocked(Transaction tr, ObjectId layerId)
        {
            if (layerId.IsNull)
            {
                return false;
            }

            return tr.GetObject(layerId, OpenMode.ForRead) is LayerTableRecord ltr && ltr.IsLocked;
        }

        private static bool TryApplySetLayer(
            Database db,
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            bool requestCreateLayerIfMissing,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            var layerName = op.Layer!.Trim();
            if (tr.GetObject(db.LayerTableId, OpenMode.ForRead) is not LayerTable lt)
            {
                error = BuildOpFailure(CadErrorCode.EditOperationFailed, 422, opIndex, "set_layer", resolvedHandle, "layer_table_unavailable", "LayerTable unavailable.");
                return false;
            }

            ObjectId targetLayerId;
            if (lt.Has(layerName))
            {
                targetLayerId = lt[layerName];
                if (tr.GetObject(targetLayerId, OpenMode.ForRead) is LayerTableRecord ltr)
                {
                    if (ltr.IsDependent)
                    {
                        error = BuildOpFailure(
                            CadErrorCode.EditOperationFailed,
                            422,
                            opIndex,
                            "set_layer",
                            resolvedHandle,
                            "target_layer_xref_dependent",
                            $"Operation {opIndex} (set_layer): target layer '{layerName}' is xref-dependent and cannot be assigned.");
                        return false;
                    }

                    if (ltr.IsLocked)
                    {
                        error = BuildOpFailure(
                            CadErrorCode.EditOperationFailed,
                            422,
                            opIndex,
                            "set_layer",
                            resolvedHandle,
                            "layer_locked",
                            $"Operation {opIndex} (set_layer): target layer '{layerName}' is locked.");
                        return false;
                    }
                }
            }
            else
            {
                var allowCreate = op.CreateLayerIfMissing ?? requestCreateLayerIfMissing;
                if (!allowCreate)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_layer",
                        resolvedHandle,
                        "layer_not_found",
                        $"Operation {opIndex} (set_layer): layer '{layerName}' not found and createLayerIfMissing=false.");
                    return false;
                }

                try
                {
                    SymbolUtilityServices.ValidateSymbolName(layerName, false);
                }
                catch (AcadException ex)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_layer",
                        resolvedHandle,
                        "invalid_layer_name",
                        $"Operation {opIndex} (set_layer): invalid layer name '{layerName}': {ex.Message}");
                    return false;
                }

                lt.UpgradeOpen();
                var newLayer = new LayerTableRecord
                {
                    Name = layerName,
                    IsLocked = false,
                };
                targetLayerId = lt.Add(newLayer);
                tr.AddNewlyCreatedDBObject(newLayer, true);
            }

            ent.UpgradeOpen();
            ent.LayerId = targetLayerId;
            detailSummary = $"Moved '{resolvedHandle}' to layer '{layerName}'.";
            return true;
        }

        private static bool TryApplySetText(
            Database db,
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            List<string> warnings,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            ObjectId? targetStyleId = null;
            if (!string.IsNullOrWhiteSpace(op.TextStyle))
            {
                var styleName = op.TextStyle!.Trim();
                if (tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) is not TextStyleTable tst || !tst.Has(styleName))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_text",
                        resolvedHandle,
                        "text_style_not_found",
                        $"Operation {opIndex} (set_text): TextStyle '{styleName}' does not exist in drawing.");
                    return false;
                }

                var styleId = tst[styleName];
                if (tr.GetObject(styleId, OpenMode.ForRead) is TextStyleTableRecord tsr && tsr.IsDependent)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_text",
                        resolvedHandle,
                        "text_style_xref_dependent",
                        $"Operation {opIndex} (set_text): TextStyle '{styleName}' is xref-dependent.");
                    return false;
                }

                targetStyleId = styleId;
            }

            if (ent is AttributeReference attrRef)
            {
                if (attrRef.IsMTextAttribute)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_text",
                        resolvedHandle,
                        "multiline_attribute_unsupported",
                        $"Operation {opIndex} (set_text): multiline MText AttributeReference '{resolvedHandle}' (Tag='{attrRef.Tag}') is not supported.");
                    return false;
                }

                if (attrRef.IsConstant)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "set_text",
                        resolvedHandle,
                        "constant_attribute_immutable",
                        $"Operation {opIndex} (set_text): AttributeReference '{resolvedHandle}' (Tag='{attrRef.Tag}') is constant and cannot be modified.");
                    return false;
                }

                ApplySingleLineAttributeTextUpdate(db, attrRef, op.Text!, targetStyleId, op.Height, warnings, resolvedHandle);
                detailSummary = $"Updated AttributeReference '{resolvedHandle}' (Tag='{attrRef.Tag}').";
                return true;
            }

            if (ent is DBText dbText)
            {
                if (AutoCadSlice4aHelpers.ContainsAutoCadPercentControlSequence(op.Text))
                {
                    warnings.Add($"DBText '{resolvedHandle}' received text containing '%%' AutoCAD control sequence.");
                }

                dbText.UpgradeOpen();
                dbText.TextString = op.Text!;
                if (targetStyleId.HasValue)
                {
                    dbText.TextStyleId = targetStyleId.Value;
                }

                if (op.Height.HasValue)
                {
                    dbText.Height = op.Height.Value;
                }

                if (dbText.Justify != AttachmentPoint.BaseLeft)
                {
                    dbText.AdjustAlignment(db);
                }

                detailSummary = $"Updated DBText '{resolvedHandle}'.";
                return true;
            }

            if (ent is MText mtext)
            {
                mtext.UpgradeOpen();
                mtext.Contents = AutoCadSlice4aHelpers.EncodeLiteralMTextContents(op.Text);
                if (targetStyleId.HasValue)
                {
                    mtext.TextStyleId = targetStyleId.Value;
                }

                if (op.Height.HasValue)
                {
                    mtext.TextHeight = op.Height.Value;
                }

                detailSummary = $"Updated MText '{resolvedHandle}'.";
                return true;
            }

            error = BuildOpFailure(
                CadErrorCode.EditOperationFailed,
                422,
                opIndex,
                "set_text",
                resolvedHandle,
                "unsupported_entity_for_set_text",
                $"Operation {opIndex} (set_text): entity '{resolvedHandle}' of type '{ent.GetType().Name}' does not support set_text.");
            return false;
        }

        private static void ApplySingleLineAttributeTextUpdate(
            Database db,
            AttributeReference attrRef,
            string plainText,
            ObjectId? targetStyleId,
            double? height,
            List<string> warnings,
            string handleForWarning)
        {
            if (AutoCadSlice4aHelpers.ContainsAutoCadPercentControlSequence(plainText))
            {
                warnings.Add($"Attribute '{handleForWarning}' (Tag='{attrRef.Tag}') received text containing '%%' AutoCAD control sequence.");
            }

            attrRef.UpgradeOpen();
            attrRef.TextString = plainText;

            if (targetStyleId.HasValue)
            {
                attrRef.TextStyleId = targetStyleId.Value;
            }

            if (height.HasValue)
            {
                attrRef.Height = height.Value;
            }

            attrRef.AdjustAlignment(db);
        }

        private static bool TryApplySetXData(
            Database db,
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            Encoding? targetXDataEncoding,
            List<string> warnings,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            var regAppName = op.RegAppName!.Trim();
            try
            {
                SymbolUtilityServices.ValidateSymbolName(regAppName, false);
            }
            catch (AcadException ex)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_xdata",
                    resolvedHandle,
                    "invalid_regapp_name",
                    $"Operation {opIndex} (set_xdata): invalid regAppName '{regAppName}': {ex.Message}");
                return false;
            }

            var pairs = new List<KeyValuePair<string, string>>();
            if (!op.Remove && op.Values != null)
            {
                foreach (var kv in op.Values)
                {
                    pairs.Add(kv);
                }
            }

            ent.UpgradeOpen();
            if (!AutoCadMutationPublicationHelper.TryApplyXDataToEntity(
                db,
                tr,
                ent,
                regAppName,
                mandatoryProvenance: null,
                userPairs: pairs,
                removeOnly: op.Remove,
                failOnOversized: true,
                targetEncoding: targetXDataEncoding,
                warnings: warnings,
                out var xdataErr))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_xdata",
                    resolvedHandle,
                    "xdata_apply_failed",
                    $"Operation {opIndex} (set_xdata): {xdataErr}");
                return false;
            }

            detailSummary = op.Remove
                ? $"Removed XDATA for RegApp '{regAppName}' on '{resolvedHandle}'."
                : $"Set {pairs.Count} XDATA key(s) for RegApp '{regAppName}' on '{resolvedHandle}'.";
            return true;
        }

        private static bool TryApplyMoveVertex(
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            var vIdx = op.VertexIndex!.Value;

            if (ent is AcadDb.Polyline lwPoly)
            {
                if (vIdx >= lwPoly.NumberOfVertices)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "vertex_index_out_of_range",
                        $"Operation {opIndex} (move_vertex): vertexIndex {vIdx} out of range (NumberOfVertices={lwPoly.NumberOfVertices}).");
                    return false;
                }

                var currentOcs = lwPoly.GetPoint2dAt(vIdx);
                if (!AutoCadSlice4aHelpers.TryComputePlanarMoveVertex2d(
                    currentOcs,
                    lwPoly.Normal,
                    lwPoly.Elevation,
                    op.Position,
                    op.Delta,
                    out var nextOcs,
                    out var moveErr))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "non_planar_vertex_edit",
                        $"Operation {opIndex} (move_vertex): {moveErr}");
                    return false;
                }

                lwPoly.UpgradeOpen();
                lwPoly.SetPointAt(vIdx, nextOcs);
                detailSummary = $"Moved LWPolyline '{resolvedHandle}' vertex {vIdx} to ({nextOcs.X:G6}, {nextOcs.Y:G6}).";
                return true;
            }

            if (ent is Polyline2d poly2d)
            {
                if (poly2d.PolyType != Poly2dType.SimplePoly)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "unsupported_polyline2d_type",
                        $"Operation {opIndex} (move_vertex): Polyline2d '{resolvedHandle}' has PolyType='{poly2d.PolyType}'; only SimplePoly is supported.");
                    return false;
                }

                var vertices = new List<Vertex2d>();
                foreach (ObjectId vId in poly2d)
                {
                    if (vId.IsNull || vId.IsErased)
                    {
                        continue;
                    }

                    if (tr.GetObject(vId, OpenMode.ForRead) is Vertex2d vtx)
                    {
                        if (vtx.VertexType != Vertex2dType.SimpleVertex)
                        {
                            error = BuildOpFailure(
                                CadErrorCode.EditOperationFailed,
                                422,
                                opIndex,
                                "move_vertex",
                                resolvedHandle,
                                "unsupported_polyline2d_vertex_type",
                                $"Operation {opIndex} (move_vertex): Polyline2d '{resolvedHandle}' contains non-SimpleVertex ('{vtx.VertexType}') and is rejected.");
                            return false;
                        }

                        vertices.Add(vtx);
                    }
                }

                if (vIdx >= vertices.Count)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "vertex_index_out_of_range",
                        $"Operation {opIndex} (move_vertex): vertexIndex {vIdx} out of range for Polyline2d '{resolvedHandle}' (count={vertices.Count}).");
                    return false;
                }

                var targetVertex = vertices[vIdx];
                var currentOcs = new AcadGeom.Point2d(targetVertex.Position.X, targetVertex.Position.Y);
                if (!AutoCadSlice4aHelpers.TryComputePlanarMoveVertex2d(
                    currentOcs,
                    poly2d.Normal,
                    poly2d.Elevation,
                    op.Position,
                    op.Delta,
                    out var nextOcs,
                    out var moveErr))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "non_planar_vertex_edit",
                        $"Operation {opIndex} (move_vertex): {moveErr}");
                    return false;
                }

                targetVertex.UpgradeOpen();
                targetVertex.Position = new AcadGeom.Point3d(nextOcs.X, nextOcs.Y, targetVertex.Position.Z);
                detailSummary = $"Moved Polyline2d '{resolvedHandle}' vertex {vIdx} to ({nextOcs.X:G6}, {nextOcs.Y:G6}).";
                return true;
            }

            if (ent is Polyline3d poly3d)
            {
                if (poly3d.PolyType != Poly3dType.SimplePoly)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "unsupported_polyline3d_type",
                        $"Operation {opIndex} (move_vertex): Polyline3d '{resolvedHandle}' has PolyType='{poly3d.PolyType}'; only SimplePoly is supported.");
                    return false;
                }

                var vertices = new List<PolylineVertex3d>();
                foreach (ObjectId vId in poly3d)
                {
                    if (vId.IsNull || vId.IsErased)
                    {
                        continue;
                    }

                    if (tr.GetObject(vId, OpenMode.ForRead) is PolylineVertex3d vtx)
                    {
                        vertices.Add(vtx);
                    }
                }

                if (vIdx >= vertices.Count)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "vertex_index_out_of_range",
                        $"Operation {opIndex} (move_vertex): vertexIndex {vIdx} out of range for Polyline3d '{resolvedHandle}' (count={vertices.Count}).");
                    return false;
                }

                var targetVertex = vertices[vIdx];
                if (!AutoCadSlice4aHelpers.TryComputeWcsMoveVertex3d(
                    targetVertex.Position,
                    op.Position,
                    op.Delta,
                    out var nextWcs,
                    out var moveErr))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "invalid_vertex_coordinates",
                        $"Operation {opIndex} (move_vertex): {moveErr}");
                    return false;
                }

                targetVertex.UpgradeOpen();
                targetVertex.Position = nextWcs;
                detailSummary = $"Moved Polyline3d '{resolvedHandle}' vertex {vIdx} to ({nextWcs.X:G6}, {nextWcs.Y:G6}, {nextWcs.Z:G6}).";
                return true;
            }

            if (ent is AcadDb.Line line)
            {
                if (vIdx > 1)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "vertex_index_out_of_range",
                        $"Operation {opIndex} (move_vertex): Line '{resolvedHandle}' only supports vertexIndex 0 (StartPoint) or 1 (EndPoint).");
                    return false;
                }

                var currentWcs = vIdx == 0 ? line.StartPoint : line.EndPoint;
                if (!AutoCadSlice4aHelpers.TryComputeWcsMoveVertex3d(
                    currentWcs,
                    op.Position,
                    op.Delta,
                    out var nextWcs,
                    out var moveErr))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        opIndex,
                        "move_vertex",
                        resolvedHandle,
                        "invalid_vertex_coordinates",
                        $"Operation {opIndex} (move_vertex): {moveErr}");
                    return false;
                }

                line.UpgradeOpen();
                if (vIdx == 0)
                {
                    line.StartPoint = nextWcs;
                }
                else
                {
                    line.EndPoint = nextWcs;
                }

                detailSummary = $"Moved Line '{resolvedHandle}' endpoint {vIdx} to ({nextWcs.X:G6}, {nextWcs.Y:G6}, {nextWcs.Z:G6}).";
                return true;
            }

            error = BuildOpFailure(
                CadErrorCode.EditOperationFailed,
                422,
                opIndex,
                "move_vertex",
                resolvedHandle,
                "unsupported_entity_for_move_vertex",
                $"Operation {opIndex} (move_vertex): entity '{resolvedHandle}' of type '{ent.GetType().Name}' does not support move_vertex (supported: LWPolyline, Polyline2d SimplePoly, Polyline3d SimplePoly, Line).");
            return false;
        }

        private static bool TryApplySetAttribute(
            Database db,
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            List<string> warnings,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            if (ent is not BlockReference bref)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "unsupported_entity_for_set_attribute",
                    $"Operation {opIndex} (set_attribute): entity '{resolvedHandle}' is '{ent.GetType().Name}', expected BlockReference (INSERT).");
                return false;
            }

            var targetTag = op.Tag!.Trim();
            var matchedAttrs = new List<AttributeReference>();
            foreach (ObjectId attId in bref.AttributeCollection)
            {
                if (attId.IsNull || attId.IsErased)
                {
                    continue;
                }

                if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference attrRef &&
                    string.Equals(attrRef.Tag?.Trim(), targetTag, StringComparison.OrdinalIgnoreCase))
                {
                    matchedAttrs.Add(attrRef);
                }
            }

            if (matchedAttrs.Count == 0)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "attribute_not_found",
                    $"Operation {opIndex} (set_attribute): BlockReference '{resolvedHandle}' has no attribute with tag '{targetTag}'.");
                return false;
            }

            if (matchedAttrs.Count > 1)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "duplicate_attribute_tag",
                    $"Operation {opIndex} (set_attribute): BlockReference '{resolvedHandle}' has {matchedAttrs.Count} attributes matching tag '{targetTag}'; ambiguous target.");
                return false;
            }

            var singleAttr = matchedAttrs[0];
            if (singleAttr.IsMTextAttribute)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "multiline_attribute_unsupported",
                    $"Operation {opIndex} (set_attribute): attribute '{targetTag}' on BlockReference '{resolvedHandle}' is a multiline MText attribute and is not supported.");
                return false;
            }

            if (singleAttr.IsConstant)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "constant_attribute_immutable",
                    $"Operation {opIndex} (set_attribute): attribute '{targetTag}' on BlockReference '{resolvedHandle}' is constant and immutable.");
                return false;
            }

            if (IsLayerLocked(tr, singleAttr.LayerId))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "set_attribute",
                    resolvedHandle,
                    "layer_locked",
                    $"Operation {opIndex} (set_attribute): attribute '{targetTag}' on BlockReference '{resolvedHandle}' resides on locked layer '{singleAttr.Layer}'.");
                return false;
            }

            ApplySingleLineAttributeTextUpdate(db, singleAttr, op.Value!, targetStyleId: null, height: null, warnings, resolvedHandle);

            detailSummary = $"Updated attribute '{targetTag}' on INSERT '{resolvedHandle}'.";
            return true;
        }

        private static bool TryApplyTransform(
            Transaction tr,
            int opIndex,
            CadEditOperation op,
            string resolvedHandle,
            Entity ent,
            out string detailSummary,
            out CadApiResponse? error)
        {
            detailSummary = string.Empty;
            error = null;

            if (AutoCadMutationPublicationHelper.IsPaperSpaceOverallViewport(tr, ent))
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "transform",
                    resolvedHandle,
                    "paperspace_viewport_protected",
                    $"Operation {opIndex} (transform): PaperSpace overall viewport cannot be transformed.");
                return false;
            }

            var mat = AutoCadSlice4aHelpers.BuildWcsTransformMatrix(
                op.Translation,
                op.RotationDeg,
                op.RotationOrigin,
                op.Scale,
                op.ScaleOrigin);

            try
            {
                ent.UpgradeOpen();
                ent.TransformBy(mat);
            }
            catch (AcadException ex)
            {
                error = BuildOpFailure(
                    CadErrorCode.EditOperationFailed,
                    422,
                    opIndex,
                    "transform",
                    resolvedHandle,
                    "transform_rejected_by_autocad",
                    $"Operation {opIndex} (transform): AutoCAD rejected TransformBy on '{resolvedHandle}': {ex.Message}");
                return false;
            }

            detailSummary = $"Transformed entity '{resolvedHandle}'.";
            return true;
        }

        private static bool TryValidateAssociativeHatchesPostEdits(
            Database db,
            Transaction tr,
            IReadOnlyList<AssociativeHatchSnapshot> hatchSnapshots,
            Dictionary<ObjectId, ModifyingOpAttribution> firstModifyingOpByHatch,
            HashSet<ObjectId> erasedHatchIds,
            HashSet<(ObjectId BoundaryId, ModifyingOpAttribution Attribution)> erasedBoundaryIds,
            out CadApiResponse? error)
        {
            error = null;

            foreach (var snap in hatchSnapshots)
            {
                if (erasedHatchIds.Contains(snap.HatchId))
                {
                    continue;
                }

                // 1. Check if any associated boundary entity of a surviving hatch was erased.
                foreach (var erasedBoundary in erasedBoundaryIds)
                {
                    foreach (var loopIds in snap.LoopBoundaries)
                    {
                        foreach (var bId in loopIds)
                        {
                            if (bId == erasedBoundary.BoundaryId)
                            {
                                var attributed = firstModifyingOpByHatch.TryGetValue(snap.HatchId, out var firstMod) &&
                                                 firstMod.OperationIndex < erasedBoundary.Attribution.OperationIndex
                                    ? firstMod
                                    : erasedBoundary.Attribution;
                                error = BuildOpFailure(
                                    CadErrorCode.EditOperationFailed,
                                    422,
                                    attributed.OperationIndex,
                                    attributed.Op,
                                    attributed.Handle,
                                    "hatch_association_broken",
                                    $"Operation {attributed.OperationIndex} ({attributed.Op}) on '{attributed.Handle}' broke associative boundary bindings on surviving Hatch '{snap.Handle}' (boundary '{erasedBoundary.Attribution.Handle}' erased in op {erasedBoundary.Attribution.OperationIndex}). Erase the hatch together or remove associativity.");
                                return false;
                            }
                        }
                    }
                }

                // 2. If this hatch or any boundary of this surviving hatch was modified/transformed, verify association & EvaluateHatch!
                if (!firstModifyingOpByHatch.TryGetValue(snap.HatchId, out var modOp))
                {
                    continue;
                }

                if (snap.HatchId.IsErased || tr.GetObject(snap.HatchId, OpenMode.ForRead) is not AcadDb.Hatch hatch || hatch.IsErased)
                {
                    continue;
                }

                if (!hatch.Associative || !DoHatchLoopIdsMatchSnapshot(hatch, snap))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        modOp.OperationIndex,
                        modOp.Op,
                        modOp.Handle,
                        "hatch_association_broken",
                        $"Operation {modOp.OperationIndex} ({modOp.Op}) on '{modOp.Handle}' broke associative boundary bindings on Hatch '{snap.Handle}'.");
                    return false;
                }

                try
                {
                    hatch.UpgradeOpen();
                    hatch.EvaluateHatch(true);
                }
                catch (AcadException ex)
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        modOp.OperationIndex,
                        modOp.Op,
                        modOp.Handle,
                        "hatch_association_broken",
                        $"Operation {modOp.OperationIndex} ({modOp.Op}) on '{modOp.Handle}' caused associative Hatch '{snap.Handle}' EvaluateHatch failure: {ex.Message}");
                    return false;
                }

                if (!DoesEvaluatedHatchMatchBoundaries(tr, hatch, snap, out var driftReason))
                {
                    error = BuildOpFailure(
                        CadErrorCode.EditOperationFailed,
                        422,
                        modOp.OperationIndex,
                        modOp.Op,
                        modOp.Handle,
                        "hatch_association_broken",
                        $"Operation {modOp.OperationIndex} ({modOp.Op}) on '{modOp.Handle}' left associative Hatch '{snap.Handle}' out of sync with its boundary geometry: {driftReason}");
                    return false;
                }
            }

            return true;
        }

        private static bool DoHatchLoopIdsMatchSnapshot(AcadDb.Hatch hatch, AssociativeHatchSnapshot snap)
        {
            if (hatch.NumberOfLoops != snap.LoopBoundaries.Count)
            {
                return false;
            }

            for (var loopIdx = 0; loopIdx < hatch.NumberOfLoops; loopIdx++)
            {
                var expected = snap.LoopBoundaries[loopIdx];
                ObjectIdCollection? actual = null;
                try
                {
                    actual = hatch.GetAssociatedObjectIdsAt(loopIdx);
                }
                catch
                {
                    return false;
                }

                var actualCount = actual?.Count ?? 0;
                if (actualCount != expected.Length)
                {
                    return false;
                }

                for (var k = 0; k < expected.Length; k++)
                {
                    if (actual![k] != expected[k])
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static bool DoesEvaluatedHatchMatchBoundaries(
            Transaction tr,
            AcadDb.Hatch hatch,
            AssociativeHatchSnapshot snap,
            out string reason)
        {
            reason = string.Empty;
            if (hatch.NumberOfLoops == 0)
            {
                reason = "Hatch has zero evaluated loops.";
                return false;
            }

            var ocsToWcs = AcadGeom.Matrix3d.PlaneToWorld(hatch.Normal);
            var wcsToOcs = ocsToWcs.Inverse();
            var elevation = hatch.Elevation;

            for (var loopIdx = 0; loopIdx < hatch.NumberOfLoops && loopIdx < snap.LoopBoundaries.Count; loopIdx++)
            {
                var assocIds = snap.LoopBoundaries[loopIdx];
                if (assocIds.Length == 0)
                {
                    reason = $"Associative hatch loop {loopIdx} has no recorded boundary IDs.";
                    return false;
                }

                var boundaryCurves = new List<AcadDb.Curve>();
                foreach (var bId in assocIds)
                {
                    if (!bId.IsNull && !bId.IsErased && tr.GetObject(bId, OpenMode.ForRead) is AcadDb.Curve bCurve && !bCurve.IsErased)
                    {
                        boundaryCurves.Add(bCurve);
                    }
                }

                if (boundaryCurves.Count == 0)
                {
                    reason = $"Associative hatch loop {loopIdx} has no resolvable live boundary curves.";
                    return false;
                }

                HatchLoop loop;
                try
                {
                    loop = hatch.GetLoopAt(loopIdx);
                }
                catch (AcadException ex)
                {
                    reason = $"GetLoopAt({loopIdx}) threw {ex.Message}";
                    return false;
                }

                var loopWcsPoints = ExtractHatchLoopSamplePointsWcs(loop, ocsToWcs, elevation);
                if (loopWcsPoints.Count == 0)
                {
                    reason = $"Evaluated loop {loopIdx} produced no sample points.";
                    return false;
                }

                // Scale tolerance reasonably to entity size to avoid floating noise while catching true drift/corner mismatch.
                double maxDiag = 1.0;
                foreach (var bc in boundaryCurves)
                {
                    try
                    {
                        var ext = bc.GeometricExtents;
                        var diag = ext.MaxPoint.DistanceTo(ext.MinPoint);
                        if (diag > maxDiag)
                        {
                            maxDiag = diag;
                        }
                    }
                    catch
                    {
                        // Ignore extents failures on single curves
                    }
                }

                var tol = Math.Clamp(maxDiag * 1e-6, 1e-4, 1e-2);

                // Check 1: Every sampled point on the evaluated HatchLoop must lie on at least one current boundary curve.
                foreach (var pt in loopWcsPoints)
                {
                    var minDist = double.MaxValue;
                    foreach (var bc in boundaryCurves)
                    {
                        try
                        {
                            var closest = bc.GetClosestPointTo(pt, extend: false);
                            var d = closest.DistanceTo(pt);
                            if (d < minDist)
                            {
                                minDist = d;
                            }
                        }
                        catch
                        {
                            // Continue to next curve
                        }
                    }

                    if (minDist > tol)
                    {
                        reason = $"Evaluated loop {loopIdx} point ({pt.X:G4}, {pt.Y:G4}, {pt.Z:G4}) is distance {minDist:G4} from boundary curves (tol {tol:G4}).";
                        return false;
                    }
                }

                // Check 2 (Symmetric): Sample points on each boundary curve must lie on the evaluated HatchLoop
                // within tolerance. Direct curve-to-curve distance avoids false negatives from discrete bbox sagitta.
                var bSampleCount = 0;
                foreach (var bc in boundaryCurves)
                {
                    foreach (var bPt in SampleBoundaryCurveWcsPoints(bc))
                    {
                        bSampleCount++;
                        var ocsPt = bPt.TransformBy(wcsToOcs);
                        var dz = Math.Abs(ocsPt.Z - elevation);
                        var d2d = ComputeDistanceToHatchLoop2d(loop, ocsPt.X, ocsPt.Y);
                        var dist3d = double.IsFinite(d2d)
                            ? Math.Sqrt((d2d * d2d) + (dz * dz))
                            : double.PositiveInfinity;
                        if (dist3d > tol)
                        {
                            reason = $"Boundary curve point ({bPt.X:G4}, {bPt.Y:G4}, {bPt.Z:G4}) is distance {dist3d:G4} from evaluated loop {loopIdx} (tol {tol:G4}).";
                            return false;
                        }
                    }
                }

                if (bSampleCount == 0)
                {
                    reason = $"Associative hatch loop {loopIdx} boundary curves produced no sample points.";
                    return false;
                }
            }

            return true;
        }

        private static List<AcadGeom.Point3d> SampleBoundaryCurveWcsPoints(AcadDb.Curve bc)
        {
            var pts = new List<AcadGeom.Point3d>();
            if (bc is AcadDb.Polyline pl && pl.NumberOfVertices > 0)
            {
                for (var v = 0; v < pl.NumberOfVertices; v++)
                {
                    try
                    {
                        pts.Add(pl.GetPoint3dAt(v));
                    }
                    catch
                    {
                        // Ignore unreadable vertex
                    }
                }

                var segCount = pl.Closed ? pl.NumberOfVertices : Math.Max(0, pl.NumberOfVertices - 1);
                for (var s = 0; s < segCount; s++)
                {
                    try
                    {
                        var isArc = Math.Abs(pl.GetBulgeAt(s)) > 1e-6;
                        if (isArc)
                        {
                            for (var k = 1; k <= 7; k++)
                            {
                                pts.Add(pl.GetPointAtParameter(s + (k / 8.0)));
                            }
                        }
                        else
                        {
                            pts.Add(pl.GetPointAtParameter(s + 0.5));
                        }
                    }
                    catch
                    {
                        // Ignore parameter evaluation failure on individual segment
                    }
                }

                return pts;
            }

            try
            {
                var p0 = bc.StartParam;
                var p1 = bc.EndParam;
                if (p1 <= p0)
                {
                    pts.Add(bc.StartPoint);
                    return pts;
                }

                const int sampleCount = 16;
                for (var k = 0; k <= sampleCount; k++)
                {
                    var param = p0 + ((p1 - p0) * k / sampleCount);
                    pts.Add(bc.GetPointAtParameter(param));
                }
            }
            catch
            {
                // Ignore curve sample failure; caller checks bSampleCount == 0
            }

            return pts;
        }

        private static double ComputeDistanceToHatchLoop2d(HatchLoop loop, double ocsX, double ocsY)
        {
            var best = double.PositiveInfinity;
            if (loop.IsPolyline && loop.Polyline != null)
            {
                var bvCol = loop.Polyline;
                if (bvCol.Count == 0)
                {
                    return best;
                }

                if (bvCol.Count == 1)
                {
                    var dx = ocsX - bvCol[0].Vertex.X;
                    var dy = ocsY - bvCol[0].Vertex.Y;
                    return Math.Sqrt((dx * dx) + (dy * dy));
                }

                for (var i = 0; i < bvCol.Count; i++)
                {
                    var v = bvCol[i].Vertex;
                    var vNext = bvCol[(i + 1) % bvCol.Count].Vertex;
                    var d = AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(
                        ocsX, ocsY, v.X, v.Y, vNext.X, vNext.Y, bvCol[i].Bulge);
                    if (d < best)
                    {
                        best = d;
                    }
                }

                return best;
            }

            if (loop.Curves != null)
            {
                var queryPt = new AcadGeom.Point2d(ocsX, ocsY);
                foreach (AcadGeom.Curve2d c2d in loop.Curves)
                {
                    if (c2d == null)
                    {
                        continue;
                    }

                    try
                    {
                        var d = c2d.GetDistanceTo(queryPt);
                        if (d < best)
                        {
                            best = d;
                        }
                    }
                    catch
                    {
                        // Continue checking remaining edge curves
                    }
                }
            }

            return best;
        }

        private static List<AcadGeom.Point3d> ExtractHatchLoopSamplePointsWcs(
            HatchLoop loop,
            AcadGeom.Matrix3d ocsToWcs,
            double elevation)
        {
            var result = new List<AcadGeom.Point3d>();
            if (loop.IsPolyline && loop.Polyline != null)
            {
                var bvCol = loop.Polyline;
                for (var i = 0; i < bvCol.Count; i++)
                {
                    var v = bvCol[i].Vertex;
                    result.Add(new AcadGeom.Point3d(v.X, v.Y, elevation).TransformBy(ocsToWcs));
                    var bulge = bvCol[i].Bulge;
                    if (Math.Abs(bulge) > 1e-6 && bvCol.Count > 1)
                    {
                        var vNext = bvCol[(i + 1) % bvCol.Count].Vertex;
                        foreach (var arcPt in AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(v.X, v.Y, vNext.X, vNext.Y, bulge, sampleCount: 3))
                        {
                            result.Add(new AcadGeom.Point3d(arcPt.X, arcPt.Y, elevation).TransformBy(ocsToWcs));
                        }
                    }
                }

                return result;
            }

            if (loop.Curves != null)
            {
                foreach (AcadGeom.Curve2d c2d in loop.Curves)
                {
                    if (c2d == null)
                    {
                        continue;
                    }

                    try
                    {
                        var pts = c2d.GetSamplePoints(17);
                        if (pts != null)
                        {
                            foreach (var p2 in pts)
                            {
                                result.Add(new AcadGeom.Point3d(p2.X, p2.Y, elevation).TransformBy(ocsToWcs));
                            }
                        }
                    }
                    catch
                    {
                        // Ignore single curve sample errors
                    }
                }
            }

            return result;
        }

        private static CadApiResponse BuildOpInvalidRequest(int opIndex, string op, string handle, string message)
        {
            return CadApiResponse.Fail(
                CadErrorCode.InvalidRequest,
                $"Operation {opIndex} ({op}): {message}",
                400,
                details: new
                {
                    operationIndex = opIndex,
                    op,
                    handle,
                    targetErrorCode = "invalid_request",
                },
                retryable: false,
                outcome: "not_started");
        }

        private static CadApiResponse BuildOpFailure(
            CadErrorCode code,
            int statusCode,
            int opIndex,
            string op,
            string handle,
            string targetErrorCode,
            string message)
        {
            return CadApiResponse.Fail(
                code,
                message,
                statusCode,
                details: new
                {
                    operationIndex = opIndex,
                    op,
                    handle,
                    targetErrorCode,
                },
                retryable: false,
                outcome: "not_committed");
        }

        private CadApiResponse FailAndRecord(string opId, CadApiResponse failure, string commitState)
        {
            failure.OperationId ??= opId;
            failure.HostSessionId ??= receiptStore.HostSessionId;
            failure.Outcome ??= commitState;
            receiptStore.CompleteFailure(
                opId,
                failure,
                failure.ErrorCode.ToErrorCodeString(),
                failure.Outcome,
                failure.Message);
            return failure;
        }

        private static void TryDeleteDirectoryQuietly(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch
            {
                // Best effort cleanup
            }
        }
    }
}
