using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Rook.Cad;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;
using AcadErrorStatus = Autodesk.AutoCAD.Runtime.ErrorStatus;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadXrefMutationService
    {
        private const int MaxCycleCheckDepth = 16;
        private static readonly TimeSpan ManageXrefTimeout = TimeSpan.FromSeconds(30);

        private readonly AutoCadApiDispatcher dispatcher;
        private readonly CadOperationReceiptStore receiptStore;

        public AutoCadXrefMutationService(
            AutoCadApiDispatcher dispatcher,
            CadOperationReceiptStore receiptStore)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            this.receiptStore = receiptStore ?? throw new ArgumentNullException(nameof(receiptStore));
        }

        public CadApiResponse ManageXref(CadManageXrefRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            var fingerprint = CadOperationReceiptStore.ComputeFingerprint("manage_xref", new
            {
                request.Action,
                request.DocumentKey,
                request.XrefNames,
                request.All,
                request.Name,
                request.FilePath,
                request.XrefType,
                request.PathType,
                request.ReloadAfterRepath,
                request.Space,
                request.Layer,
                request.InsertionPoint,
                request.Scale,
                request.RotationDeg,
            });

            var reservation = receiptStore.ReserveOrLookup("manage_xref", request.OperationId, fingerprint);
            if (reservation.Status != CadOperationReceiptStore.ReservationStatus.Reserved)
            {
                return reservation.ImmediateResponse!;
            }

            var opId = reservation.OperationId;

            try
            {
                try
                {
                    return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () => ExecuteManageXrefOnUiThread(opId, request),
                        ManageXrefTimeout).GetAwaiter().GetResult();
                }
                catch (CadDispatchTimeoutException ex) when (ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted)
                {
                    receiptStore.ReleaseNotStarted(opId);
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD manage_xref timed out before starting: {ex.Message}",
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
                        $"AutoCAD manage_xref started and exceeded the wait timeout: {ex.Message}",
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
                        $"AutoCAD manage_xref exceeded the wait timeout: {ex.Message}",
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
                        $"CAD manage_xref failed: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
        }

        private CadApiResponse ExecuteManageXrefOnUiThread(string opId, CadManageXrefRequest request)
        {
            receiptStore.MarkRunning(opId);
            var committed = false;
            var warnings = new List<string>();
            var results = new List<CadManageXrefItemResult>();
            CadOpenDocumentSummary? summary = null;

            try
            {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out summary,
                out var docError,
                requireActive: true,
                nonActiveErrorCode: CadErrorCode.DocumentNotActive))
            {
                return FailAndRecord(opId, docError!, "not_started");
            }

            if (!AutoCadDocumentResolver.EnsureAutoCadIdle(out var busyError))
            {
                return FailAndRecord(opId, busyError!, "not_started");
            }

            var db = doc!.Database;
            if (!Equals(HostApplicationServices.WorkingDatabase, db))
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.AutoCadNotIdle,
                        "AutoCAD WorkingDatabase does not match the active document; refusing xref mutation.",
                        409,
                        retryable: true,
                        outcome: "not_started"),
                    "not_started");
            }

            DocumentLock? docLock = null;
            try
            {
                docLock = doc.LockDocument(DocumentLockMode.Write, null, null, false);
            }
            catch (AcadException ex)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.AutoCadNotIdle,
                        $"Could not acquire non-interactive document write lock: {ex.Message} ({ex.ErrorStatus}).",
                        409,
                        retryable: true,
                        outcome: "not_started",
                        autocadErrorStatus: ex.ErrorStatus.ToString()),
                    "not_started");
            }

            if (docLock == null)
            {
                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.AutoCadNotIdle,
                        "Active AutoCAD document write lock returned null non-interactively.",
                        409,
                        retryable: true,
                        outcome: "not_started"),
                    "not_started");
            }

            try
            {
                try
                {
                    if (string.Equals(request.Action, "attach", StringComparison.Ordinal))
                    {
                        var attachOutcome = ExecuteAttach(doc, summary!, db, request, out results, out committed);
                        if (attachOutcome != null)
                        {
                            return FailAndRecord(opId, attachOutcome, attachOutcome.Outcome ?? "not_started");
                        }
                    }
                    else if (string.Equals(request.Action, "repath", StringComparison.Ordinal))
                    {
                        var repathOutcome = ExecuteRepath(doc, db, request, out results, out committed);
                        if (repathOutcome != null)
                        {
                            return FailAndRecord(opId, repathOutcome, repathOutcome.Outcome ?? "not_started");
                        }
                    }
                    else
                    {
                        var graphOutcome = ExecuteBatchGraphAction(db, request, out results, out committed);
                        if (graphOutcome != null)
                        {
                            return FailAndRecord(opId, graphOutcome, graphOutcome.Outcome ?? "not_started");
                        }
                    }
                }
                finally
                {
                    docLock.Dispose();
                }
            }
            catch (System.Exception lockOrInnerEx) when (committed)
            {
                warnings.Add($"Post-commit lock cleanup raised a non-fatal warning: {lockOrInnerEx.Message}");
            }

            try
            {
                doc.Editor.Regen();
            }
            catch (System.Exception ex)
            {
                warnings.Add($"Post-commit editor regen raised a non-fatal warning: {ex.Message}");
            }

            var responseData = new CadManageXrefResponse
            {
                HostSessionId = receiptStore.HostSessionId,
                OperationId = opId,
                CommitState = "committed",
                Action = request.Action,
                Document = summary!,
                DocumentSaved = false,
                AffectedCount = results.Count,
                ReturnedCount = results.Count,
                Truncated = false,
                HasWarnings = warnings.Count > 0,
                Warnings = warnings,
                Results = results,
                ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            };

            var ok = CadApiResponse.Ok(responseData);
            receiptStore.CompleteSuccess(
                opId,
                ok,
                $"manage_xref '{request.Action}' committed on {results.Count} xref(s) (document not saved).");
            return ok;
            }
            catch (System.Exception ex)
            {
                if (committed)
                {
                    warnings.Add($"Post-commit reporting raised a non-fatal warning: {ex.Message}");
                    var committedFallback = new CadManageXrefResponse
                    {
                        HostSessionId = receiptStore.HostSessionId,
                        OperationId = opId,
                        CommitState = "committed",
                        Action = request.Action,
                        Document = summary!,
                        DocumentSaved = false,
                        AffectedCount = results.Count,
                        ReturnedCount = results.Count,
                        Truncated = false,
                        HasWarnings = true,
                        Warnings = warnings,
                        Results = results,
                        ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    };

                    var okWithWarning = CadApiResponse.Ok(committedFallback);
                    receiptStore.CompleteSuccess(
                        opId,
                        okWithWarning,
                        $"manage_xref '{request.Action}' committed on {results.Count} xref(s) with post-commit warning.");
                    return okWithWarning;
                }

                return FailAndRecord(
                    opId,
                    CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"CAD manage_xref failed on AutoCAD thread: {ex.Message}",
                        500,
                        retryable: false,
                        outcome: "not_committed"),
                    "not_committed");
            }
        }

        private static CadApiResponse? ExecuteAttach(
            Document hostDoc,
            CadOpenDocumentSummary summary,
            Database db,
            CadManageXrefRequest request,
            out List<CadManageXrefItemResult> results,
            out bool transactionCommitted)
        {
            results = new List<CadManageXrefItemResult>();
            transactionCommitted = false;

            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                request.FilePath,
                out var fullTargetPath,
                out var pathErr,
                "filePath"))
            {
                return pathErr;
            }

            if (!File.Exists(fullTargetPath))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.XrefFileNotFound,
                    $"Target xref DWG '{fullTargetPath}' does not exist.",
                    404,
                    retryable: false,
                    outcome: "not_started");
            }

            var xrefName = !string.IsNullOrWhiteSpace(request.Name)
                ? request.Name!.Trim()
                : Path.GetFileNameWithoutExtension(fullTargetPath);

            try
            {
                SymbolUtilityServices.ValidateSymbolName(xrefName, allowVerticalBar: false);
            }
            catch (AcadException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    $"Invalid xref block name '{xrefName}': {ex.Message}",
                    400,
                    retryable: false,
                    outcome: "not_started",
                    autocadErrorStatus: ex.ErrorStatus.ToString());
            }

            string storedPath;
            if (string.Equals(request.PathType, "relative", StringComparison.Ordinal))
            {
                var hostDir = hostDoc.IsNamedDrawing && !string.IsNullOrWhiteSpace(hostDoc.Name)
                    ? Path.GetDirectoryName(hostDoc.Name) ?? string.Empty
                    : string.Empty;
                if (!AutoCadFileIdentity.TryComputeRelativePath(hostDir, fullTargetPath, out storedPath, out var relErr))
                {
                    return relErr;
                }
            }
            else
            {
                storedPath = fullTargetPath;
            }

            var cycleErr = CheckTransitiveXrefCycle(hostDoc, fullTargetPath, out var validatedDependencies, out var validatedEdges);
            if (cycleErr != null)
            {
                return cycleErr;
            }

            var rootTargetIdentity = validatedDependencies[0].Identity;

            string insertHandle;
            string finalSavedPath;
            string resolvedPath;

            using var tr = db.TransactionManager.StartTransaction();
            try
            {
                if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is not BlockTable blockTable)
                {
                    tr.Abort();
                    return CadApiResponse.Fail(CadErrorCode.InternalError, "Host BlockTable unavailable.", 500, outcome: "not_started");
                }

                if (blockTable.Has(xrefName))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefNameConflict,
                        $"A block or xref named '{xrefName}' already exists in the host drawing.",
                        409,
                        retryable: false,
                        outcome: "not_started");
                }

                if (!string.IsNullOrWhiteSpace(request.Layer))
                {
                    if (tr.GetObject(db.LayerTableId, OpenMode.ForRead) is not LayerTable layerTable ||
                        !layerTable.Has(request.Layer!))
                    {
                        tr.Abort();
                        return CadApiResponse.Fail(
                            CadErrorCode.InvalidRequest,
                            $"Layer '{request.Layer}' does not exist in host drawing.",
                            400,
                            retryable: false,
                            outcome: "not_started");
                    }
                }

                var spaceId = string.Equals(request.Space, "paper_space", StringComparison.Ordinal)
                    ? SymbolUtilityServices.GetBlockPaperSpaceId(db)
                    : SymbolUtilityServices.GetBlockModelSpaceId(db);

                if (tr.GetObject(spaceId, OpenMode.ForWrite) is not BlockTableRecord targetSpace)
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        $"Target host space '{request.Space}' could not be opened for write.",
                        500,
                        outcome: "not_started");
                }

                var isOverlay = string.Equals(request.XrefType, "overlay", StringComparison.Ordinal);
                var xrefBtrId = isOverlay
                    ? db.OverlayXref(fullTargetPath, xrefName)
                    : db.AttachXref(fullTargetPath, xrefName);

                if (tr.GetObject(xrefBtrId, OpenMode.ForWrite) is not BlockTableRecord xrefBtr)
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.InternalError,
                        "Attached xref BlockTableRecord could not be reopened.",
                        500,
                        outcome: "not_committed");
                }

                if (string.Equals(request.PathType, "relative", StringComparison.Ordinal))
                {
                    xrefBtr.PathName = storedPath;
                }

                var pt = request.InsertionPoint ?? new[] { 0.0, 0.0, 0.0 };
                var sc = request.Scale ?? new[] { 1.0, 1.0, 1.0 };
                using var blockRef = new BlockReference(new Point3d(pt[0], pt[1], pt[2]), xrefBtrId)
                {
                    Rotation = request.RotationDeg * Math.PI / 180.0,
                    ScaleFactors = new Scale3d(sc[0], sc[1], sc[2]),
                };
                if (!string.IsNullOrWhiteSpace(request.Layer))
                {
                    blockRef.Layer = request.Layer!;
                }

                targetSpace.AppendEntity(blockRef);
                tr.AddNewlyCreatedDBObject(blockRef, true);

                var loadedDb = xrefBtr.GetXrefDatabase(false);
                resolvedPath = loadedDb?.Filename ?? string.Empty;
                if (!AutoCadFileIdentity.VerifyLoadedPathMatchesSnapshot(resolvedPath, rootTargetIdentity))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefPathResolutionMismatch,
                        $"Pre-commit identity verification failed: AutoCAD resolved attached xref '{xrefName}' to '{resolvedPath}' " +
                        $"whose Windows file identity/revision does not match cycle-checked target '{fullTargetPath}'. Transaction rolled back.",
                        409,
                        details: new
                        {
                            xrefName,
                            requestedPath = fullTargetPath,
                            actualResolvedPath = resolvedPath,
                        },
                        retryable: false,
                        outcome: "not_committed");
                }

                if (!AutoCadFileIdentity.VerifyAllInspectedDependenciesUnchanged(validatedDependencies, out var changedDependencyPath))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefPathResolutionMismatch,
                        $"Pre-commit identity verification failed: cycle-checked dependency '{changedDependencyPath}' changed on disk before commit. Transaction rolled back.",
                        409,
                        details: new
                        {
                            xrefName,
                            requestedPath = fullTargetPath,
                            changedDependencyPath,
                        },
                        retryable: false,
                        outcome: "not_committed");
                }

                if (!VerifyInspectedChildEdgesUnchanged(db, validatedEdges, out var changedEdgeDetail))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefPathResolutionMismatch,
                        $"Pre-commit edge verification failed: {changedEdgeDetail}. Transaction rolled back.",
                        409,
                        details: new
                        {
                            xrefName,
                            requestedPath = fullTargetPath,
                            changedEdgeDetail,
                        },
                        retryable: false,
                        outcome: "not_committed");
                }

                insertHandle = AutoCadDocumentResolver.FormatHandle(blockRef.Handle);
                finalSavedPath = xrefBtr.PathName ?? storedPath;
                results.Add(new CadManageXrefItemResult
                {
                    Name = xrefName,
                    Handle = insertHandle,
                    XrefType = request.XrefType,
                    Changed = true,
                    PreviousStatus = "none",
                    CurrentStatus = "resolved",
                    PreviousPath = null,
                    CurrentPath = finalSavedPath,
                    ResolvedPath = resolvedPath,
                    TargetIdentityVerified = true,
                    VerificationStatus = "verified_attached",
                });

                tr.Commit();
                transactionCommitted = true;
            }
            catch (AcadException ex) when (!transactionCommitted)
            {
                tr.Abort();
                return CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    $"AutoCAD rejected xref attach for '{fullTargetPath}': {ex.Message} ({ex.ErrorStatus}). Transaction rolled back.",
                    422,
                    retryable: false,
                    outcome: "not_committed",
                    autocadErrorStatus: ex.ErrorStatus.ToString());
            }
            catch when (!transactionCommitted)
            {
                tr.Abort();
                throw;
            }

            return null;
        }

        private static CadApiResponse? ExecuteRepath(
            Document hostDoc,
            Database db,
            CadManageXrefRequest request,
            out List<CadManageXrefItemResult> results,
            out bool transactionCommitted)
        {
            results = new List<CadManageXrefItemResult>();
            transactionCommitted = false;

            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                request.FilePath,
                out var fullTargetPath,
                out var pathErr,
                "filePath"))
            {
                return pathErr;
            }

            if (!File.Exists(fullTargetPath))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.XrefFileNotFound,
                    $"Target repath DWG '{fullTargetPath}' does not exist.",
                    404,
                    retryable: false,
                    outcome: "not_started");
            }

            string storedPath;
            if (string.Equals(request.PathType, "relative", StringComparison.Ordinal))
            {
                var hostDir = hostDoc.IsNamedDrawing && !string.IsNullOrWhiteSpace(hostDoc.Name)
                    ? Path.GetDirectoryName(hostDoc.Name) ?? string.Empty
                    : string.Empty;
                if (!AutoCadFileIdentity.TryComputeRelativePath(hostDir, fullTargetPath, out storedPath, out var relErr))
                {
                    return relErr;
                }
            }
            else
            {
                storedPath = fullTargetPath;
            }

            var targetName = request.Name ?? request.XrefNames![0];

            using var tr = db.TransactionManager.StartTransaction();
            try
            {
                if (!TryLookupGraphTarget(
                    tr,
                    db,
                    targetName,
                    out var targetEntry,
                    out var lookupErr))
                {
                    tr.Abort();
                    return lookupErr;
                }

                var cycleErr = CheckTransitiveXrefCycle(hostDoc, fullTargetPath, out var validatedDependencies, out var validatedEdges);
                if (cycleErr != null)
                {
                    tr.Abort();
                    return cycleErr;
                }

                var rootTargetIdentity = validatedDependencies[0].Identity;

                var btr = (BlockTableRecord)tr.GetObject(targetEntry!.BtrId, OpenMode.ForWrite);
                var prevPath = btr.PathName ?? string.Empty;
                var prevStatus = AutoCadXrefService.NormalizeXrefStatus(targetEntry.NodeStatus);
                var xrefType = btr.IsFromOverlayReference ? "overlay" : "attach";
                var btrHandle = AutoCadDocumentResolver.FormatHandle(btr.Handle);

                btr.PathName = storedPath;

                bool? targetIdentityVerified;
                string verificationStatus;
                string currentStatus;
                string? resolvedPath;

                if (request.ReloadAfterRepath)
                {
                    using (var reloadIds = new ObjectIdCollection { btr.ObjectId })
                    {
                        db.ReloadXrefs(reloadIds);
                    }

                    var reloadedDb = btr.GetXrefDatabase(false);
                    resolvedPath = reloadedDb?.Filename;
                    if (!AutoCadFileIdentity.VerifyLoadedPathMatchesSnapshot(resolvedPath, rootTargetIdentity))
                    {
                        tr.Abort();
                        return CadApiResponse.Fail(
                            CadErrorCode.XrefPathResolutionMismatch,
                            $"Pre-commit identity verification failed after repath reload for '{targetEntry.Name}': resolved '{resolvedPath}' " +
                            $"whose identity/revision does not match cycle-checked target '{fullTargetPath}'. Transaction rolled back.",
                            409,
                            retryable: false,
                            outcome: "not_committed");
                    }

                    targetIdentityVerified = true;
                    verificationStatus = "verified_after_reload";
                    currentStatus = "resolved";
                }
                else
                {
                    targetIdentityVerified = false;
                    verificationStatus = "deferred_no_reload";
                    currentStatus = prevStatus;
                    resolvedPath = null;
                }

                if (!AutoCadFileIdentity.VerifyAllInspectedDependenciesUnchanged(validatedDependencies, out var changedDependencyPath))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefPathResolutionMismatch,
                        $"Pre-commit identity verification failed for repath '{targetEntry.Name}': cycle-checked dependency '{changedDependencyPath}' changed on disk before commit. Transaction rolled back.",
                        409,
                        details: new
                        {
                            xrefName = targetEntry.Name,
                            requestedPath = fullTargetPath,
                            changedDependencyPath,
                        },
                        retryable: false,
                        outcome: "not_committed");
                }

                if (!VerifyInspectedChildEdgesUnchanged(db, validatedEdges, out var changedEdgeDetail))
                {
                    tr.Abort();
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefPathResolutionMismatch,
                        $"Pre-commit edge verification failed for repath '{targetEntry.Name}': {changedEdgeDetail}. Transaction rolled back.",
                        409,
                        details: new
                        {
                            xrefName = targetEntry.Name,
                            requestedPath = fullTargetPath,
                            changedEdgeDetail,
                        },
                        retryable: false,
                        outcome: "not_committed");
                }

                var finalSavedPath = btr.PathName ?? storedPath;
                results.Add(new CadManageXrefItemResult
                {
                    Name = targetEntry.Name,
                    Handle = btrHandle,
                    XrefType = xrefType,
                    Changed = !string.Equals(prevPath, finalSavedPath, StringComparison.OrdinalIgnoreCase) || request.ReloadAfterRepath,
                    PreviousStatus = prevStatus,
                    CurrentStatus = currentStatus,
                    PreviousPath = prevPath,
                    CurrentPath = finalSavedPath,
                    ResolvedPath = resolvedPath,
                    TargetIdentityVerified = targetIdentityVerified,
                    VerificationStatus = verificationStatus,
                });

                tr.Commit();
                transactionCommitted = true;
                return null;
            }
            catch (AcadException ex) when (!transactionCommitted)
            {
                tr.Abort();
                return CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    $"AutoCAD repath failed for '{targetName}': {ex.Message} ({ex.ErrorStatus}). Transaction rolled back.",
                    422,
                    retryable: false,
                    outcome: "not_committed",
                    autocadErrorStatus: ex.ErrorStatus.ToString());
            }
            catch when (!transactionCommitted)
            {
                tr.Abort();
                throw;
            }
        }

        private static CadApiResponse? ExecuteBatchGraphAction(
            Database db,
            CadManageXrefRequest request,
            out List<CadManageXrefItemResult> results,
            out bool transactionCommitted)
        {
            results = new List<CadManageXrefItemResult>();
            transactionCommitted = false;

            using var tr = db.TransactionManager.StartTransaction();
            try
            {
                var graphMap = BuildXrefGraphClassification(tr, db);
                var targets = new List<GraphXrefInfo>();

                if (request.All)
                {
                    targets.AddRange(graphMap.TopLevelByName.Values);
                    if (targets.Count == 0)
                    {
                        tr.Commit();
                        transactionCommitted = true;
                        return null;
                    }
                }
                else
                {
                    foreach (var name in request.XrefNames!)
                    {
                        if (graphMap.TopLevelByName.TryGetValue(name, out var top))
                        {
                            targets.Add(top);
                            continue;
                        }

                        if (graphMap.NestedParentsByName.TryGetValue(name, out var parents))
                        {
                            tr.Abort();
                            return CadApiResponse.Fail(
                                CadErrorCode.NestedXrefNotMutable,
                                $"Xref '{name}' is nested under parent(s) [{string.Join(", ", parents)}] and cannot be mutated from the root host.",
                                409,
                                details: new { xrefName = name, parentNames = parents },
                                retryable: false,
                                outcome: "not_started");
                        }

                        tr.Abort();
                        return CadApiResponse.Fail(
                            CadErrorCode.XrefNotFound,
                            $"Top-level xref '{name}' was not found in the active document.",
                            404,
                            retryable: false,
                            outcome: "not_started");
                    }
                }

                var beforeSnapshots = new List<(GraphXrefInfo Target, BlockTableRecord Btr, string Handle, string XrefType, string PrevStatus, string PrevPath)>(targets.Count);
                using var ids = new ObjectIdCollection();
                foreach (var target in targets)
                {
                    if (target.BtrId.IsNull || tr.GetObject(target.BtrId, OpenMode.ForRead) is not BlockTableRecord btr)
                    {
                        tr.Abort();
                        return CadApiResponse.Fail(
                            CadErrorCode.XrefNotFound,
                            $"Xref '{target.Name}' has no valid BlockTableRecord (ghost node) and cannot be mutated via '{request.Action}'.",
                            404,
                            retryable: false,
                            outcome: "not_started");
                    }

                    beforeSnapshots.Add((
                        target,
                        btr,
                        AutoCadDocumentResolver.FormatHandle(btr.Handle),
                        btr.IsFromOverlayReference ? "overlay" : "attach",
                        AutoCadXrefService.NormalizeXrefStatus(target.NodeStatus),
                        btr.PathName ?? string.Empty));
                    ids.Add(btr.ObjectId);
                }

                if (string.Equals(request.Action, "reload", StringComparison.Ordinal))
                {
                    db.ReloadXrefs(ids);
                }
                else if (string.Equals(request.Action, "unload", StringComparison.Ordinal))
                {
                    db.UnloadXrefs(ids);
                }
                else if (string.Equals(request.Action, "detach", StringComparison.Ordinal))
                {
                    for (var i = 0; i < beforeSnapshots.Count; i++)
                    {
                        db.DetachXref(beforeSnapshots[i].Btr.ObjectId);
                    }
                }

                if (string.Equals(request.Action, "detach", StringComparison.Ordinal))
                {
                    foreach (var snap in beforeSnapshots)
                    {
                        results.Add(new CadManageXrefItemResult
                        {
                            Name = snap.Target.Name,
                            Handle = snap.Handle,
                            XrefType = snap.XrefType,
                            Changed = true,
                            PreviousStatus = snap.PrevStatus,
                            CurrentStatus = "detached",
                            PreviousPath = snap.PrevPath,
                            CurrentPath = null,
                            ResolvedPath = null,
                            TargetIdentityVerified = null,
                            VerificationStatus = "not_applicable",
                        });
                    }
                }
                else
                {
                    using var afterGraph = db.GetHostDwgXrefGraph(true);
                    var afterStatusByBtr = new Dictionary<ObjectId, (XrefStatus Status, string? ResolvedPath)>();
                    for (var i = 0; i < afterGraph.NumNodes; i++)
                    {
                        if (afterGraph.GetXrefNode(i) is XrefGraphNode afterNode && !afterNode.BlockTableRecordId.IsNull)
                        {
                            afterStatusByBtr[afterNode.BlockTableRecordId] = (afterNode.XrefStatus, afterNode.Database?.Filename);
                        }
                    }

                    foreach (var snap in beforeSnapshots)
                    {
                        var curStatus = snap.PrevStatus;
                        string? resolvedPath = null;
                        if (afterStatusByBtr.TryGetValue(snap.Btr.ObjectId, out var afterInfo))
                        {
                            curStatus = AutoCadXrefService.NormalizeXrefStatus(afterInfo.Status);
                            resolvedPath = afterInfo.ResolvedPath;
                        }
                        else if (string.Equals(request.Action, "unload", StringComparison.Ordinal))
                        {
                            curStatus = "unloaded";
                        }

                        results.Add(new CadManageXrefItemResult
                        {
                            Name = snap.Target.Name,
                            Handle = snap.Handle,
                            XrefType = snap.XrefType,
                            Changed = !string.Equals(snap.PrevStatus, curStatus, StringComparison.Ordinal) ||
                                      string.Equals(request.Action, "reload", StringComparison.Ordinal),
                            PreviousStatus = snap.PrevStatus,
                            CurrentStatus = curStatus,
                            PreviousPath = snap.PrevPath,
                            CurrentPath = snap.Btr.PathName ?? snap.PrevPath,
                            ResolvedPath = resolvedPath,
                            TargetIdentityVerified = null,
                            VerificationStatus = "not_applicable",
                        });
                    }
                }

                tr.Commit();
                transactionCommitted = true;
                return null;
            }
            catch (AcadException ex) when (!transactionCommitted)
            {
                tr.Abort();
                var code = ex.ErrorStatus == AcadErrorStatus.FileAccessErr || ex.ErrorStatus == AcadErrorStatus.FileNotFound
                    ? CadErrorCode.XrefFileNotFound
                    : CadErrorCode.DwgUnreadable;
                var http = code == CadErrorCode.XrefFileNotFound ? 404 : 422;
                return CadApiResponse.Fail(
                    code,
                    $"AutoCAD manage_xref '{request.Action}' failed: {ex.Message} ({ex.ErrorStatus}). All mutations in transaction rolled back.",
                    http,
                    retryable: false,
                    outcome: "not_committed",
                    autocadErrorStatus: ex.ErrorStatus.ToString());
            }
            catch when (!transactionCommitted)
            {
                tr.Abort();
                throw;
            }
        }

        private sealed class GraphXrefInfo
        {
            public string Name { get; init; } = string.Empty;
            public ObjectId BtrId { get; init; }
            public XrefStatus NodeStatus { get; init; }
        }

        private sealed class XrefGraphClassification
        {
            public Dictionary<string, GraphXrefInfo> TopLevelByName { get; } =
                new Dictionary<string, GraphXrefInfo>(StringComparer.OrdinalIgnoreCase);

            public Dictionary<string, List<string>> NestedParentsByName { get; } =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        }

        private static bool TryLookupGraphTarget(
            Transaction tr,
            Database db,
            string targetName,
            out GraphXrefInfo? info,
            out CadApiResponse? error)
        {
            error = null;
            var map = BuildXrefGraphClassification(tr, db);
            if (map.TopLevelByName.TryGetValue(targetName, out info))
            {
                if (info.BtrId.IsNull)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.XrefNotFound,
                        $"Xref '{targetName}' has no valid BlockTableRecord.",
                        404,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                return true;
            }

            if (map.NestedParentsByName.TryGetValue(targetName, out var parents))
            {
                info = null;
                error = CadApiResponse.Fail(
                    CadErrorCode.NestedXrefNotMutable,
                    $"Xref '{targetName}' is nested under parent(s) [{string.Join(", ", parents)}] and cannot be mutated from the root host.",
                    409,
                    details: new { xrefName = targetName, parentNames = parents },
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            info = null;
            error = CadApiResponse.Fail(
                CadErrorCode.XrefNotFound,
                $"Top-level xref '{targetName}' was not found in the active document.",
                404,
                retryable: false,
                outcome: "not_started");
            return false;
        }

        private static XrefGraphClassification BuildXrefGraphClassification(Transaction tr, Database db)
        {
            var result = new XrefGraphClassification();
            using var graph = db.GetHostDwgXrefGraph(true);
            var hostNode = graph.HostDrawing;

            for (var i = 0; i < graph.NumNodes; i++)
            {
                if (graph.GetXrefNode(i) is not XrefGraphNode node ||
                    i == 0 ||
                    ReferenceEquals(node, hostNode) ||
                    node.Equals(hostNode) ||
                    ReferenceEquals(node.Database, db) ||
                    node.XrefStatus == XrefStatus.NotAnXref)
                {
                    continue;
                }

                var nodeName = node.Name ?? string.Empty;
                if (string.IsNullOrWhiteSpace(nodeName) &&
                    !node.BlockTableRecordId.IsNull &&
                    tr.GetObject(node.BlockTableRecordId, OpenMode.ForRead) is BlockTableRecord fallbackBtr)
                {
                    nodeName = fallbackBtr.Name ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(nodeName))
                {
                    continue;
                }

                if (!node.IsNested)
                {
                    if (!result.TopLevelByName.ContainsKey(nodeName))
                    {
                        result.TopLevelByName[nodeName] = new GraphXrefInfo
                        {
                            Name = nodeName,
                            BtrId = node.BlockTableRecordId,
                            NodeStatus = node.XrefStatus,
                        };
                    }
                }
                else
                {
                    var parents = new List<string>();
                    for (var p = 0; p < node.NumIn; p++)
                    {
                        if (node.In(p) is XrefGraphNode parentNode && !string.IsNullOrWhiteSpace(parentNode.Name))
                        {
                            parents.Add(parentNode.Name);
                        }
                    }

                    if (!result.NestedParentsByName.TryGetValue(nodeName, out var existingParents))
                    {
                        result.NestedParentsByName[nodeName] = parents;
                    }
                    else
                    {
                        foreach (var pName in parents)
                        {
                            if (!existingParents.Contains(pName, StringComparer.OrdinalIgnoreCase))
                            {
                                existingParents.Add(pName);
                            }
                        }
                    }
                }
            }

            return result;
        }

        private sealed class InspectedChildEdge
        {
            public string ParentDir { get; init; } = string.Empty;
            public string SavedPath { get; init; } = string.Empty;
            public string? ExpectedResolvedPath { get; init; }
        }

        private static bool VerifyInspectedChildEdgesUnchanged(
            Database hostDb,
            IReadOnlyList<InspectedChildEdge> edges,
            out string? changedEdgeDetail)
        {
            changedEdgeDetail = null;
            if (edges == null || edges.Count == 0)
            {
                return true;
            }

            foreach (var edge in edges)
            {
                var currentResolved = ResolveChildXrefPath(
                    hostDb,
                    edge.ParentDir,
                    edge.SavedPath,
                    out var policyRejected,
                    out var policyReason);
                if (policyRejected)
                {
                    changedEdgeDetail = $"child '{edge.SavedPath}' under '{edge.ParentDir}' failed path policy ({policyReason})";
                    return false;
                }

                if (currentResolved != null && !File.Exists(currentResolved))
                {
                    currentResolved = null;
                }

                if (!string.Equals(currentResolved, edge.ExpectedResolvedPath, StringComparison.OrdinalIgnoreCase))
                {
                    changedEdgeDetail =
                        $"child '{edge.SavedPath}' under '{edge.ParentDir}' resolved to '{currentResolved ?? "<unresolved>"}' " +
                        $"(expected '{edge.ExpectedResolvedPath ?? "<unresolved>"}')";
                    return false;
                }
            }

            return true;
        }

        private static CadApiResponse? CheckTransitiveXrefCycle(
            Document hostDoc,
            string targetFullPath,
            out List<AutoCadFileIdentity.InspectedDependencySnapshot> validatedDependencies,
            out List<InspectedChildEdge> validatedEdges)
        {
            var capturedDependencies = new List<AutoCadFileIdentity.InspectedDependencySnapshot>();
            var capturedEdges = new List<InspectedChildEdge>();
            validatedDependencies = capturedDependencies;
            validatedEdges = capturedEdges;
            var recordedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (hostDoc.IsNamedDrawing &&
                !string.IsNullOrWhiteSpace(hostDoc.Name) &&
                AutoCadFileIdentity.AreSameFile(hostDoc.Name, targetFullPath))
            {
                return CadApiResponse.Fail(
                    CadErrorCode.XrefCycleDetected,
                    $"Attaching or repathing '{targetFullPath}' creates a direct circular self-reference back to host drawing '{hostDoc.Name}'.",
                    409,
                    retryable: false,
                    outcome: "not_started");
            }

            var hostIdentityKey = hostDoc.IsNamedDrawing &&
                                  !string.IsNullOrWhiteSpace(hostDoc.Name) &&
                                  AutoCadFileIdentity.TryGetOpenFileIdentity(hostDoc.Name, out var hostWinId, out _)
                ? hostWinId.IdentityKey
                : null;

            var activeAncestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var verifiedAcyclic = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stageCounter = 0;

            var tempRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "rook",
                "cad_cycle",
                Guid.NewGuid().ToString("N"));

            CadApiResponse? Visit(string currentPath, int depth)
            {
                if (depth > 1 &&
                    !AutoCadFileIdentity.TryValidateLocalDwgPath(currentPath, out currentPath, out _, "childXrefPath"))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefCycleDetected,
                        $"Could not complete transitive xref cycle check: reachable child xref path '{currentPath}' violates local-path policy (fail-closed).",
                        409,
                        details: new { reason = "xref_cycle_check_incomplete", path = currentPath, depth },
                        retryable: false,
                        outcome: "not_started");
                }

                if (!File.Exists(currentPath))
                {
                    if (depth == 1)
                    {
                        return CadApiResponse.Fail(
                            CadErrorCode.XrefFileNotFound,
                            $"Target xref DWG '{currentPath}' no longer exists.",
                            404,
                            retryable: false,
                            outcome: "not_started");
                    }

                    return null;
                }

                string nodeKey;
                if (AutoCadFileIdentity.TryGetOpenFileIdentity(currentPath, out var curId, out _))
                {
                    nodeKey = curId.IdentityKey;
                }
                else
                {
                    nodeKey = "path:" + currentPath.ToUpperInvariant();
                }

                if (hostIdentityKey != null && string.Equals(nodeKey, hostIdentityKey, StringComparison.OrdinalIgnoreCase))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefCycleDetected,
                        $"Circular xref dependency detected: '{currentPath}' references host drawing '{hostDoc.Name}' (depth {depth}).",
                        409,
                        retryable: false,
                        outcome: "not_started");
                }

                if (!activeAncestors.Add(nodeKey))
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefCycleDetected,
                        $"Circular xref dependency detected inside '{currentPath}' (depth {depth}).",
                        409,
                        retryable: false,
                        outcome: "not_started");
                }

                var currentDir = Path.GetDirectoryName(currentPath) ?? string.Empty;
                var verifiedCacheKey = nodeKey + "|" + currentDir.ToUpperInvariant();

                try
                {
                    var stagedPath = Path.Combine(tempRoot, $"d{depth}_{++stageCounter}.dwg");
                    if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                        currentPath,
                        stagedPath,
                        out var snapshotId,
                        out var headerBytes,
                        out var snapErr))
                    {
                        if (depth == 1 && snapErr != null)
                        {
                            return snapErr;
                        }

                        return CadApiResponse.Fail(
                            CadErrorCode.XrefCycleDetected,
                            $"Could not complete transitive xref cycle check at '{currentPath}' (fail-closed).",
                            409,
                            details: new { reason = "xref_cycle_check_incomplete", path = currentPath, depth },
                            retryable: false,
                            outcome: "not_started");
                    }

                    if (recordedPaths.Add(currentPath))
                    {
                        capturedDependencies.Add(new AutoCadFileIdentity.InspectedDependencySnapshot
                        {
                            FullPath = currentPath,
                            Identity = snapshotId,
                        });
                    }

                    if (verifiedAcyclic.Contains(verifiedCacheKey))
                    {
                        return null;
                    }

                    var headerProbe = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(headerBytes);
                    if (!AutoCadFileIdentity.ValidateCodePageGate(headerProbe, allowLossyCodePageConversion: false, out var cpErr))
                    {
                        if (depth == 1 && cpErr != null)
                        {
                            return cpErr;
                        }

                        return CadApiResponse.Fail(
                            CadErrorCode.XrefCycleDetected,
                            $"Cycle check could not safely inspect legacy code page for reachable child xref '{currentPath}' (fail-closed).",
                            409,
                            details: new { reason = "xref_cycle_check_incomplete", path = currentPath, depth },
                            retryable: false,
                            outcome: "not_started");
                    }

                    var childPaths = new List<string>();
                    var prevWorking = HostApplicationServices.WorkingDatabase;
                    try
                    {
                        using var childDb = new Database(buildDefaultDrawing: false, noDocument: true);
                        childDb.ReadDwgFile(stagedPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                        childDb.CloseInput(true);
                        HostApplicationServices.WorkingDatabase = childDb;

                        using var tr = childDb.TransactionManager.StartTransaction();
                        if (tr.GetObject(childDb.BlockTableId, OpenMode.ForRead) is BlockTable bt)
                        {
                            foreach (ObjectId btrId in bt)
                            {
                                if (btrId.IsNull || btrId.IsErased || tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr || !btr.IsFromExternalReference)
                                {
                                    continue;
                                }

                                if (btr.IsFromOverlayReference)
                                {
                                    continue;
                                }

                                var childSaved = btr.PathName ?? string.Empty;
                                if (string.IsNullOrWhiteSpace(childSaved))
                                {
                                    continue;
                                }

                                var resolvedChild = ResolveChildXrefPath(
                                    childDb,
                                    currentDir,
                                    childSaved,
                                    out var policyRejected,
                                    out var policyReason);
                                if (policyRejected)
                                {
                                    return CadApiResponse.Fail(
                                        CadErrorCode.XrefCycleDetected,
                                        $"Could not complete transitive xref cycle check: reachable child xref path '{childSaved}' violates local-path policy ({policyReason}).",
                                        409,
                                        details: new { reason = "xref_cycle_check_incomplete", path = childSaved, policyReason, depth },
                                        retryable: false,
                                        outcome: "not_started");
                                }

                                if (resolvedChild != null && !File.Exists(resolvedChild))
                                {
                                    resolvedChild = null;
                                }

                                capturedEdges.Add(new InspectedChildEdge
                                {
                                    ParentDir = currentDir,
                                    SavedPath = childSaved,
                                    ExpectedResolvedPath = resolvedChild,
                                });

                                if (resolvedChild == null)
                                {
                                    continue;
                                }

                                if (depth >= MaxCycleCheckDepth)
                                {
                                    return CadApiResponse.Fail(
                                        CadErrorCode.XrefCycleDetected,
                                        $"Transitive xref cycle check exceeded maximum depth ({MaxCycleCheckDepth}) with unwalked child '{resolvedChild}' (fail-closed).",
                                        409,
                                        details: new
                                        {
                                            reason = "xref_cycle_check_incomplete",
                                            maxDepth = MaxCycleCheckDepth,
                                            unwalkedChildPath = resolvedChild,
                                        },
                                        retryable: false,
                                        outcome: "not_started");
                                }

                                childPaths.Add(resolvedChild);
                            }
                        }

                        tr.Commit();
                    }
                    catch (AcadException ex)
                    {
                        return CadApiResponse.Fail(
                            CadErrorCode.XrefCycleDetected,
                            $"Could not complete transitive xref cycle check reading '{currentPath}': {ex.Message} ({ex.ErrorStatus}).",
                            409,
                            details: new { reason = "xref_cycle_check_incomplete", path = currentPath, depth },
                            retryable: false,
                            outcome: "not_started",
                            autocadErrorStatus: ex.ErrorStatus.ToString());
                    }
                    finally
                    {
                        HostApplicationServices.WorkingDatabase = prevWorking;
                    }

                    foreach (var nextChild in childPaths)
                    {
                        var err = Visit(nextChild, depth + 1);
                        if (err != null)
                        {
                            return err;
                        }
                    }

                    verifiedAcyclic.Add(verifiedCacheKey);
                    return null;
                }
                finally
                {
                    activeAncestors.Remove(nodeKey);
                }
            }

            try
            {
                var err = Visit(targetFullPath, 1);
                if (err == null && validatedDependencies.Count == 0)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.XrefCycleDetected,
                        $"Transitive xref cycle check did not record a verified target snapshot for '{targetFullPath}'.",
                        409,
                        details: new { reason = "xref_cycle_check_incomplete", path = targetFullPath },
                        retryable: false,
                        outcome: "not_started");
                }

                return err;
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(tempRoot);
            }
        }

        private static string? ResolveChildXrefPath(
            Database db,
            string parentDir,
            string savedPath,
            out bool policyRejected,
            out string? policyReason)
        {
            if (AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                parentDir,
                savedPath,
                out var validatedCandidate,
                out policyRejected,
                out policyReason))
            {
                if (!string.IsNullOrEmpty(validatedCandidate) && File.Exists(validatedCandidate))
                {
                    return validatedCandidate;
                }
            }
            else if (policyRejected)
            {
                return null;
            }

            try
            {
                var found = HostApplicationServices.Current.FindFile(savedPath, db, FindFileHint.XRefDrawing);
                if (string.IsNullOrWhiteSpace(found))
                {
                    return null;
                }

                if (!AutoCadFileIdentity.TryValidateLocalDwgPath(found, out var validFound, out var err, "childXrefPath"))
                {
                    policyRejected = true;
                    policyReason = err?.Message;
                    return null;
                }

                return validFound;
            }
            catch
            {
                return null;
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
