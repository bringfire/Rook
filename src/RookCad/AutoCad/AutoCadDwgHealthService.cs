using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Rook.Cad;
using AcadException = Autodesk.AutoCAD.Runtime.Exception;
using AcadErrorStatus = Autodesk.AutoCAD.Runtime.ErrorStatus;

namespace RookCad.AutoCad
{
    internal sealed class AutoCadDwgHealthService
    {
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(30);
        private const int MaxProxyScanNodes = 100_000;
        private const long MaxProxyScanMs = 3000;

        private static readonly Regex TotalErrorsRegex = new Regex(
            @"Total\s+errors\s+found\s+(\d+)\s+fixed\s+(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ObjectsAuditedRegex = new Regex(
            @"(\d+)\s+objects\s+audited",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ErasedObjectsRegex = new Regex(
            @"Erased\s+(\d+)\s+objects",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly AutoCadApiDispatcher dispatcher;

        public AutoCadDwgHealthService(AutoCadApiDispatcher dispatcher)
        {
            this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public CadApiResponse CheckHealth(CadDwgHealthRequest request)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (!string.IsNullOrWhiteSpace(request.FilePath))
            {
                return CheckFileHealth(request);
            }

            return CheckEditorHealth(request);
        }

        private CadApiResponse CheckFileHealth(CadDwgHealthRequest request)
        {
            if (!AutoCadFileIdentity.TryValidateLocalDwgPath(
                request.FilePath,
                out var fullPath,
                out var pathError,
                "filePath"))
            {
                return pathError!;
            }

            var originalSourceDir = Path.GetDirectoryName(fullPath) ?? string.Empty;
            var stem = Path.GetFileNameWithoutExtension(fullPath);
            var healthStageDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Temp",
                "rook",
                "cad_health",
                Guid.NewGuid().ToString("N"));
            var stagedPath = Path.Combine(healthStageDir, stem + ".dwg");
            var executionStarted = 0;

            try
            {
                if (!AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                    fullPath,
                    stagedPath,
                    out var snapshotIdentity,
                    out var headerBytes,
                    out var snapError))
                {
                    return snapError!;
                }

                var headerInfo = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(headerBytes);
                if (!AutoCadFileIdentity.ValidateCodePageGate(
                    headerInfo,
                    request.AllowLossyCodePageConversion,
                    out var cpError))
                {
                    return cpError!;
                }

                try
                {
                    return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                        () =>
                        {
                            Interlocked.Exchange(ref executionStarted, 1);
                            try
                            {
                                return ExecuteFileHealthOnUiThread(
                                    request,
                                    fullPath,
                                    originalSourceDir,
                                    stagedPath,
                                    snapshotIdentity,
                                    headerInfo);
                            }
                            finally
                            {
                                TryDeleteDirectoryQuietly(healthStageDir);
                            }
                        },
                        HealthTimeout).GetAwaiter().GetResult();
                }
                catch (CadDispatchTimeoutException ex)
                {
                    var isBeforeStart = ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted;
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD DWG health check timed out: {ex.Message}",
                        503,
                        retryable: true,
                        outcome: isBeforeStart ? "not_started" : "indeterminate",
                        recommendedNextStep: isBeforeStart
                            ? null
                            : "The read-only DWG health check already started and may still be running on AutoCAD's UI thread; wait briefly before retrying so you do not queue duplicate audits.");
                }
                catch (TimeoutException ex)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.AutoCadOperationTimeout,
                        $"AutoCAD DWG health check timed out: {ex.Message}",
                        503,
                        retryable: true,
                        outcome: "not_started");
                }
            }
            finally
            {
                if (Volatile.Read(ref executionStarted) == 0)
                {
                    TryDeleteDirectoryQuietly(healthStageDir);
                }
            }
        }

        private static CadApiResponse ExecuteFileHealthOnUiThread(
            CadDwgHealthRequest request,
            string fullPath,
            string originalSourceDir,
            string stagedPath,
            WindowsFileIdentity snapshotIdentity,
            DwgHeaderProbeResult headerInfo)
        {
            var matchedDoc = FindOpenDocumentByPathOrIdentity(fullPath, snapshotIdentity, out var docSummary);
            var warnings = new List<string>();
            var recommendedActions = new List<string>();

            if (matchedDoc != null)
            {
                warnings.Add(
                    "Target DWG is currently open in AutoCAD; disk bytes snapshot was inspected instead of unsaved editor state.");
            }

            using var db = new Database(buildDefaultDrawing: false, noDocument: true);
            try
            {
                db.ReadDwgFile(stagedPath, FileOpenMode.OpenForReadAndAllShare, allowCPConversion: true, string.Empty);
                db.CloseInput(true);
            }
            catch (AcadException ex)
            {
                if (ex.ErrorStatus == AcadErrorStatus.FileSharingViolation)
                {
                    return CadApiResponse.Fail(
                        CadErrorCode.FileLocked,
                        $"DWG file '{fullPath}' could not be opened due to a file sharing violation.",
                        409,
                        retryable: true,
                        outcome: "not_committed",
                        autocadErrorStatus: ex.ErrorStatus.ToString());
                }

                return CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    $"AutoCAD failed to read staged DWG '{fullPath}': {ex.Message} ({ex.ErrorStatus}).",
                    422,
                    retryable: false,
                    outcome: "not_committed",
                    autocadErrorStatus: ex.ErrorStatus.ToString());
            }

            var prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = db;

                var needsRecovery = db.NeedsRecovery;
                var versions = new CadDwgVersionsInfo
                {
                    RawHeaderTag = headerInfo.RawHeaderTag,
                    RawHeaderHex = headerInfo.RawHeaderHex,
                    RawHeaderFamily = headerInfo.RawHeaderFamily,
                    OriginalFileVersion = db.OriginalFileVersion.ToString(),
                    LastSavedAsVersion = db.LastSavedAsVersion.ToString(),
                    HeaderCodePageId = headerInfo.HeaderCodePageId,
                    WindowsCodePage = headerInfo.WindowsCodePage,
                    ApproxNumObjects = db.ApproxNumObjects,
                };

                CadDwgAuditInfo auditInfo;
                if (request.IncludeAudit)
                {
                    var expectedAdt = Path.ChangeExtension(stagedPath, ".adt");
                    auditInfo = RunIsolatedAuditAndParse(db, expectedAdt, fixErrors: false, request.MaxAuditLines);
                }
                else
                {
                    auditInfo = CreateSkippedAuditInfo("skipped");
                }

                var fontsInfo = request.IncludeFonts
                    ? InspectFonts(db, originalSourceDir, request.MaxFonts)
                    : CreateSkippedFontsInfo();

                var proxiesInfo = request.IncludeProxies
                    ? InspectProxies(db, request.MaxProxies)
                    : CreateSkippedProxiesInfo();

                var xrefsInfo = request.IncludeXrefs
                    ? InspectFileModeXrefs(db, originalSourceDir, request.MaxXrefs)
                    : CreateSkippedXrefsInfo();

                var healthy = ComputeHealthyDecision(needsRecovery, auditInfo);
                AppendHealthSummariesAndRecommendations(
                    healthy,
                    needsRecovery,
                    auditInfo,
                    fontsInfo,
                    proxiesInfo,
                    xrefsInfo,
                    warnings,
                    recommendedActions);

                return CadApiResponse.Ok(new CadDwgHealthResponse
                {
                    Healthy = healthy,
                    HasWarnings = warnings.Count > 0,
                    Warnings = warnings,
                    Target = new CadDwgHealthTargetInfo
                    {
                        Mode = "file",
                        FilePath = fullPath,
                        DocumentKey = docSummary?.DocumentKey,
                        DocumentName = Path.GetFileName(fullPath),
                        IsNamedDrawing = true,
                        OpenInEditor = matchedDoc != null,
                        EditorModifiedState = docSummary?.Modified,
                        DiskBytesInspectedOnly = true,
                        FileSizeBytes = snapshotIdentity.FileSizeBytes,
                        ModifiedUtc = snapshotIdentity.LastWriteUtc.ToString("O", CultureInfo.InvariantCulture),
                        FileIdentity = snapshotIdentity.IdentityKey,
                    },
                    NeedsRecovery = needsRecovery,
                    Versions = versions,
                    Audit = auditInfo,
                    Fonts = fontsInfo,
                    Proxies = proxiesInfo,
                    Xrefs = xrefsInfo,
                    RecommendedActions = recommendedActions,
                    ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                });
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorking;
            }
        }

        private CadApiResponse CheckEditorHealth(CadDwgHealthRequest request)
        {
            try
            {
                return dispatcher.InvokeOnApplicationContextWithPhaseAsync(
                    () => ExecuteEditorHealthOnUiThread(request),
                    HealthTimeout).GetAwaiter().GetResult();
            }
            catch (CadDispatchTimeoutException ex)
            {
                var isBeforeStart = ex.Phase == CadDispatchTimeoutPhase.BeforeExecutionStarted;
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"AutoCAD editor health check timed out: {ex.Message}",
                    503,
                    retryable: true,
                    outcome: isBeforeStart ? "not_started" : "indeterminate",
                    recommendedNextStep: isBeforeStart
                        ? null
                        : "The read-only editor health check already started and may still be running on AutoCAD's UI thread; wait briefly before retrying so you do not queue duplicate audits.");
            }
            catch (TimeoutException ex)
            {
                return CadApiResponse.Fail(
                    CadErrorCode.AutoCadOperationTimeout,
                    $"AutoCAD editor health check timed out: {ex.Message}",
                    503,
                    retryable: true,
                    outcome: "not_started");
            }
        }

        private static CadApiResponse ExecuteEditorHealthOnUiThread(CadDwgHealthRequest request)
        {
            if (!AutoCadDocumentResolver.TryResolveTargetDocument(
                request.DocumentKey,
                out var doc,
                out var summary,
                out var docError))
            {
                return docError!;
            }

            var db = doc!.Database;
            var warnings = new List<string>();
            var recommendedActions = new List<string>();

            var prevWorking = HostApplicationServices.WorkingDatabase;
            try
            {
                HostApplicationServices.WorkingDatabase = db;

                var needsRecovery = db.NeedsRecovery;
                var auditInfo = CreateSkippedAuditInfo("skipped_open_document_no_isolated_adt");
                var docDir = doc.IsNamedDrawing && !string.IsNullOrWhiteSpace(doc.Name)
                    ? Path.GetDirectoryName(doc.Name) ?? string.Empty
                    : string.Empty;

                var fontsInfo = request.IncludeFonts
                    ? InspectFonts(db, docDir, request.MaxFonts)
                    : CreateSkippedFontsInfo();

                var proxiesInfo = request.IncludeProxies
                    ? InspectProxies(db, request.MaxProxies)
                    : CreateSkippedProxiesInfo();

                var xrefsInfo = request.IncludeXrefs
                    ? InspectEditorModeXrefs(db, request.MaxXrefs)
                    : CreateSkippedXrefsInfo();

                var healthy = needsRecovery ? "false" : "unknown";
                warnings.Add(
                    "Audit was skipped in editor mode to protect open documents from shared AUDITCTL/.adt side effects; pass filePath for isolated full Audit verification.");

                AppendHealthSummariesAndRecommendations(
                    healthy,
                    needsRecovery,
                    auditInfo,
                    fontsInfo,
                    proxiesInfo,
                    xrefsInfo,
                    warnings,
                    recommendedActions);

                return CadApiResponse.Ok(new CadDwgHealthResponse
                {
                    Healthy = healthy,
                    HasWarnings = warnings.Count > 0,
                    Warnings = warnings,
                    Target = new CadDwgHealthTargetInfo
                    {
                        Mode = "editor",
                        FilePath = doc.IsNamedDrawing ? summary!.Path : null,
                        DocumentKey = summary!.DocumentKey,
                        DocumentName = summary.Name,
                        IsNamedDrawing = doc.IsNamedDrawing,
                        OpenInEditor = true,
                        EditorModifiedState = summary.Modified,
                        DiskBytesInspectedOnly = false,
                        FileSizeBytes = null,
                        ModifiedUtc = null,
                        FileIdentity = null,
                    },
                    NeedsRecovery = needsRecovery,
                    Versions = new CadDwgVersionsInfo
                    {
                        RawHeaderTag = null,
                        RawHeaderHex = null,
                        RawHeaderFamily = null,
                        OriginalFileVersion = db.OriginalFileVersion.ToString(),
                        LastSavedAsVersion = db.LastSavedAsVersion.ToString(),
                        HeaderCodePageId = null,
                        WindowsCodePage = null,
                        ApproxNumObjects = db.ApproxNumObjects,
                    },
                    Audit = auditInfo,
                    Fonts = fontsInfo,
                    Proxies = proxiesInfo,
                    Xrefs = xrefsInfo,
                    RecommendedActions = recommendedActions,
                    ObservedUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                });
            }
            finally
            {
                HostApplicationServices.WorkingDatabase = prevWorking;
            }
        }

        internal static CadDwgAuditInfo RunIsolatedAuditAndParse(
            Database db,
            string expectedAdtPath,
            bool fixErrors,
            int maxAuditLines)
        {
            return RunIsolatedAuditCore(
                expectedAdtPath,
                fixErrors,
                maxAuditLines,
                () => Application.GetSystemVariable("AUDITCTL"),
                val => Application.SetSystemVariable("AUDITCTL", val),
                () => DatabaseExtension.Audit(db, fixErrors, bCmdLnEcho: false));
        }

        internal static CadDwgAuditInfo RunIsolatedAuditCore(
            string expectedAdtPath,
            bool fixErrors,
            int maxAuditLines,
            Func<object?> getAuditCtl,
            Action<object> setAuditCtl,
            Action runAudit)
        {
            var prevAuditCtl = getAuditCtl();
            if (prevAuditCtl == null)
            {
                throw new InvalidOperationException("Could not read AutoCAD AUDITCTL system variable before isolated Audit; refusing to mutate AUDITCTL.");
            }

            System.Exception? auditEx = null;
            System.Exception? restoreEx = null;
            try
            {
                setAuditCtl(1);
                runAudit();
            }
            catch (System.Exception ex)
            {
                auditEx = ex;
            }
            finally
            {
                try
                {
                    setAuditCtl(prevAuditCtl);
                }
                catch (System.Exception ex)
                {
                    restoreEx = ex;
                }
            }

            if (auditEx != null && restoreEx != null)
            {
                throw new AggregateException(
                    $"Isolated Audit failed AND restoring AUDITCTL to '{prevAuditCtl}' failed.",
                    auditEx,
                    restoreEx);
            }

            if (restoreEx != null)
            {
                throw new InvalidOperationException(
                    $"Isolated Audit completed, but restoring AUDITCTL to '{prevAuditCtl}' failed: {restoreEx.Message}",
                    restoreEx);
            }

            if (auditEx != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(auditEx).Throw();
            }

            return ParseAdtReport(expectedAdtPath, fixErrors, maxAuditLines);
        }

        internal static CadDwgAuditInfo ParseAdtReport(
            string expectedAdtPath,
            bool fixErrors,
            int maxAuditLines)
        {
            if (string.IsNullOrWhiteSpace(expectedAdtPath) || !File.Exists(expectedAdtPath))
            {
                return new CadDwgAuditInfo
                {
                    Checked = true,
                    FixErrors = fixErrors,
                    ReportAvailable = false,
                    ReportStatus = "unavailable",
                    TotalObjectsAudited = null,
                    TotalErrorsFound = null,
                    TotalErrorsFixed = null,
                    ErasedObjects = null,
                    FindingsTotalCount = 0,
                    FindingsReturnedCount = 0,
                    Findings = Array.Empty<string>(),
                    Truncated = false,
                };
            }

            int? totalObjectsAudited = null;
            int? totalErrorsFound = null;
            int? totalErrorsFixed = null;
            int? erasedObjects = null;
            var findings = new List<string>();
            var findingsTotalCount = 0;

            foreach (var rawLine in File.ReadLines(expectedAdtPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0)
                {
                    continue;
                }

                var objMatch = ObjectsAuditedRegex.Match(line);
                if (objMatch.Success && int.TryParse(objMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var passObjs))
                {
                    totalObjectsAudited = Math.Max(totalObjectsAudited ?? 0, passObjs);
                    continue;
                }

                var errMatch = TotalErrorsRegex.Match(line);
                if (errMatch.Success)
                {
                    if (int.TryParse(errMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var found))
                    {
                        totalErrorsFound = found;
                    }

                    if (int.TryParse(errMatch.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fixedCount))
                    {
                        totalErrorsFixed = fixedCount;
                    }

                    continue;
                }

                var erasedMatch = ErasedObjectsRegex.Match(line);
                if (erasedMatch.Success && int.TryParse(erasedMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var erased))
                {
                    erasedObjects = erased;
                    continue;
                }

                if (line.StartsWith("Auditing ", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("Pass ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                findingsTotalCount++;
                if (findings.Count < maxAuditLines)
                {
                    findings.Add(line);
                }
            }

            var status = totalErrorsFound.HasValue ? "parsed" : "unrecognized";
            return new CadDwgAuditInfo
            {
                Checked = true,
                FixErrors = fixErrors,
                ReportAvailable = true,
                ReportStatus = status,
                TotalObjectsAudited = totalObjectsAudited,
                TotalErrorsFound = totalErrorsFound,
                TotalErrorsFixed = totalErrorsFixed,
                ErasedObjects = erasedObjects,
                FindingsTotalCount = findingsTotalCount,
                FindingsReturnedCount = findings.Count,
                Findings = findings,
                Truncated = findingsTotalCount > findings.Count,
            };
        }

        private static string ComputeHealthyDecision(bool needsRecovery, CadDwgAuditInfo audit)
        {
            if (needsRecovery ||
                (audit.Checked && audit.ReportAvailable && audit.TotalErrorsFound.HasValue && audit.TotalErrorsFound.Value > 0))
            {
                return "false";
            }

            if (!needsRecovery &&
                audit.Checked &&
                audit.ReportAvailable &&
                string.Equals(audit.ReportStatus, "parsed", StringComparison.Ordinal) &&
                audit.TotalErrorsFound == 0)
            {
                return "true";
            }

            return "unknown";
        }

        private static CadDwgFontsInfo InspectFonts(Database db, string originalSourceDir, int maxFonts)
        {
            var issues = new List<CadDwgFontIssueInfo>();
            var textStyleCount = 0;
            var missingCount = 0;
            var substitutedCount = 0;
            var indeterminateCount = 0;

            using var tr = db.TransactionManager.StartTransaction();
            if (tr.GetObject(db.TextStyleTableId, OpenMode.ForRead) is TextStyleTable textStyles)
            {
                foreach (ObjectId styleId in textStyles)
                {
                    if (styleId.IsNull || styleId.IsErased || tr.GetObject(styleId, OpenMode.ForRead) is not TextStyleTableRecord style)
                    {
                        continue;
                    }

                    textStyleCount++;
                    var styleName = style.Name ?? string.Empty;
                    var fontFile = style.FileName?.Trim() ?? string.Empty;
                    var bigFontFile = style.BigFontFileName?.Trim() ?? string.Empty;
                    var typeFace = style.Font.TypeFace?.Trim() ?? string.Empty;

                    if (!string.IsNullOrEmpty(typeFace) && string.IsNullOrEmpty(fontFile))
                    {
                        var ttfCheck = ProbeTtfFamily(styleName, typeFace);
                        if (ttfCheck != null)
                        {
                            RecordFontIssue(ttfCheck, issues, maxFonts, ref missingCount, ref substitutedCount, ref indeterminateCount);
                        }
                    }
                    else if (!string.IsNullOrEmpty(fontFile))
                    {
                        var isTtfFile = fontFile.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ||
                                        fontFile.EndsWith(".ttc", StringComparison.OrdinalIgnoreCase) ||
                                        fontFile.EndsWith(".otf", StringComparison.OrdinalIgnoreCase);

                        var hint = isTtfFile ? FindFileHint.TrueTypeFontFile : FindFileHint.CompiledShapeFile;
                        var kind = isTtfFile ? "ttf" : "shx";
                        var primaryIssue = ProbeFontFile(styleName, kind, fontFile, typeFace, originalSourceDir, db, hint);
                        if (primaryIssue != null)
                        {
                            RecordFontIssue(primaryIssue, issues, maxFonts, ref missingCount, ref substitutedCount, ref indeterminateCount);
                        }
                    }

                    if (!string.IsNullOrEmpty(bigFontFile))
                    {
                        var bigIssue = ProbeFontFile(styleName, "bigfont", bigFontFile, null, originalSourceDir, db, FindFileHint.CompiledShapeFile);
                        if (bigIssue != null)
                        {
                            RecordFontIssue(bigIssue, issues, maxFonts, ref missingCount, ref substitutedCount, ref indeterminateCount);
                        }
                    }
                }
            }

            tr.Commit();

            var totalIssues = missingCount + substitutedCount + indeterminateCount;
            return new CadDwgFontsInfo
            {
                Checked = true,
                TextStyleCount = textStyleCount,
                MissingCount = missingCount,
                SubstitutedCount = substitutedCount,
                IndeterminateCount = indeterminateCount,
                ReturnedCount = issues.Count,
                Issues = issues,
                Truncated = totalIssues > issues.Count,
            };
        }

        private static void RecordFontIssue(
            CadDwgFontIssueInfo issue,
            List<CadDwgFontIssueInfo> issues,
            int maxFonts,
            ref int missingCount,
            ref int substitutedCount,
            ref int indeterminateCount)
        {
            switch (issue.IssueStatus)
            {
                case "missing":
                    missingCount++;
                    break;
                case "substituted":
                    substitutedCount++;
                    break;
                default:
                    indeterminateCount++;
                    break;
            }

            if (issues.Count < maxFonts)
            {
                issues.Add(issue);
            }
        }

        private static CadDwgFontIssueInfo? ProbeTtfFamily(string styleName, string typeFace)
        {
            if (IsGdiFontInstalled(typeFace))
            {
                return null;
            }

            return new CadDwgFontIssueInfo
            {
                StyleName = styleName,
                FontKind = "ttf",
                RequestedFont = typeFace,
                IssueStatus = "missing",
                ResolvedPath = null,
                Detail = $"TrueType family '{typeFace}' not registered in Windows GDI font table.",
            };
        }

        private static CadDwgFontIssueInfo? ProbeFontFile(
            string styleName,
            string fontKind,
            string fontFile,
            string? typeFace,
            string originalSourceDir,
            Database db,
            FindFileHint hint)
        {
            foreach (var anchoredCandidate in AutoCadFileIdentity.EnumerateAnchoredFontCandidates(fontFile, originalSourceDir))
            {
                try
                {
                    if (File.Exists(anchoredCandidate))
                    {
                        return EvaluateResolvedFontMatch(styleName, fontKind, fontFile, anchoredCandidate);
                    }
                }
                catch
                {
                    // Continue to next anchored candidate or AutoCAD FindFile.
                }
            }

            try
            {
                var found = HostApplicationServices.Current.FindFile(fontFile, db, hint);
                if (!string.IsNullOrWhiteSpace(found))
                {
                    if (File.Exists(found))
                    {
                        return EvaluateResolvedFontMatch(styleName, fontKind, fontFile, found);
                    }

                    return new CadDwgFontIssueInfo
                    {
                        StyleName = styleName,
                        FontKind = fontKind,
                        RequestedFont = fontFile,
                        IssueStatus = "indeterminate",
                        ResolvedPath = found,
                        Detail = "FindFile returned a path that could not be verified on disk.",
                    };
                }
            }
            catch (AcadException ex) when (ex.ErrorStatus == AcadErrorStatus.FilerError || ex.ErrorStatus == AcadErrorStatus.FileNotFound)
            {
                var gdiInstalled = string.Equals(fontKind, "ttf", StringComparison.Ordinal) &&
                                   !string.IsNullOrEmpty(typeFace) &&
                                   IsGdiFontInstalled(typeFace!);
                return AutoCadFileIdentity.ClassifyUnresolvedTtfFallback(
                    styleName,
                    fontKind,
                    fontFile,
                    typeFace,
                    gdiInstalled,
                    ex.ErrorStatus.ToString());
            }
            catch (System.Exception ex)
            {
                return new CadDwgFontIssueInfo
                {
                    StyleName = styleName,
                    FontKind = fontKind,
                    RequestedFont = fontFile,
                    IssueStatus = "indeterminate",
                    ResolvedPath = null,
                    Detail = ex.Message,
                };
            }

            var hasGdiFallback = string.Equals(fontKind, "ttf", StringComparison.Ordinal) &&
                                 !string.IsNullOrEmpty(typeFace) &&
                                 IsGdiFontInstalled(typeFace!);
            return AutoCadFileIdentity.ClassifyUnresolvedTtfFallback(
                styleName,
                fontKind,
                fontFile,
                typeFace,
                hasGdiFallback,
                "not_found");
        }

        internal static CadDwgFontIssueInfo? EvaluateResolvedFontMatch(
            string styleName,
            string fontKind,
            string requestedFont,
            string resolvedPath)
        {
            var reqName = Path.GetFileName(requestedFont.Trim());
            var reqExt = Path.GetExtension(reqName);
            var reqStem = Path.GetFileNameWithoutExtension(reqName);

            var resName = Path.GetFileName(resolvedPath.Trim());
            var resExt = Path.GetExtension(resName);
            var resStem = Path.GetFileNameWithoutExtension(resName);

            var stemMatch = string.Equals(reqStem, resStem, StringComparison.OrdinalIgnoreCase);
            var extMatch = string.IsNullOrEmpty(reqExt) ||
                           string.Equals(reqExt, resExt, StringComparison.OrdinalIgnoreCase);

            if (stemMatch && extMatch)
            {
                return null;
            }

            return new CadDwgFontIssueInfo
            {
                StyleName = styleName,
                FontKind = fontKind,
                RequestedFont = requestedFont,
                IssueStatus = "substituted",
                ResolvedPath = resolvedPath,
                Detail = $"Resolved '{requestedFont}' to '{resName}'.",
            };
        }

        private static CadDwgProxiesInfo InspectProxies(Database db, int maxProxies)
        {
            var groups = new Dictionary<(string Kind, string ClassName, string DxfName, string AppDesc), int>();
            var observedEntityCount = 0;
            var observedObjectCount = 0;
            var visited = new HashSet<ObjectId>();
            var nodesScanned = 0;
            var budgetExhausted = false;
            var sw = Stopwatch.StartNew();

            bool CheckBudget()
            {
                if ((++nodesScanned & 63) == 0 && (nodesScanned >= MaxProxyScanNodes || sw.ElapsedMilliseconds >= MaxProxyScanMs))
                {
                    budgetExhausted = true;
                }

                return !budgetExhausted;
            }

            void RecordProxy(string kind, string className, string dxfName, string appDesc)
            {
                if (string.Equals(kind, "entity", StringComparison.Ordinal))
                {
                    observedEntityCount++;
                }
                else
                {
                    observedObjectCount++;
                }

                var key = (kind, className, dxfName, appDesc);
                groups.TryGetValue(key, out var cur);
                groups[key] = cur + 1;
            }

            var workStack = new Stack<ObjectId>();

            void EnqueueObject(ObjectId objectId)
            {
                if (!objectId.IsNull && !objectId.IsErased && visited.Add(objectId))
                {
                    workStack.Push(objectId);
                }
            }

            void DrainWorkStack(Transaction tr)
            {
                while (workStack.Count > 0)
                {
                    if (!CheckBudget())
                    {
                        return;
                    }

                    var currentId = workStack.Pop();
                    if (currentId.IsNull || currentId.IsErased)
                    {
                        continue;
                    }

                    var obj = tr.GetObject(currentId, OpenMode.ForRead);
                    if (obj is ProxyEntity pe)
                    {
                        RecordProxy("entity", pe.OriginalClassName ?? string.Empty, pe.OriginalDxfName ?? string.Empty, pe.ApplicationDescription ?? string.Empty);
                    }
                    else if (obj is ProxyObject po)
                    {
                        RecordProxy("object", po.OriginalClassName ?? string.Empty, po.OriginalDxfName ?? string.Empty, po.ApplicationDescription ?? string.Empty);
                    }
                    else if (obj is DBDictionary dict)
                    {
                        foreach (var entry in dict)
                        {
                            if (!CheckBudget())
                            {
                                return;
                            }

                            EnqueueObject(entry.Value);
                        }
                    }
                    else if (obj is BlockReference nestedBlockRef)
                    {
                        foreach (ObjectId attId in nestedBlockRef.AttributeCollection)
                        {
                            if (!CheckBudget())
                            {
                                return;
                            }

                            EnqueueObject(attId);
                        }
                    }

                    if (!obj.ExtensionDictionary.IsNull)
                    {
                        EnqueueObject(obj.ExtensionDictionary);
                    }
                }
            }

            using var tr = db.TransactionManager.StartTransaction();
            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable bt)
            {
                if (!bt.ExtensionDictionary.IsNull)
                {
                    EnqueueObject(bt.ExtensionDictionary);
                    DrainWorkStack(tr);
                }

                foreach (ObjectId btrId in bt)
                {
                    if (!CheckBudget())
                    {
                        break;
                    }

                    if (btrId.IsNull || btrId.IsErased || !visited.Add(btrId))
                    {
                        continue;
                    }

                    if (tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr || btr.IsFromExternalReference)
                    {
                        continue;
                    }

                    if (!btr.ExtensionDictionary.IsNull)
                    {
                        EnqueueObject(btr.ExtensionDictionary);
                        DrainWorkStack(tr);
                        if (budgetExhausted)
                        {
                            break;
                        }
                    }

                    foreach (ObjectId entId in btr)
                    {
                        if (!CheckBudget())
                        {
                            break;
                        }

                        if (entId.IsNull || entId.IsErased || !visited.Add(entId))
                        {
                            continue;
                        }

                        var dbObj = tr.GetObject(entId, OpenMode.ForRead);
                        if (dbObj is ProxyEntity pe)
                        {
                            RecordProxy("entity", pe.OriginalClassName ?? string.Empty, pe.OriginalDxfName ?? string.Empty, pe.ApplicationDescription ?? string.Empty);
                        }
                        else if (dbObj is BlockReference blockRef)
                        {
                            foreach (ObjectId attId in blockRef.AttributeCollection)
                            {
                                if (!CheckBudget())
                                {
                                    break;
                                }

                                EnqueueObject(attId);
                            }
                        }

                        if (!dbObj.ExtensionDictionary.IsNull)
                        {
                            EnqueueObject(dbObj.ExtensionDictionary);
                        }

                        if (workStack.Count > 0)
                        {
                            DrainWorkStack(tr);
                            if (budgetExhausted)
                            {
                                break;
                            }
                        }

                        if (budgetExhausted)
                        {
                            break;
                        }
                    }

                    if (budgetExhausted)
                    {
                        break;
                    }
                }
            }

            var otherSymbolTableIds = new[]
            {
                db.LayerTableId,
                db.LinetypeTableId,
                db.TextStyleTableId,
                db.DimStyleTableId,
                db.RegAppTableId,
                db.UcsTableId,
                db.ViewTableId,
                db.ViewportTableId,
            };

            foreach (var tableId in otherSymbolTableIds)
            {
                if (budgetExhausted)
                {
                    break;
                }

                if (tableId.IsNull || tableId.IsErased || !visited.Add(tableId))
                {
                    continue;
                }

                if (!CheckBudget())
                {
                    break;
                }

                if (tr.GetObject(tableId, OpenMode.ForRead) is not SymbolTable symTable)
                {
                    continue;
                }

                if (!symTable.ExtensionDictionary.IsNull)
                {
                    EnqueueObject(symTable.ExtensionDictionary);
                    DrainWorkStack(tr);
                    if (budgetExhausted)
                    {
                        break;
                    }
                }

                foreach (ObjectId recordId in symTable)
                {
                    if (!CheckBudget())
                    {
                        break;
                    }

                    if (recordId.IsNull || recordId.IsErased || !visited.Add(recordId))
                    {
                        continue;
                    }

                    var rec = tr.GetObject(recordId, OpenMode.ForRead);
                    if (!rec.ExtensionDictionary.IsNull)
                    {
                        EnqueueObject(rec.ExtensionDictionary);
                        DrainWorkStack(tr);
                        if (budgetExhausted)
                        {
                            break;
                        }
                    }
                }
            }

            if (!budgetExhausted && !db.NamedObjectsDictionaryId.IsNull)
            {
                EnqueueObject(db.NamedObjectsDictionaryId);
                DrainWorkStack(tr);
            }

            tr.Commit();

            var returned = new List<CadDwgProxyGroupInfo>();
            foreach (var kv in groups)
            {
                if (returned.Count >= maxProxies)
                {
                    break;
                }

                returned.Add(new CadDwgProxyGroupInfo
                {
                    ProxyKind = kv.Key.Kind,
                    OriginalClassName = kv.Key.ClassName,
                    OriginalDxfName = kv.Key.DxfName,
                    ApplicationDescription = kv.Key.AppDesc,
                    Count = kv.Value,
                });
            }

            return new CadDwgProxiesInfo
            {
                Checked = true,
                Coverage = "block_tables_and_dictionaries_and_extension_dicts",
                TotalsComplete = !budgetExhausted,
                ObservedEntityCount = observedEntityCount,
                ObservedObjectCount = observedObjectCount,
                ObservedGroupCount = groups.Count,
                ReturnedGroupCount = returned.Count,
                Groups = returned,
                Truncated = groups.Count > returned.Count,
                ScanBudgetExhausted = budgetExhausted,
            };
        }

        private static CadDwgHealthXrefsInfo InspectFileModeXrefs(Database db, string originalSourceDir, int maxXrefs)
        {
            var totalCount = 0;
            var resolvedCount = 0;
            var unloadedCount = 0;
            var unresolvedCount = 0;
            var unresolvedList = new List<CadDwgUnresolvedXrefInfo>();

            using var tr = db.TransactionManager.StartTransaction();
            if (tr.GetObject(db.BlockTableId, OpenMode.ForRead) is BlockTable bt)
            {
                foreach (ObjectId btrId in bt)
                {
                    if (btrId.IsNull || btrId.IsErased || tr.GetObject(btrId, OpenMode.ForRead) is not BlockTableRecord btr || !btr.IsFromExternalReference)
                    {
                        continue;
                    }

                    totalCount++;
                    var savedPath = btr.PathName ?? string.Empty;
                    if (btr.IsUnloaded)
                    {
                        unloadedCount++;
                        continue;
                    }

                    var resolved = TryResolveAnchoredXref(db, originalSourceDir, savedPath);
                    if (resolved)
                    {
                        resolvedCount++;
                    }
                    else
                    {
                        unresolvedCount++;
                        if (unresolvedList.Count < maxXrefs)
                        {
                            unresolvedList.Add(new CadDwgUnresolvedXrefInfo
                            {
                                Name = btr.Name ?? string.Empty,
                                Status = "file_not_found",
                                SavedPath = savedPath,
                            });
                        }
                    }
                }
            }

            tr.Commit();

            return new CadDwgHealthXrefsInfo
            {
                Checked = true,
                ResolutionMode = "source_dir_and_search_path",
                TotalCount = totalCount,
                ResolvedCount = resolvedCount,
                UnloadedCount = unloadedCount,
                UnresolvedCount = unresolvedCount,
                ReturnedUnresolvedCount = unresolvedList.Count,
                Unresolved = unresolvedList,
                Truncated = unresolvedCount > unresolvedList.Count,
            };
        }

        private static bool TryResolveAnchoredXref(Database db, string originalSourceDir, string savedPath)
        {
            if (string.IsNullOrWhiteSpace(savedPath))
            {
                return false;
            }

            try
            {
                if (Path.IsPathRooted(savedPath))
                {
                    if (File.Exists(savedPath))
                    {
                        return true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(originalSourceDir))
                {
                    var anchored = Path.GetFullPath(savedPath, originalSourceDir);
                    if (File.Exists(anchored))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // Fall back to AutoCAD FindFile search path lookup.
            }

            try
            {
                var found = HostApplicationServices.Current.FindFile(savedPath, db, FindFileHint.XRefDrawing);
                return !string.IsNullOrWhiteSpace(found) && File.Exists(found);
            }
            catch
            {
                return false;
            }
        }

        private static CadDwgHealthXrefsInfo InspectEditorModeXrefs(Database db, int maxXrefs)
        {
            var totalCount = 0;
            var resolvedCount = 0;
            var unloadedCount = 0;
            var unresolvedCount = 0;
            var unresolvedList = new List<CadDwgUnresolvedXrefInfo>();

            using var tr = db.TransactionManager.StartTransaction();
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

                totalCount++;
                var statusText = AutoCadXrefService.NormalizeXrefStatus(node.XrefStatus);
                if (node.XrefStatus == XrefStatus.Resolved)
                {
                    resolvedCount++;
                }
                else if (node.XrefStatus == XrefStatus.Unloaded)
                {
                    unloadedCount++;
                }
                else
                {
                    unresolvedCount++;
                    if (unresolvedList.Count < maxXrefs)
                    {
                        var savedPath = string.Empty;
                        if (!node.BlockTableRecordId.IsNull &&
                            tr.GetObject(node.BlockTableRecordId, OpenMode.ForRead) is BlockTableRecord btr)
                        {
                            savedPath = btr.PathName ?? string.Empty;
                        }

                        unresolvedList.Add(new CadDwgUnresolvedXrefInfo
                        {
                            Name = node.Name ?? string.Empty,
                            Status = statusText,
                            SavedPath = savedPath,
                        });
                    }
                }
            }

            tr.Commit();

            return new CadDwgHealthXrefsInfo
            {
                Checked = true,
                ResolutionMode = "live_editor_graph",
                TotalCount = totalCount,
                ResolvedCount = resolvedCount,
                UnloadedCount = unloadedCount,
                UnresolvedCount = unresolvedCount,
                ReturnedUnresolvedCount = unresolvedList.Count,
                Unresolved = unresolvedList,
                Truncated = unresolvedCount > unresolvedList.Count,
            };
        }

        internal static Document? FindOpenDocumentByPathOrIdentity(
            string fullPath,
            WindowsFileIdentity? identity,
            out CadOpenDocumentSummary? summary)
        {
            summary = null;
            var docs = Application.DocumentManager;
            if (docs == null)
            {
                return null;
            }

            var activeDoc = docs.MdiActiveDocument;
            foreach (Document doc in docs)
            {
                if (doc == null || !doc.IsNamedDrawing || string.IsNullOrWhiteSpace(doc.Name))
                {
                    continue;
                }

                var isMatch = AutoCadFileIdentity.AreSameFile(doc.Name, fullPath);
                if (!isMatch &&
                    identity.HasValue &&
                    AutoCadFileIdentity.TryGetOpenFileIdentity(doc.Name, out var docId, out _))
                {
                    isMatch = docId.SameFileAs(identity.Value);
                }

                if (isMatch)
                {
                    summary = AutoCadStatusService.BuildOpenDocumentSummary(doc, ReferenceEquals(doc, activeDoc));
                    return doc;
                }
            }

            return null;
        }

        private static void AppendHealthSummariesAndRecommendations(
            string healthy,
            bool needsRecovery,
            CadDwgAuditInfo audit,
            CadDwgFontsInfo fonts,
            CadDwgProxiesInfo proxies,
            CadDwgHealthXrefsInfo xrefs,
            List<string> warnings,
            List<string> recommendedActions)
        {
            if (needsRecovery || (audit.TotalErrorsFound ?? 0) > 0)
            {
                recommendedActions.Add("Run rookcad_recover_dwg to repair structural errors headlessly.");
            }

            if ((fonts.MissingCount ?? 0) > 0)
            {
                warnings.Add($"{fonts.MissingCount} missing font issue(s) detected.");
            }

            if ((fonts.IndeterminateCount ?? 0) > 0)
            {
                warnings.Add($"{fonts.IndeterminateCount} indeterminate font issue(s) detected.");
            }

            if ((proxies.ObservedEntityCount ?? 0) + (proxies.ObservedObjectCount ?? 0) > 0)
            {
                warnings.Add(
                    $"{(proxies.ObservedEntityCount ?? 0) + (proxies.ObservedObjectCount ?? 0)} proxy entity/object(s) detected across host tables/dictionaries.");
            }

            if (proxies.ScanBudgetExhausted)
            {
                warnings.Add("Proxy scan budget exhausted; observed proxy totals may be incomplete.");
            }

            if ((xrefs.UnresolvedCount ?? 0) > 0)
            {
                warnings.Add($"{xrefs.UnresolvedCount} unresolved xref(s) detected.");
                recommendedActions.Add("Use rookcad_manage_xref (repath/reload) to resolve broken external references.");
            }

            if (string.Equals(healthy, "unknown", StringComparison.Ordinal) &&
                audit.Checked &&
                !string.Equals(audit.ReportStatus, "parsed", StringComparison.Ordinal))
            {
                warnings.Add($"Audit report status was '{audit.ReportStatus}'; structural health is unknown.");
            }
        }

        private static CadDwgAuditInfo CreateSkippedAuditInfo(string reason) =>
            new CadDwgAuditInfo
            {
                Checked = false,
                FixErrors = false,
                ReportAvailable = false,
                ReportStatus = reason,
                TotalObjectsAudited = null,
                TotalErrorsFound = null,
                TotalErrorsFixed = null,
                ErasedObjects = null,
                FindingsTotalCount = 0,
                FindingsReturnedCount = 0,
                Findings = Array.Empty<string>(),
                Truncated = false,
            };

        private static CadDwgFontsInfo CreateSkippedFontsInfo() =>
            new CadDwgFontsInfo
            {
                Checked = false,
                TextStyleCount = null,
                MissingCount = null,
                SubstitutedCount = null,
                IndeterminateCount = null,
                ReturnedCount = 0,
                Issues = Array.Empty<CadDwgFontIssueInfo>(),
                Truncated = false,
            };

        private static CadDwgProxiesInfo CreateSkippedProxiesInfo() =>
            new CadDwgProxiesInfo
            {
                Checked = false,
                Coverage = "skipped",
                TotalsComplete = false,
                ObservedEntityCount = null,
                ObservedObjectCount = null,
                ObservedGroupCount = null,
                ReturnedGroupCount = 0,
                Groups = Array.Empty<CadDwgProxyGroupInfo>(),
                Truncated = false,
                ScanBudgetExhausted = false,
            };

        private static CadDwgHealthXrefsInfo CreateSkippedXrefsInfo() =>
            new CadDwgHealthXrefsInfo
            {
                Checked = false,
                ResolutionMode = "skipped",
                TotalCount = null,
                ResolvedCount = null,
                UnloadedCount = null,
                UnresolvedCount = null,
                ReturnedUnresolvedCount = 0,
                Unresolved = Array.Empty<CadDwgUnresolvedXrefInfo>(),
                Truncated = false,
            };

        internal static void TryDeleteDirectoryQuietly(string dirPath)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(dirPath) && Directory.Exists(dirPath))
                {
                    Directory.Delete(dirPath, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }

        private static bool IsGdiFontInstalled(string faceName)
        {
            if (string.IsNullOrWhiteSpace(faceName))
            {
                return false;
            }

            var hdc = GetDC(IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                var found = false;
                var lf = new LOGFONTW
                {
                    lfCharSet = 1, // DEFAULT_CHARSET
                    lfFaceName = faceName.Trim(),
                };

                EnumFontFamExProc callback = (lpelfe, lpntme, fontType, lParam) =>
                {
                    found = true;
                    return 0; // stop enumeration on first exact hit
                };

                EnumFontFamiliesExW(hdc, ref lf, callback, IntPtr.Zero, 0);
                GC.KeepAlive(callback);
                return found;
            }
            finally
            {
                ReleaseDC(IntPtr.Zero, hdc);
            }
        }

        private delegate int EnumFontFamExProc(IntPtr lpelfe, IntPtr lpntme, uint fontType, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct LOGFONTW
        {
            public int lfHeight;
            public int lfWidth;
            public int lfEscapement;
            public int lfOrientation;
            public int lfWeight;
            public byte lfItalic;
            public byte lfUnderline;
            public byte lfStrikeOut;
            public byte lfCharSet;
            public byte lfOutPrecision;
            public byte lfClipPrecision;
            public byte lfQuality;
            public byte lfPitchAndFamily;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string lfFaceName;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern int EnumFontFamiliesExW(
            IntPtr hdc,
            ref LOGFONTW lpLogfont,
            EnumFontFamExProc lpProc,
            IntPtr lParam,
            uint dwFlags);
    }
}
