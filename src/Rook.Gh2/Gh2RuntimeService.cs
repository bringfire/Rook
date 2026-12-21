using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper2.Data.Meta;
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.UI;
using Grasshopper2.Undo.Actions;
using Rhino;
using Rhino.PlugIns;

namespace Rook.Gh2
{
    /// Owns GH2 runtime bootstrap, Rhino UI-thread marshaling, K1 catalogue caching,
    /// Step 1b.2-grounded document epoch tracking, and Step 1b.3 async solve correlation.
    /// </summary>
    public sealed partial class Gh2RuntimeService
    {
        private static readonly Guid Gh2PluginGuid = new("8307876d-a461-4daa-bb77-eb3715925513");
        private static readonly MethodInfo? ExpireDelayedObjectsMethod =
            typeof(SolutionServer).GetMethod("ExpireDelayedObjects", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static readonly FieldInfo? RecordActionsField =
            typeof(Grasshopper2.Undo.Record).GetField("_actions", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo? NodeIdProperty =
            typeof(Grasshopper2.Undo.Node).GetProperty("Id", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        private static readonly List<Guid> EmptyGuidList = new();
        private sealed class InnerTrackedDocRecord
        {
            public InnerTrackedDocRecord(Guid innerDocIdentity, Guid rootDocIdentity, Document docRef)
            {
                InnerDocIdentity = innerDocIdentity;
                RootDocIdentity = rootDocIdentity;
                DocRef = new WeakReference<Document>(docRef);
                LastModifications = docRef.Modifications;
                LastHash = docRef.Hash;
            }

            public Guid InnerDocIdentity { get; }
            public Guid RootDocIdentity { get; set; }
            public WeakReference<Document> DocRef { get; set; }
            public long Epoch { get; set; } = 1;
            public long SolveGeneration { get; set; }
            public int LastModifications { get; set; }
            public Guid LastHash { get; set; }
            public bool Subscribed { get; set; }
            public Func<bool>? UnsubscribeEvents { get; set; }
        }

        private readonly object _sync = new();
        private readonly Dictionary<Guid, TrackedDocRecord> _docs = new();
        private readonly Dictionary<Guid, InnerTrackedDocRecord> _innerDocs = new();
        private readonly Gh2PolicyGuard _policyGuard;
        private PersistedUndoOrderStore? _persistedOrderStore;
        private string? _lastLoggedPersistError;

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
        private Type? _python3ComponentType;
        private Type? _baseScriptComponentType;
        private Type? _scriptVariableParameterType;
        private Type? _scriptParamType;
        private string? _hostGenerationId;
        private readonly object _quiescenceSync = new();
        private int _activeUiDelegates;
        private int _activeContinuations;
        private readonly ManualResetEventSlim _quiescentEvent = new(true);
        private readonly GlobalMutationScopeGate _mutationGate = new();
        private readonly PendingUnsubscribeCoordinator _pendingUnsub = new();
        private bool _rhinoReplaceSubscribed;

        public Action<Document, IReadOnlyList<Grasshopper2.Undo.Record>, IReadOnlyList<Guid>?, bool, IReadOnlyDictionary<Guid, int>>? OnExternalUndoRepair { get; set; }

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

        public string GetHostGenerationId(string? authoritativeFromNative = null)
        {
            if (!string.IsNullOrWhiteSpace(authoritativeFromNative))
            {
                lock (_sync)
                {
                    _hostGenerationId = authoritativeFromNative;
                }
                return authoritativeFromNative;
            }

            lock (_sync)
            {
                _hostGenerationId ??= $"rhino-{RhinoApp.ExeVersion}-{Environment.ProcessId}";
                return _hostGenerationId;
            }
        }

        public uint GetActiveRhinoDocSerialOnUiThread()
            => RhinoDoc.ActiveDoc?.RuntimeSerialNumber ?? 0;

        public bool WaitForActiveContinuations(int timeoutMs)
        {
            var clamped = Math.Max(0, timeoutMs);
            if (!_quiescentEvent.Wait(clamped))
            {
                return false;
            }

            if (_pendingUnsub.PendingCount > 0)
            {
                var drainBudget = Math.Clamp(clamped, 50, 1500);
                var drained = _pendingUnsub.TryDrain(
                    (fn, ms) => RunOnUiThreadTracked(fn, onLateComplete: null, timeoutMs: ms),
                    cb => RhinoApp.InvokeOnUiThread(cb),
                    () => EnterQuiescenceWork(isUi: true),
                    () => ExitQuiescenceWork(isUi: true),
                    drainBudget);
                if (!drained)
                {
                    return false;
                }
            }

            if (_persistedOrderStore is { PendingDirtyCount: > 0 } orderStore)
            {
                var flushBudget = Math.Clamp(clamped, 50, 1500);
                if (!orderStore.TryFlushPending(flushBudget))
                {
                    LogPersistFailureOnce(orderStore.LastPersistError);
                    if (orderStore.ShouldBlockQuiescenceOnPendingFlush())
                    {
                        return false;
                    }
                }
            }

            return _quiescentEvent.Wait(0) &&
                   _pendingUnsub.PendingCount == 0 &&
                   (_persistedOrderStore == null || !_persistedOrderStore.ShouldBlockQuiescenceOnPendingFlush());
        }

        private void LogPersistFailureOnce(string? error)
        {
            if (string.IsNullOrWhiteSpace(error))
            {
                return;
            }
            lock (_sync)
            {
                if (string.Equals(_lastLoggedPersistError, error, StringComparison.Ordinal))
                {
                    return;
                }
                _lastLoggedPersistError = error;
            }
            try
            {
                RhinoApp.WriteLine($"Rook.Gh2 undo-order cache persistence warning: {error}");
            }
            catch
            {
            }
        }

        private void EnterQuiescenceWork(bool isUi)
        {
            lock (_quiescenceSync)
            {
                if (isUi) _activeUiDelegates++;
                else _activeContinuations++;
                _quiescentEvent.Reset();
            }
        }

        private void ExitQuiescenceWork(bool isUi)
        {
            lock (_quiescenceSync)
            {
                if (isUi)
                {
                    if (_activeUiDelegates > 0) _activeUiDelegates--;
                }
                else
                {
                    if (_activeContinuations > 0) _activeContinuations--;
                }

                if (_activeUiDelegates == 0 && _activeContinuations == 0)
                {
                    _quiescentEvent.Set();
                }
            }
        }

        private sealed class UiDispatchState<T>
        {
            public const int Pending = 0;
            public const int Running = 1;
            public const int Completed = 2;
            public const int Cancelled = 3;

            public readonly ManualResetEventSlim Done = new(false);
            public int State = Pending;
            public int Refs = 2;
            public int LateCallbackClaimed;
            public int LateCallbackInvoked;
            public Action<T?, Exception?>? OnLateComplete;
            public T? Result;
            public Exception? Error;

            public void ReleaseRef()
            {
                if (Interlocked.Decrement(ref Refs) == 0)
                {
                    Done.Dispose();
                }
            }
        }

        public T RunOnUiThread<T>(Func<T> action)
            => RunOnUiThreadTracked(action, onLateComplete: null);

        public T RunOnUiThreadTracked<T>(
            Func<T> action,
            Action<T?, Exception?>? onLateComplete = null,
            int timeoutMs = 30_000)
        {
            if (RhinoApp.InvokeRequired)
            {
                var st = new UiDispatchState<T>();
                RhinoApp.InvokeOnUiThread(new Action(() =>
                {
                    var entered = false;
                    try
                    {
                        if (Interlocked.CompareExchange(ref st.State, UiDispatchState<T>.Running, UiDispatchState<T>.Pending) != UiDispatchState<T>.Pending)
                        {
                            return;
                        }

                        EnterQuiescenceWork(isUi: true);
                        entered = true;
                        try
                        {
                            st.Result = action();
                        }
                        catch (Exception ex)
                        {
                            st.Error = ex;
                        }
                        finally
                        {
                            Volatile.Write(ref st.State, UiDispatchState<T>.Completed);
                            st.Done.Set();
                            if (Volatile.Read(ref st.LateCallbackClaimed) == 1 &&
                                Interlocked.CompareExchange(ref st.LateCallbackInvoked, 1, 0) == 0)
                            {
                                try
                                {
                                    st.OnLateComplete?.Invoke(st.Result, st.Error);
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                    finally
                    {
                        if (entered)
                        {
                            ExitQuiescenceWork(isUi: true);
                        }
                        st.ReleaseRef();
                    }
                }));

                if (!st.Done.Wait(TimeSpan.FromMilliseconds(Math.Max(1, timeoutMs))))
                {
                    var prev = Interlocked.CompareExchange(ref st.State, UiDispatchState<T>.Cancelled, UiDispatchState<T>.Pending);
                    if (prev == UiDispatchState<T>.Pending)
                    {
                        st.ReleaseRef();
                        throw new TimeoutException("Timed out waiting for Rhino UI thread (cancelled before execution).");
                    }

                    st.OnLateComplete = onLateComplete;
                    Interlocked.Exchange(ref st.LateCallbackClaimed, 1);
                    if (Volatile.Read(ref st.State) == UiDispatchState<T>.Completed &&
                        Interlocked.CompareExchange(ref st.LateCallbackInvoked, 1, 0) == 0)
                    {
                        try
                        {
                            st.OnLateComplete?.Invoke(st.Result, st.Error);
                        }
                        catch
                        {
                        }
                    }

                    st.ReleaseRef();
                    throw new UiDispatchInProgressException("Timed out waiting for Rhino UI thread while delegate was already executing.");
                }

                var err = st.Error;
                var val = st.Result;
                st.ReleaseRef();

                if (err != null)
                {
                    throw new AggregateException(err.Message, err);
                }

                return val!;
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
                        var gh2Dir = Path.GetDirectoryName(typeof(Document).Assembly.Location);
                        foreach (var plugin in PluginServer.State.LoadedPlugins.OrderBy(p => p.Id))
                        {
                            var name = plugin.Name ?? plugin.Id.ToString("D");
                            var ver = plugin.Version?.ToString() ?? "0.0.0.0";
                            var pDir = !string.IsNullOrWhiteSpace(plugin.Location) ? Path.GetDirectoryName(plugin.Location) : null;
                            var isCore = (!string.IsNullOrWhiteSpace(gh2Dir) && !string.IsNullOrWhiteSpace(pDir))
                                ? string.Equals(
                                    Path.GetFullPath(pDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                    Path.GetFullPath(gh2Dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                                    StringComparison.OrdinalIgnoreCase)
                                : plugin.Id.ToString("D").StartsWith("00000000-", StringComparison.OrdinalIgnoreCase);

                            pluginsDict[plugin.Id] = new LoadedPluginDescriptor(plugin.Id, name, ver, isCore);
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
                            var pluginVersion = proxy.Plugin?.Version?.ToString() ?? "";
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
                                pluginVersion,
                                typeFull));

                            var isScript = typeFull.Contains("ScriptComponents.", StringComparison.OrdinalIgnoreCase);
                            var isAi = typeFull.Contains("AiComponent", StringComparison.OrdinalIgnoreCase) ||
                                       name.Equals("AI", StringComparison.OrdinalIgnoreCase);
                            var isMcNeelType = proxy.Plugin == null ||
                                (pluginsDict.TryGetValue(proxy.Plugin.Id, out var pDesc) && pDesc.IsMcNeel);
                            metaDict[proxy.Id] = new CatalogueTypeMetadata(name, pluginName, isAi, isScript, isMcNeelType);
                        }

                        _csharpComponentType = ResolveRuntimeType("ScriptComponents.Components.CSharpComponent");
                        _python3ComponentType = ResolveRuntimeType("ScriptComponents.Components.Python3Component");
                        _baseScriptComponentType = ResolveRuntimeType("ScriptComponents.Components.BaseScriptComponent");
                        _scriptVariableParameterType = ResolveRuntimeType("ScriptComponents.Parameters.ScriptVariableParameter");
                        _scriptParamType = ResolveRuntimeType("RhinoCodePlatform.Rhino3D.Languages.GH2.Params.ScriptParam");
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

        private static Type? ResolveRuntimeType(string fullTypeName)
        {
            foreach (var plugin in PluginServer.State.LoadedPlugins)
            {
                var t = plugin.Assembly?.GetType(fullTypeName, throwOnError: false);
                if (t != null)
                {
                    return t;
                }
            }

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var t = asm.GetType(fullTypeName, throwOnError: false);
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

        public Type? Python3ComponentType
        {
            get { lock (_sync) return _python3ComponentType; }
        }

        public Type? BaseScriptComponentType
        {
            get { lock (_sync) return _baseScriptComponentType; }
        }

        public Type? ScriptVariableParameterType
        {
            get { lock (_sync) return _scriptVariableParameterType; }
        }

        public Type? ScriptParamType
        {
            get { lock (_sync) return _scriptParamType; }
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

        private static bool TryResolveIoType(Guid typeId)
        {
            try
            {
                return GrasshopperIO.IO.ResolveType(typeId) != null;
            }
            catch
            {
                return false;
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
                return _typeMetaById.ContainsKey(typeId) ||
                       ObjectProxies.IsKnownId(typeId) ||
                       TryResolveIoType(typeId);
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
            EnsureRhinoReferenceWatcherSubscribed();
            var newlyTracked = false;
            List<Guid>? prunedIds = null;
            TrackedDocRecord rec;
            lock (_sync)
            {
                if (!_docs.TryGetValue(doc.Identity, out var existing))
                {
                    rec = new TrackedDocRecord(doc.Identity, doc)
                    {
                        RookCreatedUnsaved = rookCreatedUnsaved,
                        LastKnownCustodyMode = ComputeCustodyMode(doc, rookCreatedUnsaved),
                    };
                    RefreshCanvasIndicesLocked(doc, rec);
                    rec.LastUndoCursor = doc.Undo.FirstUndo;
                    SubscribeDocumentEvents(doc, rec);
                    _docs[doc.Identity] = rec;
                    newlyTracked = true;
                }
                else
                {
                    rec = existing;
                    rec.DocumentRef = doc;
                    if (rookCreatedUnsaved && !doc.File.HasPath)
                    {
                        rec.RookCreatedUnsaved = true;
                    }
                    SyncDeltaOnUiThreadLocked(doc, rec);
                    if (!rec.RepairingReplaceOrder)
                    {
                        RefreshCanvasIndicesLocked(doc, rec);
                        rec.LastUndoCursor = doc.Undo.FirstUndo;
                    }
                }

                // Prune closed docs from tracker and detach event listeners
                var openIds = new HashSet<Guid>(Document.AllDocuments.Select(d => d.Identity));
                foreach (var staleId in _docs.Keys.Where(id => !openIds.Contains(id)).ToList())
                {
                    if (_docs.Remove(staleId, out var staleRec) && staleRec.UnsubscribeEvents != null)
                    {
                        var fullyDetached = false;
                        try
                        {
                            fullyDetached = staleRec.UnsubscribeEvents();
                        }
                        catch
                        {
                        }
                        if (!fullyDetached)
                        {
                            _pendingUnsub.EnqueueRange(new[] { staleRec.UnsubscribeEvents });
                        }
                    }

                    PruneInnerDocsForRootLocked(staleId);
                    prunedIds ??= new List<Guid>();
                    prunedIds.Add(staleId);
                }

                // Prune any dead weak-referenced inner cluster documents
                PruneDeadInnerDocsLocked();
            }

            if (prunedIds != null)
            {
                foreach (var staleId in prunedIds)
                {
                    Gh2PreservedNullBindingStore.ClearDocument(staleId);
                    Gh2BoundRhinoGuidIndex.RemoveDocument(staleId);
                }
            }

            if (newlyTracked && !rookCreatedUnsaved)
            {
                Gh2Handlers.RestorePreservedNullBindingsFromDocumentCustomValuesOnUiThread(doc);
                RestorePreservedNullBindingUndoDeltasFromDocumentCustomValuesOnUiThread(doc);
                Gh2Handlers.RebuildBoundRhinoGuidIndexOnUiThread(doc);
            }

            return rec;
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
                    rec.ClearFileBytesBasis();
                    rec.LastExternalMutationUtc = DateTimeOffset.UtcNow;
                }
            }

            rec.LastKnownCustodyMode = ComputeCustodyMode(doc, rec.RookCreatedUnsaved);
        }

        private static void RefreshCanvasIndicesLocked(Document doc, TrackedDocRecord rec)
        {
            rec.LastKnownCanvasIndices.Clear();
            var idx = 0;
            foreach (var obj in doc.Objects.Forwards)
            {
                rec.LastKnownCanvasIndices[obj.InstanceId] = idx++;
            }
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
                        : (rec.RookMutationDepth > 0 || rec.RepairingReplaceOrder);
                    if (!ignoreAsInternal)
                    {
                        rec.Epoch++;
                        if (eventName != "SolutionStarted" || doc.Modifications != rec.LastModifications || doc.Hash != rec.LastHash)
                        {
                            rec.ClearFileBytesBasis();
                        }
                        rec.LastExternalMutationUtc = DateTimeOffset.UtcNow;
                    }
                    if (eventName == "SolutionStarted")
                    {
                        rec.SolveGeneration++;
                    }
                    if (eventName == "NodeAdded" || eventName == "NodeMerged" || eventName == "NodeRemoved")
                    {
                        rec.LastUndoCursor = doc.Undo.FirstUndo;
                    }
                    rec.LastModifications = doc.Modifications;
                    rec.LastHash = doc.Hash;
                }
            }

            static (List<Grasshopper2.Undo.Node> UndoneNodes, List<Grasshopper2.Undo.Node> RedoneNodes) ComputeTraversedNodes(
                Grasshopper2.Undo.Node? prevCursor,
                Grasshopper2.Undo.Node? newCursor)
            {
                var ancestors = new HashSet<Grasshopper2.Undo.Node>();
                for (var c = prevCursor; c != null; c = c.Parent)
                {
                    ancestors.Add(c);
                }

                Grasshopper2.Undo.Node? lca = null;
                var redoneReversed = new List<Grasshopper2.Undo.Node>();
                for (var c = newCursor; c != null; c = c.Parent)
                {
                    if (ancestors.Contains(c))
                    {
                        lca = c;
                        break;
                    }
                    redoneReversed.Add(c);
                }
                redoneReversed.Reverse();

                var undone = new List<Grasshopper2.Undo.Node>();
                for (var c = prevCursor; c != null && !ReferenceEquals(c, lca); c = c.Parent)
                {
                    undone.Add(c);
                }

                return (undone, redoneReversed);
            }

            void HandleExternalUndoRedo(bool isUndo)
            {
                MarkEvent(isUndo ? "Undone" : "Redone");
                Dictionary<Guid, int>? savedIndices = null;
                Grasshopper2.Undo.Node? prevCursor;
                IReadOnlyList<Guid>? targetRefOrder = null;
                var isExactDestinationOrder = false;
                var repairCallback = OnExternalUndoRepair;
                lock (_sync)
                {
                    if (rec.RookMutationDepth > 0 || rec.RepairingReplaceOrder)
                    {
                        return;
                    }
                    prevCursor = rec.LastUndoCursor;
                    savedIndices = new Dictionary<Guid, int>(rec.LastKnownCanvasIndices);
                    rec.RepairingReplaceOrder = true;
                }

                try
                {
                    var newCursor = doc.Undo.FirstUndo;
                    var (undoneNodes, redoneNodes) = ComputeTraversedNodes(prevCursor, newCursor);
                    var undoneRecords = new List<Grasshopper2.Undo.Record>();
                    var redoneRecords = new List<Grasshopper2.Undo.Record>();
                    var traversedRecords = new List<Grasshopper2.Undo.Record>();
                    foreach (var n in undoneNodes)
                    {
                        if (n.Record != null)
                        {
                            undoneRecords.Add(n.Record);
                            traversedRecords.Add(n.Record);
                        }
                    }
                    foreach (var n in redoneNodes)
                    {
                        if (n.Record != null)
                        {
                            redoneRecords.Add(n.Record);
                            traversedRecords.Add(n.Record);
                        }
                    }

                    if (traversedRecords.Count == 0)
                    {
                        var fallbackRec = isUndo ? doc.Undo.FirstRedo?.Record : doc.Undo.FirstUndo?.Record;
                        if (fallbackRec != null)
                        {
                            if (isUndo) undoneRecords.Add(fallbackRec);
                            else redoneRecords.Add(fallbackRec);
                            traversedRecords.Add(fallbackRec);
                        }
                    }

                    if (repairCallback != null)
                    {
                        lock (_sync)
                        {
                            (targetRefOrder, isExactDestinationOrder) = ResolveExternalTargetReferenceOrder(
                                undoneNodes,
                                redoneNodes,
                                n => TryGetRecordCanvasOrdersLocked(rec, n, out var ord)
                                    ? (true, ord.PreOrder, ord.PostOrder)
                                    : (false, EmptyGuidList, EmptyGuidList));
                        }

                        repairCallback(doc, traversedRecords, targetRefOrder, isExactDestinationOrder, savedIndices);
                    }
                    try
                    {
                        if (undoneRecords.Count > 0)
                        {
                            ApplyPreservedNullBindingDeltas(doc, undoneRecords, isUndo: true);
                        }
                        if (redoneRecords.Count > 0)
                        {
                            ApplyPreservedNullBindingDeltas(doc, redoneRecords, isUndo: false);
                        }
                        Gh2Handlers.ReconcileAfterUndoRedoOnUiThread(doc, RhinoDoc.ActiveDoc);
                    }
                    catch
                    {
                    }
                }
                finally
                {
                    lock (_sync)
                    {
                        RefreshCanvasIndicesLocked(doc, rec);
                        rec.LastUndoCursor = doc.Undo.FirstUndo;
                        rec.RepairingReplaceOrder = false;
                    }
                }
            }

            EventHandler<DocumentModifiedEventArgs> onModChanged = (_, _) => MarkEvent("ModifiedChanged");
            EventHandler<DocumentStateEventArgs> onStateChanged = (_, _) => MarkEvent("StateChanged");
            EventHandler<Grasshopper2.BeforeAfterEventArgs<Document, IDocumentParent>> onParentChanged = (_, _) => MarkEvent("ParentChanged");
            EventHandler<AfterAddObjectEventArgs> onObjAdded = (_, _) => MarkEvent("ObjectAdded");
            EventHandler<AfterRemoveObjectEventArgs> onObjRemoved = (_, _) => MarkEvent("ObjectRemoved");
            EventHandler<ObjectNameEventArgs> onObjNameChanged = (_, _) => MarkEvent("ObjectNameChanged");
            EventHandler<ObjectEventArgs> onObjExpired = (_, _) => MarkEvent("ObjectExpired");
            EventHandler<ObjectEventArgs> onObjEnabled = (_, _) => MarkEvent("ObjectEnabledChanged");
            EventHandler<ObjectEventArgs> onObjLayout = (_, _) => MarkEvent("ObjectLayoutChanged");
            EventHandler<ObjectGuidEventArgs> onObjId = (_, _) => MarkEvent("ObjectInstanceIdChanged");
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeAdded = (_, args) =>
            {
                MarkEvent("NodeAdded");
                bool isExternal;
                lock (_sync)
                {
                    isExternal = rec.RookMutationDepth == 0 && !rec.RepairingReplaceOrder;
                }
                if (isExternal)
                {
                    try
                    {
                        var addedNode = args?.Node;
                        var addedRecord = addedNode?.Record;
                        if (addedNode != null && addedRecord != null &&
                            RecordActionsField?.GetValue(addedRecord) is Grasshopper2.Undo.Action[] actions)
                        {
                            var seenParams = new HashSet<Guid>();
                            var externalDeltas = new List<PreservedNullBindingUndoDelta>();
                            foreach (var act in actions)
                            {
                                if (act is PersistentDataAction pda && pda.Id != Guid.Empty && seenParams.Add(pda.Id))
                                {
                                    var priorPreserved = Gh2PreservedNullBindingStore.GetEntriesSnapshot(doc.Identity, pda.Id);
                                    Gh2PreservedNullBindingStore.ClearParam(doc.Identity, pda.Id);
                                    externalDeltas.Add(new PreservedNullBindingUndoDelta(
                                        pda.Id,
                                        priorPreserved,
                                        new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>()));
                                }
                            }
                            if (externalDeltas.Count > 0)
                            {
                                RecordPreservedNullBindingDeltas(doc, addedNode, externalDeltas);
                                Gh2Handlers.SyncPreservedNullBindingsToDocumentCustomValuesOnUiThread(doc);
                            }
                        }
                        Gh2Handlers.RebuildBoundRhinoGuidIndexOnUiThread(doc);
                    }
                    catch
                    {
                    }
                }
            };
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeMerged = (_, args) =>
            {
                lock (_sync)
                {
                    var mergedRec = args?.Node?.Record;
                    if (mergedRec != null && !rec.MergedUndoRecords.Any(r => ReferenceEquals(r, mergedRec)))
                    {
                        rec.MergedUndoRecords.Enqueue(mergedRec);
                        while (rec.MergedUndoRecords.Count > 256)
                        {
                            rec.MergedUndoRecords.Dequeue();
                        }
                    }
                }
                MarkEvent("NodeMerged");
            };
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeRemoved = (_, _) => MarkEvent("NodeRemoved");
            EventHandler<Grasshopper2.Undo.UndoEventArgs> onUndone = (_, _) => HandleExternalUndoRedo(isUndo: true);
            EventHandler<Grasshopper2.Undo.UndoEventArgs> onRedone = (_, _) => HandleExternalUndoRedo(isUndo: false);
            EventHandler<SolutionEventArgs> onSolStarted = (_, _) => MarkEvent("SolutionStarted");

            doc.ModifiedChanged += onModChanged;
            doc.StateChanged += onStateChanged;
            doc.ParentChanged += onParentChanged;
            doc.Objects.ObjectAdded += onObjAdded;
            doc.Objects.ObjectRemoved += onObjRemoved;
            doc.Objects.ObjectNameChanged += onObjNameChanged;
            doc.Objects.ObjectExpired += onObjExpired;
            doc.Objects.ObjectEnabledChanged += onObjEnabled;
            doc.Objects.ObjectLayoutChanged += onObjLayout;
            doc.Objects.ObjectInstanceIdChanged += onObjId;
            doc.Undo.NodeAdded += onNodeAdded;
            doc.Undo.NodeMerged += onNodeMerged;
            doc.Undo.NodeRemoved += onNodeRemoved;
            doc.Undo.Undone += onUndone;
            doc.Undo.Redone += onRedone;
            doc.Solution.SolutionStarted += onSolStarted;

            var detachSteps = new List<Action>
            {
                () => doc.ModifiedChanged -= onModChanged,
                () => doc.StateChanged -= onStateChanged,
                () => doc.ParentChanged -= onParentChanged,
                () => doc.Objects.ObjectAdded -= onObjAdded,
                () => doc.Objects.ObjectRemoved -= onObjRemoved,
                () => doc.Objects.ObjectNameChanged -= onObjNameChanged,
                () => doc.Objects.ObjectExpired -= onObjExpired,
                () => doc.Objects.ObjectEnabledChanged -= onObjEnabled,
                () => doc.Objects.ObjectLayoutChanged -= onObjLayout,
                () => doc.Objects.ObjectInstanceIdChanged -= onObjId,
                () => doc.Undo.NodeAdded -= onNodeAdded,
                () => doc.Undo.NodeMerged -= onNodeMerged,
                () => doc.Undo.NodeRemoved -= onNodeRemoved,
                () => doc.Undo.Undone -= onUndone,
                () => doc.Undo.Redone -= onRedone,
                () => doc.Solution.SolutionStarted -= onSolStarted,
            };

            rec.UnsubscribeEvents = () =>
            {
                for (var i = detachSteps.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        detachSteps[i]();
                        detachSteps.RemoveAt(i);
                    }
                    catch
                    {
                    }
                }
                return detachSteps.Count == 0;
            };

            rec.Subscribed = true;
        }

        public (long InnerEpoch, long InnerSolveGeneration) EnsureInnerDocumentTrackedOnUiThread(Document innerDoc, Guid rootDocIdentity)
        {
            lock (_sync)
            {
                if (_innerDocs.TryGetValue(innerDoc.Identity, out var existing))
                {
                    existing.RootDocIdentity = rootDocIdentity;
                    if (!existing.DocRef.TryGetTarget(out var prevRef) || !ReferenceEquals(prevRef, innerDoc))
                    {
                        DetachInnerRecordLocked(existing);
                        existing.DocRef = new WeakReference<Document>(innerDoc);
                        existing.Epoch++;
                        existing.Subscribed = false;
                        SubscribeInnerDocumentEvents(innerDoc, existing);
                    }
                    else if (innerDoc.Modifications != existing.LastModifications || innerDoc.Hash != existing.LastHash)
                    {
                        existing.LastModifications = innerDoc.Modifications;
                        existing.LastHash = innerDoc.Hash;
                        existing.Epoch++;
                    }
                    return (existing.Epoch, existing.SolveGeneration);
                }

                var created = new InnerTrackedDocRecord(innerDoc.Identity, rootDocIdentity, innerDoc);
                SubscribeInnerDocumentEvents(innerDoc, created);
                _innerDocs[innerDoc.Identity] = created;
                return (created.Epoch, created.SolveGeneration);
            }
        }

        private void PruneInnerDocsForRootLocked(Guid rootDocIdentity)
        {
            foreach (var innerId in _innerDocs.Where(kv => kv.Value.RootDocIdentity == rootDocIdentity).Select(kv => kv.Key).ToList())
            {
                if (_innerDocs.Remove(innerId, out var irec))
                {
                    DetachInnerRecordLocked(irec);
                }
            }
        }

        private void PruneDeadInnerDocsLocked()
        {
            foreach (var innerId in _innerDocs.Where(kv => !kv.Value.DocRef.TryGetTarget(out _)).Select(kv => kv.Key).ToList())
            {
                if (_innerDocs.Remove(innerId, out var irec))
                {
                    DetachInnerRecordLocked(irec);
                }
            }
        }

        private void DetachInnerRecordLocked(InnerTrackedDocRecord irec)
        {
            if (irec.UnsubscribeEvents == null) return;
            var detached = false;
            try
            {
                detached = irec.UnsubscribeEvents();
            }
            catch
            {
            }
            if (!detached)
            {
                _pendingUnsub.EnqueueRange(new[] { irec.UnsubscribeEvents });
            }
        }

        private void SubscribeInnerDocumentEvents(Document innerDoc, InnerTrackedDocRecord irec)
        {
            if (irec.Subscribed)
            {
                return;
            }

            void MarkInnerEvent(bool isSolution)
            {
                lock (_sync)
                {
                    irec.Epoch++;
                    if (isSolution)
                    {
                        irec.SolveGeneration++;
                    }
                    irec.LastModifications = innerDoc.Modifications;
                    irec.LastHash = innerDoc.Hash;
                }
            }

            EventHandler<DocumentModifiedEventArgs> onMod = (_, _) => MarkInnerEvent(false);
            EventHandler<DocumentStateEventArgs> onState = (_, _) => MarkInnerEvent(false);
            EventHandler<AfterAddObjectEventArgs> onAdd = (_, _) => MarkInnerEvent(false);
            EventHandler<AfterRemoveObjectEventArgs> onRm = (_, _) => MarkInnerEvent(false);
            EventHandler<ObjectNameEventArgs> onName = (_, _) => MarkInnerEvent(false);
            EventHandler<ObjectEventArgs> onExp = (_, _) => MarkInnerEvent(false);
            EventHandler<ObjectEventArgs> onEn = (_, _) => MarkInnerEvent(false);
            EventHandler<ObjectEventArgs> onLay = (_, _) => MarkInnerEvent(false);
            EventHandler<ObjectGuidEventArgs> onId = (_, _) => MarkInnerEvent(false);
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeAdd = (_, _) => MarkInnerEvent(false);
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeMrg = (_, _) => MarkInnerEvent(false);
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeRm = (_, _) => MarkInnerEvent(false);
            EventHandler<Grasshopper2.Undo.UndoEventArgs> onUndo = (_, _) => MarkInnerEvent(false);
            EventHandler<Grasshopper2.Undo.UndoEventArgs> onRedo = (_, _) => MarkInnerEvent(false);
            EventHandler<SolutionEventArgs> onSol = (_, _) => MarkInnerEvent(true);

            innerDoc.ModifiedChanged += onMod;
            innerDoc.StateChanged += onState;
            innerDoc.Objects.ObjectAdded += onAdd;
            innerDoc.Objects.ObjectRemoved += onRm;
            innerDoc.Objects.ObjectNameChanged += onName;
            innerDoc.Objects.ObjectExpired += onExp;
            innerDoc.Objects.ObjectEnabledChanged += onEn;
            innerDoc.Objects.ObjectLayoutChanged += onLay;
            innerDoc.Objects.ObjectInstanceIdChanged += onId;
            innerDoc.Undo.NodeAdded += onNodeAdd;
            innerDoc.Undo.NodeMerged += onNodeMrg;
            innerDoc.Undo.NodeRemoved += onNodeRm;
            innerDoc.Undo.Undone += onUndo;
            innerDoc.Undo.Redone += onRedo;
            innerDoc.Solution.SolutionStarted += onSol;

            var detachSteps = new List<Action>
            {
                () => innerDoc.ModifiedChanged -= onMod,
                () => innerDoc.StateChanged -= onState,
                () => innerDoc.Objects.ObjectAdded -= onAdd,
                () => innerDoc.Objects.ObjectRemoved -= onRm,
                () => innerDoc.Objects.ObjectNameChanged -= onName,
                () => innerDoc.Objects.ObjectExpired -= onExp,
                () => innerDoc.Objects.ObjectEnabledChanged -= onEn,
                () => innerDoc.Objects.ObjectLayoutChanged -= onLay,
                () => innerDoc.Objects.ObjectInstanceIdChanged -= onId,
                () => innerDoc.Undo.NodeAdded -= onNodeAdd,
                () => innerDoc.Undo.NodeMerged -= onNodeMrg,
                () => innerDoc.Undo.NodeRemoved -= onNodeRm,
                () => innerDoc.Undo.Undone -= onUndo,
                () => innerDoc.Undo.Redone -= onRedo,
                () => innerDoc.Solution.SolutionStarted -= onSol,
            };

            irec.UnsubscribeEvents = () =>
            {
                for (var i = detachSteps.Count - 1; i >= 0; i--)
                {
                    try
                    {
                        detachSteps[i]();
                        detachSteps.RemoveAt(i);
                    }
                    catch
                    {
                    }
                }
                return detachSteps.Count == 0;
            };

            irec.Subscribed = true;
        }

        public bool WasRecordMerged(Document doc, Grasshopper2.Undo.Record? record)
        {
            if (record == null) return false;
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                return rec.MergedUndoRecords.Any(r => ReferenceEquals(r, record));
            }
        }

        public static bool DetachAllIndependent(Action?[] remainingSteps, out string? firstError)
        {
            firstError = null;
            var allOk = true;
            for (var i = 0; i < remainingSteps.Length; i++)
            {
                var step = remainingSteps[i];
                if (step == null) continue;
                try
                {
                    step();
                    remainingSteps[i] = null;
                }
                catch (Exception ex)
                {
                    allOk = false;
                    firstError ??= ex.Message;
                }
            }
            return allOk;
        }

        public static long NormalizeCreatedUtcTicks(DateTime dt) =>
            dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime().Ticks : dt.Ticks;

        private static bool TryGetNodeId(Grasshopper2.Undo.Node node, out Guid nodeId)
        {
            if (NodeIdProperty?.GetValue(node) is Guid id && id != Guid.Empty)
            {
                nodeId = id;
                return true;
            }
            nodeId = Guid.Empty;
            return false;
        }

        private static string ComputeNodeOrderKey(Grasshopper2.Undo.Node node) =>
            TryGetNodeId(node, out var nodeId) ? "node:" + nodeId.ToString("N") : ComputeRecordOrderKey(node.Record!);

        public static string ComputeRecordOrderKey(Grasshopper2.Undo.Record record)
        {
            var sb = new StringBuilder();
            sb.Append(NormalizeCreatedUtcTicks(record.Created))
              .Append('|')
              .Append(record.Name.ToString())
              .Append('|')
              .Append(record.UserName ?? "");

            if (RecordActionsField?.GetValue(record) is Grasshopper2.Undo.Action[] actions)
            {
                foreach (var act in actions)
                {
                    if (act == null) continue;
                    sb.Append(';').Append(act.GetType().Name);
                    switch (act)
                    {
                        case ReplaceObjectAction rAct:
                            sb.Append(':').Append(rAct.InstanceId.ToString("N"));
                            break;
                        case DeleteObjectAction dAct:
                            sb.Append(':').Append(dAct.InstanceId.ToString("N"));
                            break;
                        case CreateObjectAction cAct:
                            sb.Append(':').Append(cAct.InstanceId.ToString("N"));
                            break;
                        case PersistentDataAction pAct:
                            sb.Append(':').Append(pAct.Id.ToString("N"));
                            break;
                    }
                }
            }
            foreach (var aid in record.AssociatedIds)
            {
                sb.Append(";A:").Append(aid.ToString("N"));
            }

            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(bytes);
        }

        public static (IReadOnlyList<Guid>? RefOrder, bool IsExactDestination) ResolveExternalTargetReferenceOrder<TNode>(
            IReadOnlyList<TNode> undoneNodes,
            IReadOnlyList<TNode> redoneNodes,
            Func<TNode, (bool Found, List<Guid> PreOrder, List<Guid> PostOrder)> tryGetOrders)
        {
            if (redoneNodes.Count > 0)
            {
                var dest = tryGetOrders(redoneNodes[^1]);
                if (dest.Found)
                {
                    return (dest.PostOrder, true);
                }

                for (var i = redoneNodes.Count - 2; i >= 0; i--)
                {
                    var ancestor = tryGetOrders(redoneNodes[i]);
                    if (ancestor.Found)
                    {
                        return (ancestor.PostOrder, false);
                    }
                }
            }

            if (undoneNodes.Count > 0)
            {
                var exactIdx = undoneNodes.Count - 1;
                if (redoneNodes.Count == 0)
                {
                    var exact = tryGetOrders(undoneNodes[exactIdx]);
                    if (exact.Found)
                    {
                        return (exact.PreOrder, true);
                    }
                    exactIdx--;
                }

                for (var i = exactIdx; i >= 0; i--)
                {
                    var branch = tryGetOrders(undoneNodes[i]);
                    if (branch.Found)
                    {
                        return (branch.PreOrder, false);
                    }
                }
            }

            return (null, false);
        }

        private string GetOrderCacheFilePath() => Path.Combine(_policyGuard.ResolveDataDirectory(), "undo-canvas-orders.json");

        private PersistedUndoOrderStore GetPersistedOrderStoreLocked() =>
            _persistedOrderStore ??= new PersistedUndoOrderStore(GetOrderCacheFilePath(), maxEntries: 2048);

        private bool TryGetRecordCanvasOrdersLocked(
            TrackedDocRecord rec,
            Grasshopper2.Undo.Node node,
            out (List<Guid> PreOrder, List<Guid> PostOrder) orders)
        {
            var record = node.Record;
            if (record == null)
            {
                orders = default;
                return false;
            }

            if (rec.RecordCanvasOrders.TryGetValue(record, out orders))
            {
                return true;
            }

            var store = GetPersistedOrderStoreLocked();
            var found = TryGetNodeId(node, out var nodeId) &&
                        store.TryGet("node:" + nodeId.ToString("N"), out orders);
            if (!found)
            {
                var key = ComputeRecordOrderKey(record);
                found = store.TryGet(key, out orders);
            }

            if (found)
            {
                if (!rec.RecordCanvasOrders.ContainsKey(record))
                {
                    rec.RecordCanvasOrderKeys.Enqueue(record);
                }
                rec.RecordCanvasOrders[record] = orders;
                return true;
            }

            orders = default;
            return false;
        }

        public void RecordBatchCanvasOrders(Document doc, Grasshopper2.Undo.Node node, List<Guid> preOrder, List<Guid> postOrder)
        {
            var record = node.Record;
            if (record == null)
            {
                return;
            }

            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                if (!rec.RecordCanvasOrders.ContainsKey(record))
                {
                    rec.RecordCanvasOrderKeys.Enqueue(record);
                    if (rec.RecordCanvasOrderKeys.Count > 4096)
                    {
                        var liveRecords = new HashSet<Grasshopper2.Undo.Record>(ReferenceEqualityComparer.Instance);
                        foreach (var n in doc.Undo.CentralUndoSequence)
                        {
                            if (n.Record != null) liveRecords.Add(n.Record);
                        }
                        foreach (var n in doc.Undo.CentralRedoSequence)
                        {
                            if (n.Record != null) liveRecords.Add(n.Record);
                        }

                        var scanned = rec.RecordCanvasOrderKeys.Count;
                        for (var i = 0; i < scanned && rec.RecordCanvasOrderKeys.Count > 4096; i++)
                        {
                            var cand = rec.RecordCanvasOrderKeys.Dequeue();
                            if (liveRecords.Contains(cand))
                            {
                                rec.RecordCanvasOrderKeys.Enqueue(cand);
                            }
                            else
                            {
                                rec.RecordCanvasOrders.Remove(cand);
                            }
                        }
                    }
                }
                rec.RecordCanvasOrders[record] = (preOrder, postOrder);

                var store = GetPersistedOrderStoreLocked();
                if (!store.SaveEntry(ComputeNodeOrderKey(node), preOrder, postOrder) &&
                    store.LastFlushOutcome == PersistFlushOutcome.WriteFailed)
                {
                    LogPersistFailureOnce(store.LastPersistError);
                }
            }
        }

        public void RecordPreservedNullBindingDeltas(
            Document doc,
            Grasshopper2.Undo.Node? node,
            IReadOnlyList<PreservedNullBindingUndoDelta> deltas)
        {
            var record = node?.Record;
            if (record == null || deltas == null || deltas.Count == 0)
            {
                return;
            }

            var cloned = new List<PreservedNullBindingUndoDelta>(deltas.Count);
            foreach (var d in deltas)
            {
                cloned.Add(new PreservedNullBindingUndoDelta(
                    d.ParamId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(d.BeforeEntries),
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(d.AfterEntries)));
            }

            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                if (!rec.RecordPreservedNullBindingDeltas.ContainsKey(record))
                {
                    rec.RecordPreservedNullBindingDeltaKeys.Enqueue(record);
                    if (rec.RecordPreservedNullBindingDeltaKeys.Count > 4096)
                    {
                        var liveRecords = new HashSet<Grasshopper2.Undo.Record>(ReferenceEqualityComparer.Instance);
                        foreach (var n in doc.Undo.CentralUndoSequence)
                        {
                            if (n.Record != null) liveRecords.Add(n.Record);
                        }
                        foreach (var n in doc.Undo.CentralRedoSequence)
                        {
                            if (n.Record != null) liveRecords.Add(n.Record);
                        }

                        var scanned = rec.RecordPreservedNullBindingDeltaKeys.Count;
                        for (var i = 0; i < scanned && rec.RecordPreservedNullBindingDeltaKeys.Count > 4096; i++)
                        {
                            var cand = rec.RecordPreservedNullBindingDeltaKeys.Dequeue();
                            if (liveRecords.Contains(cand))
                            {
                                rec.RecordPreservedNullBindingDeltaKeys.Enqueue(cand);
                            }
                            else
                            {
                                rec.RecordPreservedNullBindingDeltas.Remove(cand);
                            }
                        }
                    }
                }
                if (rec.RecordPreservedNullBindingDeltas.TryGetValue(record, out var existing))
                {
                    existing.AddRange(cloned);
                }
                else
                {
                    rec.RecordPreservedNullBindingDeltas[record] = cloned;
                }
            }
            SyncPreservedNullBindingUndoDeltasToDocumentCustomValuesOnUiThread(doc);
        }

        public void SyncPreservedNullBindingUndoDeltasToDocumentCustomValuesOnUiThread(Document doc)
        {
            var key = Gh2PreservedNullBindingStore.PreservedNullBindingUndoDeltasCustomValueKey;
            var entries = new List<PersistedNullRhinoUndoDeltaEntry>();
            var liveNodes = new List<Grasshopper2.Undo.Node>();
            var seenRecords = new HashSet<Grasshopper2.Undo.Record>(ReferenceEqualityComparer.Instance);
            foreach (var n in doc.Undo.CentralUndoSequence.Concat(doc.Undo.CentralRedoSequence))
            {
                if (n.Record != null && seenRecords.Add(n.Record))
                {
                    liveNodes.Add(n);
                }
            }

            lock (_sync)
            {
                if (_docs.TryGetValue(doc.Identity, out var rec))
                {
                    foreach (var node in liveNodes)
                    {
                        var record = node.Record!;
                        if (!rec.RecordPreservedNullBindingDeltas.TryGetValue(record, out var list) || list.Count == 0)
                        {
                            continue;
                        }

                        var nodeKey = ComputeNodeOrderKey(node);
                        var fallbackKey = ComputeRecordOrderKey(record);
                        foreach (var delta in list)
                        {
                            var beforeLeaves = delta.BeforeEntries
                                .Where(kv => kv.Value.RhinoId != Guid.Empty)
                                .OrderBy(kv => kv.Key.PathStr, StringComparer.Ordinal)
                                .ThenBy(kv => kv.Key.LeafIndex)
                                .Select(kv => new PersistedNullRhinoBindingLeaf(kv.Key.PathStr, kv.Key.LeafIndex, kv.Value.RhinoId))
                                .ToList();
                            var afterLeaves = delta.AfterEntries
                                .Where(kv => kv.Value.RhinoId != Guid.Empty)
                                .OrderBy(kv => kv.Key.PathStr, StringComparer.Ordinal)
                                .ThenBy(kv => kv.Key.LeafIndex)
                                .Select(kv => new PersistedNullRhinoBindingLeaf(kv.Key.PathStr, kv.Key.LeafIndex, kv.Value.RhinoId))
                                .ToList();
                            entries.Add(new PersistedNullRhinoUndoDeltaEntry(nodeKey, fallbackKey, delta.ParamId, beforeLeaves, afterLeaves));
                        }
                    }
                }
            }

            var json = Gh2PreservedNullBindingStore.SerializeUndoDeltas(entries);
            if (json == null)
            {
                if (doc.CustomValues.IsDefined(key))
                {
                    doc.CustomValues.Delete(key);
                }
                return;
            }

            var existing = doc.CustomValues.Get(key, "");
            if (!string.Equals(existing, json, StringComparison.Ordinal))
            {
                doc.CustomValues.Set(key, json);
            }
        }

        public void RestorePreservedNullBindingUndoDeltasFromDocumentCustomValuesOnUiThread(Document doc)
        {
            var key = Gh2PreservedNullBindingStore.PreservedNullBindingUndoDeltasCustomValueKey;
            if (!doc.CustomValues.IsDefined(key))
            {
                return;
            }

            var persisted = Gh2PreservedNullBindingStore.DeserializeUndoDeltas(doc.CustomValues.Get(key, ""));
            if (persisted.Count == 0)
            {
                return;
            }

            var byNodeKey = new Dictionary<string, Grasshopper2.Undo.Record>(StringComparer.Ordinal);
            var byFallbackKey = new Dictionary<string, Grasshopper2.Undo.Record>(StringComparer.Ordinal);
            foreach (var n in doc.Undo.CentralUndoSequence.Concat(doc.Undo.CentralRedoSequence))
            {
                if (n.Record == null)
                {
                    continue;
                }
                var nk = ComputeNodeOrderKey(n);
                byNodeKey.TryAdd(nk, n.Record);
                var fk = ComputeRecordOrderKey(n.Record);
                byFallbackKey.TryAdd(fk, n.Record);
            }

            static Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> ToDict(List<PersistedNullRhinoBindingLeaf> leaves)
            {
                var d = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(leaves.Count);
                foreach (var l in leaves)
                {
                    if (l.RhinoId != Guid.Empty && l.LeafIndex >= 0 && !string.IsNullOrWhiteSpace(l.PathStr))
                    {
                        d[(l.PathStr, l.LeafIndex)] = (MetaData.Empty.AddRhinoId(l.RhinoId), l.RhinoId);
                    }
                }
                return d;
            }

            lock (_sync)
            {
                if (!_docs.TryGetValue(doc.Identity, out var rec))
                {
                    return;
                }

                var hydrated = new Dictionary<Grasshopper2.Undo.Record, List<PreservedNullBindingUndoDelta>>(ReferenceEqualityComparer.Instance);
                foreach (var item in persisted)
                {
                    Grasshopper2.Undo.Record? targetRecord = null;
                    if (!string.IsNullOrWhiteSpace(item.NodeKey) && byNodeKey.TryGetValue(item.NodeKey, out var nRec))
                    {
                        targetRecord = nRec;
                    }
                    else if (!string.IsNullOrWhiteSpace(item.FallbackRecordKey) && byFallbackKey.TryGetValue(item.FallbackRecordKey, out var fRec))
                    {
                        targetRecord = fRec;
                    }
                    if (targetRecord == null || rec.RecordPreservedNullBindingDeltas.ContainsKey(targetRecord))
                    {
                        continue;
                    }

                    if (!hydrated.TryGetValue(targetRecord, out var list))
                    {
                        list = new List<PreservedNullBindingUndoDelta>();
                        hydrated[targetRecord] = list;
                    }
                    list.Add(new PreservedNullBindingUndoDelta(item.ParamId, ToDict(item.Before), ToDict(item.After)));
                }

                foreach (var kv in hydrated)
                {
                    if (!rec.RecordPreservedNullBindingDeltas.ContainsKey(kv.Key))
                    {
                        rec.RecordPreservedNullBindingDeltaKeys.Enqueue(kv.Key);
                    }
                    rec.RecordPreservedNullBindingDeltas[kv.Key] = kv.Value;
                }
            }
        }

        public void ApplyPreservedNullBindingDeltas(
            Document doc,
            IReadOnlyList<Grasshopper2.Undo.Record> records,
            bool isUndo)
        {
            if (records == null || records.Count == 0)
            {
                return;
            }

            List<List<PreservedNullBindingUndoDelta>>? matched = null;
            lock (_sync)
            {
                if (_docs.TryGetValue(doc.Identity, out var rec))
                {
                    foreach (var r in records)
                    {
                        if (r != null && rec.RecordPreservedNullBindingDeltas.TryGetValue(r, out var list) && list.Count > 0)
                        {
                            matched ??= new List<List<PreservedNullBindingUndoDelta>>();
                            matched.Add(new List<PreservedNullBindingUndoDelta>(list));
                        }
                    }
                }
            }

            if (matched == null)
            {
                return;
            }

            foreach (var list in matched)
            {
                if (isUndo)
                {
                    for (var i = list.Count - 1; i >= 0; i--)
                    {
                        var d = list[i];
                        var current = Gh2PreservedNullBindingStore.GetEntriesSnapshot(doc.Identity, d.ParamId);
                        Gh2PreservedNullBindingStore.Set(doc.Identity, d.ParamId, d.BeforeEntries);
                        d.AfterEntries = current;
                    }
                }
                else
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        var d = list[i];
                        var current = Gh2PreservedNullBindingStore.GetEntriesSnapshot(doc.Identity, d.ParamId);
                        Gh2PreservedNullBindingStore.Set(doc.Identity, d.ParamId, d.AfterEntries);
                        d.BeforeEntries = current;
                    }
                }
            }
            SyncPreservedNullBindingUndoDeltasToDocumentCustomValuesOnUiThread(doc);
        }

        public bool TryGetRecordCanvasOrders(Document doc, Grasshopper2.Undo.Node? node, out (List<Guid> PreOrder, List<Guid> PostOrder) orders)
        {
            if (node?.Record == null)
            {
                orders = default;
                return false;
            }

            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                return TryGetRecordCanvasOrdersLocked(rec, node, out orders);
            }
        }

        public MutationScopeLease EnterRookMutationScope(Document doc)
        {
            return _mutationGate.Enter(
                bookkeep: () =>
                {
                    lock (_sync)
                    {
                        var rec = EnsureTrackedOnUiThread(doc);
                        rec.RookMutationDepth++;
                    }
                },
                readEnable: () => SolutionServer.EnableSolutions,
                setEnable: enable => SolutionServer.EnableSolutions = enable);
        }

        public long ExitRookMutationScope(Document doc, MutationScopeLease lease, bool mutated)
        {
            try
            {
                ExpireDelayedObjectsMethod?.Invoke(doc.Solution, null);
            }
            catch
            {
            }

            long epoch = 0;
            var perDocDecremented = false;
            _mutationGate.Exit(
                lease,
                bookkeep: () =>
                {
                    lock (_sync)
                    {
                        if (_docs.TryGetValue(doc.Identity, out var existingRec))
                        {
                            if (existingRec.RookMutationDepth > 0)
                            {
                                existingRec.RookMutationDepth--;
                            }
                            perDocDecremented = true;
                        }

                        var rec = EnsureTrackedOnUiThread(doc);
                        if (!perDocDecremented && rec.RookMutationDepth > 0)
                        {
                            rec.RookMutationDepth--;
                        }

                        if (mutated)
                        {
                            rec.Epoch++;
                            rec.ClearFileBytesBasis();
                        }

                        epoch = rec.Epoch;
                        rec.LastModifications = doc.Modifications;
                        rec.LastHash = doc.Hash;
                        rec.LastKnownCustodyMode = ComputeCustodyMode(doc, rec.RookCreatedUnsaved);
                        RefreshCanvasIndicesLocked(doc, rec);
                        rec.LastUndoCursor = doc.Undo.FirstUndo;
                    }
                },
                setEnable: prevEnable => SolutionServer.EnableSolutions = prevEnable);

            return epoch;
        }

        public long EnterRookSolveScope(Document doc)
        {
            lock (_sync)
            {
                var rec = EnsureTrackedOnUiThread(doc);
                rec.RookSolveDepth++;
                rec.SolveGeneration++;
                rec.LastSolveSeq++;
                return rec.LastSolveSeq;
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

        private void EnsureRhinoReferenceWatcherSubscribed()
        {
            var needSub = false;
            lock (_sync)
            {
                if (!_rhinoReplaceSubscribed)
                {
                    _rhinoReplaceSubscribed = true;
                    needSub = true;
                }
            }

            if (needSub)
            {
                try
                {
                    RhinoDoc.AddRhinoObject += OnRhinoObjectAdded;
                    RhinoDoc.DeleteRhinoObject += OnRhinoObjectDeleted;
                    RhinoDoc.UndeleteRhinoObject += OnRhinoObjectUndeleted;
                }
                catch
                {
                    try { RhinoDoc.AddRhinoObject -= OnRhinoObjectAdded; } catch { }
                    try { RhinoDoc.DeleteRhinoObject -= OnRhinoObjectDeleted; } catch { }
                    try { RhinoDoc.UndeleteRhinoObject -= OnRhinoObjectUndeleted; } catch { }
                    lock (_sync)
                    {
                        _rhinoReplaceSubscribed = false;
                    }
                }
            }
        }

        private void OnRhinoObjectAdded(object? sender, Rhino.DocObjects.RhinoObjectEventArgs e)
            => DispatchRhinoObjectRefresh(
                e?.TheObject?.Document ?? RhinoDoc.ActiveDoc,
                e?.ObjectId ?? Guid.Empty,
                replacementObj: e?.TheObject,
                forceDeleted: false,
                allowUndeletingObj: false);

        private void OnRhinoObjectDeleted(object? sender, Rhino.DocObjects.RhinoObjectEventArgs e)
            => DispatchRhinoObjectRefresh(
                e?.TheObject?.Document ?? RhinoDoc.ActiveDoc,
                e?.ObjectId ?? Guid.Empty,
                replacementObj: null,
                forceDeleted: true,
                allowUndeletingObj: false);

        private void OnRhinoObjectUndeleted(object? sender, Rhino.DocObjects.RhinoObjectEventArgs e)
            => DispatchRhinoObjectRefresh(
                e?.TheObject?.Document ?? RhinoDoc.ActiveDoc,
                e?.ObjectId ?? Guid.Empty,
                replacementObj: e?.TheObject,
                forceDeleted: false,
                allowUndeletingObj: true);

        private void DispatchRhinoObjectRefresh(
            RhinoDoc? targetDoc,
            Guid objId,
            Rhino.DocObjects.RhinoObject? replacementObj,
            bool forceDeleted,
            bool allowUndeletingObj)
        {
            if (targetDoc == null || objId == Guid.Empty)
            {
                return;
            }

            if (!Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(objId, out var matchingDocIds))
            {
                return;
            }

            void ApplyRefresh()
            {
                if (RhinoDoc.ActiveDoc == null || targetDoc.RuntimeSerialNumber != RhinoDoc.ActiveDoc.RuntimeSerialNumber)
                {
                    return;
                }

                List<Document> docsSnapshot;
                lock (_sync)
                {
                    docsSnapshot = new List<Document>(matchingDocIds.Count);
                    foreach (var docId in matchingDocIds)
                    {
                        if (_docs.TryGetValue(docId, out var r) && r.DocumentRef != null)
                        {
                            docsSnapshot.Add(r.DocumentRef);
                        }
                    }
                }

                foreach (var ghDoc in docsSnapshot)
                {
                    try
                    {
                        Gh2Handlers.RefreshReferencedParametersForRhinoObjectOnUiThread(
                            ghDoc,
                            targetDoc,
                            objId,
                            replacementObj,
                            forceDeleted,
                            allowUndeletingObj);
                    }
                    catch
                    {
                    }
                }
            }

            try
            {
                if (RhinoApp.InvokeRequired)
                {
                    RhinoApp.InvokeOnUiThread((Action)ApplyRefresh);
                }
                else
                {
                    ApplyRefresh();
                }
            }
            catch
            {
            }
        }

        public long GetCurrentSolveGeneration(Guid docId)
        {
            lock (_sync)
            {
                return _docs.TryGetValue(docId, out var rec) ? rec.SolveGeneration : 0L;
            }
        }

        public void EnsureReferencesReconciledOnUiThread(Document doc)
        {
            TrackedDocRecord rec;
            lock (_sync)
            {
                rec = EnsureTrackedOnUiThread(doc);
                if (rec.ReferencesReconciled)
                {
                    return;
                }
                rec.ReferencesReconciled = true;
            }

            var rdoc = RhinoDoc.ActiveDoc;
            if (rdoc == null)
            {
                return;
            }

            var lease = EnterRookMutationScope(doc);
            try
            {
                Gh2Handlers.ReconcileAllReferencedParametersOnUiThread(doc, rdoc);
            }
            finally
            {
                ExitRookMutationScope(doc, lease, mutated: false);
            }
        }

        public long? UpdateLastSolveState(Guid docId, string solveState, long solveSeq = 0)
            => UpdateLastSolveState(docId, solveState, solveSeq, out _, expectedCurrentSolveGen: null);

        public long? UpdateLastSolveState(
            Guid docId,
            string solveState,
            long solveSeq,
            out bool wasSuperseded,
            long? expectedCurrentSolveGen = null)
        {
            wasSuperseded = false;
            lock (_sync)
            {
                if (_docs.TryGetValue(docId, out var rec))
                {
                    if ((solveSeq > 0 && solveSeq < rec.LastSettledSolveSeq) ||
                        (expectedCurrentSolveGen.HasValue && rec.SolveGeneration != expectedCurrentSolveGen.Value))
                    {
                        wasSuperseded = true;
                        return null;
                    }
                    if (solveSeq > rec.LastSettledSolveSeq)
                    {
                        rec.LastSettledSolveSeq = solveSeq;
                    }
                    rec.LastSolveState = solveState;
                    rec.SolveGeneration++;
                    return rec.SolveGeneration;
                }
                return null;
            }
        }

        public void UntrackDocument(Guid docId)
        {
            lock (_sync)
            {
                if (_docs.Remove(docId, out var rec) && rec.UnsubscribeEvents != null)
                {
                    var fullyDetached = false;
                    try
                    {
                        fullyDetached = rec.UnsubscribeEvents();
                    }
                    catch
                    {
                    }
                    if (!fullyDetached)
                    {
                        _pendingUnsub.EnqueueRange(new[] { rec.UnsubscribeEvents });
                    }
                }
                PruneInnerDocsForRootLocked(docId);
            }
            Gh2PreservedNullBindingStore.ClearDocument(docId);
            Gh2BoundRhinoGuidIndex.RemoveDocument(docId);
        }

        public void Shutdown()
        {
            List<TrackedDocRecord> toUnsubscribe;
            List<InnerTrackedDocRecord> innerToUnsubscribe;
            bool detachRhinoReplace;
            lock (_sync)
            {
                toUnsubscribe = _docs.Values.ToList();
                _docs.Clear();
                innerToUnsubscribe = _innerDocs.Values.ToList();
                _innerDocs.Clear();
                detachRhinoReplace = _rhinoReplaceSubscribed;
                _rhinoReplaceSubscribed = false;
                _initialized = false;
            }

            if (detachRhinoReplace)
            {
                try { RhinoDoc.AddRhinoObject -= OnRhinoObjectAdded; } catch { }
                try { RhinoDoc.DeleteRhinoObject -= OnRhinoObjectDeleted; } catch { }
                try { RhinoDoc.UndeleteRhinoObject -= OnRhinoObjectUndeleted; } catch { }
            }

            _pendingUnsub.EnqueueRange(toUnsubscribe.Select(r => r.UnsubscribeEvents));
            _pendingUnsub.EnqueueRange(innerToUnsubscribe.Select(r => r.UnsubscribeEvents));
            Gh2PreservedNullBindingStore.ClearAll();
            Gh2BoundRhinoGuidIndex.ClearAll();
            if (_pendingUnsub.PendingCount > 0)
            {
                _pendingUnsub.TryDrain(
                    (fn, ms) => RunOnUiThreadTracked(fn, onLateComplete: null, timeoutMs: ms),
                    cb => RhinoApp.InvokeOnUiThread(cb),
                    () => EnterQuiescenceWork(isUi: true),
                    () => ExitQuiescenceWork(isUi: true),
                    timeoutMs: 3000);
            }

            if (_persistedOrderStore is { PendingDirtyCount: > 0 } store && !store.TryFlushPending(1500))
            {
                LogPersistFailureOnce(store.LastPersistError);
            }
        }

        public IReadOnlyList<TrackedDocumentSnapshot> SnapshotOpenDocumentsOnUiThread()
        {
            Guid? activeCanvasId = null;
            var inEditorIds = new HashSet<Guid>();
            try
            {
                var editor = Editor.Instance;
                if (editor != null)
                {
                    if (editor.Canvas?.Document != null)
                    {
                        activeCanvasId = editor.Canvas.Document.Identity;
                    }
                    var bag = editor.Documents;
                    if (bag?.All != null)
                    {
                        foreach (var stack in bag.All)
                        {
                            if (stack?.Documents != null)
                            {
                                foreach (var d in stack.Documents)
                                {
                                    if (d != null)
                                        inEditorIds.Add(d.Identity);
                                }
                            }
                            if (stack?.Head != null)
                                inEditorIds.Add(stack.Head.Identity);
                        }
                    }
                }
            }
            catch
            {
                // Headless or partially initialized GH2 UI: degrade cleanly to false flags.
            }

            var result = new List<TrackedDocumentSnapshot>();
            foreach (var doc in Document.AllDocuments.ToList())
            {
                var rec = EnsureTrackedOnUiThread(doc);
                var undoDepth = doc.Undo.CentralUndoSequence.Count();
                var redoDepth = doc.Undo.CentralRedoSequence.Count();
                var isActive = activeCanvasId.HasValue && doc.Identity == activeCanvasId.Value;
                var isInEditor = isActive || inEditorIds.Contains(doc.Identity);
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
                    FormatUndoRecordName(doc.Undo.FirstRedo?.Record),
                    isActive,
                    isInEditor));
            }
            return result;
        }

    }
}
