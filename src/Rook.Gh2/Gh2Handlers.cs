using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Grasshopper2.Components;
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
using EtoPointF = Eto.Drawing.PointF;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;
using SysAction = System.Action;

namespace Rook.Gh2
{
    internal sealed class Gh2Handlers
    {
        private readonly Gh2PolicyGuard _policy;
        private readonly Gh2RuntimeService _runtime;
        private readonly Gh2OperationRegistry _ops;

        public Gh2Handlers(Gh2PolicyGuard policy, Gh2RuntimeService runtime, Gh2OperationRegistry ops)
        {
            _policy = policy;
            _runtime = runtime;
            _ops = ops;
        }

        public Gh2Result Handle(JsonElement req, int maxCapacityBytes)
        {
            var op = GetString(req, "op") ?? "";
            var hostGen = _runtime.GetHostGenerationId(GetString(req, "host_generation_id"));

            if (op == "status")
            {
                return HandleStatus(req);
            }

            var (ok, initErr) = _runtime.EnsureInitialized();
            if (!ok)
            {
                return Gh2Responses.Error(
                    503,
                    "gh2_runtime_init_failed",
                    $"Grasshopper 2 runtime failed to initialize: {initErr}",
                    "Check Rhino 9 Grasshopper 2 installation and call gh2_status.");
            }

            return op switch
            {
                "document" => HandleDocument(req, hostGen),
                "library" => HandleLibrary(req, hostGen, maxCapacityBytes),
                "snapshot" => HandleSnapshot(req, hostGen, maxCapacityBytes),
                "inspect_output" => HandleInspectOutput(req, hostGen, maxCapacityBytes),
                "errors" => HandleErrors(req, hostGen, maxCapacityBytes),
                "edit" => HandleEdit(req),
                "undo" => HandleUndo(req),
                "create_script" => HandleCreateScript(req),
                _ => Gh2Responses.Error(
                    400,
                    "unknown_gh2_op",
                    $"Unsupported GH2 operation '{op}'.",
                    "Use one of: status, document, library, snapshot, inspect_output, errors, edit, undo, create_script."),
            };
        }

        private sealed record SnapshotUiResult(
            bool Ok, string ErrCode, string ErrMsg, string DocId, long Epoch,
            bool Mod, int Mods, string Hash, string? FilePath, string CustodyMode,
            int UndoDepth, string? FirstUndo, string? FirstRedo,
            List<object> Items, List<object> Wires);

        private sealed record InspectOutputUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string DocId, long Epoch, string ParamId, string ParamName,
            string Phase, bool Stale, string StateKind,
            List<object> Messages, List<object> Twigs, object? AmbiguousMatches);

        private sealed record ErrorsUiResult(
            bool Ok, string ErrCode, string ErrMsg, string DocId, long Epoch, List<object> Items);

        private sealed record EditMutationUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            bool Changed, bool UndoMerged, long Epoch,
            Dictionary<string, string> CreatedIds, int FailedIdx, bool RollbackVerified);

        private sealed record UndoUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string? RecordName, List<string> AssociatedIds,
            int PreDepth, int PostDepth, long Epoch, bool MergedDetected);

        private sealed record CreateScriptUiResult(
            int Status, string ErrCode, string ErrMsg, string Next,
            string ObjectId, string ConsoleOutId, long Epoch,
            List<object> InPins, List<object> OutPins);

        private Gh2Result HandleStatus(JsonElement req)
        {
            var operationId = GetString(req, "operation_id");
            var (ok, initError) = _runtime.EnsureInitialized();
            var roots = _policy.LoadTrustedRoots();
            var plugins = _runtime.GetLoadedPluginsSnapshot().Values
                .OrderBy(p => p.Name)
                .Select(p => new { id = p.Id.ToString("D"), name = p.Name, version = p.Version, isMcNeel = p.IsMcNeel })
                .ToList();

            var openDocs = ok
                ? _runtime.RunOnUiThread(() => _runtime.SnapshotOpenDocumentsOnUiThread())
                : Array.Empty<TrackedDocumentSnapshot>();

            var opReceipt = !string.IsNullOrWhiteSpace(operationId) ? _ops.TryGet(operationId) : null;

            return Gh2Responses.Ok(new
            {
                rhinoVersion = $"{RhinoApp.ExeVersion}.{RhinoApp.ExeServiceRelease}",
                gh2BridgeReady = ok,
                k1State = _runtime.K1State,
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
                openDocuments = openDocs,
                operationReceipt = opReceipt,
                scopeLimits = new[]
                {
                    "L-1: rhino_execute/rhino_command routes outside gate",
                    "L-2: UI/file-watcher/external solves untracked by admission"
                },
            });
        }

        private Gh2Result HandleDocument(JsonElement req, string hostGen)
        {
            var action = (GetString(req, "action") ?? "").Trim().ToLowerInvariant();
            var roots = _policy.LoadTrustedRoots();

            switch (action)
            {
                case "new":
                {
                    return _runtime.RunOnUiThread(() =>
                    {
                        var doc = Document.NewInertDocument();
                        var rec = _runtime.EnsureTrackedOnUiThread(doc, rookCreatedUnsaved: true);
                        return Gh2Responses.Ok(new
                        {
                            action = "new",
                            docIdentity = doc.Identity.ToString("D"),
                            epoch = rec.Epoch,
                            custodyMode = rec.LastKnownCustodyMode,
                            filePath = (string?)null,
                            trustedRootsStatus = roots.Status,
                            liveKey = new { hostGenerationId = hostGen, gh2DocIdentity = doc.Identity.ToString("D"), epoch = rec.Epoch },
                        });
                    });
                }

                case "open":
                {
                    var path = GetString(req, "path");
                    var loadedPlugins = _runtime.GetLoadedPluginsSnapshot();
                    var check = _policy.InspectArchiveForOpen(
                        path ?? "",
                        loadedPlugins,
                        _runtime.ResolveCatalogueMetadata,
                        _runtime.IsKnownCatalogId);

                    if (!check.Allowed)
                    {
                        return Gh2Responses.Error(
                            400,
                            check.ErrorCode ?? "open_refused",
                            check.Message ?? "Pre-open inspection refused this archive.",
                            check.NextAction ?? "Verify file path, format (.ghz), and required plugins.");
                    }

                    return _runtime.RunOnUiThread(() =>
                    {
                        var beforeDocs = new HashSet<Guid>(Document.AllDocuments.Select(d => d.Identity));
                        var io = new DocumentIO(null!, false, false, false, false);
                        var openedOk = io.Open(check.CanonicalPath!, Array.Empty<Document>(), _ => { });
                        var openedDoc = io.Document;

                        var newlyAdded = Document.AllDocuments
                            .Where(d => !beforeDocs.Contains(d.Identity))
                            .ToList();

                        if (!openedOk || openedDoc == null)
                        {
                            CloseOpenedDocs(newlyAdded);
                            return Gh2Responses.Error(
                                422,
                                "gh2_open_failed",
                                $"Grasshopper 2 DocumentIO.Open failed for '{check.CanonicalPath}'.",
                                "Inspect the file in Grasshopper 2 UI to see load errors.");
                        }

                        var placeholders = openedDoc.Objects.Forwards
                            .Where(o => o.GetType().FullName?.Contains("Placeholder", StringComparison.OrdinalIgnoreCase) ?? false)
                            .Select(o => $"{o.UserName} ({o.GetType().FullName})")
                            .ToList();

                        if (placeholders.Count > 0)
                        {
                            if (!newlyAdded.Contains(openedDoc))
                            {
                                newlyAdded.Add(openedDoc);
                            }
                            CloseOpenedDocs(newlyAdded);
                            return Gh2Responses.Error(
                                422,
                                "late_placeholder_detected",
                                $"Opened archive produced {placeholders.Count} placeholder object(s) and was closed cleanly: {string.Join(", ", placeholders)}.",
                                "Replace missing/obsolete components before opening via Rook.",
                                details: new { openedAndClosed = true, placeholders });
                        }

                        var rec = _runtime.EnsureTrackedOnUiThread(openedDoc, rookCreatedUnsaved: false);
                        var undoDepth = openedDoc.Undo.CentralUndoSequence.Count();
                        return Gh2Responses.Ok(new
                        {
                            action = "open",
                            docIdentity = openedDoc.Identity.ToString("D"),
                            epoch = rec.Epoch,
                            filePath = openedDoc.File.HasPath ? openedDoc.File.Path : check.CanonicalPath,
                            contentSha256 = check.ContentSha256,
                            custodyMode = check.CustodyMode,
                            undoDepth,
                            objectCount = openedDoc.Objects.Count,
                            receipt = new
                            {
                                visitedFiles = check.VisitedFiles,
                                n1Slots = check.N1Slots,
                                declaredDependencies = check.DeclaredDependencies,
                                scripts = check.Scripts,
                                thirdPartyTypes = check.ThirdPartyTypes,
                                aiComponents = check.AiComponents,
                                trustedRootsStatus = roots.Status,
                                pluginSetHash = _runtime.PluginSetHash,
                                examinedTableRevision = _policy.ExaminedTableRevision,
                                limitsRevision = _policy.LimitsRevision,
                            },
                        });
                    });
                }

                case "save":
                case "save_copy":
                {
                    var docIdStr = GetString(req, "doc_identity");
                    if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
                    {
                        return epErr!;
                    }

                    var targetPath = GetString(req, "path");
                    var overwrite = GetBool(req, "overwrite") ?? false;

                    return _runtime.RunOnUiThread(() =>
                    {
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

                        _runtime.EnterRookMutationScope(doc);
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
                            // Epoch closed below once save result is known
                        }

                        if (!savedOk)
                        {
                            _runtime.ExitRookMutationScope(doc, mutated: false);
                            return Gh2Responses.Error(
                                500,
                                "gh2_save_failed",
                                $"Grasshopper 2 {action} failed for '{effectivePath}'.",
                                "Check disk permissions and destination path validity.");
                        }

                        var newEpoch = _runtime.ExitRookMutationScope(doc, mutated: action == "save");
                        return Gh2Responses.Ok(new
                        {
                            action,
                            docIdentity = doc.Identity.ToString("D"),
                            epoch = newEpoch,
                            savedPath = IoPath.GetFullPath(effectivePath),
                            liveDocFilePath = doc.File.HasPath ? doc.File.Path : null,
                            modified = doc.Modified,
                            custodyMode = _runtime.EnsureTrackedOnUiThread(doc).LastKnownCustodyMode,
                        });
                    });
                }

                case "close":
                {
                    var docIdStr = GetString(req, "doc_identity");
                    if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
                    {
                        return epErr!;
                    }

                    var saveIfDirty = GetBool(req, "save_if_dirty") ?? false;
                    return _runtime.RunOnUiThread(() =>
                    {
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

                        if (doc.Modified && !saveIfDirty)
                        {
                            return Gh2Responses.Error(
                                409,
                                "document_dirty_close_refused",
                                "Document has unsaved modifications and save_if_dirty=false.",
                                "Save via gh2_document(action='save') or retry close with save_if_dirty=true if discarding or saving is intended.");
                        }

                        var closedId = doc.Identity;
                        doc.Unmodify();
                        doc.Close();
                        _runtime.UntrackDocument(closedId);

                        return Gh2Responses.Ok(new
                        {
                            action = "close",
                            docIdentity = closedId.ToString("D"),
                            closed = true,
                        });
                    });
                }

                default:
                    return Gh2Responses.Error(
                        400,
                        "invalid_document_action",
                        $"Invalid action '{action}'.",
                        "Pass action as one of: new, open, save, save_copy, close.");
            }
        }

        private Gh2Result HandleLibrary(JsonElement req, string hostGen, int maxCapacityBytes)
        {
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

        private Gh2Result HandleSnapshot(JsonElement req, string hostGen, int maxCapacityBytes)
        {
            var docIdStr = GetString(req, "doc_identity");
            var includeWires = GetBool(req, "include_wires") ?? true;
            var includeLayout = GetBool(req, "include_layout") ?? false;
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var snapData = _runtime.RunOnUiThread(() =>
            {
                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new SnapshotUiResult(false, errCode!, errMsg!, "", 0L,
                        false, 0, "", null, "untrusted", 0, null, null, new List<object>(), new List<object>());
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var items = new List<object>();

                foreach (var obj in doc.Objects.Forwards)
                {
                    double? sliderMin = null, sliderMax = null, sliderVal = null;
                    if (obj is NumberSliderObject slider)
                    {
                        var lim = slider.InternalSlider.Limits;
                        sliderMin = lim.HasLowerLimit ? (double)lim.Lower : null;
                        sliderMax = lim.HasUpperLimit ? (double)lim.Upper : null;
                        sliderVal = (double)slider.InternalSlider.Values.Average;
                    }

                    IReadOnlyList<object>? inParams = null;
                    IReadOnlyList<object>? outParams = null;
                    if (obj is Component comp)
                    {
                        inParams = comp.Parameters.Inputs
                            .Select((p, idx) => (object)new
                            {
                                index = idx,
                                paramId = p.InstanceId.ToString("D"),
                                userName = p.UserName,
                                name = p.Nomen.Name,
                                access = p.Access.ToString(),
                                phase = p.Phase.ToString(),
                            })
                            .ToList();
                        outParams = comp.Parameters.Outputs
                            .Select((p, idx) => (object)new
                            {
                                index = idx,
                                paramId = p.InstanceId.ToString("D"),
                                userName = p.UserName,
                                name = p.Nomen.Name,
                                access = p.Access.ToString(),
                                phase = p.Phase.ToString(),
                            })
                            .ToList();
                    }

                    object? listenInfo = null;
                    if (obj is Listen listenObj)
                    {
                        listenInfo = new
                        {
                            userName = listenObj.UserName,
                            shoutId = listenObj.ShoutId == Guid.Empty ? null : listenObj.ShoutId.ToString("D"),
                            dependencyIndex = listenObj.DependencyIndex.ToString(),
                            currentDependency = SerializeAbsRelPaths(listenObj.CurrentDependency),
                            slots = new
                            {
                                A = SerializeAbsRelPaths(listenObj.DependencyA),
                                B = SerializeAbsRelPaths(listenObj.DependencyB),
                                C = SerializeAbsRelPaths(listenObj.DependencyC),
                                D = SerializeAbsRelPaths(listenObj.DependencyD),
                            },
                        };
                    }

                    object? shoutInfo = null;
                    if (obj is Shout shoutObj)
                    {
                        shoutInfo = new
                        {
                            userName = shoutObj.UserName,
                            streamData = shoutObj.StreamData,
                            streamPath = shoutObj.StreamPath,
                            streamBackup = shoutObj.StreamBackup,
                            clusterOutput = shoutObj.ClusterOutput,
                        };
                    }

                    var proxy = ObjectProxies.FindByType(obj.GetType());
                    items.Add(new
                    {
                        instanceId = obj.InstanceId.ToString("D"),
                        ioId = proxy?.Id.ToString("D"),
                        typeName = obj.GetType().FullName,
                        userName = obj.UserName,
                        nomenName = obj.Nomen.Name,
                        displayName = obj.DisplayName,
                        phase = obj.Phase.ToString(),
                        enabled = obj.Activity == ObjectActivity.Enabled,
                        pivot = includeLayout ? new { x = obj.Attributes.Pivot.X, y = obj.Attributes.Pivot.Y } : null,
                        slider = sliderVal.HasValue ? new { value = sliderVal, min = sliderMin, max = sliderMax } : null,
                        listen = listenInfo,
                        shout = shoutInfo,
                        inputs = inParams,
                        outputs = outParams,
                    });
                }

                var wires = includeWires
                    ? doc.Objects.AllWires.Select(w => (object)new { sourceParamId = w.Source.ToString("D"), targetParamId = w.Target.ToString("D") }).ToList()
                    : new List<object>();

                return new SnapshotUiResult(
                    true, "", "",
                    doc.Identity.ToString("D"),
                    rec.Epoch,
                    doc.Modified,
                    doc.Modifications,
                    doc.Hash.ToString("D"),
                    doc.File.HasPath ? doc.File.Path : null,
                    rec.LastKnownCustodyMode,
                    doc.Undo.CentralUndoSequence.Count(),
                    Gh2RuntimeService.FormatUndoRecordName(doc.Undo.FirstUndo?.Record),
                    Gh2RuntimeService.FormatUndoRecordName(doc.Undo.FirstRedo?.Record),
                    items,
                    wires);
            });

            if (!snapData.Ok)
            {
                return Gh2Responses.Error(404, snapData.ErrCode, snapData.ErrMsg, "Open or create a GH2 document via gh2_document.");
            }

            var versionKey = $"{snapData.DocId}:{snapData.Epoch}";
            var filterHash = Gh2Json.ComputeSha256Hex($"wires={includeWires}|layout={includeLayout}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "snapshot", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_snapshot without cursor.");
            }

            return Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                snapData.Items,
                token!.Offset,
                hostGen,
                "snapshot",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = snapData.DocId,
                    ["epoch"] = snapData.Epoch,
                    ["modified"] = snapData.Mod,
                    ["modifications"] = snapData.Mods,
                    ["hash"] = snapData.Hash,
                    ["filePath"] = snapData.FilePath,
                    ["custodyMode"] = snapData.CustodyMode,
                    ["undoDepth"] = snapData.UndoDepth,
                    ["firstUndoName"] = snapData.FirstUndo,
                    ["firstRedoName"] = snapData.FirstRedo,
                    ["totalObjects"] = snapData.Items.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["objects"] = page,
                    ["wires"] = token.Offset == 0 ? snapData.Wires : null,
                });
        }

        private Gh2Result HandleInspectOutput(JsonElement req, string hostGen, int maxCapacityBytes)
        {
            var objectIdStr = GetString(req, "object_id");
            if (string.IsNullOrWhiteSpace(objectIdStr) || !Guid.TryParse(objectIdStr, out var objectGuid))
            {
                return Gh2Responses.Error(400, "invalid_object_id", "A valid GUID 'object_id' is required.", "Get object instanceId from gh2_snapshot.");
            }

            var docIdStr = GetString(req, "doc_identity");
            var selectorEl = req.TryGetProperty("param_name_or_index", out var pEl) ? pEl : default;
            var selectorStr = selectorEl.ValueKind == JsonValueKind.String
                ? selectorEl.GetString()
                : (selectorEl.ValueKind == JsonValueKind.Number ? selectorEl.GetInt32().ToString(CultureInfo.InvariantCulture) : null);
            var maxItemsPerTwig = Math.Clamp(GetInt(req, "max_items_per_twig") ?? 100, 1, 2000);
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var inspectData = _runtime.RunOnUiThread(() =>
            {
                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new InspectOutputUiResult(404, errCode!, errMsg!, "Open a GH2 document.",
                        "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var obj = doc.Objects.Find(objectGuid);
                if (obj == null)
                {
                    return new InspectOutputUiResult(404, "object_not_found", $"Object '{objectGuid:D}' was not found in document '{doc.Identity:D}'.",
                        "Call gh2_snapshot to list current object IDs.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                }

                IParameter? targetParam = null;
                if (obj is IParameter directParam)
                {
                    targetParam = directParam;
                }
                else if (obj is Component comp)
                {
                    var outputs = comp.Parameters.Outputs.ToList();
                    if (outputs.Count == 0)
                    {
                        return new InspectOutputUiResult(400, "component_has_no_outputs", $"Component '{obj.UserName}' has zero output parameters.",
                            "Inspect another component or parameter.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                    }

                    if (string.IsNullOrWhiteSpace(selectorStr))
                    {
                        targetParam = outputs.Count == 2 && outputs[0].GetType().Name.Contains("Console", StringComparison.OrdinalIgnoreCase)
                            ? outputs[1]
                            : outputs[0];
                    }
                    else if (int.TryParse(selectorStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                    {
                        if (idx < 0 || idx >= outputs.Count)
                        {
                            return new InspectOutputUiResult(400, "parameter_index_out_of_range",
                                $"Output index {idx} out of range [0..{outputs.Count - 1}].",
                                "Use a valid param_name_or_index.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                        }
                        targetParam = outputs[idx];
                    }
                    else if (Guid.TryParse(selectorStr, out var pGuid))
                    {
                        targetParam = outputs.FirstOrDefault(p => p.InstanceId == pGuid);
                        if (targetParam == null)
                        {
                            return new InspectOutputUiResult(404, "parameter_not_found", $"Output parameter GUID '{pGuid:D}' not found on component.",
                                "Use gh2_snapshot to check output paramIds.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                        }
                    }
                    else
                    {
                        var matches = outputs
                            .Select((p, i) => (Param: p, Index: i))
                            .Where(x => string.Equals(x.Param.UserName, selectorStr, StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(x.Param.Nomen.Name, selectorStr, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        if (matches.Count == 0)
                        {
                            return new InspectOutputUiResult(404, "parameter_not_found", $"Output '{selectorStr}' not found.",
                                "Pass an exact output name, GUID, or 0-based index.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                        }
                        if (matches.Count > 1)
                        {
                            var matchList = matches.Select(m => new { index = m.Index, paramId = m.Param.InstanceId.ToString("D"), userName = m.Param.UserName }).ToList();
                            return new InspectOutputUiResult(400, "ambiguous_parameter_selector",
                                $"Multiple outputs match '{selectorStr}'. Pass an explicit numeric index or paramId.",
                                "Retry with param_name_or_index set to one of the returned indices.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), matchList);
                        }
                        targetParam = matches[0].Param;
                    }
                }
                else
                {
                    return new InspectOutputUiResult(400, "object_not_inspectable", $"Object '{obj.GetType().Name}' does not expose parameters.",
                        "Select a component or standalone parameter.", "", 0L, "", "", "", false, "", new List<object>(), new List<object>(), null);
                }

                var st = targetParam.State;
                var phaseStr = st?.Phase.ToString() ?? targetParam.Phase.ToString();
                var stale = st == null || st.Phase != Phase.Completed;
                var data = st?.Data;
                var msgs = ExtractMessages(data, targetParam);
                var tree = data?.Tree();

                string stateKind;
                var twigs = new List<object>();

                if (st == null || (data == null && st.Phase is Phase.Irrelevant or Phase.Expired or Phase.Computing))
                {
                    stateKind = "unavailable_unsolved";
                }
                else if (data == null)
                {
                    stateKind = "missing_data";
                }
                else if (tree == null)
                {
                    stateKind = data.Messages.Count > 0 ? "missing_data" : "unreadable";
                }
                else if (tree.PathCount == 0 || tree.LeafCount == 0)
                {
                    stateKind = "empty_tree";
                }
                else if (tree.ItemCount == 0 && tree.NullCount > 0)
                {
                    stateKind = "null_items";
                }
                else
                {
                    stateKind = "values";
                }

                if (tree != null)
                {
                    var paths = tree.Paths;
                    for (var ti = 0; ti < tree.PathCount; ti++)
                    {
                        var pathLabel = paths[ti].ToString();
                        var twig = tree.Twigs[ti];
                        var itemCount = twig.LeafCount;
                        var cap = Math.Min(itemCount, maxItemsPerTwig);
                        var serializedItems = new List<object?>();
                        for (var ii = 0; ii < cap; ii++)
                        {
                            serializedItems.Add(FormatDataItem(twig.ItemAt(ii)));
                        }

                        twigs.Add(new
                        {
                            path = pathLabel,
                            totalItems = itemCount,
                            nullCount = twig.NullCount,
                            omittedItems = itemCount - cap,
                            items = serializedItems,
                        });
                    }
                }

                return new InspectOutputUiResult(200, "", "", "", doc.Identity.ToString("D"), rec.Epoch,
                    targetParam.InstanceId.ToString("D"), targetParam.UserName ?? targetParam.Nomen.Name,
                    phaseStr, stale, stateKind, msgs, twigs, null);
            });

            if (inspectData.Status != 200)
            {
                return Gh2Responses.Error(
                    inspectData.Status,
                    inspectData.ErrCode,
                    inspectData.ErrMsg,
                    inspectData.Next,
                    details: inspectData.AmbiguousMatches);
            }

            var versionKey = $"{inspectData.DocId}:{inspectData.Epoch}:{inspectData.ParamId}";
            var filterHash = Gh2Json.ComputeSha256Hex($"obj={objectGuid:D}|p={inspectData.ParamId}|cap={maxItemsPerTwig}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "inspect_output", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_inspect_output without cursor.");
            }

            return Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                inspectData.Twigs,
                token!.Offset,
                hostGen,
                "inspect_output",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = inspectData.DocId,
                    ["epoch"] = inspectData.Epoch,
                    ["objectId"] = objectGuid.ToString("D"),
                    ["paramId"] = inspectData.ParamId,
                    ["paramName"] = inspectData.ParamName,
                    ["phase"] = inspectData.Phase,
                    ["stale"] = inspectData.Stale,
                    ["stateKind"] = inspectData.StateKind,
                    ["messages"] = token.Offset == 0 ? inspectData.Messages : null,
                    ["totalTwigs"] = inspectData.Twigs.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                });
        }

        private Gh2Result HandleErrors(JsonElement req, string hostGen, int maxCapacityBytes)
        {
            var docIdStr = GetString(req, "doc_identity");
            var severity = (GetString(req, "severity") ?? "all").Trim().ToLowerInvariant();
            var cursorStr = GetString(req, "cursor");
            var maxBytes = Gh2Responses.NormalizeMaxBytes(GetInt(req, "max_bytes"), maxCapacityBytes);

            var errorsResult = _runtime.RunOnUiThread(() =>
            {
                var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                if (doc == null)
                {
                    return new ErrorsUiResult(false, errCode!, errMsg!, "", 0L, new List<object>());
                }

                var rec = _runtime.EnsureTrackedOnUiThread(doc);
                var items = new List<object>();

                void AddMsgsForObject(IDocumentObject target, string scope, string? parentId)
                {
                    var st = target.State;
                    if (st?.FaultException != null && (severity == "all" || severity == "error"))
                    {
                        items.Add(new
                        {
                            objectId = target.InstanceId.ToString("D"),
                            parentObjectId = parentId,
                            userName = target.UserName ?? target.Nomen.Name,
                            scope,
                            level = "Error",
                            text = st.FaultException.GetBaseException().Message,
                            info = st.FaultException.GetType().FullName,
                        });
                    }

                    var msgs = st?.Data?.Messages;
                    if (msgs != null)
                    {
                        for (var mi = 0; mi < msgs.Count; mi++)
                        {
                            var m = msgs[mi];
                            var lvl = m.Level.ToString();
                            if (severity != "all" && !string.Equals(lvl, severity, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            items.Add(new
                            {
                                objectId = target.InstanceId.ToString("D"),
                                parentObjectId = parentId,
                                userName = target.UserName ?? target.Nomen.Name,
                                scope,
                                level = lvl,
                                text = m.Text,
                                info = m.Info,
                            });
                        }
                    }
                }

                foreach (var obj in doc.Objects.Forwards)
                {
                    AddMsgsForObject(obj, "object", null);
                    if (obj is Component comp)
                    {
                        var pid = obj.InstanceId.ToString("D");
                        foreach (var inp in comp.Parameters.Inputs) AddMsgsForObject(inp, "input_param", pid);
                        foreach (var outp in comp.Parameters.Outputs) AddMsgsForObject(outp, "output_param", pid);
                    }
                }

                return new ErrorsUiResult(true, "", "", doc.Identity.ToString("D"), rec.Epoch, items);
            });

            if (!errorsResult.Ok)
            {
                return Gh2Responses.Error(404, errorsResult.ErrCode, errorsResult.ErrMsg, "Open a GH2 document first.");
            }

            var versionKey = $"{errorsResult.DocId}:{errorsResult.Epoch}";
            var filterHash = Gh2Json.ComputeSha256Hex($"sev={severity}");
            if (!Gh2Cursor.TryDecodeAndValidate(cursorStr, hostGen, "errors", versionKey, filterHash, out var token, out var cursorErr))
            {
                return Gh2Responses.Error(409, "stale_cursor", cursorErr!, "Retry gh2_errors without cursor.");
            }

            return Gh2Responses.BuildPagedEnvelope(
                maxBytes,
                errorsResult.Items,
                token!.Offset,
                hostGen,
                "errors",
                versionKey,
                filterHash,
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["docIdentity"] = errorsResult.DocId,
                    ["epoch"] = errorsResult.Epoch,
                    ["severity"] = severity,
                    ["totalMatching"] = errorsResult.Items.Count,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["unlistedByReason"] = remaining > 0 ? new { byte_budget = remaining } : null,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["errors"] = page,
                });
        }

        private Gh2Result HandleEdit(JsonElement req)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_edit requires explicit 'doc_identity'.", "Get docIdentity from gh2_document or gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            if (!req.TryGetProperty("ops", out var opsEl) || opsEl.ValueKind != JsonValueKind.Array)
            {
                return Gh2Responses.Error(400, "invalid_ops", "'ops' must be a JSON array.", "Pass an array of edit operations.");
            }

            var opElements = opsEl.EnumerateArray().ToList();
            if (opElements.Count > 256)
            {
                return Gh2Responses.Error(400, "batch_too_large", $"Batch has {opElements.Count} ops; maximum is 256.", "Split edits across smaller batches.");
            }

            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            if (!Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "invalid_doc_identity", $"Invalid doc_identity '{docIdStr}'.", "Provide a valid document GUID.");
            }

            if (!_ops.TryReserve("edit", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            Document? targetDoc = null;
            bool editCommitted = false;

            try
            {
                var mutationOutcome = _runtime.RunOnUiThread(() =>
                {
                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new EditMutationUiResult(404, errCode!, errMsg!, "Call gh2_status to inspect open docs.",
                            false, false, 0L, new Dictionary<string, string>(), -1, true);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new EditMutationUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, but document is at epoch {curEpoch}.",
                            "Refresh gh2_snapshot to obtain the latest epoch.", false, false, curEpoch, new Dictionary<string, string>(), -1, true);
                    }

                    // Phase 1: Zero-mutation pre-validation of all ops
                    var tempIds = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < opElements.Count; i++)
                    {
                        var opItem = opElements[i];
                        var kind = (GetString(opItem, "op") ?? "").Trim().ToLowerInvariant();
                        switch (kind)
                        {
                            case "add_object":
                            {
                                var ioStr = GetString(opItem, "io_id");
                                if (!Guid.TryParse(ioStr, out var ioGuid) || !ObjectProxies.IsKnownId(ioGuid))
                                {
                                    return new EditMutationUiResult(400, "unknown_component_id", $"op[{i}] add_object: unknown io_id '{ioStr}'.",
                                        "Query gh2_library for valid component io_id values.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var tempId = GetString(opItem, "temp_id");
                                if (!string.IsNullOrWhiteSpace(tempId) && !tempIds.Add(tempId))
                                {
                                    return new EditMutationUiResult(400, "duplicate_temp_id", $"op[{i}] duplicate temp_id '{tempId}'.",
                                        "Use distinct temp_id strings per added object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "remove_object":
                            {
                                if (ResolveObjRef(doc, GetString(opItem, "object_id"), tempIds) == null && !tempIds.Contains(GetString(opItem, "object_id") ?? ""))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] remove_object: object_id '{GetString(opItem, "object_id")}' not found.",
                                        "Check object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "connect":
                            case "disconnect":
                            {
                                if (string.IsNullOrWhiteSpace(GetString(opItem, "source_object_id")) ||
                                    string.IsNullOrWhiteSpace(GetString(opItem, "target_object_id")))
                                {
                                    return new EditMutationUiResult(400, "missing_wire_endpoints", $"op[{i}] {kind} requires source_object_id and target_object_id.",
                                        "Provide source/target object IDs or temp_ids.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "set_slider":
                            {
                                var val = GetDouble(opItem, "value");
                                if (!val.HasValue)
                                {
                                    return new EditMutationUiResult(400, "missing_slider_value", $"op[{i}] set_slider requires numeric 'value'.",
                                        "Pass numeric value within slider limits.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var target = GetString(opItem, "object_id");
                                if (!string.IsNullOrWhiteSpace(target) && tempIds.Contains(target))
                                {
                                    // Deferred to Phase 2 after temp_id creation; type and range errors roll back cleanly.
                                    break;
                                }
                                var obj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                if (obj is not NumberSliderObject slider)
                                {
                                    return new EditMutationUiResult(400, "invalid_slider_target", $"op[{i}] set_slider target is not a NumberSliderObject.",
                                        "Verify object_id points to a NumberSliderObject in gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var lim = slider.InternalSlider.Limits;
                                var dec = Convert.ToDecimal(val.Value);
                                if ((lim.HasLowerLimit && dec < lim.Lower) || (lim.HasUpperLimit && dec > lim.Upper))
                                {
                                    return new EditMutationUiResult(400, "slider_value_out_of_range",
                                        $"op[{i}] slider value {val.Value} is outside [{lim.Lower}, {lim.Upper}].",
                                        $"Choose a value between {lim.Lower} and {lim.Upper}.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "rename":
                            case "move":
                            case "set_enabled":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target) || (!tempIds.Contains(target) && doc.Objects.Find(ParseGuidOrEmpty(target)) == null))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] {kind}: object_id '{target}' not found.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                break;
                            }
                            case "configure_listen":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_listen requires object_id.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                if (!tempIds.Contains(target))
                                {
                                    var existingObj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                    if (existingObj == null)
                                    {
                                        return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_listen: object_id '{target}' not found.",
                                            "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    if (existingObj is not Listen)
                                    {
                                        return new EditMutationUiResult(400, "invalid_listen_target", $"op[{i}] configure_listen target '{target}' is not a Listen parameter.",
                                            "Target a Grasshopper2.Parameters.Special.Listen object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                }
                                if (!TryParseListenDependency(opItem, out var listenSlot, out var hasSlot))
                                {
                                    return new EditMutationUiResult(400, "invalid_listen_slot", $"op[{i}] configure_listen has unrecognized slot value.",
                                        "Pass slot as 'A', 'B', 'C', 'D', 'local' (or 0, 1, 2, 3, -1).", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                var depPath = GetString(opItem, "path");
                                if (!string.IsNullOrWhiteSpace(depPath))
                                {
                                    if (!hasSlot || listenSlot == Listen.Dependency.Local)
                                    {
                                        return new EditMutationUiResult(400, "invalid_listen_slot",
                                            $"op[{i}] configure_listen requires a file slot ('A'..'D' or 0..3) when 'path' is provided.",
                                            "Specify slot='A', 'B', 'C', or 'D' alongside path.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    var pathCheck = _policy.CheckPathAgainstPolicy(depPath, forWrite: false);
                                    if (!pathCheck.Allowed)
                                    {
                                        return new EditMutationUiResult(403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                                            pathCheck.Message ?? $"op[{i}] configure_listen path denied by policy.",
                                            "Choose a path within configured trusted roots.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                }
                                break;
                            }
                            case "configure_shout":
                            {
                                var target = GetString(opItem, "object_id");
                                if (string.IsNullOrWhiteSpace(target))
                                {
                                    return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_shout requires object_id.",
                                        "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                }
                                if (!tempIds.Contains(target))
                                {
                                    var existingObj = doc.Objects.Find(ParseGuidOrEmpty(target));
                                    if (existingObj == null)
                                    {
                                        return new EditMutationUiResult(404, "object_not_found", $"op[{i}] configure_shout: object_id '{target}' not found.",
                                            "Verify object_id via gh2_snapshot.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    if (existingObj is not Shout)
                                    {
                                        return new EditMutationUiResult(400, "invalid_shout_target", $"op[{i}] configure_shout target '{target}' is not a Shout parameter.",
                                            "Target a Grasshopper2.Parameters.Special.Shout object.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                }
                                var streamPath = GetString(opItem, "stream_path");
                                if (!string.IsNullOrWhiteSpace(streamPath))
                                {
                                    if (_policy.IsProtectedInternalWritePath(streamPath, out var reason))
                                    {
                                        return new EditMutationUiResult(403, "protected_internal_path",
                                            reason ?? $"op[{i}] configure_shout stream_path targets a protected internal path.",
                                            "Choose a stream_path outside Rook's internal GH2 data store.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                    var pathCheck = _policy.CheckPathAgainstPolicy(streamPath, forWrite: true);
                                    if (!pathCheck.Allowed)
                                    {
                                        return new EditMutationUiResult(403, pathCheck.ErrorCode ?? "path_outside_trusted_roots",
                                            pathCheck.Message ?? $"op[{i}] configure_shout stream_path denied by policy.",
                                            "Choose a stream_path within configured trusted roots.", false, false, curEpoch, new Dictionary<string, string>(), i, true);
                                    }
                                }
                                break;
                            }
                            default:
                                return new EditMutationUiResult(400, "unknown_edit_op", $"op[{i}] unsupported edit op '{kind}'.",
                                    "Supported ops: add_object, remove_object, connect, disconnect, set_slider, rename, move, set_enabled, configure_listen, configure_shout.",
                                    false, false, curEpoch, new Dictionary<string, string>(), i, true);
                        }
                    }

                    // Phase 2: Execute with per-op compensating inverse capture (including op 0)
                    var undoPreDepth = doc.Undo.CentralUndoSequence.Count();
                    var createdByTemp = new Dictionary<string, IDocumentObject>(StringComparer.Ordinal);
                    var createdIds = new Dictionary<string, string>(StringComparer.Ordinal);
                    var rollbacks = new List<SysAction>();
                    var al = new ActionList();

                    _runtime.EnterRookMutationScope(doc);
                    int failedIdx = -1;
                    string? failReason = null;

                    try
                    {
                        for (var i = 0; i < opElements.Count; i++)
                        {
                            failedIdx = i;
                            var opItem = opElements[i];
                            var kind = (GetString(opItem, "op") ?? "").Trim().ToLowerInvariant();

                            switch (kind)
                            {
                                case "add_object":
                                {
                                    var ioGuid = Guid.Parse(GetString(opItem, "io_id")!);
                                    var x = (float)(GetDouble(opItem, "x") ?? 0.0);
                                    var y = (float)(GetDouble(opItem, "y") ?? 0.0);
                                    var created = ObjectProxies.TryEmit<IDocumentObject>(ioGuid);
                                    if (created == null)
                                    {
                                        throw new InvalidOperationException($"ObjectProxies.TryEmit returned null for {ioGuid:D}.");
                                    }

                                    doc.Methods.DropObject(created, new EtoPointF(x, y), al);
                                    var userName = GetString(opItem, "user_name");
                                    if (!string.IsNullOrWhiteSpace(userName))
                                    {
                                        created.UserName = userName;
                                    }

                                    var tempId = GetString(opItem, "temp_id");
                                    if (!string.IsNullOrWhiteSpace(tempId))
                                    {
                                        createdByTemp[tempId] = created;
                                        createdIds[tempId] = created.InstanceId.ToString("D");
                                    }

                                    rollbacks.Add(() => doc.Objects.Remove(created));
                                    break;
                                }

                                case "remove_object":
                                {
                                    var idStr = GetString(opItem, "object_id")!;
                                    var obj = ResolveObject(doc, idStr, createdByTemp)
                                        ?? throw new KeyNotFoundException($"Object '{idStr}' not found.");
                                    var priorLoc = obj.Attributes.Pivot;
                                    doc.Methods.DeleteObjects(new[] { obj }, Array.Empty<WireEnds>(), al);
                                    rollbacks.Add(() => doc.Objects.Add(obj, priorLoc));
                                    break;
                                }

                                case "connect":
                                {
                                    var srcParam = ResolveParam(doc, createdByTemp, GetString(opItem, "source_object_id")!, opItem, "source_param", false);
                                    var dstParam = ResolveParam(doc, createdByTemp, GetString(opItem, "target_object_id")!, opItem, "target_param", true);
                                    Connections.Connect(srcParam, dstParam, al);
                                    rollbacks.Add(() => Connections.Disconnect(srcParam, dstParam, new ActionList()));
                                    break;
                                }

                                case "disconnect":
                                {
                                    var srcParam = ResolveParam(doc, createdByTemp, GetString(opItem, "source_object_id")!, opItem, "source_param", false);
                                    var dstParam = ResolveParam(doc, createdByTemp, GetString(opItem, "target_object_id")!, opItem, "target_param", true);
                                    Connections.Disconnect(srcParam, dstParam, al);
                                    rollbacks.Add(() => Connections.Connect(srcParam, dstParam, new ActionList()));
                                    break;
                                }

                                case "set_slider":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as NumberSliderObject
                                        ?? throw new InvalidOperationException("Target is not a NumberSliderObject.");
                                    var priorValue = obj.InternalSlider.Values.Average;
                                    var nextValue = Convert.ToDecimal(GetDouble(opItem, "value")!.Value);
                                    var lim = obj.InternalSlider.Limits;
                                    if ((lim.HasLowerLimit && nextValue < lim.Lower) || (lim.HasUpperLimit && nextValue > lim.Upper))
                                    {
                                        throw new ArgumentOutOfRangeException("value", $"Slider value {nextValue} is outside [{lim.Lower}, {lim.Upper}].");
                                    }
                                    rollbacks.Add(() => obj.InternalSlider.Values.Assign(priorValue));
                                    obj.InternalSlider.Values.Assign(nextValue);
                                    break;
                                }

                                case "rename":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("Rename target not found.");
                                    var priorName = obj.UserName;
                                    var newName = GetString(opItem, "user_name") ?? "";
                                    var ra = new RenameAction(obj);
                                    al.Add(ra);
                                    obj.UserName = newName;
                                    rollbacks.Add(() => obj.UserName = priorName);
                                    break;
                                }

                                case "move":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("Move target not found.");
                                    var priorPivot = obj.Attributes.Pivot;
                                    var nx = (float)(GetDouble(opItem, "x") ?? priorPivot.X);
                                    var ny = (float)(GetDouble(opItem, "y") ?? priorPivot.Y);
                                    var pa = new PivotAction(obj);
                                    al.Add(pa);
                                    obj.Attributes.Pivot = new EtoPointF(nx, ny);
                                    rollbacks.Add(() => obj.Attributes.Pivot = priorPivot);
                                    break;
                                }

                                case "set_enabled":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp)
                                        ?? throw new KeyNotFoundException("set_enabled target not found.");
                                    var priorActivity = obj.Activity;
                                    var enabled = GetBool(opItem, "enabled") ?? true;
                                    if (enabled)
                                    {
                                        doc.Methods.EnableObjects(new[] { obj }, al);
                                    }
                                    else
                                    {
                                        doc.Methods.DisableObjects(new[] { obj }, al);
                                    }
                                    rollbacks.Add(() => obj.Activity = priorActivity);
                                    break;
                                }

                                case "configure_listen":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as Listen
                                        ?? throw new InvalidOperationException("Target is not a Listen parameter.");
                                    var priorName = obj.UserName;
                                    var priorIdx = obj.DependencyIndex;
                                    var priorA = obj.DependencyA;
                                    var priorB = obj.DependencyB;
                                    var priorC = obj.DependencyC;
                                    var priorD = obj.DependencyD;
                                    rollbacks.Add(() =>
                                    {
                                        obj.UserName = priorName;
                                        obj.DependencyIndex = priorIdx;
                                        obj.DependencyA = priorA;
                                        obj.DependencyB = priorB;
                                        obj.DependencyC = priorC;
                                        obj.DependencyD = priorD;
                                        obj.Expire();
                                    });

                                    if (opItem.TryGetProperty("user_name", out _))
                                    {
                                        var ra = new RenameAction(obj);
                                        al.Add(ra);
                                        obj.UserName = GetString(opItem, "user_name") ?? "";
                                    }

                                    TryParseListenDependency(opItem, out var dep, out var hasSlot);
                                    var depPath = GetString(opItem, "path");
                                    if (!string.IsNullOrWhiteSpace(depPath))
                                    {
                                        var fullTarget = IoPath.GetFullPath(depPath);
                                        var omitRel = GetBool(opItem, "omit_relative") ?? false;
                                        var origin = omitRel
                                            ? ""
                                            : (GetString(opItem, "origin_path") ?? (doc.File.HasPath ? doc.File.Path : ""));
                                        var paths = AbsRelPaths.FromAbsolute(fullTarget, origin);
                                        switch (dep)
                                        {
                                            case Listen.Dependency.FileA: obj.DependencyA = paths; break;
                                            case Listen.Dependency.FileB: obj.DependencyB = paths; break;
                                            case Listen.Dependency.FileC: obj.DependencyC = paths; break;
                                            case Listen.Dependency.FileD: obj.DependencyD = paths; break;
                                        }
                                        if (GetBool(opItem, "activate") ?? true)
                                        {
                                            obj.DependencyIndex = dep;
                                        }
                                    }
                                    else if (hasSlot)
                                    {
                                        obj.DependencyIndex = dep;
                                    }

                                    obj.Expire();
                                    break;
                                }

                                case "configure_shout":
                                {
                                    var obj = ResolveObject(doc, GetString(opItem, "object_id")!, createdByTemp) as Shout
                                        ?? throw new InvalidOperationException("Target is not a Shout parameter.");
                                    var priorName = obj.UserName;
                                    var priorStreamData = obj.StreamData;
                                    var priorStreamPath = obj.StreamPath;
                                    var priorStreamBackup = obj.StreamBackup;
                                    rollbacks.Add(() =>
                                    {
                                        obj.UserName = priorName;
                                        obj.StreamData = priorStreamData;
                                        obj.StreamPath = priorStreamPath;
                                        obj.StreamBackup = priorStreamBackup;
                                        obj.Expire();
                                    });

                                    if (opItem.TryGetProperty("user_name", out _))
                                    {
                                        var ra = new RenameAction(obj);
                                        al.Add(ra);
                                        obj.UserName = GetString(opItem, "user_name") ?? "";
                                    }

                                    var streamData = GetBool(opItem, "stream_data");
                                    if (streamData.HasValue)
                                    {
                                        obj.StreamData = streamData.Value;
                                    }

                                    if (opItem.TryGetProperty("stream_path", out var spEl) && spEl.ValueKind == JsonValueKind.String)
                                    {
                                        obj.StreamPath = spEl.GetString() ?? "";
                                    }

                                    var streamBackup = GetBool(opItem, "stream_backup");
                                    if (streamBackup.HasValue)
                                    {
                                        obj.StreamBackup = streamBackup.Value;
                                    }

                                    obj.Expire();
                                    break;
                                }
                            }
                        }

                        if (opElements.Count > 0)
                        {
                            doc.Undo.Do(new VerbNoun("Rook", "EditBatch"), al);
                        }
                        failedIdx = -1;
                    }
                    catch (Exception ex)
                    {
                        failReason = ex.Message;
                        var rollbackOk = true;
                        for (var r = rollbacks.Count - 1; r >= 0; r--)
                        {
                            try
                            {
                                rollbacks[r]();
                            }
                            catch
                            {
                                rollbackOk = false;
                            }
                        }

                        var epochAfterFail = _runtime.ExitRookMutationScope(doc, mutated: !rollbackOk);
                        return new EditMutationUiResult(
                            422,
                            rollbackOk ? "edit_batch_aborted_rolled_back" : "edit_rollback_incomplete",
                            $"op[{failedIdx}] failed: {failReason}",
                            rollbackOk ? "Fix the failing op parameters and retry." : "Inspect gh2_snapshot before continuing.",
                            !rollbackOk,
                            false,
                            epochAfterFail,
                            createdIds,
                            failedIdx,
                            rollbackOk);
                    }

                    var undoPostDepth = doc.Undo.CentralUndoSequence.Count();
                    var undoMerged = opElements.Count > 0 && undoPostDepth == undoPreDepth;
                    var newEpoch = _runtime.ExitRookMutationScope(doc, mutated: opElements.Count > 0);
                    return new EditMutationUiResult(200, "", "", "", opElements.Count > 0, undoMerged, newEpoch, createdIds, -1, true);
                });

                if (mutationOutcome.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", mutationOutcome.Changed, message: mutationOutcome.ErrMsg);
                    return Gh2Responses.Error(
                        mutationOutcome.Status,
                        mutationOutcome.ErrCode,
                        mutationOutcome.ErrMsg,
                        mutationOutcome.Next,
                        changed: mutationOutcome.Changed,
                        operationId: opRecord.OperationId,
                        details: new
                        {
                            failedOpIndex = mutationOutcome.FailedIdx,
                            rollbackVerified = mutationOutcome.RollbackVerified,
                            epoch = mutationOutcome.Epoch,
                        });
                }

                editCommitted = true;

                if (!solve || targetDoc == null)
                {
                    _ops.Complete(opRecord!.OperationId, "completed", mutationOutcome.Changed, "not_requested");
                    return Gh2Responses.Ok(new
                    {
                        docIdentity = parsedDocId.ToString("D"),
                        epoch = mutationOutcome.Epoch,
                        operationId = opRecord.OperationId,
                        changed = mutationOutcome.Changed,
                        createdObjectIds = mutationOutcome.CreatedIds,
                        undoMergedWithPrior = mutationOutcome.UndoMerged,
                        solveState = "not_requested",
                    });
                }

                var settlement = _runtime.ExecuteSolveAndWait(
                    targetDoc,
                    opRecord!,
                    editCommitted,
                    timeoutMs,
                    late => _ops.Complete(opRecord!.OperationId, "completed", editCommitted, late.SolveState, late.ErrorMessage));
                if (settlement.TimedOut)
                {
                    _ops.MarkTimedOutCancelling(opRecord!.OperationId, editCommitted, settlement.ErrorMessage!);
                    return Gh2Responses.Error(
                        504,
                        "solve_timed_out",
                        settlement.ErrorMessage!,
                        "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                        changed: editCommitted,
                        operationId: opRecord.OperationId,
                        details: new { editCommitted, timedOut = true, epoch = settlement.PostEpoch });
                }

                _ops.Complete(opRecord!.OperationId, "completed", editCommitted, settlement.SolveState, settlement.ErrorMessage);
                return Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    epoch = settlement.PostEpoch,
                    operationId = opRecord.OperationId,
                    changed = mutationOutcome.Changed,
                    createdObjectIds = mutationOutcome.CreatedIds,
                    undoMergedWithPrior = mutationOutcome.UndoMerged,
                    solveState = settlement.SolveState,
                    solutionId = settlement.SolutionId,
                    phase = settlement.Phase,
                    supersededBySolutionId = settlement.SupersededBySolutionId,
                    concurrentEditDuringSolve = settlement.ConcurrentEditDuringSolve,
                    errorMessage = settlement.ErrorMessage,
                });
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", editCommitted, message: ex.Message);
                return Gh2Responses.Error(500, "edit_failed", ex.Message, "Call gh2_status and gh2_snapshot to inspect state.", changed: editCommitted, operationId: opRecord.OperationId);
            }
        }

        private Gh2Result HandleUndo(JsonElement req)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_undo requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var direction = (GetString(req, "direction") ?? "undo").Trim().ToLowerInvariant();
            if (direction != "undo" && direction != "redo")
            {
                return Gh2Responses.Error(400, "invalid_undo_direction", $"direction must be 'undo' or 'redo', got '{direction}'.", "Pass direction='undo' or direction='redo'.");
            }

            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            if (!_ops.TryReserve("undo", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            Document? targetDoc = null;
            try
            {
                var undoRes = _runtime.RunOnUiThread(() =>
                {
                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new UndoUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            null, new List<string>(), 0, 0, 0L, false);
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new UndoUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot before retrying undo.", null, new List<string>(), 0, 0, curEpoch, false);
                    }

                    var targetNode = direction == "undo" ? doc.Undo.FirstUndo : doc.Undo.FirstRedo;
                    if (targetNode == null)
                    {
                        return new UndoUiResult(409, $"nothing_to_{direction}", $"Undo/Redo stack has no entry to {direction}.",
                            "No action was taken.", null, new List<string>(), 0, 0, curEpoch, false);
                    }

                    var recName = Gh2RuntimeService.FormatUndoRecordName(targetNode.Record) ?? "Unknown";
                    var assocIds = targetNode.Record?.AssociatedIds.Select(g => g.ToString("D")).ToList() ?? new List<string>();
                    var actionCount = targetNode.Record?.Count ?? 0;
                    var preDepth = doc.Undo.CentralUndoSequence.Count();

                    _runtime.EnterRookMutationScope(doc);
                    try
                    {
                        if (direction == "undo")
                        {
                            doc.Undo.Undo();
                        }
                        else
                        {
                            doc.Undo.Redo();
                        }
                    }
                    finally
                    {
                        // exited below
                    }

                    var postDepth = doc.Undo.CentralUndoSequence.Count();
                    var newEpoch = _runtime.ExitRookMutationScope(doc, mutated: true);
                    var mergedDetected = actionCount > 1;
                    return new UndoUiResult(200, "", "", "", recName, assocIds, preDepth, postDepth, newEpoch, mergedDetected);
                });

                if (undoRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "completed", false, message: undoRes.ErrMsg);
                    return Gh2Responses.Error(undoRes.Status, undoRes.ErrCode, undoRes.ErrMsg, undoRes.Next, changed: false, operationId: opRecord.OperationId);
                }

                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage));
                    if (settlement.TimedOut)
                    {
                        _ops.MarkTimedOutCancelling(opRecord!.OperationId, true, settlement.ErrorMessage!);
                        return Gh2Responses.Error(
                            504,
                            "solve_timed_out",
                            settlement.ErrorMessage!,
                            "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                            changed: true,
                            operationId: opRecord.OperationId,
                            details: new { editCommitted = true, timedOut = true, epoch = settlement.PostEpoch });
                    }
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                return Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    direction,
                    changed = true,
                    epoch = settlement?.PostEpoch ?? undoRes.Epoch,
                    operationId = opRecord.OperationId,
                    recordName = undoRes.RecordName,
                    associatedIds = undoRes.AssociatedIds,
                    preDepth = undoRes.PreDepth,
                    postDepth = undoRes.PostDepth,
                    mergedRecordDetected = undoRes.MergedDetected,
                    solveState = settlement?.SolveState ?? "not_requested",
                    solutionId = settlement?.SolutionId,
                });
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", false, message: ex.Message);
                return Gh2Responses.Error(500, "undo_failed", ex.Message, "Inspect gh2_status and gh2_snapshot.", operationId: opRecord.OperationId);
            }
        }

        private Gh2Result HandleCreateScript(JsonElement req)
        {
            var docIdStr = GetString(req, "doc_identity");
            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(400, "doc_identity_required", "gh2_create_script requires valid 'doc_identity'.", "Get docIdentity from gh2_snapshot.");
            }

            if (!TryGetExpectedEpoch(req, out var expectedEpoch, out var epErr))
            {
                return epErr!;
            }

            var title = GetString(req, "title") ?? "";
            var body = GetString(req, "body") ?? "";
            var x = (float)(GetDouble(req, "x") ?? 0.0);
            var y = (float)(GetDouble(req, "y") ?? 0.0);
            var solve = GetBool(req, "solve") ?? true;
            var timeoutMs = Gh2Responses.NormalizeTimeoutMs(GetInt(req, "timeout_ms"));

            var inputs = ParsePinSpecs(req, "inputs");
            var outputs = ParsePinSpecs(req, "outputs");
            var (valid, valErrCode, valErrMsg) = Gh2ScriptValidator.ValidatePinsAndBody(title, body, inputs, outputs);
            if (!valid)
            {
                return Gh2Responses.Error(400, valErrCode!, valErrMsg!, "Fix pin names/access ('item' only) or RunScript body and retry.");
            }

            var csType = _runtime.CSharpComponentType;
            var createMethod = csType?.GetMethod("Create", new[] { typeof(string), typeof(string) });
            if (createMethod == null)
            {
                return Gh2Responses.Error(503, "csharp_component_type_unavailable", "G2ScriptComponents CSharpComponent.Create was not resolved.", "Call gh2_status to inspect loaded GH2 plugins.");
            }

            if (!_ops.TryReserve("create_script", parsedDocId, out var opRecord))
            {
                return Gh2Responses.Error(429, "too_many_active_operations", "Maximum concurrent GH2 operations reached.", "Poll gh2_status and retry shortly.");
            }

            Document? targetDoc = null;
            try
            {
                var createRes = _runtime.RunOnUiThread(() =>
                {
                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return new CreateScriptUiResult(404, errCode!, errMsg!, "Call gh2_status.",
                            "", "", 0L, new List<object>(), new List<object>());
                    }

                    targetDoc = doc;
                    var curEpoch = _runtime.GetCurrentEpoch(doc);
                    if (curEpoch != expectedEpoch)
                    {
                        return new CreateScriptUiResult(409, "epoch_mismatch", $"Expected epoch {expectedEpoch}, current epoch is {curEpoch}.",
                            "Refresh gh2_snapshot and retry.", "", "", curEpoch, new List<object>(), new List<object>());
                    }

                    if (createMethod.Invoke(null, new object[] { title, body }) is not Component comp)
                    {
                        return new CreateScriptUiResult(500, "create_script_failed", "CSharpComponent.Create returned null or non-Component.",
                            "Verify script syntax.", "", "", curEpoch, new List<object>(), new List<object>());
                    }

                    _runtime.EnterRookMutationScope(doc);
                    try
                    {
                        var al = new ActionList();
                        doc.Methods.DropObject(comp, new EtoPointF(x, y), al);

                        while (comp.Parameters.InputCount < inputs.Count)
                        {
                            comp.DoCreateParameter(Side.Input, comp.Parameters.InputCount, al);
                        }
                        while (comp.Parameters.InputCount > inputs.Count && comp.CanRemoveParameter(Side.Input, comp.Parameters.InputCount - 1))
                        {
                            comp.DoRemoveParameter(Side.Input, comp.Parameters.InputCount - 1, al);
                        }

                        for (var i = 0; i < inputs.Count; i++)
                        {
                            var p = comp.Parameters.Input(i);
                            SetPinNames(p, inputs[i].Name);
                        }

                        // Output 0 is ConsoleOutParameter; map requested outputs to physical 1..outputs.Count
                        var targetOutTotal = 1 + outputs.Count;
                        while (comp.Parameters.OutputCount < targetOutTotal)
                        {
                            comp.DoCreateParameter(Side.Output, comp.Parameters.OutputCount, al);
                        }
                        while (comp.Parameters.OutputCount > targetOutTotal && comp.CanRemoveParameter(Side.Output, comp.Parameters.OutputCount - 1))
                        {
                            comp.DoRemoveParameter(Side.Output, comp.Parameters.OutputCount - 1, al);
                        }

                        for (var i = 0; i < outputs.Count; i++)
                        {
                            var p = comp.Parameters.Output(1 + i);
                            SetPinNames(p, outputs[i].Name);
                        }

                        comp.VariableParameterMaintenance();
                        doc.Undo.Do(new VerbNoun("Create", "CSharpScript"), al);

                        var inList = comp.Parameters.Inputs
                            .Select((p, idx) => (object)new { index = idx, paramId = p.InstanceId.ToString("D"), name = p.UserName, variableName = GetVariableName(p) })
                            .ToList();
                        var outList = comp.Parameters.Outputs
                            .Skip(1)
                            .Select((p, idx) => (object)new { index = 1 + idx, paramId = p.InstanceId.ToString("D"), name = p.UserName, variableName = GetVariableName(p) })
                            .ToList();
                        var consoleOutId = comp.Parameters.OutputCount > 0 ? comp.Parameters.Output(0).InstanceId.ToString("D") : "";
                        var nextEpoch = _runtime.ExitRookMutationScope(doc, mutated: true);

                        return new CreateScriptUiResult(200, "", "", "", comp.InstanceId.ToString("D"), consoleOutId, nextEpoch, inList, outList);
                    }
                    catch
                    {
                        _runtime.ExitRookMutationScope(doc, mutated: true);
                        throw;
                    }
                });

                if (createRes.Status != 200)
                {
                    _ops.Complete(opRecord!.OperationId, "failed", false, message: createRes.ErrMsg);
                    return Gh2Responses.Error(createRes.Status, createRes.ErrCode, createRes.ErrMsg, createRes.Next, operationId: opRecord.OperationId);
                }

                SolveSettlementResult? settlement = null;
                if (solve && targetDoc != null)
                {
                    settlement = _runtime.ExecuteSolveAndWait(
                        targetDoc,
                        opRecord!,
                        editCommitted: true,
                        timeoutMs,
                        late => _ops.Complete(opRecord!.OperationId, "completed", true, late.SolveState, late.ErrorMessage));
                    if (settlement.TimedOut)
                    {
                        _ops.MarkTimedOutCancelling(opRecord!.OperationId, true, settlement.ErrorMessage!);
                        return Gh2Responses.Error(
                            504,
                            "solve_timed_out",
                            settlement.ErrorMessage!,
                            "Poll gh2_status(operation_id=...) to observe terminal settlement.",
                            changed: true,
                            operationId: opRecord.OperationId,
                            details: new { editCommitted = true, timedOut = true, objectId = createRes.ObjectId, epoch = settlement.PostEpoch });
                    }
                }

                _ops.Complete(opRecord!.OperationId, "completed", true, settlement?.SolveState ?? "not_requested");
                return Gh2Responses.Ok(new
                {
                    docIdentity = parsedDocId.ToString("D"),
                    objectId = createRes.ObjectId,
                    consoleOutputId = createRes.ConsoleOutId,
                    title,
                    inputs = createRes.InPins,
                    outputs = createRes.OutPins,
                    epoch = settlement?.PostEpoch ?? createRes.Epoch,
                    operationId = opRecord.OperationId,
                    changed = true,
                    solveState = settlement?.SolveState ?? "not_requested",
                    solutionId = settlement?.SolutionId,
                });
            }
            catch (Exception ex)
            {
                _ops.Complete(opRecord!.OperationId, "failed", false, message: ex.Message);
                return Gh2Responses.Error(500, "create_script_failed", ex.Message, "Check RunScript body syntax and retry.", operationId: opRecord.OperationId);
            }
        }

        private static void CloseOpenedDocs(IEnumerable<Document> docs)
        {
            foreach (var d in docs)
            {
                try { d.Unmodify(); } catch { }
                try { d.Close(); } catch { }
            }
        }

        private static Gh2Result EpochMismatch(Guid docId, long expected, long current) =>
            Gh2Responses.Error(
                409,
                "epoch_mismatch",
                $"Stale expected_epoch={expected}; document '{docId:D}' is at epoch={current}.",
                "Call gh2_snapshot to read the current epoch before retrying.");

        private static bool TryGetExpectedEpoch(JsonElement req, out long epoch, out Gh2Result? error)
        {
            epoch = 0;
            error = null;
            if (!req.TryGetProperty("expected_epoch", out var el) || el.ValueKind != JsonValueKind.Number || !el.TryGetInt64(out epoch) || epoch < 1)
            {
                error = Gh2Responses.Error(400, "invalid_expected_epoch", "Mutating routes require integer 'expected_epoch' >= 1.", "Call gh2_snapshot or gh2_document to get the current epoch.");
                return false;
            }
            return true;
        }

        private static void SetPinNames(IParameter p, string name)
        {
            p.UserName = name;
            var prop = p.GetType().GetProperty("VariableName");
            if (prop != null && prop.CanWrite)
            {
                prop.SetValue(p, name);
            }
        }

        private static string? GetVariableName(IParameter p)
        {
            return p.GetType().GetProperty("VariableName")?.GetValue(p) as string;
        }

        private static List<ScriptPinSpec> ParsePinSpecs(JsonElement req, string key)
        {
            var list = new List<ScriptPinSpec>();
            if (!req.TryGetProperty(key, out var el) || el.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    list.Add(new ScriptPinSpec(item.GetString() ?? ""));
                }
                else if (item.ValueKind == JsonValueKind.Object)
                {
                    list.Add(new ScriptPinSpec(GetString(item, "name") ?? "", GetString(item, "access") ?? "item"));
                }
            }
            return list;
        }

        private static IDocumentObject? ResolveObjRef(Document doc, string? idOrTemp, HashSet<string> tempIds)
        {
            if (string.IsNullOrWhiteSpace(idOrTemp) || tempIds.Contains(idOrTemp))
            {
                return null;
            }

            return doc.Objects.Find(ParseGuidOrEmpty(idOrTemp));
        }

        private static IDocumentObject? ResolveObject(Document doc, string idOrTemp, Dictionary<string, IDocumentObject> byTemp)
        {
            if (byTemp.TryGetValue(idOrTemp, out var created))
            {
                return created;
            }

            return doc.Objects.Find(ParseGuidOrEmpty(idOrTemp));
        }

        private static IParameter ResolveParam(
            Document doc,
            Dictionary<string, IDocumentObject> byTemp,
            string objectIdOrTemp,
            JsonElement opItem,
            string selectorKey,
            bool isInput)
        {
            var obj = ResolveObject(doc, objectIdOrTemp, byTemp)
                ?? throw new KeyNotFoundException($"Object '{objectIdOrTemp}' not found.");

            if (obj is IParameter direct)
            {
                return direct;
            }

            if (obj is not Component comp)
            {
                throw new InvalidOperationException($"Object '{objectIdOrTemp}' has no parameters.");
            }

            var list = (isInput ? comp.Parameters.Inputs : comp.Parameters.Outputs).ToList();
            if (list.Count == 0)
            {
                throw new InvalidOperationException($"Component '{comp.UserName}' has no {(isInput ? "inputs" : "outputs")}.");
            }

            if (!opItem.TryGetProperty(selectorKey, out var selEl) || selEl.ValueKind == JsonValueKind.Null)
            {
                // Default to first output (skipping Console if C# script) or first input
                if (!isInput && list.Count > 1 && list[0].GetType().Name.Contains("Console", StringComparison.OrdinalIgnoreCase))
                {
                    return list[1];
                }
                return list[0];
            }

            if (selEl.ValueKind == JsonValueKind.Number && selEl.TryGetInt32(out var idx))
            {
                if (idx < 0 || idx >= list.Count)
                {
                    throw new ArgumentOutOfRangeException(selectorKey, $"Index {idx} out of range [0..{list.Count - 1}].");
                }
                return list[idx];
            }

            var s = selEl.GetString() ?? "";
            if (Guid.TryParse(s, out var pid))
            {
                return list.FirstOrDefault(p => p.InstanceId == pid)
                    ?? throw new KeyNotFoundException($"Parameter GUID '{pid:D}' not found.");
            }

            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedIdx) &&
                parsedIdx >= 0 && parsedIdx < list.Count)
            {
                return list[parsedIdx];
            }

            var matches = list
                .Where(p => string.Equals(p.UserName, s, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Nomen.Name, s, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matches.Count == 0)
            {
                throw new KeyNotFoundException($"Parameter '{s}' not found.");
            }
            if (matches.Count > 1)
            {
                throw new InvalidOperationException($"Ambiguous parameter selector '{s}'.");
            }
            return matches[0];
        }

        private static List<object> ExtractMessages(SolutionData? data, IParameter param)
        {
            var result = new List<object>();
            if (data != null)
            {
                var msgs = data.Messages;
                for (var i = 0; i < msgs.Count; i++)
                {
                    var m = msgs[i];
                    result.Add(new { level = m.Level.ToString(), text = m.Text, info = m.Info });
                }
            }

            if (param.State?.FaultException != null)
            {
                result.Add(new { level = "Error", text = param.State.FaultException.GetBaseException().Message, info = "FaultException" });
            }
            return result;
        }

        private static object? FormatDataItem(object? item)
        {
            if (item == null) return null;
            if (item is bool or int or long or double or float or decimal or string)
            {
                return item;
            }
            return new { type = item.GetType().FullName, text = item.ToString() };
        }

        private static object? SerializeAbsRelPaths(AbsRelPaths? paths)
        {
            if (paths == null)
            {
                return null;
            }
            return new
            {
                absolute = paths.HasAbsolute ? paths.Absolute?.ToString() : null,
                relative = paths.HasRelative ? paths.Relative?.ToString() : null,
            };
        }

        private static bool TryParseListenDependency(JsonElement opItem, out Listen.Dependency dep, out bool hasSlot)
        {
            dep = Listen.Dependency.Local;
            hasSlot = false;
            if (!opItem.TryGetProperty("slot", out var slotEl) || slotEl.ValueKind == JsonValueKind.Null)
            {
                return true;
            }

            hasSlot = true;
            if (slotEl.ValueKind == JsonValueKind.Number && slotEl.TryGetInt32(out var slotInt))
            {
                switch (slotInt)
                {
                    case 0: dep = Listen.Dependency.FileA; return true;
                    case 1: dep = Listen.Dependency.FileB; return true;
                    case 2: dep = Listen.Dependency.FileC; return true;
                    case 3: dep = Listen.Dependency.FileD; return true;
                    case -1: dep = Listen.Dependency.Local; return true;
                    default: return false;
                }
            }

            if (slotEl.ValueKind == JsonValueKind.String)
            {
                var raw = (slotEl.GetString() ?? "").Trim().ToLowerInvariant();
                switch (raw)
                {
                    case "a":
                    case "filea":
                    case "0":
                        dep = Listen.Dependency.FileA; return true;
                    case "b":
                    case "fileb":
                    case "1":
                        dep = Listen.Dependency.FileB; return true;
                    case "c":
                    case "filec":
                    case "2":
                        dep = Listen.Dependency.FileC; return true;
                    case "d":
                    case "filed":
                    case "3":
                        dep = Listen.Dependency.FileD; return true;
                    case "local":
                    case "-1":
                        dep = Listen.Dependency.Local; return true;
                    default:
                        return false;
                }
            }

            return false;
        }

        private static Guid ParseGuidOrEmpty(string? raw) => Guid.TryParse(raw, out var g) ? g : Guid.Empty;

        private static string? GetString(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
                ? p.GetString()
                : null;

        private static bool? GetBool(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) &&
               (p.ValueKind == JsonValueKind.True || p.ValueKind == JsonValueKind.False)
                ? p.GetBoolean()
                : null;

        private static int? GetInt(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v)
                ? v
                : null;

        private static double? GetDouble(JsonElement el, string prop)
            => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v)
                ? v
                : null;
    }
}
