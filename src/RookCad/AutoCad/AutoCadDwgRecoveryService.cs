using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;
using AcadErrorStatus = Autodesk.AutoCAD.Runtime.ErrorStatus;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgRecoveryService
    {
        private static readonly TimeSpan RecoverTimeout = TimeSpan.FromSeconds(60);

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;

        public AutoCadDwgRecoveryService(
            AutoCadApiDispatcher dispatcher,
            CadOperationReceiptStore receiptStore)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
        }

        public CadApiResponse Recover(CadRecoverDwgRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var fingerprint = CadOperationReceiptStore.ComputeFingerprint("recover_dwg", new
            {
                request.FilePath,
                request.OutputPath,
                request.InPlace,
                request.Overwrite,
                request.CreateBackup,
                request.TargetVersion,
                request.AllowLossyCodePageConversion,
                request.ReloadReferencingXrefs,
                request.SkipUnloadedXrefs,
                request.VerifyAfterWrite,
                request.MaxAuditLines,
            });

            var reservation = receiptStore.ReserveOrLookup("recover_dwg", request.OperationId, fingerprint);
            if (reservation.Status != CadOperationReceiptStore.ReservationStatus.Reserved)
            {
                return reservation.ImmediateResponse!;
            }

            var opId = reservation.OperationId;
            string? stageRootDir = null;
            var executionStarted = 0;

            try
            {
                if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                    request.FilePath,
                    out var sourcePath,
                    out var srcPathErr,
                    "filePath"))
                {
                    return FailAndRecord(opId, srcPathErr!, "not_started");
                }

                string destPath;
                if (request.InPlace)
                {
                    destPath = sourcePath;
                }
                else
                {
                    if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                        request.OutputPath,
                        out destPath,
                        out var dstPathErr,
                        "outputPath"))
                    {
                        return FailAndRecord(opId, dstPathErr!, "not_started");
                    }

                    if (AutoCadFileIdentity.AreSameFile(sourcePath, destPath))
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.SameFileRequiresInPlace,
                                $"Destination '{destPath}' resolves to source '{sourcePath}'; pass inPlace=true without outputPath.",
                                400,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }
                }

                if (!File.Exists(sourcePath))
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

                var destDir = Path.GetDirectoryName(destPath) ?? string.Empty;
                if (string.IsNullOrEmpty(destDir) || !Directory.Exists(destDir))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.FileNotFound,
                            $"Destination parent directory '{destDir}' does not exist.",
                            404,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }

                var stem = Path.GetFileNameWithoutExtension(sourcePath);
                stageRootDir = Path.Combine(destDir, ".rook_stage_" + Guid.NewGuid().ToString("N"));
                var fixDir = Path.Combine(stageRootDir, "fix");
                var verifyDir = Path.Combine(stageRootDir, "verify");
                var fixStagedPath = Path.Combine(fixDir, stem + ".dwg");

                // Freeze destination existence & identity BEFORE entering the UI dispatch queue so
                // concurrent creation or replacement while queued (including in-place edits) cannot bypass guards.
                var destinationBaseline = AutoCadFileIdentity.CaptureDestinationBaseline(destPath);

                try
                {
                    var uiResult = dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () =>
                        {
                            Interlocked.Exchange(ref executionStarted, 1);
                            return ExecuteRecoverOnUiThread(
                                opId,
                                request,
                                sourcePath,
                                destPath,
                                destDir,
                                stageRootDir,
                                fixDir,
                                verifyDir,
                                fixStagedPath,
                                destinationBaseline);
                        },
                        RecoverTimeout).GetAwaiter().GetResult();

                    return uiResult;
                }
                catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
                {
                    receiptStore.ReleaseNotStarted(opId);
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD DWG recovery timed out before starting: {ex.Message}",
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
                        $"AutoCAD DWG recovery started and exceeded the wait timeout: {ex.Message}",
                        504,
                        retryable: false,
                        outcome: "indeterminate",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId,
                        recommendedNextStep: "Do NOT retry blindly; call rookcad_operation_receipt with operationId.");
                }
                catch (TimeoutException ex)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.OperationInFlight,
                        $"AutoCAD DWG recovery exceeded the wait timeout: {ex.Message}",
                        504,
                        retryable: false,
                        outcome: "indeterminate",
                        operationId: opId,
                        hostSessionId: receiptStore.HostSessionId,
                        recommendedNextStep: "Call rookcad_operation_receipt with operationId to inspect the outcome.");
                }
            }
            catch (System.Exception ex)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"DWG recovery failed: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "indeterminate"),
                    "indeterminate");
            }
            finally
            {
                if (Volatile.Read(ref executionStarted) == 0 && stageRootDir != null)
                {
                    AutoCadDwgHealthService.TryDeleteDirectoryQuietly(stageRootDir);
                }
            }
        }

        private CadApiResponse ExecuteRecoverOnUiThread(
            string opId,
            CadRecoverDwgRequest request,
            string sourcePath,
            string destPath,
            string destDir,
            string stageRootDir,
            string fixDir,
            string verifyDir,
            string fixStagedPath,
            AutoCadFileIdentity.DestinationBaselineSnapshot destinationBaseline)
        {
            var preserveStageDir = false;
            var stageDirCreated = false;
            var published = false;
            CadRecoverDwgResponse? committedResponseData = null;
            receiptStore.MarkRunning(opId);
            try
            {
            // 1. Check open-editor conflicts BEFORE baseline/overwrite/staging checks so open editor targets cleanly report 409 dwg_open_in_editor.
            if (request.InPlace)
            {
                if (AutoCadDwgHealthService.FindOpenDocumentByPathOrIdentity(sourcePath, null, out _) != null)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgOpenInEditor,
                            $"Cannot recover '{sourcePath}' in-place while it is open in AutoCAD.",
                            409,
                            retryable: false,
                            outcome: "not_started"),
                        "not_started");
                }
            }
            else if (AutoCadDwgHealthService.FindOpenDocumentByPathOrIdentity(
                destPath,
                null,
                out _) != null)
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

            // 2. Evaluate the pre-queue destination baseline AFTER open-editor check and BEFORE creating staging directories.
            if (!AutoCadFileIdentity.EvaluateDestinationBaseline(
                request.InPlace,
                request.Overwrite,
                destinationBaseline,
                destPath,
                out var publishReplace,
                out var expectedDestIdentity,
                out var expectedDestMtimeUtc,
                out var baselineError))
            {
                return FailAndRecord(opId, baselineError!, baselineError!.Outcome ?? "not_started");
            }

            // 3. Re-validate source and destination path policy at point-of-use before creating staging or opening files.
            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(sourcePath, out _, out var srcLivePathErr, "filePath"))
            {
                return FailAndRecord(opId, srcLivePathErr!, "not_started");
            }

            if (!request.InPlace &&
                !AutoCadFileIdentity.TryValidateLocalDwgPath(destPath, out _, out var dstLivePathErr, "outputPath"))
            {
                return FailAndRecord(opId, dstLivePathErr!, "not_started");
            }

            // 4. Defer staging directory creation until editor, baseline & point-of-use path checks succeed.
            Directory.CreateDirectory(fixDir);
            Directory.CreateDirectory(verifyDir);
            stageDirCreated = true;

            // 5. Single write-denying snapshot of source + NLS pre-open check.
            if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                sourcePath,
                fixStagedPath,
                out var sourceIdentity,
                out var sourceHeaderBytes,
                out var snapError))
            {
                return FailAndRecord(opId, snapError!, "not_started");
            }

            if (request.InPlace)
            {
                if (!AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(
                    destinationBaseline,
                    sourceIdentity,
                    sourcePath,
                    out var inPlaceBaselineErr))
                {
                    return FailAndRecord(opId, inPlaceBaselineErr!, inPlaceBaselineErr!.Outcome ?? "not_started");
                }

                expectedDestIdentity = sourceIdentity;
                expectedDestMtimeUtc = sourceIdentity.LastWriteUtc;
            }

            var sourceHeaderInfo = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(sourceHeaderBytes);
            if (!AutoCadFileIdentity.ValidateCodePageGate(
                sourceHeaderInfo,
                request.AllowLossyCodePageConversion,
                out var cpError))
            {
                return FailAndRecord(opId, cpError!, "not_started");
            }

            DwgVersion origVersion;
            DwgVersion saveVersion;
            CadDwgAuditInfo fixAudit;
            var warnings = new List<string>();
            var stagedOutPath = Path.Combine(verifyDir, "recovered.dwg");

            var prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                using (var db = new Database(buildDefaultDrawing: false, noDocument: true))
                {
                    try
                    {
                        db.ReadDwgFile(fixStagedPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                        db.CloseInput(true);
                    }
                    catch (AcadException ex)
                    {
                        var code = ex.ErrorStatus == AcadErrorStatus.FileSharingViolation
                            ? CadErrorCode.FileLocked
                            : CadErrorCode.DwgUnreadable;
                        var status = code == CadErrorCode.FileLocked ? 409 : 422;
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                code,
                                $"AutoCAD failed reading staged DWG '{sourcePath}': {ex.Message} ({ex.ErrorStatus}).",
                                status,
                                retryable: code == CadErrorCode.FileLocked,
                                outcome: "not_committed",
                                autocadErrorStatus: ex.ErrorStatus.ToString()),
                            "not_committed");
                    }

                    HostApplicationServices.WorkingDatabase = db;
                    origVersion = db.OriginalFileVersion;

                    if (string.Equals(request.TargetVersion, "preserve", StringComparison.Ordinal))
                    {
                        var origTag = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(origVersion);
                        if (!AutoCadFileIdentity.TryMapDwgVersionTagToEnum(origTag, out saveVersion))
                        {
                            return FailAndRecord(
                                opId,
                                CadApiResponse.Fail(
                                    CadErrorCode.UnsupportedDwgVersion,
                                    $"Source DWG version '{origVersion}' is not writable with targetVersion='preserve'. Specify an explicit writable targetVersion.",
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
                                422,
                                retryable: false,
                                outcome: "not_started"),
                            "not_started");
                    }

                    var fixAdtPath = Path.ChangeExtension(fixStagedPath, ".adt");
                    fixAudit = AutoCadDwgHealthService.RunIsolatedAuditAndParse(
                        db,
                        fixAdtPath,
                        fixErrors: true,
                        request.MaxAuditLines);

                    db.SaveAs(stagedOutPath, saveVersion);
                }
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorking;
            }

            var expectedHeaderTag = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion);
            var outHeaderBytes = AutoCadFileIdentity.ReadHeaderBytes(stagedOutPath);
            var outHeaderProbe = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(outHeaderBytes);

            CadRecoverVerificationInfo verification;
            if (request.VerifyAfterWrite)
            {
                if (!string.Equals(outHeaderProbe.RawHeaderTag, expectedHeaderTag, StringComparison.Ordinal))
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgUnreadable,
                            $"Verification failed: staged output header '{outHeaderProbe.RawHeaderTag}' does not match expected '{expectedHeaderTag}'.",
                            422,
                            retryable: false,
                            outcome: "not_committed"),
                        "not_committed");
                }

                var verifyCheckPath = Path.Combine(verifyDir, "verify_open.dwg");
                File.Copy(stagedOutPath, verifyCheckPath, overwrite: true);

                if (!AutoCadFileIdentity.ValidateCodePageGate(
                    outHeaderProbe,
                    request.AllowLossyCodePageConversion,
                    out var verifyCpError))
                {
                    return FailAndRecord(opId, verifyCpError!, "not_committed");
                }

                var prevVerifyWorking = HostApplicationServices.WorkingDatabase;
                try
                {
                    using var verifyDb = new Database(buildDefaultDrawing: false, noDocument: true);
                    verifyDb.ReadDwgFile(verifyCheckPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                    verifyDb.CloseInput(true);
                    HostApplicationServices.WorkingDatabase = verifyDb;

                    var verifyNeedsRecovery = verifyDb.NeedsRecovery;
                    var verifyAdtPath = Path.ChangeExtension(verifyCheckPath, ".adt");
                    var verifyAudit = AutoCadDwgHealthService.RunIsolatedAuditAndParse(
                        verifyDb,
                        verifyAdtPath,
                        fixErrors: false,
                        request.MaxAuditLines);

                    var ok = !verifyNeedsRecovery &&
                             verifyAudit.ReportAvailable &&
                             string.Equals(verifyAudit.ReportStatus, "parsed", StringComparison.Ordinal) &&
                             verifyAudit.TotalErrorsFound == 0;

                    if (!ok)
                    {
                        return FailAndRecord(
                            opId,
                            CadApiResponse.Fail(
                                CadErrorCode.DwgUnreadable,
                                $"Post-write verification failed for '{sourcePath}' (needsRecovery={verifyNeedsRecovery}, " +
                                $"reportStatus={verifyAudit.ReportStatus}, remainingErrors={verifyAudit.TotalErrorsFound?.ToString() ?? "null"}); nothing was published.",
                                422,
                                retryable: false,
                                outcome: "not_committed"),
                            "not_committed");
                    }

                    verification = new CadRecoverVerificationInfo
                    {
                        Requested = true,
                        Verified = true,
                        NeedsRecovery = verifyNeedsRecovery,
                        RawHeaderTag = outHeaderProbe.RawHeaderTag,
                        RawHeaderHex = outHeaderProbe.RawHeaderHex,
                        TotalErrorsFound = verifyAudit.TotalErrorsFound,
                        ReportStatus = verifyAudit.ReportStatus,
                    };
                }
                catch (AcadException ex)
                {
                    return FailAndRecord(
                        opId,
                        CadApiResponse.Fail(
                            CadErrorCode.DwgUnreadable,
                            $"Post-write verification failed opening output: {ex.Message} ({ex.ErrorStatus}).",
                            422,
                            retryable: false,
                            outcome: "not_committed",
                            autocadErrorStatus: ex.ErrorStatus.ToString()),
                        "not_committed");
                }
                finally
                {
                    HostApplicationServices.WorkingDatabase = prevVerifyWorking;
                }
            }
            else
            {
                verification = new CadRecoverVerificationInfo
                {
                    Requested = false,
                    Verified = false,
                    NeedsRecovery = null,
                    RawHeaderTag = outHeaderProbe.RawHeaderTag,
                    RawHeaderHex = outHeaderProbe.RawHeaderHex,
                    TotalErrorsFound = null,
                    ReportStatus = "skipped",
                };
            }

            var backupCreated = false;
            string? backupPath = null;
            string? lingeringTempBackup = null;

            // Re-validate destination path policy right before publication to close directory-junction swaps during audit/save.
            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                destPath,
                out _,
                out var publishPathErr,
                request.InPlace ? "filePath" : "outputPath"))
            {
                return FailAndRecord(opId, publishPathErr!, "not_committed");
            }

            if (!publishReplace)
            {
                if (!AutoCadFileIdentity.TryPublishCreateNew(stagedOutPath, destPath, out var pubError))
                {
                    if (pubError!.ErrorCode == CadErrorCode.PartialPublication)
                    {
                        preserveStageDir = true;
                    }

                    return FailAndRecord(
                        opId,
                        pubError,
                        pubError.Outcome ?? "not_committed");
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
                    request.CreateBackup,
                    expectedDestIdentity,
                    expectedDestMtimeUtc,
                    out lingeringTempBackup,
                    out var cleanupWarning,
                    out var pubError))
                {
                    if (pubError!.ErrorCode == CadErrorCode.PartialPublication)
                    {
                        preserveStageDir = true;
                    }

                    return FailAndRecord(
                        opId,
                        pubError,
                        pubError.Outcome ?? "indeterminate");
                }

                if (request.CreateBackup)
                {
                    backupCreated = true;
                    backupPath = replaceBackupCandidate;
                }

                if (!string.IsNullOrEmpty(cleanupWarning))
                {
                    warnings.Add(cleanupWarning!);
                }
            }

            published = true;
            committedResponseData = new CadRecoverDwgResponse
            {
                HostSessionId = receiptStore.HostSessionId,
                OperationId = opId,
                CommitState = "committed",
                Mode = request.InPlace ? "in_place" : "copy",
                SourcePath = sourcePath,
                OutputPath = destPath,
                BackupCreated = backupCreated,
                BackupPath = backupCreated ? backupPath : null,
                LingeringTempBackupPath = lingeringTempBackup,
                SourceOriginalFileVersion = origVersion.ToString(),
                WrittenVersion = expectedHeaderTag,
                FixAudit = fixAudit,
                Verification = verification,
                XrefReload = new CadRecoverXrefReloadInfo { Requested = request.ReloadReferencingXrefs },
                HasWarnings = warnings.Count > 0,
                Warnings = warnings,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };

            CadRecoverXrefReloadInfo xrefReload;
            if (request.ReloadReferencingXrefs)
            {
                try
                {
                    xrefReload = AutoCadXrefReloadHelper.TryReloadReferencingXrefs(destPath, request.SkipUnloadedXrefs, warnings);
                }
                catch (System.Exception ex)
                {
                    warnings.Add($"Post-publication xref reload encountered an unexpected error: {ex.Message}");
                    xrefReload = new CadRecoverXrefReloadInfo
                    {
                        Requested = true,
                        FailedCount = 1,
                    };
                }
            }
            else
            {
                xrefReload = new CadRecoverXrefReloadInfo { Requested = false };
            }

            committedResponseData.XrefReload = xrefReload;
            committedResponseData.HasWarnings = warnings.Count > 0;
            committedResponseData.ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

            var okResponse = CadApiResponse.Ok(committedResponseData);
            receiptStore.CompleteSuccess(
                opId,
                okResponse,
                $"Recovered '{Path.GetFileName(sourcePath)}' -> '{destPath}' ({expectedHeaderTag}).");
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
                    committedResponseData.HasWarnings = true;
                    committedResponseData.Warnings = updatedWarnings;
                    var okWithWarning = CadApiResponse.Ok(committedResponseData);
                    receiptStore.CompleteSuccess(
                        opId,
                        okWithWarning,
                        $"Recovered '{Path.GetFileName(sourcePath)}' -> '{destPath}' ({committedResponseData.WrittenVersion}) with post-publication warning.");
                    return okWithWarning;
                }

                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"DWG recovery failed on AutoCAD thread: {ex.Message}",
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
