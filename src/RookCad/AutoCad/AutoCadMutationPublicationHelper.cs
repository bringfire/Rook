using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;

namespace RookCad.AutoCad
{
    internal static class AutoCadMutationPublicationHelper
    {
        private sealed class FrozenXrefRecord
        {
            public ObjectId BtrId { get; init; }

            public string BtrName { get; init; } = string.Empty;

            public string SavedPath { get; init; } = string.Empty;

            public bool IsRelative { get; init; }

            public string? ResolvedOriginalPath { get; init; }

            public WindowsFileIdentity? FrozenTargetIdentity { get; init; }
        }

        internal sealed class WorkingDatabaseScope : IDisposable
        {
            private readonly Database previous;
            private bool disposed;

            public WorkingDatabaseScope(Database target)
            {
                previous = HostApplicationServices.WorkingDatabase;
                HostApplicationServices.WorkingDatabase = target;
            }

            public void Dispose()
            {
                if (!disposed)
                {
                    disposed = true;
                    HostApplicationServices.WorkingDatabase = previous;
                }
            }
        }

        public static bool ValidateTemplateEmptyIfUndefinedUnits(
            Database templateDb,
            out CadApiResponse? error)
        {
            error = null;
            using var tr = templateDb.TransactionManager.StartTransaction();
            if (tr.GetObject(templateDb.BlockTableId, OpenMode.ForRead) is not BlockTable bt)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    "Template BlockTable could not be opened for unit compatibility check.",
                    422,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            foreach (ObjectId btrId in bt)
            {
                if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr ||
                    btr.IsFromExternalReference ||
                    btr.IsFromOverlayReference)
                {
                    continue;
                }

                foreach (ObjectId entId in btr)
                {
                    if (tr.GetObject(entId, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                    {
                        continue;
                    }

                    // Mandatory PaperSpace overall layout viewport is AutoCAD's empty-layout sentinel.
                    if (btr.IsLayout &&
                        !string.Equals(btr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase) &&
                        IsPaperSpaceOverallViewport(tr, ent))
                    {
                        continue;
                    }

                    error = CadApiResponse.Fail(
                        CadErrorCode.InvalidRequest,
                        $"Template uses Undefined Insunits but contains geometry in '{btr.Name}' ({ent.GetType().Name}); set explicit template Insunits before exporting.",
                        400,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }
            }

            tr.Commit();
            return true;
        }

        public static bool IsPaperSpaceOverallViewport(Transaction tr, Entity ent)
        {
            if (ent is not Viewport vp)
            {
                return false;
            }

            if (vp.Number == 1)
            {
                return true;
            }

            // Unactivated side-database layouts created via Layout.Initialize() leave the
            // mandatory PaperSpace overall viewport at Number == -1 until interactive activation;
            // AutoCAD stores it at index 0 of Layout.GetViewports().
            if (!vp.OwnerId.IsNull &&
                tr.GetObject(vp.OwnerId, OpenMode.ForRead) is BlockTableRecord ownerBtr &&
                ownerBtr.IsLayout &&
                !string.Equals(ownerBtr.Name, BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase) &&
                !ownerBtr.LayoutId.IsNull &&
                tr.GetObject(ownerBtr.LayoutId, OpenMode.ForRead) is Layout layout)
            {
                using var vpIds = layout.GetViewports();
                if (vpIds != null && vpIds.Count > 0 && vpIds[0] == vp.ObjectId)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool TryValidateAndRebaseXrefs(
            Database db,
            string originalOwnerDir,
            string finalOwnerDir,
            IReadOnlyCollection<string> plannedDestinationPaths,
            out CadApiResponse? error)
        {
            error = null;
            var batchDestSet = new HashSet<string>(plannedDestinationPaths, StringComparer.OrdinalIgnoreCase);
            var batchDestIdentities = new List<WindowsFileIdentity>();
            foreach (var dest in plannedDestinationPaths)
            {
                if (File.Exists(dest) &&
                    AutoCadFileIdentity.TryGetOpenFileIdentity(dest, out var destId, out _))
                {
                    batchDestIdentities.Add(destId);
                }
            }

            var isRelocated = !string.Equals(
                Path.GetFullPath(originalOwnerDir).TrimEnd('\\', '/'),
                Path.GetFullPath(finalOwnerDir).TrimEnd('\\', '/'),
                StringComparison.OrdinalIgnoreCase);

            var xrefs = new List<FrozenXrefRecord>();
            using (var tr = db.TransactionManager.StartTransaction())
            {
                if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable bt)
                {
                    foreach (ObjectId btrId in bt)
                    {
                        if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr ||
                            (!btr.IsFromExternalReference && !btr.IsFromOverlayReference))
                        {
                            continue;
                        }

                        var savedPath = btr.PathName ?? string.Empty;
                        var isRelative = !string.IsNullOrWhiteSpace(savedPath) && !Path.IsPathRooted(savedPath);
                        string? resolvedOrig = null;
                        WindowsFileIdentity? frozenId = null;

                        if (!string.IsNullOrWhiteSpace(savedPath))
                        {
                            if (!AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                                originalOwnerDir,
                                savedPath,
                                out var candidate,
                                out var policyRejected,
                                out var policyReason))
                            {
                                if (policyRejected && isRelocated && isRelative)
                                {
                                    error = CadApiResponse.Fail(
                                        CadErrorCode.InvalidPathPolicy,
                                        $"Relocated relative xref '{btr.Name}' ('{savedPath}') violates local path policy from '{originalOwnerDir}': {policyReason}",
                                        400,
                                        retryable: false,
                                        outcome: "not_started");
                                    return false;
                                }

                                // Policy-rejected (e.g., UNC/reparse/DOS-reserved) or unresolvable candidate:
                                // never probe the filesystem via TryGetOpenFileIdentity/CreateFileW.
                            }
                            else if (!string.IsNullOrEmpty(candidate))
                            {
                                resolvedOrig = candidate;

                                // Unconditional check against every planned destination path in the batch.
                                if (batchDestSet.Contains(candidate))
                                {
                                    error = CadApiResponse.Fail(
                                        CadErrorCode.InvalidRequest,
                                        $"Referenced xref '{btr.Name}' ('{savedPath}') targets '{candidate}', which is overwritten by this operation.",
                                        400,
                                        retryable: false,
                                        outcome: "not_started");
                                    return false;
                                }

                                if (AutoCadFileIdentity.TryGetOpenFileIdentity(candidate, out var targetId, out _))
                                {
                                    frozenId = targetId;
                                    foreach (var bId in batchDestIdentities)
                                    {
                                        if (targetId.SameFileAs(bId))
                                        {
                                            error = CadApiResponse.Fail(
                                                CadErrorCode.InvalidRequest,
                                                $"Referenced xref '{btr.Name}' resolves to a file identity overwritten by this operation.",
                                                400,
                                                retryable: false,
                                                outcome: "not_started");
                                            return false;
                                        }
                                    }
                                }
                            }
                        }

                        xrefs.Add(new FrozenXrefRecord
                        {
                            BtrId = btrId,
                            BtrName = btr.Name ?? string.Empty,
                            SavedPath = savedPath,
                            IsRelative = isRelative,
                            ResolvedOriginalPath = resolvedOrig,
                            FrozenTargetIdentity = frozenId,
                        });
                    }
                }

                if (isRelocated)
                {
                    foreach (var xr in xrefs)
                    {
                        if (!xr.IsRelative)
                        {
                            continue;
                        }

                        if (string.IsNullOrEmpty(xr.ResolvedOriginalPath))
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Cannot relocate DWG containing unresolvable relative xref '{xr.BtrName}' ('{xr.SavedPath}').",
                                400,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }

                        if (!AutoCadFileIdentity.TryComputeRelativePath(
                            finalOwnerDir,
                            xr.ResolvedOriginalPath!,
                            out var rebasedRelPath,
                            out _))
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Cannot rebase relative xref '{xr.BtrName}' ('{xr.SavedPath}') from '{originalOwnerDir}' to '{finalOwnerDir}' (cross-volume or invalid path).",
                                400,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }

                        // Verify rebased path resolves from finalOwnerDir back to the exact original target & identity.
                        var rebasedResolved = Path.GetFullPath(rebasedRelPath, finalOwnerDir);
                        if (!string.Equals(rebasedResolved, xr.ResolvedOriginalPath, StringComparison.OrdinalIgnoreCase))
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Rebased relative xref '{xr.BtrName}' resolved to '{rebasedResolved}' instead of original '{xr.ResolvedOriginalPath}'.",
                                400,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }

                        if (xr.FrozenTargetIdentity.HasValue)
                        {
                            if (!AutoCadFileIdentity.TryGetOpenFileIdentity(rebasedResolved, out var currentTargetId, out _) ||
                                !currentTargetId.SameFileAs(xr.FrozenTargetIdentity.Value))
                            {
                                error = CadApiResponse.Fail(
                                    CadErrorCode.InvalidRequest,
                                    $"Rebased relative xref '{xr.BtrName}' target identity under '{finalOwnerDir}' no longer matches frozen target '{xr.ResolvedOriginalPath}'.",
                                    400,
                                    retryable: false,
                                    outcome: "not_started");
                                return false;
                            }
                        }
                        else
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.InvalidRequest,
                                $"Cannot relocate DWG containing unresolved or inaccessible relative xref '{xr.BtrName}' ('{xr.SavedPath}') at '{xr.ResolvedOriginalPath}'.",
                                400,
                                retryable: false,
                                outcome: "not_started");
                            return false;
                        }

                        if (tr.GetObject(xr.BtrId, OpenMode.ForWrite) is BlockTableRecord writeBtr)
                        {
                            writeBtr.PathName = rebasedRelPath;
                        }
                    }
                }

                tr.Commit();
            }

            return true;
        }

        public static bool ValidateDatabaseStringsForLegacyOutput(
            Database db,
            DwgVersion saveVersion,
            DwgHeaderProbeResult? sourceHeader,
            bool allowLossy,
            List<string> warnings,
            out int windowsCodePage,
            out int? expectedCodePageId,
            out CadApiResponse? error)
        {
            error = null;
            if (!AutoCadFileIdentity.TryResolveLegacyOutputCodePage(
                saveVersion,
                sourceHeader,
                out windowsCodePage,
                out expectedCodePageId,
                out error))
            {
                return false;
            }

            if (!AutoCadFileIdentity.IsLegacyVersion(saveVersion))
            {
                return true;
            }

            var strings = CollectAllPersistableDatabaseStrings(db);
            if (!AutoCadFileIdentity.TryValidateStringsForCodePage(strings, windowsCodePage, out var badSample))
            {
                if (!allowLossy)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.CodePageConversionUnavailable,
                        $"Writing legacy DWG format '{AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion)}' (Windows CP {windowsCodePage}) would lose non-representable characters (e.g. '{badSample}'). Pass allowLossyCodePageConversion=true or choose a Unicode version (ac1021+).",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                warnings.Add($"Legacy target '{AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(saveVersion)}' (CP {windowsCodePage}) required lossy character conversion (e.g. '{badSample}').");
            }

            return true;
        }

        private static List<string> CollectAllPersistableDatabaseStrings(Database db)
        {
            var strings = new List<string>();
            using var tr = db.TransactionManager.StartTransaction();

            void CollectTableNames(ObjectId tableId)
            {
                if (tableId.IsNull || tr.GetObject(tableId, OpenMode.ForRead) is not SymbolTable tbl)
                {
                    return;
                }

                foreach (ObjectId id in tbl)
                {
                    if (tr.GetObject(id, OpenMode.ForRead) is SymbolTableRecord rec)
                    {
                        if (!string.IsNullOrEmpty(rec.Name))
                        {
                            strings.Add(rec.Name);
                        }

                        CollectXDataStrings(rec.XData, strings);
                    }
                }
            }

            CollectTableNames(db.LayerTableId);
            CollectTableNames(db.LinetypeTableId);
            CollectTableNames(db.TextStyleTableId);
            CollectTableNames(db.RegAppTableId);
            CollectTableNames(db.DimStyleTableId);
            CollectTableNames(db.ViewTableId);
            CollectTableNames(db.UcsTableId);
            CollectTableNames(db.ViewportTableId);

            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable bt)
            {
                foreach (ObjectId btrId in bt)
                {
                    if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(btr.Name))
                    {
                        strings.Add(btr.Name);
                    }

                    CollectXDataStrings(btr.XData, strings);

                    foreach (ObjectId entId in btr)
                    {
                        if (tr.GetObject(entId, OpenMode.ForRead) is not Entity ent || ent.IsErased)
                        {
                            continue;
                        }

                        CollectXDataStrings(ent.XData, strings);
                        switch (ent)
                        {
                            case DBText txt:
                                if (!string.IsNullOrEmpty(txt.TextString)) strings.Add(txt.TextString);
                                break;
                            case MText mtxt:
                                if (!string.IsNullOrEmpty(mtxt.Text)) strings.Add(mtxt.Text);
                                if (!string.IsNullOrEmpty(mtxt.Contents)) strings.Add(mtxt.Contents);
                                break;
                            case BlockReference bref:
                                foreach (ObjectId attId in bref.AttributeCollection)
                                {
                                    if (tr.GetObject(attId, OpenMode.ForRead) is AttributeReference att && !att.IsErased)
                                    {
                                        CollectXDataStrings(att.XData, strings);
                                        if (!string.IsNullOrEmpty(att.Tag)) strings.Add(att.Tag);
                                        if (!string.IsNullOrEmpty(att.TextString)) strings.Add(att.TextString);
                                    }
                                }
                                break;
                            case Polyline2d poly2d:
                                foreach (ObjectId vId in poly2d)
                                {
                                    if (!vId.IsNull && !vId.IsErased && tr.GetObject(vId, OpenMode.ForRead) is DBObject vtx2d && !vtx2d.IsErased)
                                    {
                                        CollectXDataStrings(vtx2d.XData, strings);
                                    }
                                }
                                break;
                            case Polyline3d poly3d:
                                foreach (ObjectId vId in poly3d)
                                {
                                    if (!vId.IsNull && !vId.IsErased && tr.GetObject(vId, OpenMode.ForRead) is DBObject vtx3d && !vtx3d.IsErased)
                                    {
                                        CollectXDataStrings(vtx3d.XData, strings);
                                    }
                                }
                                break;
                        }
                    }
                }
            }

            tr.Commit();
            return strings;
        }

        private static void CollectXDataStrings(ResultBuffer? buffer, List<string> target)
        {
            if (buffer == null)
            {
                return;
            }

            foreach (TypedValue tv in buffer)
            {
                if ((tv.TypeCode == (int)DxfCode.ExtendedDataAsciiString ||
                     tv.TypeCode == (int)DxfCode.ExtendedDataRegAppName) &&
                    tv.Value is string s &&
                    !string.IsNullOrEmpty(s))
                {
                    target.Add(s);
                }
            }
        }

        public static bool TryRunMandatoryVerificationGate(
            string stagedBuildPath,
            string verifyCopyPath,
            string verifyAdtPath,
            DwgVersion expectedSaveVersion,
            int? expectedLegacyCodePageId,
            int maxAuditLines,
            out CadRecoverVerificationInfo verificationInfo,
            out CadApiResponse? error)
        {
            verificationInfo = new CadRecoverVerificationInfo
            {
                Requested = true,
                Verified = false,
                ReportStatus = "failed",
            };
            error = null;

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(verifyCopyPath)!);
                File.Copy(stagedBuildPath, verifyCopyPath, overwrite: true);

                var verifyHeaderBytes = AutoCadFileIdentity.ReadHeaderBytes(verifyCopyPath);
                var verifyHeader = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(verifyHeaderBytes);

                var expectedTag = AutoCadFileIdentity.MapDwgVersionEnumToHeaderTag(expectedSaveVersion);
                if (!string.Equals(verifyHeader.RawHeaderTag, expectedTag, StringComparison.Ordinal))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.DwgVerificationFailed,
                        $"Verification failed for '{stagedBuildPath}': expected header '{expectedTag}', found '{verifyHeader.RawHeaderTag ?? "unknown"}'.",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                if (!verifyHeader.IsUnicodeFormat && expectedLegacyCodePageId.HasValue)
                {
                    var expectedCpSupported = AutoCadFileIdentity.TryMapLegacyCodePageIdToWindowsCodePage(
                        expectedLegacyCodePageId.Value,
                        out var expectedWindowsCp);
                    if (!verifyHeader.CodePageSupported ||
                        !expectedCpSupported ||
                        !verifyHeader.WindowsCodePage.HasValue ||
                        verifyHeader.WindowsCodePage.Value != expectedWindowsCp)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.DwgVerificationFailed,
                            $"Verification failed for legacy DWG '{stagedBuildPath}': expected Windows code page {expectedWindowsCp} (ID {expectedLegacyCodePageId.Value}), found CP {verifyHeader.WindowsCodePage?.ToString() ?? "null"} (ID {verifyHeader.HeaderCodePageId?.ToString() ?? "null"}).",
                            422,
                            retryable: false,
                            outcome: "not_committed");
                        return false;
                    }
                }

                if (!AutoCadFileIdentity.ValidateCodePageGate(verifyHeader, allowLossyCodePageConversion: false, out var cpGateErr))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.DwgVerificationFailed,
                        cpGateErr?.Message ?? "Verification output failed NLS code-page gate.",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                using var verifyDb = new Database(buildDefaultDrawing: false, noDocument: true);
                verifyDb.ReadDwgFile(verifyCopyPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                verifyDb.CloseInput(true);

                using (new WorkingDatabaseScope(verifyDb))
                {
                    var needsRecovery = verifyDb.NeedsRecovery;
                    var verifyAudit = AutoCadDwgHealthService.RunIsolatedAuditAndParse(
                        verifyDb,
                        verifyAdtPath,
                        fixErrors: false,
                        maxAuditLines);

                    verificationInfo = new CadRecoverVerificationInfo
                    {
                        Requested = true,
                        Verified = !needsRecovery &&
                                   string.Equals(verifyAudit.ReportStatus, "parsed", StringComparison.Ordinal) &&
                                   (verifyAudit.TotalErrorsFound ?? -1) == 0,
                        NeedsRecovery = needsRecovery,
                        RawHeaderTag = verifyHeader.RawHeaderTag,
                        RawHeaderHex = verifyHeader.RawHeaderHex,
                        TotalErrorsFound = verifyAudit.TotalErrorsFound,
                        ReportStatus = verifyAudit.ReportStatus,
                    };

                    if (!verificationInfo.Verified)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.DwgVerificationFailed,
                            $"Verification audit refused publication of '{stagedBuildPath}' " +
                            $"(NeedsRecovery={needsRecovery}, ReportStatus={verifyAudit.ReportStatus}, Errors={verifyAudit.TotalErrorsFound?.ToString() ?? "null"}).",
                            422,
                            details: new
                            {
                                needsRecovery,
                                rawHeaderTag = verifyHeader.RawHeaderTag,
                                reportStatus = verifyAudit.ReportStatus,
                                totalErrorsFound = verifyAudit.TotalErrorsFound,
                            },
                            retryable: false,
                            outcome: "not_committed");
                        return false;
                    }
                }

                return true;
            }
            catch (System.Exception ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.DwgVerificationFailed,
                    $"Isolated verification failed for '{stagedBuildPath}': {ex.Message}",
                    422,
                    retryable: false,
                    outcome: "not_committed");
                return false;
            }
        }

        public static bool TryApplyXDataToEntity(
            Database db,
            Transaction tr,
            Entity entity,
            string regAppName,
            IReadOnlyList<KeyValuePair<string, string>>? mandatoryProvenance,
            IReadOnlyList<KeyValuePair<string, string>>? userPairs,
            bool removeOnly,
            bool failOnOversized,
            Encoding? targetEncoding,
            List<string> warnings,
            out string? errorMessage)
        {
            errorMessage = null;

            if (tr.GetObject(db.RegAppTableId, OpenMode.ForRead) is not RegAppTable regTable)
            {
                errorMessage = "RegAppTable unavailable in target database.";
                return false;
            }

            if (removeOnly)
            {
                if (!regTable.Has(regAppName))
                {
                    return true;
                }

                // Replacing with only ExtendedDataRegAppName clears ONLY that app's XData, preserving sibling apps.
                using var clearBuf = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, regAppName));
                entity.XData = clearBuf;
                return true;
            }

            if (!regTable.Has(regAppName))
            {
                regTable.UpgradeOpen();
                var regRec = new RegAppTableRecord { Name = regAppName };
                regTable.Add(regRec);
                tr.AddNewlyCreatedDBObject(regRec, true);
            }

            var siblingBytes = AutoCadSlice4aHelpers.EstimateResultBufferXDataBytes(entity.XData, regAppName);
            if (!AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                regAppName,
                mandatoryProvenance,
                userPairs,
                siblingBytes,
                failOnOversized,
                targetEncoding,
                out var encodedItems,
                out var xdataWarnings,
                out errorMessage))
            {
                return false;
            }

            if (xdataWarnings.Count > 0)
            {
                warnings.AddRange(xdataWarnings);
            }

            var typedValues = new List<TypedValue>(encodedItems.Count + 1)
            {
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, regAppName),
            };
            foreach (var item in encodedItems)
            {
                typedValues.Add(new TypedValue((int)DxfCode.ExtendedDataAsciiString, item));
            }

            using var rb = new ResultBuffer(typedValues.ToArray());
            entity.XData = rb;
            return true;
        }

        public static bool TryWriteManifest(string manifestPath, object manifestPayload, out string? errorMessage)
        {
            errorMessage = null;
            string? tmpPath = null;
            try
            {
                var dir = Path.GetDirectoryName(manifestPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = JsonSerializer.Serialize(manifestPayload, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true,
                });
                tmpPath = $"{manifestPath}.tmp.{Guid.NewGuid().ToString("N").Substring(0, 8)}";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                File.Move(tmpPath, manifestPath, overwrite: true);
                tmpPath = null;
                return true;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(tmpPath))
                {
                    try
                    {
                        if (File.Exists(tmpPath))
                        {
                            File.Delete(tmpPath);
                        }
                    }
                    catch
                    {
                    }
                }

                errorMessage = ex.Message;
                return false;
            }
        }

        public static void WriteManifestQuietly(string manifestPath, object manifestPayload)
        {
            TryWriteManifest(manifestPath, manifestPayload, out _);
        }
    }
}
