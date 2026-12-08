using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.UI;
using Rhino;
using Rhino.PlugIns;

namespace Rook.Gh2
{
    public sealed record CatalogueEntryDto(
        string IoId,
        string Name,
        string Info,
        string Chapter,
        string Section,
        bool Obsolete,
        string PluginId,
        string PluginName,
        string TypeFullName);

    public sealed record TrackedDocumentSnapshot(
        string DocIdentity,
        long Epoch,
        int Modifications,
        string Hash,
        bool Modified,
        string? FilePath,
        string CustodyMode,
        bool RookCreatedUnsaved,
        string LastSolveState,
        int UndoDepth,
        int RedoDepth,
        string? FirstUndoName,
        string? FirstRedoName);

    public sealed record SolveSettlementResult(
        string SolveState,
        string? SolutionId,
        string? Phase,
        string? SupersededBySolutionId,
        bool ConcurrentEditDuringSolve,
        long PostEpoch,
        bool TimedOut,
        string? ErrorMessage);

    public sealed class TrackedDocRecord
    {
        public Guid Identity { get; }
        public long Epoch { get; set; } = 1;
        public int LastModifications { get; set; }
        public Guid LastHash { get; set; }
        public bool RookCreatedUnsaved { get; set; }
        public string LastKnownCustodyMode { get; set; } = "trusted_file";
        public string LastSolveState { get; set; } = "unsolved";
        public bool Subscribed { get; set; }
        public int RookMutationDepth { get; set; }
        public int RookSolveDepth { get; set; }
        public DateTimeOffset? LastExternalMutationUtc { get; set; }
        public Document? DocumentRef { get; set; }

        public TrackedDocRecord(Guid identity, Document doc)
        {
            Identity = identity;
            DocumentRef = doc;
            LastModifications = doc.Modifications;
            LastHash = doc.Hash;
        }
    }

    /// <summary>
    /// Owns GH2 runtime bootstrap, Rhino UI-thread marshaling, K1 catalogue caching,
    /// Step 1b.2-grounded document epoch tracking, and Step 1b.3 async solve correlation.
    /// </summary>
    public sealed class Gh2RuntimeService
    {
        private static readonly Guid Gh2PluginGuid = new("8307876d-a461-4daa-bb77-eb3715925513");

        private readonly object _sync = new();
        private readonly Dictionary<Guid, TrackedDocRecord> _docs = new();
        private readonly Gh2PolicyGuard _policyGuard;

        private bool _initialized;
        private string _k1State = "uninitialized";
        private string? _initError;
        private string _pluginSetHash = "";
        private IReadOnlyDictionary<Guid, LoadedPluginDescriptor> _loadedPlugins =
            new Dictionary<Guid, LoadedPluginDescriptor>();
        private IReadOnlyDictionary<Guid, CatalogueTypeMetadata> _typeMetaById =
            new Dictionary<Guid, CatalogueTypeMetadata>();
        private IReadOnlyList<CatalogueEntryDto> _catalogue = Array.Empty<CatalogueEntryDto>();
        private Type? _csharpComponentType;
        private string? _hostGenerationId;

        public Gh2RuntimeService(Gh2PolicyGuard policyGuard)
        {
            _policyGuard = policyGuard;
        }

        public string K1State
        {
            get { lock (_sync) return _k1State; }
        }

        public string? InitError
        {
            get { lock (_sync) return _initError; }
        }

        public string PluginSetHash
        {
            get { lock (_sync) return _pluginSetHash; }
        }

        public string GetHostGenerationId(string? suppliedFromNative = null)
        {
            if (!string.IsNullOrWhiteSpace(suppliedFromNative))
            {
                return suppliedFromNative;
            }

            lock (_sync)
            {
                _hostGenerationId ??= $"rhino-{RhinoApp.ExeVersion}-{Environment.ProcessId}";
                return _hostGenerationId;
            }
        }

        public T RunOnUiThread<T>(Func<T> action)
        {
            if (RhinoApp.InvokeRequired)
            {
                T? result = default;
                Exception? captured = null;
                using var done = new ManualResetEventSlim(false);
                RhinoApp.InvokeOnUiThread(new Action(() =>
                {
                    try
                    {
                        result = action();
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        done.Set();
                    }
                }));

                if (!done.Wait(TimeSpan.FromSeconds(30)))
                {
                    throw new TimeoutException("Timed out waiting for Rhino UI thread.");
                }

                if (captured != null)
                {
                    throw new AggregateException(captured.Message, captured);
                }

                return result!;
            }

            return action();
        }

        public void RunOnUiThread(Action action)
        {
            RunOnUiThread(() =>
            {
                action();
                return true;
            });
        }

        public (bool Ok, string? ErrorMessage) EnsureInitialized()
        {
            lock (_sync)
            {
                if (_initialized && _k1State == "ready")
                {
                    return (true, null);
                }
            }

            try
            {
                return RunOnUiThread(() =>
                {
                    lock (_sync)
                    {
                        if (_initialized && _k1State == "ready")
                        {
                            return (true, (string?)null);
                        }

                        var loaded = PlugIn.LoadPlugIn(Gh2PluginGuid);
                        if (!loaded)
                        {
                            _k1State = "failed";
                            _initError = $"PlugIn.LoadPlugIn({Gh2PluginGuid}) returned false.";
                            return (false, _initError);
                        }

                        PluginServer.LoadAllScopedPlugins();

                        var pluginsDict = new Dictionary<Guid, LoadedPluginDescriptor>();
                        var hashBuilder = new StringBuilder();
                        foreach (var plugin in PluginServer.State.LoadedPlugins.OrderBy(p => p.Id))
                        {
                            var name = plugin.Name ?? plugin.Id.ToString("D");
                            var ver = plugin.Version?.ToString() ?? "0.0.0.0";
                            var loc = plugin.Location ?? "";
                            var isMcNeel =
                                loc.IndexOf("Grasshopper2", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                (plugin.Copyright?.IndexOf("McNeel", StringComparison.OrdinalIgnoreCase) ?? -1) >= 0;

                            pluginsDict[plugin.Id] = new LoadedPluginDescriptor(plugin.Id, name, ver, isMcNeel);
                            hashBuilder.Append(plugin.Id.ToString("D")).Append(':').Append(ver).Append('|');
                        }

                        var entries = new List<CatalogueEntryDto>();
                        var metaDict = new Dictionary<Guid, CatalogueTypeMetadata>();
                        foreach (var proxy in ObjectProxies.Proxies.OrderBy(p => p.Nomen.Chapter).ThenBy(p => p.Nomen.Section).ThenBy(p => p.Nomen.Name).ThenBy(p => p.Id))
                        {
                            var name = proxy.Nomen.Name ?? proxy.Type?.Name ?? proxy.Id.ToString("D");
                            var info = proxy.Nomen.Info ?? "";
                            var chapter = proxy.Nomen.Chapter ?? "";
                            var section = proxy.Nomen.Section ?? "";
                            var pluginId = proxy.Plugin?.Id.ToString("D") ?? "";
                            var pluginName = proxy.Plugin?.Name ?? "";
                            var typeFull = proxy.Type?.FullName ?? "";

                            entries.Add(new CatalogueEntryDto(
                                proxy.Id.ToString("D"),
                                name,
                                info,
                                chapter,
                                section,
                                proxy.Obsolete,
                                pluginId,
                                pluginName,
                                typeFull));

                            var isScript = typeFull.Contains("ScriptComponents.", StringComparison.OrdinalIgnoreCase);
                            var isAi = typeFull.Contains("AiComponent", StringComparison.OrdinalIgnoreCase) ||
                                       name.Equals("AI", StringComparison.OrdinalIgnoreCase);
                            var isMcNeelType = proxy.Plugin == null ||
                                (pluginsDict.TryGetValue(proxy.Plugin.Id, out var pDesc) && pDesc.IsMcNeel);
                            metaDict[proxy.Id] = new CatalogueTypeMetadata(name, pluginName, isAi, isScript, isMcNeelType);
                        }

                        _csharpComponentType = ResolveCSharpComponentType();
                        _loadedPlugins = pluginsDict;
                        _typeMetaById = metaDict;
                        _catalogue = entries;
                        _pluginSetHash = Gh2Json.ComputeSha256Hex($"{RhinoApp.ExeVersion}:{RhinoApp.ExeServiceRelease}:{hashBuilder}");
                        _k1State = "ready";
                        _initError = null;
                        _initialized = true;
                        return (true, (string?)null);
                    }
                });
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _k1State = "failed";
                    _initError = ex.Message;
                }
                return (false, ex.Message);
            }
        }

        private static Type? ResolveCSharpComponentType()
        {
            foreach (var plugin in PluginServer.State.LoadedPlugins)
            {
                var t = plugin.Assembly?.GetType("ScriptComponents.Components.CSharpComponent", throwOnError: false);
                if (t != null)
                {
                    return t;
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType("ScriptComponents.Components.CSharpComponent", throwOnError: false);
                if (t != null)
                {
                    return t;
                }
            }

            return null;
        }

        public Type? CSharpComponentType
        {
            get { lock (_sync) return _csharpComponentType; }
        }

        public IReadOnlyDictionary<Guid, LoadedPluginDescriptor> GetLoadedPluginsSnapshot()
        {
            lock (_sync) return _loadedPlugins;
        }

        public CatalogueTypeMetadata? ResolveCatalogueMetadata(Guid typeId)
        {
            lock (_sync)
            {
                return _typeMetaById.TryGetValue(typeId, out var meta) ? meta : null;
            }
        }

        public bool IsKnownCatalogId(Guid typeId)
        {
            lock (_sync)
            {
                if (!_initialized)
                {
                    return true;
                }
                return _typeMetaById.ContainsKey(typeId) || ObjectProxies.IsKnownId(typeId);
            }
        }

        public IReadOnlyList<CatalogueEntryDto> GetCatalogueEntries()
        {
            lock (_sync) return _catalogue;
        }

        public Document? ResolveDocumentOnUiThread(string? docIdentityStr, out string? errorCode, out string? message)
        {
            errorCode = null;
            message = null;
            var docs = Document.AllDocuments.ToList();
            if (docs.Count == 0)
            {
                errorCode = "no_open_gh2_document";
                message = "No Grasshopper 2 document is currently open.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(docIdentityStr))
            {
                if (docs.Count == 1)
                {
                    var sole = docs[0];
                    EnsureTrackedOnUiThread(sole);
                    return sole;
                }

                errorCode = "doc_identity_required";
                message = $"Multiple GH2 documents ({docs.Count}) are open; specify 'doc_identity'.";
                return null;
            }

            if (!Guid.TryParse(docIdentityStr, out var requestedId))
            {
                errorCode = "invalid_doc_identity";
                message = $"Invalid doc_identity GUID '{docIdentityStr}'.";
                return null;
            }

            var found = docs.FirstOrDefault(d => d.Identity == requestedId);
            if (found == null)
            {
                errorCode = "document_not_found";
                message = $"No open GH2 document matches doc_identity '{requestedId:D}'.";
                return null;
            }

            EnsureTrackedOnUiThread(found);
            return found;
        }

        public TrackedDocRecord EnsureTrackedOnUiThread(Document doc, bool rookCreatedUnsaved = false)
        {
            lock (_sync)
            {
                if (!_docs.TryGetValue(doc.Identity, out var rec))
                {
                    rec = new TrackedDocRecord(doc.Identity, doc)
                    {
                        RookCreatedUnsaved = rookCreatedUnsaved,
                        LastKnownCustodyMode = ComputeCustodyMode(doc, rookCreatedUnsaved),
                    };
                    SubscribeDocumentEvents(doc, rec);
                    _docs[doc.Identity] = rec;
                }
                else
                {
                    rec.DocumentRef = doc;
                    if (rookCreatedUnsaved && !doc.File.HasPath)
                    {
                        rec.RookCreatedUnsaved = true;
                    }
                    SyncDeltaOnUiThreadLocked(doc, rec);
                }

                // Prune closed docs from tracker
                var openIds = new HashSet<Guid>(Document.AllDocuments.Select(d => d.Identity));
                foreach (var staleId in _docs.Keys.Where(id => !openIds.Contains(id)).ToList())
                {
                    _docs.Remove(staleId);
                }

                return rec;
            }
        }

        private string ComputeCustodyMode(Document doc, bool rookCreatedUnsaved)
        {
            if (doc.File.HasPath && !string.IsNullOrWhiteSpace(doc.File.Path))
            {
                var check = _policyGuard.CheckPathAgainstPolicy(doc.File.Path, forWrite: false);
                return check.Allowed ? "trusted_file" : "untrusted";
            }

            return rookCreatedUnsaved ? "rook_unsaved" : "untrusted";
        }

        private void SyncDeltaOnUiThreadLocked(Document doc, TrackedDocRecord rec)
        {
            if (doc.Modifications != rec.LastModifications || doc.Hash != rec.LastHash)
            {
                rec.LastModifications = doc.Modifications;
                rec.LastHash = doc.Hash;
                if (rec.RookMutationDepth == 0)
                {
                    rec.Epoch++;
                    rec.LastExternalMutationUtc = DateTimeOffset.UtcNow;
                }
            }

            rec.LastKnownCustodyMode = ComputeCustodyMode(doc, rec.RookCreatedUnsaved);
        }

        private void SubscribeDocumentEvents(Document doc, TrackedDocRecord rec)
        {
            if (rec.Subscribed)
            {
                return;
            }

            void MarkEvent(string eventName)
            {
                lock (_sync)
                {
                    var ignoreAsInternal = eventName == "SolutionStarted"
                        ? (rec.RookMutationDepth > 0 || rec.RookSolveDepth > 0)
                        : (rec.RookMutationDepth > 0);
                    if (!ignoreAsInternal)
                    {
                        rec.Epoch++;
                        rec.LastExternalMutationUtc = DateTimeOffset.UtcNow;
                    }
                    rec.LastModifications = doc.Modifications;
                    rec.LastHash = doc.Hash;
                }
            }

            doc.ModifiedChanged += (_, _) => MarkEvent("ModifiedChanged");
            doc.StateChanged += (_, _) => MarkEvent("StateChanged");
            doc.ParentChanged += (_, _) => MarkEvent("ParentChanged");
            doc.Objects.ObjectAdded += (_, _) => MarkEvent("ObjectAdded");
            doc.Objects.ObjectRemoved += (_, _) => MarkEvent("ObjectRemoved");
            doc.Objects.ObjectNameChanged += (_, _) => MarkEvent("ObjectNameChanged");
            doc.Objects.ObjectExpired += (_, _) => MarkEvent("ObjectExpired");
            doc.Objects.ObjectEnabledChanged += (_, _) => MarkEvent("ObjectEnabledChanged");
            doc.Objects.ObjectLayoutChanged += (_, _) => MarkEvent("ObjectLayoutChanged");
            doc.Objects.ObjectInstanceIdChanged += (_, _) => MarkEvent("ObjectInstanceIdChanged");
            doc.Undo.NodeAdded += (_, _) => MarkEvent("NodeAdded");
            doc.Undo.NodeMerged += (_, _) => MarkEvent("NodeMerged");
            doc.Undo.NodeRemoved += (_, _) => MarkEvent("NodeRemoved");
            doc.Undo.Undone += (_, _) => MarkEvent("Undone");
            doc.Undo.Redone += (_, _) => MarkEvent("Redone");
            doc.Solution.SolutionStarted += (_, _) => MarkEvent("SolutionStarted");

            rec.Subscribed = true;
        }

        public void EnterRookMutationScope(Document doc)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                rec.RookMutationDepth++;
            }
        }

        public long ExitRookMutationScope(Document doc, bool mutated)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                if (rec.RookMutationDepth > 0)
                {
                    rec.RookMutationDepth--;
                }

                if (mutated)
                {
                    rec.Epoch++;
                }

                rec.LastModifications = doc.Modifications;
                rec.LastHash = doc.Hash;
                rec.LastKnownCustodyMode = ComputeCustodyMode(doc, rec.RookCreatedUnsaved);
                return rec.Epoch;
            }
        }

        public void EnterRookSolveScope(Document doc)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                rec.RookSolveDepth++;
            }
        }

        public void ExitRookSolveScope(Document doc)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                if (rec.RookSolveDepth > 0)
                {
                    rec.RookSolveDepth--;
                }
                rec.LastModifications = doc.Modifications;
                rec.LastHash = doc.Hash;
            }
        }

        public static string? FormatUndoRecordName(Grasshopper2.Undo.Record? record)
        {
            if (record == null)
            {
                return null;
            }
            if (!string.IsNullOrWhiteSpace(record.UserName))
            {
                return record.UserName;
            }
            var vn = record.Name.ToString();
            return string.IsNullOrWhiteSpace(vn) ? null : vn;
        }

        public long GetCurrentEpoch(Document doc)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                return rec.Epoch;
            }
        }

        public void UpdateLastSolveState(Guid docId, string solveState)
        {
            lock (_sync)
            {
                if (_docs.TryGetValue(docId, out var rec))
                {
                    rec.LastSolveState = solveState;
                }
            }
        }

        public void UntrackDocument(Guid docId)
        {
            lock (_sync)
            {
                _docs.Remove(docId);
            }
        }

        public IReadOnlyList<TrackedDocumentSnapshot> SnapshotOpenDocumentsOnUiThread()
        {
            var result = new List<TrackedDocumentSnapshot>();
            foreach (var doc in Document.AllDocuments.ToList())
            {
                var rec = EnsureTrackedOnUiThread(doc);
                var undoDepth = doc.Undo.CentralUndoSequence.Count();
                var redoDepth = doc.Undo.CentralRedoSequence.Count();
                result.Add(new TrackedDocumentSnapshot(
                    doc.Identity.ToString("D"),
                    rec.Epoch,
                    doc.Modifications,
                    doc.Hash.ToString("D"),
                    doc.Modified,
                    doc.File.HasPath ? doc.File.Path : null,
                    rec.LastKnownCustodyMode,
                    rec.RookCreatedUnsaved,
                    rec.LastSolveState,
                    undoDepth,
                    redoDepth,
                    FormatUndoRecordName(doc.Undo.FirstUndo?.Record),
                    FormatUndoRecordName(doc.Undo.FirstRedo?.Record)));
            }
            return result;
        }

        public SolveSettlementResult ExecuteSolveAndWait(
            Document doc,
            Gh2OperationRecord opRecord,
            bool editCommitted,
            int timeoutMs,
            Action<SolveSettlementResult>? onLateCompletion = null)
        {
            long preEpoch = 0;
            bool callingStart = false;
            bool aboutToStartFired = false;
            bool startedFired = false;
            bool completedFired = false;
            bool cancelledFired = false;
            bool faultedFired = false;
            bool stoppedFired = false;
            SolutionId? matchedId = null;
            SolutionId? laterStartedId = null;
            string? faultMsg = null;
            int solveScopeReleased = 0;

            EventHandler<SolutionIdEventArgs> onAboutToStart = (_, args) =>
            {
                if (callingStart && matchedId == null)
                {
                    matchedId = args.Id;
                    aboutToStartFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onStarted = (_, args) =>
            {
                if (!callingStart && matchedId == null)
                {
                    return;
                }
                matchedId ??= args.SolutionId;
                if (args.SolutionId == matchedId.Value)
                {
                    startedFired = true;
                }
                else if (!callingStart)
                {
                    laterStartedId = args.SolutionId;
                }
            };
            EventHandler<SolutionEventArgs> onCompleted = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    completedFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onCancelled = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    cancelledFired = true;
                }
            };
            EventHandler<SolutionEventArgs> onStopped = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    stoppedFired = true;
                }
            };
            EventHandler<SolutionExceptionEventArgs> onFaulted = (_, args) =>
            {
                if (matchedId.HasValue && args.SolutionId == matchedId.Value)
                {
                    faultedFired = true;
                    faultMsg = args.Exception?.Message;
                }
            };

            Task<Solution> solveTask = null!;
            bool solutionsEnabled = false;

            RunOnUiThread(() =>
            {
                preEpoch = GetCurrentEpoch(doc);
                solutionsEnabled = SolutionServer.EnableSolutions;
                EnterRookSolveScope(doc);
                doc.Solution.SolutionAboutToStart += onAboutToStart;
                doc.Solution.SolutionStarted += onStarted;
                doc.Solution.SolutionCompleted += onCompleted;
                doc.Solution.SolutionCancelled += onCancelled;
                doc.Solution.SolutionStopped += onStopped;
                doc.Solution.SolutionFaulted += onFaulted;

                callingStart = true;
                try
                {
                    solveTask = doc.Solution.Start(opRecord.Cts, SolutionMode.Headless);
                }
                finally
                {
                    callingStart = false;
                }
            });

            void DetachHandlersOnUiThread()
            {
                try
                {
                    RunOnUiThread(() =>
                    {
                        doc.Solution.SolutionAboutToStart -= onAboutToStart;
                        doc.Solution.SolutionStarted -= onStarted;
                        doc.Solution.SolutionCompleted -= onCompleted;
                        doc.Solution.SolutionCancelled -= onCancelled;
                        doc.Solution.SolutionStopped -= onStopped;
                        doc.Solution.SolutionFaulted -= onFaulted;
                        if (Interlocked.Exchange(ref solveScopeReleased, 1) == 0)
                        {
                            ExitRookSolveScope(doc);
                        }
                    });
                }
                catch
                {
                    if (Interlocked.Exchange(ref solveScopeReleased, 1) == 0)
                    {
                        ExitRookSolveScope(doc);
                    }
                }
            }

            try
            {
                solveTask!.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                _ = solveTask!.ContinueWith(completedTask =>
                {
                    DetachHandlersOnUiThread();
                    string lateState = "cancelled";
                    string? lateSolId = matchedId?.ToString();
                    string? latePhase = null;
                    string? lateErr = null;
                    try
                    {
                        if (completedTask.IsFaulted)
                        {
                            lateState = "task_faulted";
                            lateErr = completedTask.Exception?.GetBaseException().Message;
                        }
                        else if (completedTask.IsCompletedSuccessfully)
                        {
                            var sol = completedTask.Result;
                            lateSolId = sol.Id.ToString();
                            latePhase = sol.Phase.ToString();
                            lateState = sol.Phase switch
                            {
                                SolutionPhase.Completed => "settled",
                                SolutionPhase.Cancelled => "cancelled",
                                SolutionPhase.Faulted => "faulted",
                                _ => "indeterminate",
                            };
                        }
                    }
                    catch (Exception ex)
                    {
                        lateState = "task_faulted";
                        lateErr = ex.Message;
                    }

                    long latePostEpoch = preEpoch;
                    try
                    {
                        latePostEpoch = RunOnUiThread(() => GetCurrentEpoch(doc));
                    }
                    catch
                    {
                    }
                    UpdateLastSolveState(doc.Identity, lateState);
                    onLateCompletion?.Invoke(new SolveSettlementResult(
                        lateState, lateSolId, latePhase, laterStartedId?.ToString(),
                        latePostEpoch != preEpoch, latePostEpoch, TimedOut: false, lateErr));
                }, TaskScheduler.Default);

                return new SolveSettlementResult(
                    SolveState: "timed_out_cancelling",
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: laterStartedId?.ToString(),
                    ConcurrentEditDuringSolve: false,
                    PostEpoch: preEpoch,
                    TimedOut: true,
                    ErrorMessage: $"Solve timed out after {timeoutMs} ms.");
            }
            catch (TaskCanceledException)
            {
                var postEpochDisabled = RunOnUiThread(() => GetCurrentEpoch(doc));
                DetachHandlersOnUiThread();
                UpdateLastSolveState(doc.Identity, "disabled");
                return new SolveSettlementResult(
                    SolveState: "disabled",
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: postEpochDisabled != preEpoch,
                    PostEpoch: postEpochDisabled,
                    TimedOut: false,
                    ErrorMessage: null);
            }
            catch (Exception ex)
            {
                DetachHandlersOnUiThread();
                var postEpochFault = RunOnUiThread(() => GetCurrentEpoch(doc));
                UpdateLastSolveState(doc.Identity, "task_faulted");
                return new SolveSettlementResult(
                    SolveState: "task_faulted",
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: postEpochFault != preEpoch,
                    PostEpoch: postEpochFault,
                    TimedOut: false,
                    ErrorMessage: ex.Message);
            }

            string solveState;
            string? resultSolId = null;
            string? resultPhase = null;

            if (solveTask.IsCanceled)
            {
                solveState = "disabled";
            }
            else if (solveTask.IsFaulted)
            {
                solveState = "task_faulted";
                faultMsg ??= solveTask.Exception?.GetBaseException().Message;
            }
            else if (solveTask.IsCompletedSuccessfully)
            {
                var sol = solveTask.Result;
                resultSolId = sol.Id.ToString();
                resultPhase = sol.Phase.ToString();

                if (sol.Phase == SolutionPhase.Completed)
                {
                    if (startedFired && completedFired)
                    {
                        solveState = "settled";
                    }
                    else if (aboutToStartFired && !startedFired)
                    {
                        solveState = "no_op";
                    }
                    else
                    {
                        solveState = "settled";
                    }
                }
                else if (sol.Phase == SolutionPhase.Cancelled || cancelledFired || stoppedFired)
                {
                    solveState = laterStartedId.HasValue ? "superseded" : "cancelled";
                }
                else if (sol.Phase == SolutionPhase.Faulted || faultedFired)
                {
                    solveState = "faulted";
                }
                else
                {
                    solveState = "indeterminate";
                }
            }
            else
            {
                solveState = "indeterminate";
            }

            DetachHandlersOnUiThread();
            var postEpoch = RunOnUiThread(() => GetCurrentEpoch(doc));
            UpdateLastSolveState(doc.Identity, solveState);

            return new SolveSettlementResult(
                SolveState: solveState,
                SolutionId: resultSolId ?? matchedId?.ToString(),
                Phase: resultPhase,
                SupersededBySolutionId: laterStartedId?.ToString(),
                ConcurrentEditDuringSolve: postEpoch != preEpoch,
                PostEpoch: postEpoch,
                TimedOut: false,
                ErrorMessage: faultMsg);
        }
    }
}
