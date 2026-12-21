using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grasshopper2.Bake;
using Grasshopper2.Components;
using Grasshopper2.Components.Standard;
using Grasshopper2.Data;
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.Parameters;
using Grasshopper2.Parameters.Special;
using Grasshopper2.SpecialObjects;
using Grasshopper2.UI;
using Rhino;
using Rhino.DocObjects;
using Rhino.FileIO;
using Rhino.Geometry;
using Rook.Gh2.GraphRoots;
using IoDirectory = System.IO.Directory;
using IoFile = System.IO.File;
using IoPath = System.IO.Path;

namespace Rook.Gh2
{
    internal sealed partial class Gh2Handlers
    {
        private static readonly UTF8Encoding GraphRootsUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private sealed record CachedGraphRootsSnapshot(
            string SnapshotToken,
            string DocIdentity,
            Guid VersionId,
            long Epoch,
            string VersionBasis,
            string ExtractionSource,
            ImportSnapshot Snapshot,
            DateTimeOffset CreatedUtc);

        private sealed class SnapshotHandleCache
        {
            private const int MaxEntries = 8;
            private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
            private readonly object _gate = new();
            private readonly LinkedList<CachedGraphRootsSnapshot> _lru = new();

            public void Put(CachedGraphRootsSnapshot item)
            {
                lock (_gate)
                {
                    PruneExpiredLocked();
                    for (var node = _lru.First; node != null; node = node.Next)
                    {
                        if (string.Equals(node.Value.SnapshotToken, item.SnapshotToken, StringComparison.Ordinal))
                        {
                            _lru.Remove(node);
                            break;
                        }
                    }

                    _lru.AddFirst(item);
                    while (_lru.Count > MaxEntries)
                    {
                        _lru.RemoveLast();
                    }
                }
            }

            public bool TryGetValid(string token, string? docIdentity, long currentEpoch, out CachedGraphRootsSnapshot? found)
            {
                lock (_gate)
                {
                    PruneExpiredLocked();
                    for (var node = _lru.First; node != null; node = node.Next)
                    {
                        if (!string.Equals(node.Value.SnapshotToken, token, StringComparison.Ordinal))
                            continue;

                        if (!string.IsNullOrWhiteSpace(docIdentity) &&
                            !string.Equals(node.Value.DocIdentity, docIdentity, StringComparison.OrdinalIgnoreCase))
                        {
                            found = null;
                            return false;
                        }

                        if (node.Value.Epoch != currentEpoch)
                        {
                            _lru.Remove(node);
                            found = null;
                            return false;
                        }

                        _lru.Remove(node);
                        _lru.AddFirst(node);
                        found = node.Value;
                        return true;
                    }

                    found = null;
                    return false;
                }
            }

            private void PruneExpiredLocked()
            {
                var cutoff = DateTimeOffset.UtcNow - Ttl;
                var node = _lru.First;
                while (node != null)
                {
                    var next = node.Next;
                    if (node.Value.CreatedUtc < cutoff)
                    {
                        _lru.Remove(node);
                    }
                    node = next;
                }
            }
        }

        private readonly SnapshotHandleCache _graphRootsSnapshots = new();

        private Gh2Result HandleProvenanceCheck(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            _ = hostGen;
            var action = (GetString(req, "action") ?? "verify_objects").Trim().ToLowerInvariant();
            return action switch
            {
                "fetch_execution_receipt" => HandleFetchExecutionReceipt(req, maxCapacityBytes),
                "ack_execution_receipt" => HandleAckExecutionReceipt(req),
                "verify_objects" => HandleVerifyObjects(req, maxCapacityBytes, expectedRhinoSerial),
                _ => Gh2Responses.Error(
                    400,
                    "invalid_provenance_action",
                    $"Unsupported /gh2/provenance-check action '{action}'.",
                    "Use 'fetch_execution_receipt', 'ack_execution_receipt', or 'verify_objects'."),
            };
        }

        private Gh2Result HandleFetchExecutionReceipt(JsonElement req, int maxCapacityBytes)
        {
            var execIdStr = GetString(req, "execution_id");
            if (string.IsNullOrWhiteSpace(execIdStr) || !Guid.TryParse(execIdStr, out var execGuid) || execGuid == Guid.Empty)
            {
                return Gh2Responses.Error(
                    400,
                    "execution_id_required",
                    "fetch_execution_receipt requires a valid GUID 'execution_id'.",
                    "Pass the pre-dispatch execution_id GUID.");
            }

            var normExecId = execGuid.ToString("D");
            if (!_receiptStore.TryLookupCompleted(normExecId, out var fullReceipt, out var summary))
            {
                return Gh2Responses.Error(
                    404,
                    "receipt_not_found",
                    $"No completed execution receipt found for execution_id '{normExecId}'.",
                    "If the operation is in flight, poll gh2_status(operation_id=...).");
            }

            if (fullReceipt == null)
            {
                return Gh2Responses.Ok(new
                {
                    executionId = normExecId,
                    receiptComplete = false,
                    summaryOnly = true,
                    summary,
                });
            }

            var cursor = GetString(req, "cursor");
            var effectiveMaxBytes = GraphRootsConstants.DefaultMaxPageBytes;
            if (maxCapacityBytes > 0)
            {
                effectiveMaxBytes = Math.Min(effectiveMaxBytes, Math.Max(32_768, maxCapacityBytes - 4096));
            }

            object MakeWireEnvelope(string section, IReadOnlyList<object> items, string? nextCursor, bool hasMore, int serializedBytes) =>
                new
                {
                    success = true,
                    data = new
                    {
                        executionId = normExecId,
                        section,
                        items,
                        hasMore,
                        nextCursor,
                        serializedUtf8Bytes = serializedBytes,
                    },
                };

            try
            {
                var page = ReceiptPaginator.ReadPage(
                    fullReceipt,
                    cursor,
                    effectiveMaxBytes,
                    MakeWireEnvelope,
                    Gh2Json.Options);

                if (page.SingleItemTooLarge)
                {
                    try
                    {
                        var overflowPath = _receiptStore.EnsurePendingFileForOverflow(fullReceipt);
                        return Gh2Responses.Ok(new
                        {
                            executionId = normExecId,
                            overflowFilePath = overflowPath,
                            hasMore = false,
                        });
                    }
                    catch (Exception ex)
                    {
                        return Gh2Responses.Error(
                            413,
                            "single_item_too_large",
                            $"Single ExecutionReceipt item exceeded {effectiveMaxBytes} byte budget and overflow write failed: {ex.Message}",
                            "Inspect pending-receipts file directly if disk permissions allow.");
                    }
                }

                return new Gh2Result(200, page.SerializedWireJson);
            }
            catch (GraphRootsValidationException vex)
            {
                return Gh2Responses.Error(400, vex.Code, vex.Message, "Restart fetch_execution_receipt without cursor.");
            }
        }

        private Gh2Result HandleAckExecutionReceipt(JsonElement req)
        {
            var execIdStr = GetString(req, "execution_id");
            if (string.IsNullOrWhiteSpace(execIdStr) || !Guid.TryParse(execIdStr, out var execGuid) || execGuid == Guid.Empty)
            {
                return Gh2Responses.Error(
                    400,
                    "execution_id_required",
                    "ack_execution_receipt requires a valid GUID 'execution_id'.",
                    "Pass a valid execution_id GUID.");
            }

            var normExecId = execGuid.ToString("D");
            var deleted = _receiptStore.Acknowledge(normExecId);
            return Gh2Responses.Ok(new
            {
                executionId = normExecId,
                acknowledged = deleted,
                pendingFileRemoved = deleted,
            });
        }

        private Gh2Result HandleVerifyObjects(JsonElement req, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            _ = maxCapacityBytes;
            var requestedObjIds = new List<Guid>();
            if (req.TryGetProperty("rhino_object_ids", out var rObjEl) && rObjEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in rObjEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g) && g != Guid.Empty)
                    {
                        requestedObjIds.Add(g);
                    }
                }
            }

            var requestedRefGuids = new List<Guid>();
            if (req.TryGetProperty("expected_ref_guids", out var refEl) && refEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in refEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g) && g != Guid.Empty)
                    {
                        if (!requestedRefGuids.Contains(g))
                            requestedRefGuids.Add(g);
                    }
                }
            }

            var requestedBakeKeys = new List<(Guid DocId, Guid ParamId, string BakeKey)>();
            if (req.TryGetProperty("expected_bake_keys", out var bkEl) && bkEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in bkEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var dStr = GetString(el, "doc_id") ?? GetString(el, "gh2DocIdentity") ?? GetString(el, "docId");
                    var pStr = GetString(el, "source_param_id") ?? GetString(el, "sourceParamId");
                    var bk = GetString(el, "bake_key") ?? GetString(el, "bakeKey");
                    if (Guid.TryParse(dStr, out var dGuid) && dGuid != Guid.Empty &&
                        Guid.TryParse(pStr, out var pGuid) && pGuid != Guid.Empty &&
                        !string.IsNullOrWhiteSpace(bk))
                    {
                        requestedBakeKeys.Add((dGuid, pGuid, bk.Trim()));
                    }
                }
            }

            var requestedDocIds = new List<Guid>();
            Guid? explicitCallerDocGuid = null;
            var docIdStr = GetString(req, "doc_identity");
            if (!string.IsNullOrWhiteSpace(docIdStr) && Guid.TryParse(docIdStr, out var explicitDocGuid) && explicitDocGuid != Guid.Empty)
            {
                explicitCallerDocGuid = explicitDocGuid;
                requestedDocIds.Add(explicitDocGuid);
            }
            if (req.TryGetProperty("doc_identities", out var dArrEl) && dArrEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in dArrEl.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var g) && g != Guid.Empty && !requestedDocIds.Contains(g))
                    {
                        requestedDocIds.Add(g);
                    }
                }
            }

            var docHints = new Dictionary<Guid, (string? SourceFilePath, HashSet<Guid> SourceParamIds)>();
            if (req.TryGetProperty("doc_hints", out var hintsEl) && hintsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in hintsEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var hintDocStr = GetString(el, "doc_id") ?? GetString(el, "docId") ?? GetString(el, "gh2DocIdentity");
                    if (!Guid.TryParse(hintDocStr, out var hintDocGuid) || hintDocGuid == Guid.Empty) continue;
                    var srcPath = GetString(el, "source_file_path") ?? GetString(el, "sourceFilePath");
                    if (!docHints.TryGetValue(hintDocGuid, out var entry))
                    {
                        entry = (srcPath, new HashSet<Guid>());
                    }
                    else if (string.IsNullOrWhiteSpace(entry.SourceFilePath) && !string.IsNullOrWhiteSpace(srcPath))
                    {
                        entry = (srcPath, entry.SourceParamIds);
                    }
                    foreach (var propName in new[] { "source_param_ids", "sourceParamIds" })
                    {
                        if (el.TryGetProperty(propName, out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var pel in pArr.EnumerateArray())
                            {
                                if (pel.ValueKind == JsonValueKind.String && Guid.TryParse(pel.GetString(), out var pg) && pg != Guid.Empty)
                                    entry.SourceParamIds.Add(pg);
                            }
                        }
                    }
                    docHints[hintDocGuid] = entry;
                    if (!requestedDocIds.Contains(hintDocGuid))
                        requestedDocIds.Add(hintDocGuid);
                }
            }

            try
            {
                return _runtime.RunOnUiThread(() =>
                {
                    var rdoc = RhinoDoc.ActiveDoc;
                    if (rdoc == null)
                    {
                        return Gh2Responses.Error(409, "no_active_rhino_doc", "No active Rhino document is open.",
                            "Open a Rhino document before verifying live provenance.");
                    }

                    var actualSerial = rdoc.RuntimeSerialNumber;
                    if (expectedRhinoSerial.HasValue && actualSerial != expectedRhinoSerial.Value)
                    {
                        return Gh2Responses.Error(409, "rhino_doc_serial_mismatch",
                            $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                            "Refresh rhino_sessions / gh2_status and rebind before retrying.");
                    }

                    var objectStates = new List<object>(requestedObjIds.Count);
                    var docSet = new HashSet<Guid>(requestedDocIds);
                    foreach (var g in requestedObjIds)
                    {
                        var ro = rdoc.Objects.FindId(g);
                        if (ro == null)
                        {
                            objectStates.Add(new
                            {
                                rhinoObjectGuid = g.ToString("D"),
                                exists = false,
                                isDeleted = false,
                            });
                            continue;
                        }

                        var rawStamp = ro.Attributes?.GetUserString(ProvenanceStamp.UserStringKey);
                        ProvenanceStampPointer? parsedStamp = null;
                        if (!string.IsNullOrWhiteSpace(rawStamp) && ProvenanceStamp.TryParseStamp(rawStamp, out parsedStamp) && parsedStamp != null)
                        {
                            if (Guid.TryParse(parsedStamp.Doc, out var stampDoc) && stampDoc != Guid.Empty)
                            {
                                docSet.Add(stampDoc);
                            }
                        }

                        string? actualLayer = null;
                        if (ro.Attributes != null && ro.Attributes.LayerIndex >= 0 && ro.Attributes.LayerIndex < rdoc.Layers.Count)
                        {
                            actualLayer = rdoc.Layers[ro.Attributes.LayerIndex].FullPath;
                        }
                        var actualName = ro.Attributes == null || string.IsNullOrEmpty(ro.Attributes.Name) ? null : ro.Attributes.Name;
                        var bkData = default(BakeKey);
                        var hasNativeBakeKey = !ro.IsDeleted && BakeKey.HarvestFromObject(ro, out bkData) == BakeDataState.Valid;

                        objectStates.Add(new
                        {
                            rhinoObjectGuid = g.ToString("D"),
                            exists = !ro.IsDeleted,
                            isDeleted = ro.IsDeleted,
                            objectType = ro.ObjectType.ToString(),
                            layer = actualLayer,
                            name = actualName,
                            rawStamp,
                            parsedStamp,
                            hasNativeBakeKey,
                            nativeBakeProcessGuid = hasNativeBakeKey && bkData != null ? bkData.ProcessGuid.ToString("D") : null,
                            nativeBakeProcessName = hasNativeBakeKey && bkData != null ? bkData.ProcessName : null,
                            liveOutputGeometrySha256 = ro.IsDeleted ? null : ComputeGeometrySha256(ro.Geometry),
                        });
                    }

                    var refStates = new List<object>(requestedRefGuids.Count);
                    foreach (var rg in requestedRefGuids)
                    {
                        var ro = rdoc.Objects.FindId(rg);
                        var exists = ro != null && !ro.IsDeleted;
                        refStates.Add(new
                        {
                            rhinoObjectGuid = rg.ToString("D"),
                            exists,
                            objectType = exists ? ro!.ObjectType.ToString() : null,
                            geometrySha256 = exists ? ComputeGeometrySha256(ro!.Geometry) : null,
                        });
                    }

                    // Scan alive BakeKey ownership across requested (docId, paramId, bakeKey) tuples
                    var allLiveBakedByProcess = new Dictionary<Guid, List<RhinoObject>>();
                    foreach (var (_, bakedRo) in BakeContext.FindBakedObjects(rdoc, BakeDataState.Valid))
                    {
                        if (bakedRo == null || bakedRo.IsDeleted) continue;
                        if (BakeKey.HarvestFromObject(bakedRo, out var hk) == BakeDataState.Valid)
                        {
                            if (!allLiveBakedByProcess.TryGetValue(hk.ProcessGuid, out var list))
                            {
                                list = new List<RhinoObject>();
                                allLiveBakedByProcess[hk.ProcessGuid] = list;
                            }
                            list.Add(bakedRo);
                        }
                    }

                    var bakeKeyStates = new List<object>(requestedBakeKeys.Count);
                    foreach (var (dGuid, pGuid, bk) in requestedBakeKeys)
                    {
                        var aliveGuids = new HashSet<Guid>();
                        var aliveOwners = new List<object>();

                        void AddOwner(RhinoObject ownerRo)
                        {
                            if (ownerRo.IsDeleted || !aliveGuids.Add(ownerRo.Id))
                                return;
                            var rawStamp = ownerRo.Attributes?.GetUserString(ProvenanceStamp.UserStringKey);
                            ProvenanceStampPointer? parsed = null;
                            if (!string.IsNullOrWhiteSpace(rawStamp))
                                ProvenanceStamp.TryParseStamp(rawStamp, out parsed);
                            aliveOwners.Add(new
                            {
                                rhinoObjectGuid = ownerRo.Id.ToString("D"),
                                stamped = parsed != null,
                                exec = parsed?.Exec,
                                aid = parsed?.Aid,
                            });
                        }

                        foreach (var lg in _bakeLedger.GetOwnedGuids(actualSerial, dGuid, pGuid, bk))
                        {
                            var ro = rdoc.Objects.FindId(lg);
                            if (ro != null && !ro.IsDeleted) AddOwner(ro);
                        }

                        var candidateProcessGuids = new[]
                        {
                            Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(pGuid, bk),
                            Gh2EditValueParsers.DeriveLegacyDocScopedBakeProcessGuid(dGuid, pGuid, bk),
                        };
                        foreach (var processGuid in candidateProcessGuids)
                        {
                            if (allLiveBakedByProcess.TryGetValue(processGuid, out var foundList))
                            {
                                foreach (var ro in foundList)
                                {
                                    if (BakeKey.HarvestFromObject(ro, out var hk) == BakeDataState.Valid &&
                                        string.Equals(hk.ProcessName, bk, StringComparison.Ordinal))
                                    {
                                        AddOwner(ro);
                                    }
                                }
                            }
                        }

                        bakeKeyStates.Add(new
                        {
                            docId = dGuid.ToString("D"),
                            sourceParamId = pGuid.ToString("D"),
                            bakeKey = bk,
                            aliveOwners,
                        });
                    }

                    var allOpenDocs = Document.AllDocuments.ToList();
                    var computedOpenDocs = new Dictionary<Guid, (
                        TrackedDocRecord Rec,
                        (Guid VersionId, string VersionBasis, string? SourceFilePath, string? SourceFileSha256) VerInfo,
                        (string InputsDigestSha256, List<ExecutionInputEntry> Inputs, List<ExecutionRhinoRefEntry> RhinoRefs) InputsInfo)>();

                    var openDocStates = new List<object>(docSet.Count);
                    foreach (var dGuid in docSet)
                    {
                        var doc = _runtime.ResolveDocumentOnUiThread(dGuid.ToString("D"), out _, out _);
                        if (doc == null && docHints.TryGetValue(dGuid, out var hint))
                        {
                            // Priority A: unique normalized sourceFilePath match across open GH2 documents.
                            var normHintPath = NormalizeComparableFilePath(hint.SourceFilePath);
                            if (!string.IsNullOrEmpty(normHintPath))
                            {
                                var pathMatches = new List<Document>();
                                foreach (var cand in allOpenDocs)
                                {
                                    var candRec = _runtime.EnsureTrackedOnUiThread(cand);
                                    var candPath = NormalizeComparableFilePath(candRec.LastKnownFilePath ?? (cand.File.HasPath ? cand.File.Path : null));
                                    if (!string.IsNullOrEmpty(candPath) &&
                                        string.Equals(candPath, normHintPath, StringComparison.OrdinalIgnoreCase))
                                    {
                                        pathMatches.Add(cand);
                                    }
                                }
                                if (pathMatches.Count == 1)
                                {
                                    doc = pathMatches[0];
                                }
                            }

                            // Priority B: explicit caller doc_identity or unique matching parameter InstanceId set (fail closed on ambiguity).
                            if (doc == null && hint.SourceParamIds.Count > 0)
                            {
                                if (explicitCallerDocGuid.HasValue)
                                {
                                    var explicitDoc = _runtime.ResolveDocumentOnUiThread(explicitCallerDocGuid.Value.ToString("D"), out _, out _);
                                    if (explicitDoc != null && DocumentContainsAllParams(explicitDoc, hint.SourceParamIds))
                                    {
                                        doc = explicitDoc;
                                    }
                                }
                                if (doc == null)
                                {
                                    var paramMatches = allOpenDocs
                                        .Where(cand => DocumentContainsAllParams(cand, hint.SourceParamIds))
                                        .ToList();
                                    if (paramMatches.Count == 1)
                                    {
                                        doc = paramMatches[0];
                                    }
                                }
                            }
                        }

                        if (doc == null)
                        {
                            openDocStates.Add(new
                            {
                                docIdentity = dGuid.ToString("D"),
                                isLoaded = false,
                            });
                            continue;
                        }

                        if (!computedOpenDocs.TryGetValue(doc.Identity, out var computed))
                        {
                            var rec = _runtime.EnsureTrackedOnUiThread(doc);
                            _runtime.EnsureReferencesReconciledOnUiThread(doc);
                            var verInfo = ComputeDocumentVersionInfoOnUiThread(doc, rec);
                            var inputsInfo = ComputeFullInputsDigestAndRefsOnUiThread(doc, rdoc);
                            computed = (rec, verInfo, inputsInfo);
                            computedOpenDocs[doc.Identity] = computed;
                        }

                        var reopenedMatch = doc.Identity != dGuid;
                        if (reopenedMatch)
                        {
                            openDocStates.Add(new
                            {
                                docIdentity = doc.Identity.ToString("D"),
                                resolvedForDocIdentity = dGuid.ToString("D"),
                                reopenedMatch = true,
                                isLoaded = true,
                                versionId = computed.VerInfo.VersionId.ToString("D"),
                                versionBasis = computed.VerInfo.VersionBasis,
                                sourceFilePath = computed.VerInfo.SourceFilePath,
                                sourceFileSha256 = computed.VerInfo.SourceFileSha256,
                                epoch = computed.Rec.Epoch,
                                solveGeneration = computed.Rec.SolveGeneration,
                                inputsDigestSha256 = computed.InputsInfo.InputsDigestSha256,
                                rhinoRefs = computed.InputsInfo.RhinoRefs,
                            });
                        }
                        else
                        {
                            openDocStates.Add(new
                            {
                                docIdentity = doc.Identity.ToString("D"),
                                isLoaded = true,
                                versionId = computed.VerInfo.VersionId.ToString("D"),
                                versionBasis = computed.VerInfo.VersionBasis,
                                sourceFilePath = computed.VerInfo.SourceFilePath,
                                sourceFileSha256 = computed.VerInfo.SourceFileSha256,
                                epoch = computed.Rec.Epoch,
                                solveGeneration = computed.Rec.SolveGeneration,
                                inputsDigestSha256 = computed.InputsInfo.InputsDigestSha256,
                                rhinoRefs = computed.InputsInfo.RhinoRefs,
                            });
                        }
                    }

                    return Gh2Responses.Ok(new
                    {
                        hostGenerationId = _runtime.GetHostGenerationId(),
                        rhinoDocSerial = actualSerial,
                        objects = objectStates,
                        rhinoRefs = refStates,
                        bakeKeys = bakeKeyStates,
                        documents = openDocStates,
                    });
                });
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", uiEx.Message, "Poll gh2_status and retry.");
            }
            catch (TimeoutException tEx)
            {
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", tEx.Message, "Retry after Rhino UI settles.");
            }
            catch (Exception ex)
            {
                return Gh2Responses.Error(500, "provenance_verify_failed", ex.Message, "Inspect gh2_status and retry.");
            }
        }

        private static string? NormalizeComparableFilePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                return IoPath.GetFullPath(path.Trim())
                    .TrimEnd(IoPath.DirectorySeparatorChar, IoPath.AltDirectorySeparatorChar);
            }
            catch
            {
                return path.Trim().TrimEnd('\\', '/');
            }
        }

        private static bool DocumentContainsAllParams(Document doc, IReadOnlyCollection<Guid> paramIds)
        {
            if (paramIds.Count == 0)
                return false;
            foreach (var pid in paramIds)
            {
                if (FindParameterById(doc, pid) == null)
                    return false;
            }
            return true;
        }

        private Gh2Result HandleGraphRootsSnapshot(JsonElement req, string hostGen, int maxCapacityBytes, uint? expectedRhinoSerial)
        {
            var docIdStr = GetString(req, "doc_identity");
            var snapshotToken = GetString(req, "snapshot_token");
            var cursor = GetString(req, "cursor");
            var includeExtensions = GetBool(req, "include_extensions") ?? true;
            var requestedBasis = GetString(req, "version_basis") ?? "auto";
            if (requestedBasis is not ("auto" or "file_bytes" or "canonical_live_graph"))
            {
                return Gh2Responses.Error(
                    400,
                    "invalid_version_basis",
                    $"Unsupported version_basis '{requestedBasis}'.",
                    "Use 'auto', 'file_bytes', or 'canonical_live_graph'.");
            }

            if (string.IsNullOrWhiteSpace(docIdStr) || !Guid.TryParse(docIdStr, out var parsedDocId))
            {
                return Gh2Responses.Error(
                    400,
                    "doc_identity_required",
                    "graphroots_snapshot requires a valid 'doc_identity' GUID.",
                    "Call gh2_status or gh2_document to obtain docIdentity.");
            }

            if (!string.IsNullOrWhiteSpace(cursor) && string.IsNullOrWhiteSpace(snapshotToken))
            {
                return Gh2Responses.Error(
                    400,
                    "snapshot_token_required",
                    "Follow-up cursor pages require 'snapshot_token'.",
                    "Pass the snapshotToken returned on page 0.");
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(cursor))
                {
                    var epochCheck = _runtime.RunOnUiThread<(bool Ok, Gh2Result? Err, long Epoch)>(() =>
                    {
                        if (expectedRhinoSerial.HasValue)
                        {
                            var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                            if (actualSerial != expectedRhinoSerial.Value)
                            {
                                return (false, Gh2Responses.Error(
                                    409,
                                    "rhino_doc_serial_mismatch",
                                    $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                    "Refresh rhino_sessions / gh2_status and rebind before retrying."), 0L);
                            }
                        }

                        var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                        if (doc == null)
                        {
                            return (false, Gh2Responses.Error(
                                404,
                                errCode ?? "document_not_found",
                                errMsg ?? $"GH2 document '{parsedDocId:D}' is not currently loaded.",
                                "Call gh2_status or reopen the document."), 0L);
                        }

                        var rec = _runtime.EnsureTrackedOnUiThread(doc);
                        return (true, null, rec.Epoch);
                    });

                    if (!epochCheck.Ok)
                        return epochCheck.Err!;

                    if (!_graphRootsSnapshots.TryGetValid(snapshotToken!, parsedDocId.ToString("D"), epochCheck.Epoch, out var cached) || cached == null)
                    {
                        return Gh2Responses.Error(
                            409,
                            "snapshot_cursor_expired",
                            "Snapshot cursor expired or document was mutated after snapshot capture.",
                            "Re-request graphroots_snapshot without a cursor to capture a fresh snapshot.");
                    }

                    return BuildPagedGraphRootsResponse(cached, cursor, maxCapacityBytes);
                }

                var capture = _runtime.RunOnUiThread<(bool Ok, Gh2Result? Err, CachedGraphRootsSnapshot? Handle)>(() =>
                {
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = _runtime.GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return (false, Gh2Responses.Error(
                                409,
                                "rhino_doc_serial_mismatch",
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                "Refresh rhino_sessions / gh2_status and rebind before retrying."), null);
                        }
                    }

                    var doc = _runtime.ResolveDocumentOnUiThread(docIdStr, out var errCode, out var errMsg);
                    if (doc == null)
                    {
                        return (false, Gh2Responses.Error(
                            404,
                            errCode ?? "document_not_found",
                            errMsg ?? $"GH2 document '{parsedDocId:D}' is not currently loaded.",
                            "Call gh2_status or reopen the document."), null);
                    }

                    var rec = _runtime.EnsureTrackedOnUiThread(doc);
                    if (requestedBasis == "file_bytes" && !rec.LastKnownFileVersionId.HasValue)
                    {
                        return (false, Gh2Responses.Error(
                            409,
                            "file_bytes_basis_unavailable",
                            "Document has been edited or not yet saved/opened with an immutable .ghz file hash.",
                            "Save the document via gh2_document(action='save') or pass version_basis='auto'."), null);
                    }

                    var built = BuildLiveImportSnapshotOnUiThread(doc, rec, includeExtensions, requestedBasis, maxCapacityBytes);
                    return (true, null, built);
                });

                if (!capture.Ok || capture.Handle == null)
                    return capture.Err!;

                ImportSnapshotValidator.Validate(capture.Handle.Snapshot);
                _graphRootsSnapshots.Put(capture.Handle);
                return BuildPagedGraphRootsResponse(capture.Handle, rawCursor: null, maxCapacityBytes);
            }
            catch (GraphRootsValidationException vex)
            {
                var status = string.Equals(vex.Code, "result_too_large", StringComparison.Ordinal) ? 413 : 422;
                return Gh2Responses.Error(status, vex.Code, vex.Message, "Inspect graph entities or reduce dense entity count <= 100,000.");
            }
            catch (UiDispatchInProgressException uiEx)
            {
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", uiEx.Message, "Poll gh2_status and retry.");
            }
            catch (TimeoutException tEx)
            {
                return Gh2Responses.Error(504, "ui_dispatch_timed_out", tEx.Message, "Retry after Rhino UI settles.");
            }
            catch (Exception ex)
            {
                return Gh2Responses.Error(500, "graphroots_snapshot_failed", ex.Message, "Inspect gh2_status and retry.");
            }
        }

        private Gh2Result BuildPagedGraphRootsResponse(CachedGraphRootsSnapshot handle, string? rawCursor, int maxCapacityBytes)
        {
            var effectiveMaxBytes = GraphRootsConstants.DefaultMaxPageBytes;
            if (maxCapacityBytes > 0)
            {
                effectiveMaxBytes = Math.Min(effectiveMaxBytes, Math.Max(32_768, maxCapacityBytes - 4096));
            }

            object MakeWireEnvelope(string section, IReadOnlyList<object> items, string? nextCursor, bool hasMore, int serializedBytes) =>
                new
                {
                    success = true,
                    data = new
                    {
                        snapshotToken = handle.SnapshotToken,
                        docIdentity = handle.DocIdentity,
                        versionId = handle.VersionId.ToString("D"),
                        epoch = handle.Epoch,
                        extractionSource = handle.ExtractionSource,
                        versionBasis = handle.VersionBasis,
                        section,
                        items,
                        hasMore,
                        nextCursor,
                        serializedUtf8Bytes = serializedBytes,
                    },
                };

            var page = SnapshotPaginator.ReadPage(
                handle.Snapshot,
                rawCursor,
                effectiveMaxBytes,
                MakeWireEnvelope,
                Gh2Json.Options);

            if (page.SingleItemTooLarge)
            {
                try
                {
                    var overflowPath = WriteSnapshotOverflowFile(handle.SnapshotToken, handle.Snapshot);
                    return Gh2Responses.Ok(new
                    {
                        snapshotToken = handle.SnapshotToken,
                        docIdentity = handle.DocIdentity,
                        versionId = handle.VersionId.ToString("D"),
                        epoch = handle.Epoch,
                        extractionSource = handle.ExtractionSource,
                        versionBasis = handle.VersionBasis,
                        overflowFilePath = overflowPath,
                        hasMore = false,
                    });
                }
                catch (Exception ex)
                {
                    return Gh2Responses.Error(
                        413,
                        "single_item_too_large",
                        $"Single GraphRoots entity exceeded {effectiveMaxBytes} byte page budget and overflow write failed: {ex.Message}",
                        "Reduce oversized script/extension payload and retry.");
                }
            }

            return new Gh2Result(200, page.SerializedWireJson);
        }

        private string WriteSnapshotOverflowFile(string snapshotToken, ImportSnapshot snapshot)
        {
            var dataDir = _policy.ResolveDataDirectory();
            var overflowDir = IoPath.Combine(dataDir, "snapshot-overflow");
            IoDirectory.CreateDirectory(overflowDir);
            var safeToken = string.Concat(snapshotToken.Where(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'));
            if (string.IsNullOrWhiteSpace(safeToken))
                safeToken = Guid.NewGuid().ToString("N");
            var target = IoPath.Combine(overflowDir, $"{safeToken}.json");
            var temp = IoPath.Combine(overflowDir, $"{safeToken}.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(snapshot, GraphRootsJson.Portable);
            IoFile.WriteAllText(temp, json, GraphRootsUtf8NoBom);
            IoFile.Move(temp, target, overwrite: true);
            return IoPath.GetFullPath(target);
        }

        private static CachedGraphRootsSnapshot BuildLiveImportSnapshotOnUiThread(
            Document rootDoc,
            TrackedDocRecord rec,
            bool includeExtensions,
            string requestedBasis,
            int maxCapacityBytes)
        {
            var documents = new List<ImportDocument>();
            var nodes = new List<ImportNode>();
            var ports = new List<ImportPort>();
            var edges = new List<ImportEdge>();
            var memberships = new List<ImportGroupMembership>();
            var nests = new List<ImportNest>();
            var libraries = new Dictionary<string, ImportLibrary>(StringComparer.Ordinal);
            var libraryVersions = new Dictionary<string, ImportLibraryVersion>(StringComparer.Ordinal);
            var nodeTypes = new Dictionary<string, ImportNodeType>(StringComparer.Ordinal);
            var usedBy = new Dictionary<string, ImportUsedBy>(StringComparer.Ordinal);

            var activeClusterDocs = new HashSet<Guid>();
            var emittedClustersByVersion = new Dictionary<Guid, string>();
            var emittedNestKeys = new HashSet<string>(StringComparer.Ordinal);

            void RegisterLibraryAndNodeType(string typeId, string? typeName, string? libraryId, string? libraryName, string? version, string docId, Guid docVerId)
            {
                if (!string.IsNullOrWhiteSpace(libraryId) && !string.IsNullOrWhiteSpace(version))
                {
                    if (!libraries.ContainsKey(libraryId))
                    {
                        libraries[libraryId] = new ImportLibrary
                        {
                            Origin = GraphOrigins.Grasshopper,
                            LibraryId = libraryId,
                            Name = libraryName,
                        };
                    }

                    var lvKey = $"{libraryId}\u001f{version}";
                    if (!libraryVersions.ContainsKey(lvKey))
                    {
                        libraryVersions[lvKey] = new ImportLibraryVersion
                        {
                            Origin = GraphOrigins.Grasshopper,
                            LibraryId = libraryId,
                            Version = version,
                            AssemblyVersion = version,
                            Name = libraryName,
                        };
                    }

                    var ubKey = $"{libraryId}\u001f{version}\u001f{docId}\u001f{docVerId:D}";
                    if (!usedBy.ContainsKey(ubKey))
                    {
                        usedBy[ubKey] = new ImportUsedBy
                        {
                            Origin = GraphOrigins.Grasshopper,
                            LibraryId = libraryId,
                            Version = version,
                            AssemblyVersion = version,
                            DocumentId = docId,
                            VersionId = docVerId,
                        };
                    }

                    if (!nodeTypes.ContainsKey(typeId))
                    {
                        nodeTypes[typeId] = new ImportNodeType
                        {
                            Origin = GraphOrigins.Grasshopper,
                            TypeId = typeId,
                            Name = typeName,
                            LibraryId = libraryId,
                            Version = version,
                            AssemblyVersion = version,
                        };
                    }
                }
                else if (!nodeTypes.ContainsKey(typeId))
                {
                    nodeTypes[typeId] = new ImportNodeType
                    {
                        Origin = GraphOrigins.Grasshopper,
                        TypeId = typeId,
                        Name = typeName,
                    };
                }
            }

            (string DocId, Guid VersionId, List<(string TypeId, string? TypeName, string? LibId, string? LibName, string? LibVer)> TypeRefs) ExportDocRecursive(
                Document currentDoc,
                bool isNested,
                string? overrideBasis,
                string? overrideFileSha256,
                Guid? overrideRootVersionId,
                string? overrideFilePath)
            {
                var rawObjects = currentDoc.Objects.Forwards.ToList();
                var rawWires = currentDoc.Objects.AllWires.ToList();

                // Map incoming wire order per target port: GH2 stores input connection order directly on IParameter.Inputs.
                var incomingOrder = new Dictionary<(Guid SourceId, Guid TargetId), int>();
                foreach (var obj in rawObjects)
                {
                    if (obj is Component comp)
                    {
                        foreach (var inp in comp.Parameters.Inputs)
                        {
                            var idx = 0;
                            foreach (var srcId in inp.Inputs.Forwards)
                            {
                                incomingOrder[(srcId, inp.InstanceId)] = idx++;
                            }
                        }
                    }
                    else if (obj is AbstractParameter ap)
                    {
                        var idx = 0;
                        foreach (var srcId in ap.Inputs.Forwards)
                        {
                            incomingOrder[(srcId, ap.InstanceId)] = idx++;
                        }
                    }
                }

                // Track wire incidence for floating parameters so synthetic Port.Direction is "In", "Out", or "Both".
                var sourcePortCounts = new HashSet<Guid>(rawWires.Select(w => w.Source));
                var targetPortCounts = new HashSet<Guid>(rawWires.Select(w => w.Target));

                var docNodes = new List<ImportNode>();
                var docPorts = new List<ImportPort>();
                var docEdges = new List<ImportEdge>();
                var docGroups = new List<ImportGroupMembership>();
                var canonicalNodes = new List<CanonicalVersionHasher.CanonicalNode>();
                var canonicalPorts = new List<CanonicalVersionHasher.CanonicalPort>();
                var canonicalEdges = new List<CanonicalVersionHasher.CanonicalEdge>();
                var canonicalGroups = new List<CanonicalVersionHasher.CanonicalGroup>();
                var portableClusterNodes = new List<CanonicalVersionHasher.PortableClusterNode>();
                var portableClusterPorts = new List<CanonicalVersionHasher.PortableClusterPort>();
                var portableClusterEdges = new List<CanonicalVersionHasher.PortableClusterEdge>();
                var portableClusterGroups = new List<CanonicalVersionHasher.PortableClusterGroup>();
                var typeRefs = new List<(string TypeId, string? TypeName, string? LibId, string? LibName, string? LibVer)>();
                var docNests = new List<(string ChildDocId, Guid ChildVerId)>();
                var portNamesById = new Dictionary<string, string>(StringComparer.Ordinal);
                var clusterBoundaryPortMap = new Dictionary<string, string>(StringComparer.Ordinal);
                var docObjectIdSet = new HashSet<Guid>(rawObjects.Select(o => o.InstanceId));

                foreach (var obj in rawObjects)
                {
                    var nodeIdStr = obj.InstanceId.ToString("D");
                    var proxy = ObjectProxies.FindByType(obj.GetType());
                    var typeIdStr = (proxy?.Id ?? Guid.Empty).ToString("D");
                    var pluginIdStr = proxy?.Plugin?.Id.ToString("D");
                    var pluginName = proxy?.Plugin?.Name;
                    var pluginVersion = proxy?.Plugin?.Version?.ToString();
                    typeRefs.Add((typeIdStr, proxy?.Nomen.Name ?? obj.Nomen.Name, pluginIdStr, pluginName, pluginVersion));

                    var hidden = obj.DisplayCapable && obj.Display != ObjectDisplay.Visible;
                    var locked = obj.Activity != ObjectActivity.Enabled;
                    var pivotX = obj.Attributes.Pivot.X;
                    var pivotY = obj.Attributes.Pivot.Y;
                    var nodeExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                    var canonNodeExts = new Dictionary<string, object?>(StringComparer.Ordinal);

                    void AddNodeExt(string k, object? v, bool forceExport = false)
                    {
                        if (v == null) return;
                        canonNodeExts[k] = v;
                        if (includeExtensions || forceExport)
                            nodeExts[k] = v;
                    }

                    string kind;
                    string? scriptSource = null;
                    string? scriptLanguage = null;
                    string? childClusterVerStr = null;

                    if (obj is GroupObject grp)
                    {
                        kind = NodeKinds.Group;
                        AddNodeExt("gh2.groupColour", grp.GroupColour.ToString());
                        var memberList = grp.ContentIds.Select(id => id.ToString("D")).ToList();
                        var filteredMembers = new List<string>();
                        foreach (var memberId in memberList)
                        {
                            if (!string.Equals(memberId, nodeIdStr, StringComparison.Ordinal))
                            {
                                docGroups.Add(new ImportGroupMembership
                                {
                                    VersionId = Guid.Empty, // patched after doc VersionId is known
                                    MemberNodeId = memberId,
                                    GroupNodeId = nodeIdStr,
                                });
                                if (Guid.TryParse(memberId, out var mg) && docObjectIdSet.Contains(mg))
                                    filteredMembers.Add(memberId);
                            }
                        }
                        canonicalGroups.Add(new CanonicalVersionHasher.CanonicalGroup(nodeIdStr, grp.GroupColour.ToString(), null, memberList));
                        portableClusterGroups.Add(new CanonicalVersionHasher.PortableClusterGroup(nodeIdStr, filteredMembers));
                    }
                    else if (obj is Cluster cluster)
                    {
                        kind = NodeKinds.Cluster;
                        if (cluster.InnerDocument != null && activeClusterDocs.Add(cluster.InnerDocument.Identity))
                        {
                            try
                            {
                                var innerRes = ExportDocRecursive(
                                    cluster.InnerDocument,
                                    isNested: true,
                                    overrideBasis: "canonical_live_graph",
                                    overrideFileSha256: null,
                                    overrideRootVersionId: null,
                                    overrideFilePath: null);
                                childClusterVerStr = innerRes.VersionId.ToString("D");
                                AddNodeExt(WellKnownExtensionKeys.ClusterVersionId, childClusterVerStr, forceExport: true);
                                docNests.Add((innerRes.DocId, innerRes.VersionId));
                                foreach (var tr in innerRes.TypeRefs)
                                {
                                    typeRefs.Add(tr);
                                }
                            }
                            finally
                            {
                                activeClusterDocs.Remove(cluster.InnerDocument.Identity);
                            }
                        }

                        var paramPairs = new List<string>();
                        foreach (var cp in cluster.Parameters.Inputs.Concat(cluster.Parameters.Outputs))
                        {
                            if (cp.CustomValues != null && cp.CustomValues.IsDefined("__cluster"))
                            {
                                var innerMediator = cp.CustomValues.Get("__cluster", Guid.Empty);
                                if (innerMediator != Guid.Empty)
                                {
                                    var outerStr = cp.InstanceId.ToString("D");
                                    var innerStr = innerMediator.ToString("D");
                                    paramPairs.Add($"{outerStr}={innerStr}");
                                    clusterBoundaryPortMap[outerStr] = innerStr;
                                }
                            }
                        }

                        if (paramPairs.Count > 0)
                        {
                            paramPairs.Sort(StringComparer.Ordinal);
                            AddNodeExt(WellKnownExtensionKeys.ClusterParamMap, string.Join(";", paramPairs));
                        }
                    }
                    else if (obj is Component)
                    {
                        kind = NodeKinds.Operator;
                        var iscType = obj.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");
                        if (iscType != null)
                        {
                            scriptSource = iscType.GetProperty("Text")?.GetValue(obj) as string;
                            var langSpec = iscType.GetProperty("LanguageSpec")?.GetValue(obj)?.ToString() ?? "";
                            scriptLanguage = NormalizeLanguageSpec(langSpec, obj);
                            if (!string.IsNullOrWhiteSpace(langSpec))
                            {
                                AddNodeExt("gh2.scriptSignatureJson", JsonSerializer.Serialize(new { languageSpec = langSpec }, GraphRootsJson.Portable));
                            }
                        }
                    }
                    else
                    {
                        kind = NodeKinds.Parameter;
                    }

                    if (hidden)
                        AddNodeExt("gh2.hidden", true);

                    if (obj is Listen listenObj)
                    {
                        AddNodeExt("gh2.listenSlotsJson", JsonSerializer.Serialize(new
                        {
                            shoutId = listenObj.ShoutId == Guid.Empty ? null : listenObj.ShoutId.ToString("D"),
                            dependencyIndex = listenObj.DependencyIndex.ToString(),
                        }, GraphRootsJson.Portable));
                    }
                    else if (obj is Shout shoutObj)
                    {
                        AddNodeExt("gh2.shoutConfigJson", JsonSerializer.Serialize(new
                        {
                            streamData = shoutObj.StreamData,
                            streamPath = shoutObj.StreamPath,
                            streamBackup = shoutObj.StreamBackup,
                        }, GraphRootsJson.Portable));
                    }

                    string? nodeWidgetSha = null;
                    if (obj is NumberSliderObject sliderObj)
                    {
                        var lim = sliderObj.InternalSlider.Limits;
                        var low = lim.HasLowerLimit ? (double?)Convert.ToDouble(lim.Lower) : null;
                        var upp = lim.HasUpperLimit ? (double?)Convert.ToDouble(lim.Upper) : null;
                        var val = Convert.ToDouble(sliderObj.InternalSlider.Values.Average);
                        nodeWidgetSha = CanonicalVersionHasher.HashPortableSlider(low, upp, val);
                        AddNodeExt("gh2.sliderConfigJson", JsonSerializer.Serialize(new
                        {
                            kind = "slider",
                            lower = low,
                            upper = upp,
                            value = val,
                        }, GraphRootsJson.Portable));
                    }
                    else
                    {
                        var inputState = ExtractSnapshotInputState(obj);
                        if (inputState != null)
                        {
                            if (obj is DataPanelObject dp)
                            {
                                var pTxt = ExtractPanelText(dp);
                                nodeWidgetSha = CanonicalVersionHasher.HashPortablePanel(pTxt);
                                AddNodeExt("gh2.panelText", pTxt);
                            }
                            else if (obj is ToggleObject tg)
                            {
                                nodeWidgetSha = CanonicalVersionHasher.HashPortableToggle(tg.ToggleState);
                                AddNodeExt("gh2.toggleValue", tg.ToggleState);
                            }
                            else if (obj is ColourSwatchObject sw)
                            {
                                var hex = FromGhColour(sw.Colour).Hex;
                                nodeWidgetSha = CanonicalVersionHasher.HashPortableColour(hex);
                                AddNodeExt("gh2.colourHex", hex);
                            }
                            else
                                AddNodeExt("gh2.sliderConfigJson", JsonSerializer.Serialize(inputState, GraphRootsJson.Portable));
                        }
                    }

                    if (obj is Component compObj)
                    {
                        foreach (var p in compObj.Parameters.Inputs)
                            EmitComponentPort(p, PortDirections.In);
                        foreach (var p in compObj.Parameters.Outputs)
                            EmitComponentPort(p, PortDirections.Out);

                        void EmitComponentPort(IParameter p, string dir)
                        {
                            var pidStr = p.InstanceId.ToString("D");
                            var pName = !string.IsNullOrEmpty(p.UserName)
                                ? p.UserName
                                : (!string.IsNullOrEmpty(p.Nomen.Name) ? p.Nomen.Name : null);
                            if (!string.IsNullOrEmpty(pName))
                                portNamesById[pidStr] = pName;

                            var pExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                            var canonPortExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                            var ap = p as AbstractParameter;
                            string? pModsSha = null;
                            List<string>? pRefIds = null;
                            if (ap != null)
                            {
                                pModsSha = HashPortableModifiersFromParam(ap);
                                pRefIds = CollectAllRhinoReferenceIds(ap.PersistentDataWeak, rootDoc.Identity, ap.InstanceId);
                                var mods = SerializeParameterModifiers(ap);
                                if (mods != null)
                                {
                                    var modsJson = JsonSerializer.Serialize(mods, GraphRootsJson.Portable);
                                    canonPortExts["gh2.modifiersJson"] = modsJson;
                                    if (includeExtensions)
                                        pExts["gh2.modifiersJson"] = modsJson;
                                }

                                var pDataHash = ComputeFullPersistentDataSha256(ap.PersistentDataWeak);
                                if (pDataHash != null)
                                    canonPortExts["gh2.persistentDataSha256"] = pDataHash;

                                if (includeExtensions)
                                {
                                    var pData = SerializePersistentDataSummary(ap.PersistentDataWeak);
                                    if (pData != null)
                                        pExts["gh2.persistentDataJson"] = JsonSerializer.Serialize(pData, GraphRootsJson.Portable);
                                }
                            }
                            if (string.Equals(p.GetType().FullName, "ScriptComponents.Parameters.ScriptVariableParameter", StringComparison.Ordinal))
                            {
                                var hint = ReadPinTypeHint(p);
                                if (!string.IsNullOrWhiteSpace(hint))
                                {
                                    canonPortExts["gh2.typeHint"] = hint;
                                    if (includeExtensions)
                                        pExts["gh2.typeHint"] = hint;
                                }
                            }

                            var normalizedAccess = NormalizePortAccess(p.Access);
                            docPorts.Add(new ImportPort
                            {
                                DocumentId = "", // patched once DocId known
                                VersionId = Guid.Empty,
                                NodeId = nodeIdStr,
                                PortId = pidStr,
                                Name = pName,
                                Direction = dir,
                                Access = normalizedAccess,
                                Extensions = pExts.Count > 0 ? pExts : null,
                            });
                            canonicalPorts.Add(new CanonicalVersionHasher.CanonicalPort(
                                pidStr, nodeIdStr, dir, normalizedAccess, pName,
                                canonPortExts.Count > 0 ? canonPortExts : null));
                            portableClusterPorts.Add(new CanonicalVersionHasher.PortableClusterPort(
                                pidStr, nodeIdStr, dir, normalizedAccess, pName, pModsSha, pRefIds));
                        }
                    }
                    else if (obj is AbstractParameter floatingAp)
                    {
                        var hasIn = targetPortCounts.Contains(floatingAp.InstanceId);
                        var hasOut = sourcePortCounts.Contains(floatingAp.InstanceId);
                        var synDir = (hasIn, hasOut) switch
                        {
                            (true, true) => PortDirections.Both,
                            (true, false) => PortDirections.In,
                            _ => PortDirections.Out,
                        };

                        var refIds = CollectAllRhinoReferenceIds(floatingAp.PersistentDataWeak, rootDoc.Identity, floatingAp.InstanceId);
                        var synModSha = HashPortableModifiersFromParam(floatingAp);
                        var mods = SerializeParameterModifiers(floatingAp);
                        if (mods != null)
                            AddNodeExt("gh2.modifiersJson", JsonSerializer.Serialize(mods, GraphRootsJson.Portable));
                        var pDataHash = ComputeFullPersistentDataSha256(floatingAp.PersistentDataWeak);
                        if (pDataHash != null)
                            canonNodeExts["gh2.persistentDataSha256"] = pDataHash;
                        if (includeExtensions)
                        {
                            var pData = SerializePersistentDataSummary(floatingAp.PersistentDataWeak);
                            if (pData != null && obj is not NumberSliderObject and not DataPanelObject and not ToggleObject and not ColourSwatchObject and not ValueListObject)
                                nodeExts["gh2.persistentDataJson"] = JsonSerializer.Serialize(pData, GraphRootsJson.Portable);
                        }
                        if (refIds.Count > 0)
                            AddNodeExt("gh2.rhinoReferenceIds", refIds.ToArray());

                        var synName = !string.IsNullOrEmpty(obj.UserName)
                            ? obj.UserName
                            : (!string.IsNullOrEmpty(obj.Nomen.Name) ? obj.Nomen.Name : null);
                        if (!string.IsNullOrEmpty(synName))
                            portNamesById[nodeIdStr] = synName;

                        var synAccess = NormalizePortAccess(floatingAp.Access);
                        docPorts.Add(new ImportPort
                        {
                            DocumentId = "",
                            VersionId = Guid.Empty,
                            NodeId = nodeIdStr,
                            PortId = nodeIdStr,
                            Name = synName,
                            Direction = synDir,
                            Access = synAccess,
                        });
                        canonicalPorts.Add(new CanonicalVersionHasher.CanonicalPort(
                            nodeIdStr, nodeIdStr, synDir, synAccess, synName, null));
                        portableClusterPorts.Add(new CanonicalVersionHasher.PortableClusterPort(
                            nodeIdStr, nodeIdStr, synDir, synAccess, synName, synModSha, refIds));
                    }

                    var nodeNick = string.IsNullOrWhiteSpace(obj.UserName) ? null : obj.UserName;
                    docNodes.Add(new ImportNode
                    {
                        DocumentId = "",
                        VersionId = Guid.Empty,
                        NodeId = nodeIdStr,
                        Origin = GraphOrigins.Grasshopper,
                        TypeId = typeIdStr,
                        Name = obj.Nomen.Name,
                        NickName = nodeNick,
                        Kind = kind,
                        Locked = locked,
                        X = pivotX,
                        Y = pivotY,
                        Source = scriptSource,
                        Language = scriptLanguage,
                        Extensions = nodeExts.Count > 0 ? nodeExts : null,
                    });
                    canonicalNodes.Add(new CanonicalVersionHasher.CanonicalNode(
                        nodeIdStr, typeIdStr, kind, obj.Nomen.Name,
                        nodeNick,
                        locked, hidden, pivotX, pivotY, childClusterVerStr, scriptSource, scriptLanguage, null,
                        canonNodeExts.Count > 0 ? canonNodeExts : null));
                    portableClusterNodes.Add(new CanonicalVersionHasher.PortableClusterNode(
                        nodeIdStr, typeIdStr, kind, locked, hidden, childClusterVerStr, scriptSource, scriptLanguage,
                        obj.Nomen.Name, nodeNick, nodeWidgetSha));
                }

                // Emit Edges (skip invalid self-loops defensively if GH2 somehow holds one)
                var validPortIds = new HashSet<string>(docPorts.Select(p => p.PortId), StringComparer.Ordinal);
                var seenEdges = new HashSet<string>(StringComparer.Ordinal);
                foreach (var w in rawWires)
                {
                    var sId = w.Source.ToString("D");
                    var tId = w.Target.ToString("D");
                    if (string.Equals(sId, tId, StringComparison.Ordinal))
                        continue;
                    if (!validPortIds.Contains(sId) || !validPortIds.Contains(tId))
                        continue;
                    if (!seenEdges.Add($"{sId}\u001f{tId}"))
                        continue;

                    var wireOrder = incomingOrder.TryGetValue((w.Source, w.Target), out var wo) ? wo : 0;
                    var eExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (clusterBoundaryPortMap.TryGetValue(sId, out var csId))
                        eExts[WellKnownExtensionKeys.ClusterSourcePortId] = csId;
                    if (clusterBoundaryPortMap.TryGetValue(tId, out var ctId))
                        eExts[WellKnownExtensionKeys.ClusterTargetPortId] = ctId;
                    if (includeExtensions)
                        eExts["gh2.wireOrder"] = (double)wireOrder;

                    portNamesById.TryGetValue(sId, out var sName);
                    portNamesById.TryGetValue(tId, out var tName);

                    docEdges.Add(new ImportEdge
                    {
                        DocumentId = "",
                        VersionId = Guid.Empty,
                        SourcePortId = sId,
                        TargetPortId = tId,
                        SourceName = sName,
                        TargetName = tName,
                        Extensions = eExts.Count > 0 ? eExts : null,
                    });
                    canonicalEdges.Add(new CanonicalVersionHasher.CanonicalEdge(sId, tId, wireOrder, csId, ctId));
                    portableClusterEdges.Add(new CanonicalVersionHasher.PortableClusterEdge(sId, tId, wireOrder, csId, ctId));
                }

                // Compute VersionId and DocumentId (include current document's library versions deterministically before hashing)
                var canonicalLibs = typeRefs
                    .Where(tr => !string.IsNullOrWhiteSpace(tr.LibId) && !string.IsNullOrWhiteSpace(tr.LibVer))
                    .Select(tr => new CanonicalVersionHasher.CanonicalLibraryVersion(tr.LibId!, tr.LibVer!, tr.LibVer))
                    .Distinct()
                    .ToList();

                Guid docVersionId;
                string basis;
                if (isNested)
                {
                    docVersionId = CanonicalVersionHasher.ComputePortableClusterVersionId(
                        portableClusterNodes, portableClusterPorts, portableClusterEdges, portableClusterGroups);
                    basis = "canonical_live_graph";
                }
                else
                {
                    if (overrideRootVersionId.HasValue && overrideBasis == "file_bytes")
                    {
                        docVersionId = overrideRootVersionId.Value;
                        basis = "file_bytes";
                    }
                    else
                    {
                        docVersionId = CanonicalVersionHasher.ComputeLiveDocumentVersionId(
                            canonicalNodes, canonicalPorts, canonicalEdges, canonicalGroups, canonicalLibs);
                        basis = "canonical_live_graph";
                    }
                }

                // Nested clusters share child VersionId as DocumentId; file-backed roots align DocumentId with offline .ghz DocumentId.
                var docIdStr = (isNested || basis == "file_bytes")
                    ? docVersionId.ToString("D")
                    : currentDoc.Identity.ToString("D");

                foreach (var tr in typeRefs)
                {
                    RegisterLibraryAndNodeType(tr.TypeId, tr.TypeName, tr.LibId, tr.LibName, tr.LibVer, docIdStr, docVersionId);
                }

                foreach (var cn in docNests)
                {
                    var nestKey = $"{docIdStr}\u001f{docVersionId:D}\u001f{cn.ChildDocId}\u001f{cn.ChildVerId:D}";
                    if (emittedNestKeys.Add(nestKey))
                    {
                        nests.Add(new ImportNest
                        {
                            ParentDocumentId = docIdStr,
                            ParentVersionId = docVersionId,
                            ChildDocumentId = cn.ChildDocId,
                            ChildVersionId = cn.ChildVerId,
                        });
                    }
                }

                if (isNested && !emittedClustersByVersion.TryAdd(docVersionId, docIdStr))
                {
                    return (docIdStr, docVersionId, typeRefs);
                }

                var docPath = overrideFilePath ?? (currentDoc.File.HasPath ? currentDoc.File.Path : null);
                var docExts = new Dictionary<string, object?>(StringComparer.Ordinal);
                if (includeExtensions)
                {
                    docExts["gh2.majorVersion"] = (double)GraphRootsConstants.MajorVersion;
                    docExts["gh2.extractionSource"] = "live_rhino9";
                    docExts["gh2.versionBasis"] = basis;
                    if (!isNested)
                        docExts["gh2.runtimeDocIdentity"] = currentDoc.Identity.ToString("D");
                    if (!string.IsNullOrWhiteSpace(overrideFileSha256))
                        docExts["gh2.fileSha256"] = overrideFileSha256;
                }

                DateTime? createdUtc = null;
                DateTime? writtenUtc = null;
                string? fileName = null;
                if (!string.IsNullOrWhiteSpace(docPath))
                {
                    fileName = IoPath.GetFileName(docPath);
                    if (IoFile.Exists(docPath))
                    {
                        createdUtc = IoFile.GetCreationTimeUtc(docPath);
                        writtenUtc = IoFile.GetLastWriteTimeUtc(docPath);
                    }
                }

                documents.Add(new ImportDocument
                {
                    DocumentId = docIdStr,
                    VersionId = docVersionId,
                    Origin = GraphOrigins.Grasshopper,
                    FileName = fileName,
                    FilePath = docPath,
                    IsNested = isNested,
                    FileCreationTimeUtc = createdUtc,
                    FileLastWriteTimeUtc = writtenUtc,
                    Extensions = docExts.Count > 0 ? docExts : null,
                });

                foreach (var n in docNodes)
                {
                    nodes.Add(new ImportNode
                    {
                        DocumentId = docIdStr,
                        VersionId = docVersionId,
                        NodeId = n.NodeId,
                        Origin = n.Origin,
                        TypeId = n.TypeId,
                        Name = n.Name,
                        NickName = n.NickName,
                        Kind = n.Kind,
                        Locked = n.Locked,
                        X = n.X,
                        Y = n.Y,
                        Source = n.Source,
                        Language = n.Language,
                        Text = n.Text,
                        Extensions = n.Extensions,
                    });
                }

                foreach (var p in docPorts)
                {
                    ports.Add(new ImportPort
                    {
                        DocumentId = docIdStr,
                        VersionId = docVersionId,
                        NodeId = p.NodeId,
                        PortId = p.PortId,
                        Name = p.Name,
                        Direction = p.Direction,
                        Access = p.Access,
                        Extensions = p.Extensions,
                    });
                }

                foreach (var e in docEdges)
                {
                    edges.Add(new ImportEdge
                    {
                        DocumentId = docIdStr,
                        VersionId = docVersionId,
                        SourcePortId = e.SourcePortId,
                        TargetPortId = e.TargetPortId,
                        SourceName = e.SourceName,
                        TargetName = e.TargetName,
                        Extensions = e.Extensions,
                    });
                }

                foreach (var gm in docGroups)
                {
                    memberships.Add(new ImportGroupMembership
                    {
                        VersionId = docVersionId,
                        MemberNodeId = gm.MemberNodeId,
                        GroupNodeId = gm.GroupNodeId,
                    });
                }

                return (docIdStr, docVersionId, typeRefs);
            }

            var useFileBytes = (requestedBasis == "file_bytes" || (requestedBasis == "auto" && rec.LastKnownFileVersionId.HasValue))
                && rec.LastKnownFileVersionId.HasValue;
            var rootBasis = useFileBytes ? "file_bytes" : "canonical_live_graph";
            var rootPath = useFileBytes ? (rec.LastKnownFilePath ?? (rootDoc.File.HasPath ? rootDoc.File.Path : null)) : (rootDoc.File.HasPath ? rootDoc.File.Path : null);
            var rootResult = ExportDocRecursive(
                rootDoc,
                isNested: false,
                overrideBasis: rootBasis,
                overrideFileSha256: useFileBytes ? rec.LastKnownFileBytesSha256 : null,
                overrideRootVersionId: useFileBytes ? rec.LastKnownFileVersionId : null,
                overrideFilePath: rootPath);

            var snapshot = new ImportSnapshot
            {
                Documents = documents,
                Nodes = nodes,
                Ports = ports,
                Edges = edges,
                GroupMemberships = memberships,
                Nests = nests,
                Libraries = libraries.Values.OrderBy(l => l.LibraryId, StringComparer.Ordinal).ToList(),
                LibraryVersions = libraryVersions.Values.OrderBy(lv => lv.LibraryId, StringComparer.Ordinal).ThenBy(lv => lv.Version, StringComparer.Ordinal).ToList(),
                NodeTypes = nodeTypes.Values.OrderBy(nt => nt.TypeId, StringComparer.Ordinal).ToList(),
                UsedBy = usedBy.Values.OrderBy(ub => ub.LibraryId, StringComparer.Ordinal).ThenBy(ub => ub.DocumentId, StringComparer.Ordinal).ToList(),
            };

            _ = maxCapacityBytes;
            return new CachedGraphRootsSnapshot(
                SnapshotToken: Guid.NewGuid().ToString("N"),
                DocIdentity: rootDoc.Identity.ToString("D"),
                VersionId: rootResult.VersionId,
                Epoch: rec.Epoch,
                VersionBasis: rootBasis,
                ExtractionSource: "live_rhino9",
                Snapshot: snapshot,
                CreatedUtc: DateTimeOffset.UtcNow);
        }

        private static string NormalizePortAccess(Grasshopper2.Parameters.Access access) => access switch
        {
            Grasshopper2.Parameters.Access.Item => "item",
            Grasshopper2.Parameters.Access.Twig => "list",
            Grasshopper2.Parameters.Access.Tree => "tree",
            _ => access.ToString().ToLowerInvariant(),
        };

        private static string NormalizeLanguageSpec(string langSpec, IDocumentObject obj)
        {
            if (langSpec.Contains("python", StringComparison.OrdinalIgnoreCase))
                return "python";
            if (langSpec.Contains("csharp", StringComparison.OrdinalIgnoreCase) || langSpec.Contains("cs", StringComparison.OrdinalIgnoreCase))
                return "csharp";
            var full = obj.GetType().FullName ?? "";
            if (full.Contains("Python", StringComparison.OrdinalIgnoreCase))
                return "python";
            return "csharp";
        }

        private static string HashPortableModifiersFromParam(AbstractParameter ap)
        {
            var m = ap.Modifiers;
            return CanonicalVersionHasher.HashPortableModifiers(
                m.Graft,
                m.Flatten,
                m.Simplify,
                m.Reverse,
                m.RemoveNullItems,
                m.RemoveEmptyTwigs,
                m.RemoveInvalidItems,
                m.Sort,
                ap.ExpressionEnabled,
                string.IsNullOrEmpty(ap.ExpressionText) ? null : ap.ExpressionText);
        }

        private static string ExtractPanelText(DataPanelObject dp)
        {
            var tree = dp.PersistentDataWeak;
            if (tree == null || tree.LeafCount == 0)
                return "";
            var lines = new List<string>();
            for (var ti = 0; ti < tree.PathCount; ti++)
            {
                var twig = tree.Twigs[ti];
                for (var ii = 0; ii < twig.LeafCount; ii++)
                {
                    lines.Add(twig.ItemAt(ii)?.ToString() ?? "");
                }
            }
            return string.Join("\n", lines);
        }

        private static List<string> CollectAllRhinoReferenceIds(ITree? tree, Guid rootDocId, Guid paramInstanceId)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (tree != null && tree.LeafCount > 0)
            {
                for (var ti = 0; ti < tree.PathCount; ti++)
                {
                    var twig = tree.Twigs[ti];
                    var path = tree.Paths[ti];
                    for (var ii = 0; ii < twig.LeafCount; ii++)
                    {
                        var md = twig.MetaAt(ii);
                        if (md == null && rootDocId != Guid.Empty && paramInstanceId != Guid.Empty && twig.ItemAt(ii) == null &&
                            Gh2PreservedNullBindingStore.TryGet(rootDocId, paramInstanceId, path.ToString(), ii, out var cachedMeta))
                        {
                            md = cachedMeta as MetaData;
                        }
                        if (md != null && md.Get(StandardNames.Rhino.Id, out Guid rId) && rId != Guid.Empty)
                        {
                            ids.Add(rId.ToString("D"));
                        }
                    }
                }
            }

            if (rootDocId != Guid.Empty && paramInstanceId != Guid.Empty)
            {
                foreach (var entry in Gh2PreservedNullBindingStore.GetEntriesForParam(rootDocId, paramInstanceId))
                {
                    if (entry.RhinoId != Guid.Empty)
                        ids.Add(entry.RhinoId.ToString("D"));
                }
            }

            return ids.OrderBy(s => s, StringComparer.Ordinal).ToList();
        }

        internal static readonly SerializationOptions CanonicalGeometryJsonOptions = new()
        {
            WriteRenderMeshes = false,
            WriteAnalysisMeshes = false,
            WriteUserData = false,
        };

        private static string? ComputeGeometrySha256(GeometryBase? geom)
        {
            if (geom == null)
            {
                return null;
            }

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void AppendStr(string s) => sha.AppendData(Encoding.UTF8.GetBytes(s + "\n"));

            AppendStr($"type={geom.GetType().FullName ?? geom.GetType().Name}");

            switch (geom)
            {
                case Brep brep:
                    AppendStr(FormattableString.Invariant($"crc={brep.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"counts={brep.Vertices.Count},{brep.Edges.Count},{brep.Faces.Count},{brep.Loops.Count},{brep.Trims.Count},{brep.Surfaces.Count},{brep.Curves3D.Count},{brep.Curves2D.Count}"));
                    for (var i = 0; i < brep.Surfaces.Count; i++)
                        AppendStr(FormattableString.Invariant($"s[{i}]={brep.Surfaces[i]?.DataCRC(0) ?? 0}"));
                    for (var i = 0; i < brep.Edges.Count; i++)
                        AppendStr(FormattableString.Invariant($"e[{i}]={brep.Edges[i]?.DataCRC(0) ?? 0}"));
                    for (var i = 0; i < brep.Vertices.Count; i++)
                        AppendStr(FormattableString.Invariant($"v[{i}]={brep.Vertices[i]?.DataCRC(0) ?? 0}"));
                    for (var i = 0; i < brep.Faces.Count; i++)
                        AppendStr(FormattableString.Invariant($"f[{i}]={brep.Faces[i]?.DataCRC(0) ?? 0}"));
                    break;

                case Extrusion extrusion:
                    AppendStr(FormattableString.Invariant($"crc={extrusion.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"ext={extrusion.ProfileCount},{extrusion.CapCount},{extrusion.IsCappedAtBottom},{extrusion.IsCappedAtTop}"));
                    break;

                case Surface surface:
                    AppendStr(FormattableString.Invariant($"crc={surface.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"srf={surface.Degree(0)},{surface.Degree(1)},{surface.IsClosed(0)},{surface.IsClosed(1)}"));
                    break;

                case SubD subd:
                    AppendStr(FormattableString.Invariant($"crc={subd.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"subd={subd.Vertices.Count},{subd.Edges.Count},{subd.Faces.Count}"));
                    break;

                case Mesh mesh:
                    AppendStr(FormattableString.Invariant($"crc={mesh.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"mesh={mesh.Vertices.Count},{mesh.Faces.Count}"));
                    break;

                case Curve curve:
                    AppendStr(FormattableString.Invariant($"crc={curve.DataCRC(0)}"));
                    AppendStr(FormattableString.Invariant(
                        $"crv={curve.Degree},{curve.IsClosed},{curve.SpanCount}"));
                    break;

                case Hatch hatch:
                    AppendStr(FormattableString.Invariant($"crc={hatch.DataCRC(0)}"));
                    AppendStr(string.Concat(
                        "hatch=",
                        hatch.PatternIndex.ToString(CultureInfo.InvariantCulture),
                        ",",
                        hatch.PatternScale.ToString("R", CultureInfo.InvariantCulture),
                        ",",
                        hatch.PatternRotation.ToString("R", CultureInfo.InvariantCulture)));
                    break;

                case AnnotationBase annotation:
                    AppendStr(FormattableString.Invariant($"crc={annotation.DataCRC(0)}"));
                    break;

                case InstanceReferenceGeometry instanceRef:
                    AppendStr(FormattableString.Invariant($"crc={instanceRef.DataCRC(0)}"));
                    AppendStr($"idef={instanceRef.ParentIdefId:D}");
                    break;

                default:
                    var json = geom.ToJSON(CanonicalGeometryJsonOptions);
                    if (string.IsNullOrEmpty(json))
                    {
                        return null;
                    }
                    return Gh2Json.ComputeSha256Hex(json);
            }

            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        private static string? ComputeFullPersistentDataSha256(ITree? tree)
        {
            if (tree == null || tree.LeafCount == 0)
            {
                return null;
            }
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void AppendStr(string s) => sha.AppendData(Encoding.UTF8.GetBytes(s + "\n"));
            AppendStr($"paths={tree.PathCount};leaves={tree.LeafCount}");
            for (var ti = 0; ti < tree.PathCount; ti++)
            {
                var twig = tree.Twigs[ti];
                AppendStr($"p:{tree.Paths[ti]}");
                for (var ii = 0; ii < twig.LeafCount; ii++)
                {
                    var item = twig.ItemAt(ii);
                    if (item == null)
                    {
                        AppendStr($"[{ii}]=null");
                    }
                    else if (item is GeometryBase g)
                    {
                        AppendStr($"[{ii}]=geom:{ComputeGeometrySha256(g) ?? ""}");
                    }
                    else
                    {
                        AppendStr($"[{ii}]={item.GetType().FullName}:{item}");
                    }
                }
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        private static (Guid VersionId, string VersionBasis, string? SourceFilePath, string? SourceFileSha256)
            ComputeDocumentVersionInfoOnUiThread(Document doc, TrackedDocRecord rec)
        {
            var docPath = rec.LastKnownFilePath ?? (doc.File.HasPath ? doc.File.Path : null);
            if (rec.LastKnownFileVersionId.HasValue)
            {
                return (
                    rec.LastKnownFileVersionId.Value,
                    "file_bytes",
                    docPath,
                    rec.LastKnownFileBytesSha256);
            }

            var built = BuildLiveImportSnapshotOnUiThread(
                doc,
                rec,
                includeExtensions: false,
                requestedBasis: "canonical_live_graph",
                maxCapacityBytes: 0);
            return (built.VersionId, built.VersionBasis, docPath, rec.LastKnownFileBytesSha256);
        }

        private static (string InputsDigestSha256, List<ExecutionInputEntry> Inputs, List<ExecutionRhinoRefEntry> RhinoRefs)
            ComputeFullInputsDigestAndRefsOnUiThread(Document rootDoc, RhinoDoc? rdoc)
        {
            var inputEntries = new List<ExecutionInputEntry>();
            var rhinoRefs = new List<ExecutionRhinoRefEntry>();
            var seenRefKeys = new HashSet<string>(StringComparer.Ordinal);
            var activeClusterIds = new HashSet<Guid>();
            var globalCanonicalParts = new List<string>();

            void CollectRefsForParam(AbstractParameter ap)
            {
                var refIds = CollectAllRhinoReferenceIds(ap.PersistentDataWeak, rootDoc.Identity, ap.InstanceId);
                foreach (var refIdStr in refIds)
                {
                    var key = $"{ap.InstanceId:D}\u001f{refIdStr}";
                    if (!seenRefKeys.Add(key))
                        continue;

                    var exists = false;
                    string? objType = null;
                    string? geomHash = null;
                    if (rdoc != null && Guid.TryParse(refIdStr, out var rGuid) && rGuid != Guid.Empty)
                    {
                        var ro = rdoc.Objects.FindId(rGuid);
                        if (ro != null && !ro.IsDeleted)
                        {
                            exists = true;
                            objType = ro.ObjectType.ToString();
                            geomHash = ComputeGeometrySha256(ro.Geometry);
                        }
                    }

                    rhinoRefs.Add(new ExecutionRhinoRefEntry(
                        ap.InstanceId.ToString("D"),
                        ap.ParentObject?.InstanceId.ToString("D") ?? ap.InstanceId.ToString("D"),
                        refIdStr,
                        exists,
                        objType,
                        geomHash));
                }
            }

            void ScanDocument(Document doc, string scopePrefix)
            {
                foreach (var obj in doc.Objects.Forwards.OrderBy(o => o.InstanceId))
                {
                    var objIdStr = obj.InstanceId.ToString("D");
                    var objPayload = new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["scope"] = scopePrefix,
                        ["nodeId"] = objIdStr,
                        ["activity"] = obj.Activity.ToString(),
                        ["display"] = obj.DisplayCapable ? obj.Display.ToString() : null,
                    };

                    var isRelevantInput = false;

                    switch (obj)
                    {
                        case NumberSliderObject slider:
                        {
                            isRelevantInput = true;
                            var lim = slider.InternalSlider.Limits;
                            objPayload["kind"] = "slider";
                            objPayload["values"] = slider.InternalSlider.Values.Values.Select(v => v.ToString(CultureInfo.InvariantCulture)).ToArray();
                            objPayload["lower"] = lim.HasLowerLimit ? lim.Lower.ToString(CultureInfo.InvariantCulture) : null;
                            objPayload["upper"] = lim.HasUpperLimit ? lim.Upper.ToString(CultureInfo.InvariantCulture) : null;
                            break;
                        }
                        case DataPanelObject panel:
                        {
                            isRelevantInput = true;
                            objPayload["kind"] = "panel";
                            objPayload["text"] = ExtractPanelText(panel);
                            break;
                        }
                        case ToggleObject toggle:
                        {
                            isRelevantInput = true;
                            objPayload["kind"] = "toggle";
                            objPayload["toggleState"] = toggle.ToggleState;
                            break;
                        }
                        case ColourSwatchObject swatch:
                        {
                            isRelevantInput = true;
                            objPayload["kind"] = "colour_swatch";
                            objPayload["colour"] = FromGhColour(swatch.Colour).Hex;
                            break;
                        }
                        case ValueListObject vlist:
                        {
                            isRelevantInput = true;
                            var peers = vlist.Items.ToList();
                            objPayload["kind"] = "value_list";
                            objPayload["mode"] = vlist.Mode.ToString();
                            objPayload["items"] = Enumerable.Range(0, peers.Count)
                                .Select(i => new
                                {
                                    index = i,
                                    selected = vlist.ItemSelected(i),
                                    label = peers[i]?.Item?.ToString() ?? peers[i]?.ToString() ?? "",
                                })
                                .ToArray();
                            break;
                        }
                        case Listen listenObj:
                        {
                            isRelevantInput = true;
                            objPayload["kind"] = "listen";
                            objPayload["shoutId"] = listenObj.ShoutId == Guid.Empty ? null : listenObj.ShoutId.ToString("D");
                            objPayload["dependency"] = listenObj.DependencyIndex.ToString();
                            break;
                        }
                        case Shout shoutObj:
                        {
                            isRelevantInput = true;
                            objPayload["kind"] = "shout";
                            objPayload["streamData"] = shoutObj.StreamData;
                            objPayload["streamPath"] = shoutObj.StreamPath;
                            objPayload["streamBackup"] = shoutObj.StreamBackup;
                            break;
                        }
                    }

                    var iscType = obj.GetType().GetInterfaces().FirstOrDefault(i => i.FullName == "RhinoCodePlatform.GH.IScriptComponent");
                    if (iscType != null)
                    {
                        isRelevantInput = true;
                        objPayload["scriptSource"] = iscType.GetProperty("Text")?.GetValue(obj) as string;
                        objPayload["scriptLanguage"] = iscType.GetProperty("LanguageSpec")?.GetValue(obj)?.ToString();
                    }

                    if (obj is AbstractParameter floatingAp)
                    {
                        CollectRefsForParam(floatingAp);
                        var mods = SerializeParameterModifiers(floatingAp);
                        var fullTree = ExtractFullTreeForDigest(floatingAp.PersistentDataWeak);
                        if (mods != null || fullTree != null)
                            isRelevantInput = true;
                        objPayload["modifiers"] = mods;
                        objPayload["persistentData"] = fullTree;
                    }
                    else if (obj is Component comp)
                    {
                        var inputParams = new List<object>();
                        foreach (var inp in comp.Parameters.Inputs)
                        {
                            var ap = inp as AbstractParameter;
                            if (ap != null)
                            {
                                CollectRefsForParam(ap);
                                var mods = SerializeParameterModifiers(ap);
                                var fullTree = ExtractFullTreeForDigest(ap.PersistentDataWeak);
                                var refs = CollectAllRhinoReferenceIds(ap.PersistentDataWeak, rootDoc.Identity, ap.InstanceId);
                                if (mods != null || fullTree != null || refs.Count > 0)
                                    isRelevantInput = true;
                                inputParams.Add(new
                                {
                                    portId = ap.InstanceId.ToString("D"),
                                    modifiers = mods,
                                    persistentData = fullTree,
                                    rhinoRefIds = refs,
                                });
                            }
                        }
                        objPayload["inputParams"] = inputParams;

                        if (obj is Cluster cluster && cluster.InnerDocument != null && activeClusterIds.Add(cluster.InnerDocument.Identity))
                        {
                            try
                            {
                                ScanDocument(cluster.InnerDocument, $"{scopePrefix}/cluster:{objIdStr}");
                            }
                            finally
                            {
                                activeClusterIds.Remove(cluster.InnerDocument.Identity);
                            }
                        }
                    }

                    var summaryJson = JsonSerializer.Serialize(objPayload, GraphRootsJson.Portable);
                    var digest = Gh2Json.ComputeSha256Hex(summaryJson);
                    globalCanonicalParts.Add($"{objIdStr}:{digest}");

                    if (isRelevantInput)
                    {
                        inputEntries.Add(new ExecutionInputEntry(
                            objIdStr,
                            objPayload.TryGetValue("kind", out var kObj) && kObj is string ks ? ks : obj.GetType().Name,
                            obj.Nomen.Name,
                            string.IsNullOrWhiteSpace(obj.UserName) ? null : obj.UserName,
                            digest,
                            summaryJson));
                    }
                }
            }

            ScanDocument(rootDoc, "root");

            rhinoRefs.Sort((a, b) =>
            {
                var cmp = StringComparer.Ordinal.Compare(a.ParamId, b.ParamId);
                return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.RhinoObjectGuid, b.RhinoObjectGuid);
            });
            inputEntries.Sort((a, b) => StringComparer.Ordinal.Compare(a.NodeId, b.NodeId));

            foreach (var rf in rhinoRefs)
            {
                globalCanonicalParts.Add($"ref:{rf.ParamId}:{rf.RhinoObjectGuid}:{(rf.ExistsInActiveDoc ? "1" : "0")}:{rf.GeometrySha256 ?? ""}");
            }

            var overallDigest = Gh2Json.ComputeSha256Hex(string.Join("\n", globalCanonicalParts));
            return (overallDigest, inputEntries, rhinoRefs);
        }

        private static object? ExtractFullTreeForDigest(ITree? tree)
        {
            if (tree == null || (tree.PathCount == 0 && tree.LeafCount == 0))
            {
                return null;
            }

            var twigs = new List<object>(tree.PathCount);
            for (var ti = 0; ti < tree.PathCount; ti++)
            {
                var twig = tree.Twigs[ti];
                var pathStr = tree.Paths[ti].ToString();
                var items = new List<object?>(twig.LeafCount);
                for (var ii = 0; ii < twig.LeafCount; ii++)
                {
                    var itemVal = twig.ItemAt(ii);
                    if (itemVal is GeometryBase gb)
                    {
                        items.Add(new { type = gb.GetType().FullName, sha256 = ComputeGeometrySha256(gb) });
                    }
                    else
                    {
                        items.Add(FormatDataItem(itemVal));
                    }
                }
                twigs.Add(new { path = pathStr, items });
            }

            return new
            {
                pathCount = tree.PathCount,
                itemCount = tree.ItemCount,
                nullCount = tree.NullCount,
                twigs,
            };
        }
    }
}
