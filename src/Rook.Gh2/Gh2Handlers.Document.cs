using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Grasshopper2.Components;
using Grasshopper2.Components.Standard;
using Grasshopper2.Data;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.UI;
using Grasshopper2.Undo;
using Grasshopper2.Undo.Actions;
using GrasshopperIO;
using Rhino;
using Rook.Gh2.Support;
using EtoPointF = Eto.Drawing.PointF;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;
using SysAction = System.Action;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private Gh2Result HandleStatus(JsonElement req, string hostGen, uint? expectedRhinoSerial)
        {
            if (!TryParseExpectedRhinoDocSerial(req, out var statusSerial, out var serialErr))
            {
                return serialErr!;
            }
            expectedRhinoSerial ??= statusSerial;

            var operationId = GetString(req, "operation_id");
            var docFilterStr = GetString(req, "doc_identity");
            var hasDocFilter = !string.IsNullOrWhiteSpace(docFilterStr);
            Guid parsedFilterGuid = Guid.Empty;
            if (hasDocFilter && !Guid.TryParse(docFilterStr, out parsedFilterGuid))
            {
                return Gh2Responses.Error(400, "invalid_doc_identity", $"Invalid doc_identity filter '{docFilterStr}'.", "Provide a valid document GUID.");
            }

            var (ok, initError) = _runtime.EnsureInitialized();
            var roots = _policy.LoadTrustedRoots();
            var plugins = _runtime.GetLoadedPluginsSnapshot().Values
                .OrderBy(p => p.Name)
                .Select(p => new { id = p.Id.ToString("D"), name = p.Name, version = p.Version, isMcNeel = p.IsMcNeel })
                .ToList();

            uint rhinoSerial = 0;
            IReadOnlyList<TrackedDocumentSnapshot> allOpenDocs = Array.Empty<TrackedDocumentSnapshot>();
            if (ok)
            {
                var uiSnap = _runtime.RunOnUiThread(() => (
                    Serial: _runtime.GetActiveRhinoDocSerialOnUiThread(),
                    Docs: _runtime.SnapshotOpenDocumentsOnUiThread()));
                if (expectedRhinoSerial.HasValue && uiSnap.Serial != expectedRhinoSerial.Value)
                {
                    return Gh2Responses.Error(
                        409,
                        "rhino_doc_serial_mismatch",
                        $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {uiSnap.Serial}.",
                        "Refresh rhino_sessions / gh2_status and rebind before retrying.");
                }
                rhinoSerial = uiSnap.Serial;
                allOpenDocs = uiSnap.Docs;
            }

            var filteredDocs = hasDocFilter
                ? allOpenDocs.Where(d => Guid.TryParse(d.DocIdentity, out var g) && g == parsedFilterGuid).ToList()
                : allOpenDocs;

            var opReceipt = !string.IsNullOrWhiteSpace(operationId) ? _ops.TryGet(operationId) : null;

            return Gh2Responses.Ok(new
            {
                rhinoVersion = $"{RhinoApp.ExeVersion}.{RhinoApp.ExeServiceRelease}",
                hostGenerationId = hostGen,
                rhinoDocSerial = rhinoSerial,
                gh2BridgeReady = ok,
                k1State = _runtime.K1State,
                k1SchemaVersion = 1,
                initError,
                pluginSetHash = _runtime.PluginSetHash,
                examinedTableRevision = _policy.ExaminedTableRevision,
                limitsRevision = _policy.LimitsRevision,
                loadedPlugins = plugins,
                trustedRoots = new
                {
                    status = roots.Status,
                    path = roots.Path,
                    roots = roots.Roots,
                    unresolvableRoots = roots.UnresolvableRoots,
                    error = roots.Error,
                },
                activeOperationsCount = _ops.ActiveCount,
                filteredDocIdentity = hasDocFilter ? parsedFilterGuid.ToString("D") : null,
                filteredDocFound = hasDocFilter ? filteredDocs.Count > 0 : (bool?)null,
                openDocuments = filteredDocs,
                operationReceipt = opReceipt,
                scopeLimits = new[]
                {
                    "L-1: rhino_execute/rhino_command routes outside gate",
                    "L-2: UI/file-watcher/external solves untracked by admission"
                },
            });
        }

        private Gh2Result HandleDocument(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var action = (GetString(req, "action") ?? "").Trim().ToLowerInvariant();
            var roots = _policy.LoadTrustedRoots();

            switch (action)
            {
                case "new":
                {
                    try
                    {
                        return _runtime.RunOnUiThreadTracked(() =>
                        {
                            var serErr = VerifyRhinoSerialOnUiThread(expectedRhinoSerial);
                            if (serErr != null) return serErr;

                            var doc = Document.NewInertDocument();
                            var rec = _runtime.EnsureTrackedOnUiThread(doc, rookCreatedUnsaved: true);
                            var serial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                            var docIdStr = doc.Identity.ToString("D");
                            return Gh2Responses.Ok(new
                            {
                                action = "new",
                                docIdentity = docIdStr,
                                epoch = rec.Epoch,
                                changed = true,
                                custodyMode = rec.LastKnownCustodyMode,
                                filePath = (string?)null,
                                trustedRootsStatus = roots.Status,
                                k1SchemaVersion = 1,
                                liveKey = BuildLiveKey(hostGen, serial, docIdStr, rec.Epoch),
                                documentLocator = BuildDocumentLocator(null, null, rec.LastKnownCustodyMode),
                            });
                        }, onLateComplete: null);
                    }
                    catch (UiDispatchInProgressException uiEx)
                    {
                        return Gh2Responses.ErrorIndeterminateChange(
                            504,
                            "ui_dispatch_in_progress",
                            uiEx.Message,
                            "Call gh2_status before retrying gh2_document(new).",
                            details: new { action, uiDispatchInProgress = true, timedOut = true });
                    }
                }

                case "open":
                {
                    var path = GetString(req, "path");
                    var loadedPlugins = _runtime.GetLoadedPluginsSnapshot();
                    var check = _policy.InspectArchiveForOpen(
                        path ?? "",
                        loadedPlugins,
                        _runtime.ResolveCatalogueMetadata,
                        _runtime.IsKnownCatalogId,
                        typeof(Document).Assembly.GetName().Version?.ToString());

                    if (!check.Allowed)
                    {
                        return Gh2Responses.Error(
                            400,
                            check.ErrorCode ?? "open_refused",
                            check.Message ?? "Pre-open inspection refused this archive.",
                            check.NextAction ?? "Verify file path, format (.ghz), and required plugins.");
                    }

                    try
                    {
                        return _runtime.RunOnUiThreadTracked(() =>
                        {
                            var serErr = VerifyRhinoSerialOnUiThread(expectedRhinoSerial);
                            if (serErr != null) return serErr;

                            var beforeDocs = new HashSet<Guid>(Document.AllDocuments.Select(d => d.Identity));
                            var io = new DocumentIO(null!, false, false, false, false);
                            var openedOk = io.Open(check.CanonicalPath!, Array.Empty<Document>(), _ => { });
                            var openedDoc = io.Document;

                            var newlyAdded = Document.AllDocuments
                                .Where(d => !beforeDocs.Contains(d.Identity))
                                .ToList();

                            if (!openedOk || openedDoc == null)
                            {
                                var (failClosedCnt, openFailCloseErrs) = CloseOpenedDocs(newlyAdded, _runtime);
                                var openFailRemained = failClosedCnt < newlyAdded.Count || openFailCloseErrs.Count > 0;
                                return Gh2Responses.Error(
                                    422,
                                    "gh2_open_failed",
                                    $"Grasshopper 2 DocumentIO.Open failed for '{check.CanonicalPath}'.",
                                    "Inspect the file in Grasshopper 2 UI to see load errors.",
                                    changed: openFailRemained,
                                    details: openFailCloseErrs.Count > 0 ? new { closedCount = failClosedCnt, closeErrors = openFailCloseErrs } : null);
                            }

                            var docsToInspect = new List<Document>(newlyAdded);
                            if (!docsToInspect.Any(d => d.Identity == openedDoc.Identity))
                            {
                                docsToInspect.Add(openedDoc);
                            }

                            var placeholders = docsToInspect
                                .SelectMany(d => d.Objects.Forwards
                                    .Where(o => o.GetType().FullName?.Contains("Placeholder", StringComparison.OrdinalIgnoreCase) ?? false)
                                    .Select(o => $"{d.Identity:D}:{o.UserName} ({o.GetType().FullName})"))
                                .ToList();

                            if (placeholders.Count > 0)
                            {
                                var (closedCnt, closeErrors) = CloseOpenedDocs(newlyAdded, _runtime);
                                var docsRemained = closeErrors.Count > 0 || closedCnt < newlyAdded.Count;
                                return Gh2Responses.Error(
                                    422,
                                    "late_placeholder_detected",
                                    $"Opened archive produced {placeholders.Count} placeholder object(s): {string.Join(", ", placeholders)}.",
                                    "Replace missing/obsolete components before opening via Rook.",
                                    changed: docsRemained,
                                    details: new
                                    {
                                        openedAndClosed = closeErrors.Count == 0 && closedCnt == newlyAdded.Count && newlyAdded.Count > 0,
                                        closedCount = closedCnt,
                                        closeErrors,
                                        placeholders,
                                    });
                            }

                            var rec = _runtime.EnsureTrackedOnUiThread(openedDoc, rookCreatedUnsaved: false);
                            var undoDepth = openedDoc.Undo.CentralUndoSequence.Count();
                            var serial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                            var docIdStr = openedDoc.Identity.ToString("D");
                            var livePath = openedDoc.File.HasPath ? openedDoc.File.Path : check.CanonicalPath;

                            var effectiveMax = Math.Min(Gh2Responses.MaxAllowedBytes, maxCapacityBytes > 0 ? maxCapacityBytes : Gh2Responses.MaxAllowedBytes);
                            const int receiptItemCap = 64;
                            var visitedCapped = CapReceiptList(check.VisitedFiles, receiptItemCap, out var visitedOmitted);
                            var n1Capped = CapReceiptList(check.N1Slots, receiptItemCap, out var n1Omitted);
                            var depsCapped = CapReceiptList(check.DeclaredDependencies, receiptItemCap, out var depsOmitted);
                            var scriptsCapped = CapReceiptList(check.Scripts, receiptItemCap, out var scriptsOmitted);
                            var thirdPartyCapped = CapReceiptList(check.ThirdPartyTypes, receiptItemCap, out var thirdPartyOmitted);
                            var aiCapped = CapReceiptList(check.AiComponents, receiptItemCap, out var aiOmitted);

                            Gh2Result BuildOpenResult(bool includeDetailedLists, bool truncated) => Gh2Responses.Ok(new
                            {
                                action = "open",
                                docIdentity = docIdStr,
                                epoch = rec.Epoch,
                                changed = true,
                                filePath = livePath,
                                contentSha256 = check.ContentSha256,
                                custodyMode = check.CustodyMode,
                                undoDepth,
                                objectCount = openedDoc.Objects.Count,
                                k1SchemaVersion = 1,
                                liveKey = BuildLiveKey(hostGen, serial, docIdStr, rec.Epoch),
                                documentLocator = BuildDocumentLocator(livePath, check.ContentSha256, check.CustodyMode),
                                receipt = new
                                {
                                    receiptTruncated = truncated ? (bool?)true : null,
                                    visitedFiles = includeDetailedLists ? visitedCapped : Array.Empty<string>(),
                                    visitedFilesOmitted = includeDetailedLists ? visitedOmitted : check.VisitedFiles.Count,
                                    n1Slots = includeDetailedLists ? n1Capped : Array.Empty<N1SlotDiagnostic>(),
                                    n1SlotsOmitted = includeDetailedLists ? n1Omitted : check.N1Slots.Count,
                                    declaredDependencies = includeDetailedLists ? depsCapped : Array.Empty<string>(),
                                    declaredDependenciesOmitted = includeDetailedLists ? depsOmitted : check.DeclaredDependencies.Count,
                                    scripts = includeDetailedLists ? scriptsCapped : Array.Empty<string>(),
                                    scriptsOmitted = includeDetailedLists ? scriptsOmitted : check.Scripts.Count,
                                    thirdPartyTypes = includeDetailedLists ? thirdPartyCapped : Array.Empty<string>(),
                                    thirdPartyTypesOmitted = includeDetailedLists ? thirdPartyOmitted : check.ThirdPartyTypes.Count,
                                    aiComponents = includeDetailedLists ? aiCapped : Array.Empty<string>(),
                                    aiComponentsOmitted = includeDetailedLists ? aiOmitted : check.AiComponents.Count,
                                    trustedRootsStatus = roots.Status,
                                    pluginSetHash = _runtime.PluginSetHash,
                                    examinedTableRevision = _policy.ExaminedTableRevision,
                                    limitsRevision = _policy.LimitsRevision,
                                },
                            });

                            var fullRes = BuildOpenResult(includeDetailedLists: true, truncated: false);
                            if (Gh2Json.Utf8ByteCount(fullRes.ResponseJson) <= effectiveMax)
                            {
                                return fullRes;
                            }

                            var compactRes = BuildOpenResult(includeDetailedLists: false, truncated: true);
                            if (Gh2Json.Utf8ByteCount(compactRes.ResponseJson) <= effectiveMax)
                            {
                                return compactRes;
                            }

                            return Gh2Responses.Ok(new
                            {
                                action = "open",
                                docIdentity = docIdStr,
                                epoch = rec.Epoch,
                                changed = true,
                                filePath = livePath,
                                custodyMode = check.CustodyMode,
                                receiptTruncated = true,
                            });
                        }, onLateComplete: null);
                    }
                    catch (UiDispatchInProgressException uiEx)
                    {
                        return Gh2Responses.ErrorIndeterminateChange(
                            504,
                            "ui_dispatch_in_progress",
                            uiEx.Message,
                            "Call gh2_status and gh2_snapshot before retrying.",
                            details: new { action, uiDispatchInProgress = true, timedOut = true });
                    }
                }

                case "save":
                case "save_copy":
                {
                    var docIdStr = GetString(req, "doc_identity");
                    if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out _))
                    {
                        return Gh2Responses.Error(400, "doc_identity_required", $"gh2_document({action}) requires an explicit valid 'doc_identity'.", "Get docIdentity from gh2_status or gh2_document(new/open).");
                    }
                    if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
                    {
                        return epErr!;
                    }

                    var targetPath = GetString(req, "path");
                    var overwrite = GetBool(req, "overwrite") ?? false;

                    try
                    {
                        return _runtime.RunOnUiThreadTracked(() =>
                        {
                            var serErr = VerifyRhinoSerialOnUiThread(expectedRhinoSerial);
                            if (serErr != null) return serErr;

                            var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                            if (doc == null)
                            {
                                return Gh2Responses.Error(404, errCode!, errMsg!, "Call gh2_status to inspect open documents.");
                            }

                            var currentEpoch = _runtime.GetCurrentEpoch(doc);
                            if (currentEpoch != expectedEpoch)
                            {
                                return EpochMismatch(doc.Identity, expectedEpoch, currentEpoch);
                            }

                            var effectivePath = !string.IsNullOrWhiteSpace(targetPath)
                                ? targetPath
                                : (action == "save" && doc.File.HasPath ? doc.File.Path : null);

                            if (string.IsNullOrWhiteSpace(effectivePath))
                            {
                                return Gh2Responses.Error(
                                    400,
                                    "missing_save_path",
                                    $"'{action}' requires a target 'path' because the document has no existing file path.",
                                    "Pass a .ghz file path.");
                            }

                            if (!string.Equals(IoPath.GetExtension(effectivePath), ".ghz", StringComparison.OrdinalIgnoreCase))
                            {
                                return Gh2Responses.Error(
                                    400,
                                    "invalid_save_extension",
                                    $"Target path '{effectivePath}' must end with .ghz.",
                                    "Specify a path ending with .ghz.");
                            }

                            var writePolicy = _policy.CheckPathAgainstPolicy(effectivePath, forWrite: true, roots);
                            if (!writePolicy.Allowed)
                            {
                                return Gh2Responses.Error(
                                    403,
                                    writePolicy.ErrorCode!,
                                    writePolicy.Message!,
                                    "Choose a writable .ghz path outside Rook's internal store and inside configured trusted roots.");
                            }

                            if (IoFile.Exists(effectivePath) && !overwrite)
                            {
                                return Gh2Responses.Error(
                                    409,
                                    "destination_exists",
                                    $"Destination '{effectivePath}' already exists and overwrite=false.",
                                    "Pass overwrite=true if you intend to replace the existing file.");
                            }

                            var dir = IoPath.GetDirectoryName(IoPath.GetFullPath(effectivePath));
                            if (!string.IsNullOrWhiteSpace(dir))
                            {
                                IoDirectory.CreateDirectory(dir);
                            }

                            var scopeExited = false;
                            var scopeLease = _runtime.EnterRookMutationScope(doc);
                            bool savedOk;
                            try
                            {
                                var io = new DocumentIO(doc, false, false, false, false);
                                savedOk = action == "save"
                                    ? io.Save(effectivePath, FileContents.All)
                                    : io.SaveCopy(effectivePath, FileContents.All);
                            }
                            finally
                            {
                                if (!scopeExited)
                                {
                                    scopeExited = true;
                                    _runtime.ExitRookMutationScope(doc, scopeLease, mutated: false);
                                }
                            }

                            if (!savedOk)
                            {
                                return Gh2Responses.Error(
                                    500,
                                    "gh2_save_failed",
                                    $"Grasshopper 2 {action} failed for '{effectivePath}'.",
                                    "Check disk permissions and destination path validity.");
                            }

                            var rec = _runtime.EnsureTrackedOnUiThread(doc);
                            if (action == "save")
                            {
                                var markLease = _runtime.EnterRookMutationScope(doc);
                                _runtime.ExitRookMutationScope(doc, markLease, mutated: true);
                            }
                            var fullSaved = IoPath.GetFullPath(effectivePath);
                            var liveDocFilePath = doc.File.HasPath ? doc.File.Path : null;
                            var serial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                            var docGuidStr = doc.Identity.ToString("D");
                            var locatorPath = action == "save" ? fullSaved : liveDocFilePath;
                            return Gh2Responses.Ok(new
                            {
                                action,
                                docIdentity = docGuidStr,
                                epoch = rec.Epoch,
                                changed = action == "save",
                                savedPath = fullSaved,
                                liveDocFilePath,
                                modified = doc.Modified,
                                custodyMode = rec.LastKnownCustodyMode,
                                k1SchemaVersion = 1,
                                liveKey = BuildLiveKey(hostGen, serial, docGuidStr, rec.Epoch),
                                documentLocator = BuildDocumentLocator(locatorPath, null, rec.LastKnownCustodyMode),
                            });
                        }, onLateComplete: null);
                    }
                    catch (UiDispatchInProgressException uiEx)
                    {
                        return Gh2Responses.ErrorIndeterminateChange(
                            504,
                            "ui_dispatch_in_progress",
                            uiEx.Message,
                            "Call gh2_status and gh2_snapshot before retrying.",
                            details: new { action, uiDispatchInProgress = true, timedOut = true });
                    }
                }

                case "close":
                {
                    var docIdStr = GetString(req, "doc_identity");
                    if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out _))
                    {
                        return Gh2Responses.Error(400, "doc_identity_required", "gh2_document(close) requires an explicit valid 'doc_identity'.", "Get docIdentity from gh2_status or gh2_document(new/open).");
                    }
                    if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
                    {
                        return epErr!;
                    }

                    var saveIfDirty = GetBool(req, "save_if_dirty") ?? false;
                    var discardUnsaved = GetBool(req, "discard_unsaved") ?? false;
                    if (saveIfDirty && discardUnsaved)
                    {
                        return Gh2Responses.Error(
                            400,
                            "invalid_close_flags",
                            "Cannot set both save_if_dirty=true and discard_unsaved=true.",
                            "Pass either save_if_dirty=true or discard_unsaved=true.");
                    }
                    var targetPath = GetString(req, "path");
                    var overwrite = GetBool(req, "overwrite") ?? false;

                    try
                    {
                        return _runtime.RunOnUiThreadTracked(() =>
                        {
                            var serErr = VerifyRhinoSerialOnUiThread(expectedRhinoSerial);
                            if (serErr != null) return serErr;

                            var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                            if (doc == null)
                            {
                                return Gh2Responses.Error(404, errCode!, errMsg!, "Call gh2_status to inspect open documents.");
                            }

                            var currentEpoch = _runtime.GetCurrentEpoch(doc);
                            if (currentEpoch != expectedEpoch)
                            {
                                return EpochMismatch(doc.Identity, expectedEpoch, currentEpoch);
                            }

                            var savedBeforeClose = false;
                            var discardedChanges = false;
                            string? savedPathOut = null;

                            if (doc.Modified)
                            {
                                if (discardUnsaved)
                                {
                                    doc.Unmodify();
                                    discardedChanges = true;
                                }
                                else if (!saveIfDirty)
                                {
                                    return Gh2Responses.Error(
                                        409,
                                        "document_dirty_close_refused",
                                        "Document has unsaved modifications and save_if_dirty=false.",
                                        "Pass save_if_dirty=true to save before closing, or discard_unsaved=true to discard changes.");
                                }
                                else
                                {
                                    var effectivePath = !string.IsNullOrWhiteSpace(targetPath)
                                        ? targetPath
                                        : (doc.File.HasPath ? doc.File.Path : null);
                                    if (string.IsNullOrWhiteSpace(effectivePath))
                                    {
                                        return Gh2Responses.Error(
                                            400,
                                            "missing_save_path",
                                            "Cannot save dirty unsaved document on close without a destination 'path'.",
                                            "Pass a '.ghz' path with save_if_dirty=true, or set discard_unsaved=true.");
                                    }

                                    if (!string.Equals(IoPath.GetExtension(effectivePath), ".ghz", StringComparison.OrdinalIgnoreCase))
                                    {
                                        return Gh2Responses.Error(
                                            400,
                                            "invalid_save_extension",
                                            $"Target path '{effectivePath}' must end with .ghz.",
                                            "Specify a path ending with .ghz.");
                                    }

                                    var writePolicy = _policy.CheckPathAgainstPolicy(effectivePath, forWrite: true, roots);
                                    if (!writePolicy.Allowed)
                                    {
                                        return Gh2Responses.Error(
                                            403,
                                            writePolicy.ErrorCode!,
                                            writePolicy.Message!,
                                            "Choose a writable .ghz path outside Rook's internal store and inside configured trusted roots.");
                                    }

                                    var fullSaveTarget = IoPath.GetFullPath(effectivePath);
                                    var isExistingOwnFile = doc.File.HasPath &&
                                        string.Equals(IoPath.GetFullPath(doc.File.Path), fullSaveTarget, StringComparison.OrdinalIgnoreCase);
                                    if (IoFile.Exists(fullSaveTarget) && !overwrite && !isExistingOwnFile)
                                    {
                                        return Gh2Responses.Error(
                                            409,
                                            "destination_exists",
                                            $"Destination '{fullSaveTarget}' already exists and overwrite=false.",
                                            "Pass overwrite=true if you intend to replace the existing file.");
                                    }

                                    var dir = IoPath.GetDirectoryName(fullSaveTarget);
                                    if (!string.IsNullOrWhiteSpace(dir))
                                    {
                                        IoDirectory.CreateDirectory(dir);
                                    }

                                    var closeSaveLease = _runtime.EnterRookMutationScope(doc);
                                    bool savedOk;
                                    try
                                    {
                                        var io = new DocumentIO(doc, false, false, false, false);
                                        savedOk = io.Save(fullSaveTarget, FileContents.All);
                                    }
                                    finally
                                    {
                                        _runtime.ExitRookMutationScope(doc, closeSaveLease, mutated: false);
                                    }

                                    if (!savedOk)
                                    {
                                        return Gh2Responses.Error(
                                            500,
                                            "gh2_save_failed",
                                            $"Grasshopper 2 save before close failed for '{fullSaveTarget}'. Document remains open.",
                                            "Check disk permissions and destination path validity.");
                                    }

                                    savedBeforeClose = true;
                                    savedPathOut = fullSaveTarget;
                                }
                            }

                            var closedId = doc.Identity;
                            doc.Close();
                            _runtime.UntrackDocument(closedId);

                            return Gh2Responses.Ok(new
                            {
                                action = "close",
                                docIdentity = closedId.ToString("D"),
                                closed = true,
                                savedBeforeClose,
                                savedPath = savedPathOut,
                                discardedUnsavedChanges = discardedChanges,
                            });
                        }, onLateComplete: null);
                    }
                    catch (UiDispatchInProgressException uiEx)
                    {
                        return Gh2Responses.ErrorIndeterminateChange(
                            504,
                            "ui_dispatch_in_progress",
                            uiEx.Message,
                            "Call gh2_status and gh2_snapshot before retrying.",
                            details: new { action = "close", uiDispatchInProgress = true, timedOut = true });
                    }
                }

                default:
                    return Gh2Responses.Error(
                        400,
                        "invalid_document_action",
                        $"Invalid action '{action}'.",
                        "Pass action as one of: new, open, save, save_copy, close.");
            }
        }

        private Gh2Result HandleLibrary(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            if (expectedRhinoSerial.HasValue)
            {
                var serialErr = _runtime.RunOnUiThread(() => VerifyRhinoSerialOnUiThread(expectedRhinoSerial));
                if (serialErr != null)
                {
                    return serialErr;
                }
            }

            var query = GetString(req, "query")?.Trim();
            var chapter = GetString(req, "chapter")?.Trim();
            var ioId = GetString(req, "io_id")?.Trim();
            var includeObsolete = GetBool(req, "include_obsolete") ?? false;
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var versionKey = _runtime.PluginSetHash;
            var filterHash = Gh2Json.ComputeSha256Hex($"q={query}|c={chapter}|id={ioId}|obs={includeObsolete}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "library", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_library without cursor.");
            }

            var filtered = _runtime.GetCatalogueEntries()
                .Where(e => includeObsolete || !e.Obsolete)
                .Where(e => string.IsNullOrEmpty(ioId) || string.Equals(e.IoId, ioId, StringComparison.OrdinalIgnoreCase))
                .Where(e => string.IsNullOrEmpty(chapter) || e.Chapter.Contains(chapter, StringComparison.OrdinalIgnoreCase))
                .Where(e => string.IsNullOrEmpty(query) ||
                            e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            e.Info.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                            e.Section.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

            return Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                filtered,
                token!.Offset,
                hostGen,
                "library",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["pluginSetHash"] = versionKey,
                    ["totalMatching"] = filtered.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["items"] = page,
                });
        }

        private static (int ClosedCount, List<string> Errors) CloseOpenedDocs(IEnumerable<Document> docs, Gh2RuntimeService runtime)
        {
            var closedCount = 0;
            var errors = new List<string>();
            foreach (var d in docs)
            {
                try { runtime.UntrackDocument(d.Identity); } catch { }
                try
                {
                    d.Unmodify();
                    d.Close();
                    closedCount++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{d.Identity:D}: {ex.Message}");
                }
            }
            return (closedCount, errors);
        }

    }
}
