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
using Grasshopper2.Doc;
using Grasshopper2.Framework;
using Grasshopper2.UI;
using Grasshopper2.Undo.Actions;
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
        bool? ConcurrentEditDuringSolve,
        long? PostEpoch,
        bool TimedOut,
        string? ErrorMessage,
        int BlockedStatus = 0,
        string? BlockedCode = null,
        string? BlockedNextAction = null);

    public sealed class MutationScopeLease
    {
        private int _released;

        internal bool TryClaimRelease() => Interlocked.Exchange(ref _released, 1) == 0;
    }

    /// <summary>
    /// Thread-safe re-entrant gate for global <see cref="SolutionServer.EnableSolutions"/> suspension across Rook mutations.
    /// Enforces idempotent at-most-once release per acquired <see cref="MutationScopeLease"/> and restores solutions independently of bookkeeping.
    /// </summary>
    public sealed class GlobalMutationScopeGate
    {
        private readonly object _sync = new();
        private int _depth;
        private bool? _savedEnableSolutions;

        public int Depth
        {
            get { lock (_sync) return _depth; }
        }

        public bool HasSavedState
        {
            get { lock (_sync) return _savedEnableSolutions.HasValue; }
        }

        public MutationScopeLease Enter(Action bookkeep, Func<bool> readEnable, Action<bool> setEnable)
        {
            bookkeep();
            bool outermost;
            lock (_sync)
            {
                _depth++;
                outermost = _depth == 1;
            }

            if (outermost)
            {
                try
                {
                    var prevEnable = readEnable();
                    lock (_sync)
                    {
                        _savedEnableSolutions = prevEnable;
                    }
                    if (prevEnable)
                    {
                        setEnable(false);
                    }
                }
                catch
                {
                }
            }

            return new MutationScopeLease();
        }

        public void Exit(MutationScopeLease? lease, Action bookkeep, Action<bool> setEnable)
        {
            if (lease == null || !lease.TryClaimRelease())
            {
                return;
            }

            try
            {
                bookkeep();
            }
            finally
            {
                bool? restoreEnable = null;
                lock (_sync)
                {
                    if (_depth > 0)
                    {
                        _depth--;
                    }
                    if (_depth == 0)
                    {
                        restoreEnable = _savedEnableSolutions;
                        _savedEnableSolutions = null;
                    }
                }

                if (restoreEnable.HasValue)
                {
                    try
                    {
                        setEnable(restoreEnable.Value);
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    /// <summary>
    /// Retains event unsubscription callbacks until UI execution actually completes every detachment so
    /// partial or failed fallbacks never vanish from quiescence tracking.
    /// </summary>
    public sealed class PendingUnsubscribeCoordinator
    {
        private readonly object _sync = new();
        private readonly List<Func<bool>> _pending = new();

        public int PendingCount
        {
            get { lock (_sync) return _pending.Count; }
        }

        public void EnqueueRange(IEnumerable<Func<bool>?> unsubscribers)
        {
            lock (_sync)
            {
                foreach (var act in unsubscribers)
                {
                    if (act != null && !_pending.Contains(act))
                    {
                        _pending.Add(act);
                    }
                }
            }
        }

        public bool TryDrain(
            Func<Func<bool>, int, bool> runTracked,
            Action<Action> postToUiThread,
            Action enterUiWork,
            Action exitUiWork,
            int timeoutMs)
        {
            List<Func<bool>> snapshot;
            lock (_sync)
            {
                if (_pending.Count == 0)
                {
                    return true;
                }
                snapshot = _pending.ToList();
            }

            void ExecuteAndRemoveSucceeded()
            {
                var succeeded = new List<Func<bool>>();
                foreach (var item in snapshot)
                {
                    try
                    {
                        if (item())
                        {
                            succeeded.Add(item);
                        }
                    }
                    catch
                    {
                    }
                }

                if (succeeded.Count > 0)
                {
                    lock (_sync)
                    {
                        foreach (var doneItem in succeeded)
                        {
                            _pending.Remove(doneItem);
                        }
                    }
                }
            }

            try
            {
                runTracked(() =>
                {
                    ExecuteAndRemoveSucceeded();
                    return true;
                }, timeoutMs);
                return PendingCount == 0;
            }
            catch (UiDispatchInProgressException)
            {
                // Already running ExecuteAndRemoveSucceeded on the UI thread under quiescence tracking.
                return PendingCount == 0;
            }
            catch
            {
                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                enterUiWork();
                try
                {
                    postToUiThread(() =>
                    {
                        try
                        {
                            ExecuteAndRemoveSucceeded();
                        }
                        finally
                        {
                            done.TrySetResult(true);
                            exitUiWork();
                        }
                    });
                    done.Task.Wait(Math.Max(1, Math.Min(timeoutMs, 2000)));
                }
                catch
                {
                    exitUiWork();
                }

                return PendingCount == 0;
            }
        }
    }

    public sealed class UiDispatchInProgressException : TimeoutException
    {
        public UiDispatchInProgressException(string message) : base(message)
        {
        }
    }

    public sealed class TrackedDocRecord
    {
        public Guid Identity { get; }
        public long Epoch { get; set; } = 1;
        public long SolveGeneration { get; set; } = 1;
        public long LastSolveSeq { get; set; }
        public long LastSettledSolveSeq { get; set; }
        public int LastModifications { get; set; }
        public Guid LastHash { get; set; }
        public bool RookCreatedUnsaved { get; set; }
        public string LastKnownCustodyMode { get; set; } = "trusted_file";
        public string LastSolveState { get; set; } = "unsolved";
        public bool Subscribed { get; set; }
        public Func<bool>? UnsubscribeEvents { get; set; }
        public int RookMutationDepth { get; set; }
        public int RookSolveDepth { get; set; }
        public DateTimeOffset? LastExternalMutationUtc { get; set; }
        public Document? DocumentRef { get; set; }
        public Queue<Grasshopper2.Undo.Record> MergedUndoRecords { get; } = new();
        public Dictionary<Guid, int> LastKnownCanvasIndices { get; } = new();
        public Dictionary<Grasshopper2.Undo.Record, (List<Guid> PreOrder, List<Guid> PostOrder)> RecordCanvasOrders { get; } = new();
        public Queue<Grasshopper2.Undo.Record> RecordCanvasOrderKeys { get; } = new();
        public Grasshopper2.Undo.Node? LastUndoCursor { get; set; }
        public bool RepairingReplaceOrder { get; set; }

        public TrackedDocRecord(Guid identity, Document doc)
        {
            Identity = identity;
            DocumentRef = doc;
            LastModifications = doc.Modifications;
            LastHash = doc.Hash;
        }
    }

    public enum PersistFlushOutcome
    {
        Flushed,
        MutexTimedOut,
        WriteFailed,
    }

    public sealed class PersistedUndoOrderStore
    {
        private readonly string _filePath;
        private readonly int _maxEntries;
        private readonly int _mutexTimeoutMs;
        private readonly string _mutexName;
        private readonly object _lock = new();
        private readonly Dictionary<string, (List<Guid> PreOrder, List<Guid> PostOrder)> _cache = new(StringComparer.Ordinal);
        private readonly List<string> _dirtyKeys = new();
        private readonly Dictionary<string, (List<Guid> PreOrder, List<Guid> PostOrder)> _dirtyEntries = new(StringComparer.Ordinal);
        private long _lastWriteUtcTicks;
        private long _lastLength = -1;
        private bool _loadedOnce;
        private PersistFlushOutcome _lastFlushOutcome = PersistFlushOutcome.Flushed;
        private string? _lastPersistError;
        private int _consecutiveMutexTimeouts;

        public string MutexName => _mutexName;

        public int PendingDirtyCount
        {
            get
            {
                lock (_lock)
                {
                    return _dirtyEntries.Count;
                }
            }
        }

        public PersistFlushOutcome LastFlushOutcome
        {
            get
            {
                lock (_lock)
                {
                    return _lastFlushOutcome;
                }
            }
        }

        public string? LastPersistError
        {
            get
            {
                lock (_lock)
                {
                    return _lastPersistError;
                }
            }
        }

        public int ConsecutiveMutexTimeouts
        {
            get
            {
                lock (_lock)
                {
                    return _consecutiveMutexTimeouts;
                }
            }
        }

        public bool ShouldBlockQuiescenceOnPendingFlush()
        {
            lock (_lock)
            {
                return _dirtyEntries.Count > 0 &&
                       _lastFlushOutcome == PersistFlushOutcome.MutexTimedOut &&
                       _consecutiveMutexTimeouts < 3;
            }
        }

        public PersistedUndoOrderStore(string filePath, int maxEntries = 2048, int mutexTimeoutMs = 5000)
        {
            _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
            _maxEntries = Math.Max(1, maxEntries);
            _mutexTimeoutMs = Math.Max(1, mutexTimeoutMs);
            var norm = Path.GetFullPath(filePath).ToUpperInvariant();
            var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(norm)));
            _mutexName = @"Local\RookGh2UndoOrders_" + hashHex[..16];
        }

        private bool WithCrossProcessMutex(int timeoutMs, Func<bool> action, out bool acquired, out string? mutexError)
        {
            Mutex? mutex = null;
            acquired = false;
            mutexError = null;
            try
            {
                mutex = new Mutex(initiallyOwned: false, _mutexName);
                try
                {
                    acquired = mutex.WaitOne(Math.Max(0, timeoutMs));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                return acquired && action();
            }
            catch (Exception ex)
            {
                mutexError = ex.Message;
                return false;
            }
            finally
            {
                if (acquired && mutex != null)
                {
                    try { mutex.ReleaseMutex(); } catch { }
                }
                mutex?.Dispose();
            }
        }

        private (bool Exists, long WriteTicks, long Length) ProbeFileMetadataNoThrow()
        {
            try
            {
                var info = new FileInfo(_filePath);
                if (!info.Exists)
                {
                    return (false, 0L, -1L);
                }
                return (true, info.LastWriteTimeUtc.Ticks, info.Length);
            }
            catch
            {
                return (false, 0L, -1L);
            }
        }

        private (List<string> OrderedKeys, Dictionary<string, (List<Guid> PreOrder, List<Guid> PostOrder)> Map) ReadDiskEntriesNoThrow()
        {
            var orderedKeys = new List<string>();
            var map = new Dictionary<string, (List<Guid> PreOrder, List<Guid> PostOrder)>(StringComparer.Ordinal);
            try
            {
                if (!File.Exists(_filePath))
                {
                    return (orderedKeys, map);
                }

                using var jdoc = JsonDocument.Parse(File.ReadAllBytes(_filePath));
                if (jdoc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return (orderedKeys, map);
                }

                foreach (var item in jdoc.RootElement.EnumerateArray())
                {
                    var key = item.TryGetProperty("key", out var kEl) ? kEl.GetString() : null;
                    if (string.IsNullOrWhiteSpace(key) ||
                        !item.TryGetProperty("pre", out var preEl) || preEl.ValueKind != JsonValueKind.Array ||
                        !item.TryGetProperty("post", out var postEl) || postEl.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    var pre = new List<Guid>();
                    foreach (var g in preEl.EnumerateArray())
                    {
                        if (g.ValueKind == JsonValueKind.String && Guid.TryParse(g.GetString(), out var gid))
                        {
                            pre.Add(gid);
                        }
                    }

                    var post = new List<Guid>();
                    foreach (var g in postEl.EnumerateArray())
                    {
                        if (g.ValueKind == JsonValueKind.String && Guid.TryParse(g.GetString(), out var gid))
                        {
                            post.Add(gid);
                        }
                    }

                    if (!map.ContainsKey(key))
                    {
                        orderedKeys.Add(key);
                    }
                    map[key] = (pre, post);
                }
            }
            catch
            {
            }

            return (orderedKeys, map);
        }

        private bool ReloadFromDiskLocked()
        {
            var (_, map) = ReadDiskEntriesNoThrow();
            _cache.Clear();
            foreach (var kv in map)
            {
                _cache[kv.Key] = kv.Value;
            }
            foreach (var dirtyKey in _dirtyKeys)
            {
                if (_dirtyEntries.TryGetValue(dirtyKey, out var dirtyOrd))
                {
                    _cache[dirtyKey] = dirtyOrd;
                }
            }
            var (_, wt, ln) = ProbeFileMetadataNoThrow();
            _lastWriteUtcTicks = wt;
            _lastLength = ln;
            _loadedOnce = true;
            return true;
        }

        private bool TryFlushDirtyLocked(int timeoutMs)
        {
            if (_dirtyEntries.Count == 0)
            {
                _lastFlushOutcome = PersistFlushOutcome.Flushed;
                _lastPersistError = null;
                _consecutiveMutexTimeouts = 0;
                return true;
            }

            string? writeError = null;
            var ok = WithCrossProcessMutex(timeoutMs, () =>
            {
                var (orderedKeys, map) = ReadDiskEntriesNoThrow();
                foreach (var dirtyKey in _dirtyKeys)
                {
                    if (!_dirtyEntries.TryGetValue(dirtyKey, out var dirtyOrd))
                    {
                        continue;
                    }
                    orderedKeys.Remove(dirtyKey);
                    orderedKeys.Add(dirtyKey);
                    map[dirtyKey] = dirtyOrd;
                }

                while (orderedKeys.Count > _maxEntries)
                {
                    var oldest = orderedKeys[0];
                    orderedKeys.RemoveAt(0);
                    map.Remove(oldest);
                }

                var writeOk = false;
                try
                {
                    var dir = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    var rows = new List<object>(orderedKeys.Count);
                    foreach (var k in orderedKeys)
                    {
                        if (map.TryGetValue(k, out var ord))
                        {
                            rows.Add(new
                            {
                                key = k,
                                pre = ord.PreOrder.Select(g => g.ToString("D")).ToArray(),
                                post = ord.PostOrder.Select(g => g.ToString("D")).ToArray(),
                            });
                        }
                    }

                    var tmp = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(rows));
                        File.Move(tmp, _filePath, overwrite: true);
                        writeOk = true;
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(tmp))
                            {
                                File.Delete(tmp);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch (Exception ex)
                {
                    writeError = ex.Message;
                    writeOk = false;
                }

                if (!writeOk)
                {
                    return false;
                }

                _dirtyKeys.Clear();
                _dirtyEntries.Clear();
                _cache.Clear();
                foreach (var kv in map)
                {
                    _cache[kv.Key] = kv.Value;
                }
                var (_, wt, ln) = ProbeFileMetadataNoThrow();
                _lastWriteUtcTicks = wt;
                _lastLength = ln;
                _loadedOnce = true;
                return true;
            }, out var acquired, out var mutexError);

            if (ok)
            {
                _lastFlushOutcome = PersistFlushOutcome.Flushed;
                _lastPersistError = null;
                _consecutiveMutexTimeouts = 0;
                return true;
            }

            if (mutexError != null)
            {
                _lastFlushOutcome = PersistFlushOutcome.WriteFailed;
                _consecutiveMutexTimeouts = 0;
                _lastPersistError = mutexError;
            }
            else if (!acquired)
            {
                _lastFlushOutcome = PersistFlushOutcome.MutexTimedOut;
                _consecutiveMutexTimeouts++;
                _lastPersistError = $"Timed out waiting for undo-order store mutex '{_mutexName}'.";
            }
            else
            {
                _lastFlushOutcome = PersistFlushOutcome.WriteFailed;
                _consecutiveMutexTimeouts = 0;
                _lastPersistError = string.IsNullOrWhiteSpace(writeError)
                    ? $"Failed persisting undo canvas order store at '{_filePath}'."
                    : writeError;
            }
            return false;
        }

        public bool TryGet(string key, out (List<Guid> PreOrder, List<Guid> PostOrder) orders)
        {
            lock (_lock)
            {
                if (_dirtyEntries.Count > 0)
                {
                    TryFlushDirtyLocked(Math.Min(_mutexTimeoutMs, 250));
                }

                if (_cache.TryGetValue(key, out orders))
                {
                    return true;
                }

                var (exists, writeTicks, len) = ProbeFileMetadataNoThrow();
                if (exists && (!_loadedOnce || writeTicks != _lastWriteUtcTicks || len != _lastLength))
                {
                    WithCrossProcessMutex(_mutexTimeoutMs, ReloadFromDiskLocked, out _, out _);
                    if (_cache.TryGetValue(key, out orders))
                    {
                        return true;
                    }
                }

                orders = default;
                return false;
            }
        }

        public bool SaveEntry(string key, List<Guid> preOrder, List<Guid> postOrder)
        {
            var preCopy = new List<Guid>(preOrder);
            var postCopy = new List<Guid>(postOrder);

            lock (_lock)
            {
                _cache[key] = (preCopy, postCopy);
                _dirtyKeys.Remove(key);
                _dirtyKeys.Add(key);
                _dirtyEntries[key] = (preCopy, postCopy);
                while (_dirtyKeys.Count > _maxEntries)
                {
                    var oldest = _dirtyKeys[0];
                    _dirtyKeys.RemoveAt(0);
                    _dirtyEntries.Remove(oldest);
                }

                return TryFlushDirtyLocked(_mutexTimeoutMs);
            }
        }

        public bool TryFlushPending(int? timeoutMs = null)
        {
            lock (_lock)
            {
                return TryFlushDirtyLocked(timeoutMs ?? _mutexTimeoutMs);
            }
        }
    }

    /// <summary>
    /// Owns GH2 runtime bootstrap, Rhino UI-thread marshaling, K1 catalogue caching,
    /// Step 1b.2-grounded document epoch tracking, and Step 1b.3 async solve correlation.
    /// </summary>
    public sealed class Gh2RuntimeService
    {
        private static readonly Guid Gh2PluginGuid = new("8307876d-a461-4daa-bb77-eb3715925513");
        private static readonly MethodInfo? ExpireDelayedObjectsMethod =
            typeof(SolutionServer).GetMethod("ExpireDelayedObjects", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static readonly FieldInfo? RecordActionsField =
            typeof(Grasshopper2.Undo.Record).GetField("_actions", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo? NodeIdProperty =
            typeof(Grasshopper2.Undo.Node).GetProperty("Id", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

        private static readonly List<Guid> EmptyGuidList = new();
        private readonly object _sync = new();
        private readonly Dictionary<Guid, TrackedDocRecord> _docs = new();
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
        private string? _hostGenerationId;
        private readonly object _quiescenceSync = new();
        private int _activeUiDelegates;
        private int _activeContinuations;
        private readonly ManualResetEventSlim _quiescentEvent = new(true);
        private readonly GlobalMutationScopeGate _mutationGate = new();
        private readonly PendingUnsubscribeCoordinator _pendingUnsub = new();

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
            lock (_sync)
            {
                if (!_docs.TryGetValue(doc.Identity, out var rec))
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
                }
                else
                {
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
                    if (repairCallback != null)
                    {
                        var newCursor = doc.Undo.FirstUndo;
                        var (undoneNodes, redoneNodes) = ComputeTraversedNodes(prevCursor, newCursor);
                        var traversedRecords = new List<Grasshopper2.Undo.Record>();
                        foreach (var n in undoneNodes)
                        {
                            if (n.Record != null) traversedRecords.Add(n.Record);
                        }
                        foreach (var n in redoneNodes)
                        {
                            if (n.Record != null) traversedRecords.Add(n.Record);
                        }

                        if (traversedRecords.Count == 0)
                        {
                            var fallbackRec = isUndo ? doc.Undo.FirstRedo?.Record : doc.Undo.FirstUndo?.Record;
                            if (fallbackRec != null) traversedRecords.Add(fallbackRec);
                        }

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
            EventHandler<Grasshopper2.Undo.UndoNodeEventArgs> onNodeAdded = (_, _) => MarkEvent("NodeAdded");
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

        public void UpdateLastSolveState(Guid docId, string solveState, long solveSeq = 0)
        {
            lock (_sync)
            {
                if (_docs.TryGetValue(docId, out var rec))
                {
                    if (solveSeq > 0 && solveSeq < rec.LastSettledSolveSeq)
                    {
                        return;
                    }
                    if (solveSeq > rec.LastSettledSolveSeq)
                    {
                        rec.LastSettledSolveSeq = solveSeq;
                    }
                    rec.LastSolveState = solveState;
                    rec.SolveGeneration++;
                }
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
            }
        }

        public static bool ShouldUpdateSolveStateOnStartException(long enteredSolveSeq) => enteredSolveSeq > 0;

        public static SolveSettlementResult BuildStartExceptionSettlement(
            Exception startException,
            bool handlersDetached,
            string? matchedSolutionId)
        {
            if (handlersDetached)
            {
                return new SolveSettlementResult(
                    SolveState: "task_faulted",
                    SolutionId: matchedSolutionId,
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: false,
                    ErrorMessage: startException.Message);
            }

            return new SolveSettlementResult(
                SolveState: "indeterminate",
                SolutionId: matchedSolutionId,
                Phase: null,
                SupersededBySolutionId: null,
                ConcurrentEditDuringSolve: null,
                PostEpoch: null,
                TimedOut: false,
                ErrorMessage: $"{startException.Message} (UI solve-handler detachment failed; retry queued.)");
        }

        public void Shutdown()
        {
            List<TrackedDocRecord> toUnsubscribe;
            lock (_sync)
            {
                toUnsubscribe = _docs.Values.ToList();
                _docs.Clear();
                _initialized = false;
            }

            _pendingUnsub.EnqueueRange(toUnsubscribe.Select(r => r.UnsubscribeEvents));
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
            Action<SolveSettlementResult>? onLateCompletion = null,
            long? expectedPreSolveEpoch = null,
            uint? expectedRhinoSerial = null,
            Func<Document, (int Status, string Code, string Message, string NextAction)?>? validateTargetsOnUiThread = null)
        {
            long preEpoch = expectedPreSolveEpoch ?? 0;
            long solveSeq = 0;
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
            bool solutionsEnabled = false;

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

            var detachTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var solveDetachQueued = 0;
            var startCatchDetached = 1;
            Action?[] solveDetachSteps =
            {
                () => doc.Solution.SolutionAboutToStart -= onAboutToStart,
                () => doc.Solution.SolutionStarted -= onStarted,
                () => doc.Solution.SolutionCompleted -= onCompleted,
                () => doc.Solution.SolutionCancelled -= onCancelled,
                () => doc.Solution.SolutionStopped -= onStopped,
                () => doc.Solution.SolutionFaulted -= onFaulted,
            };

            bool DetachHandlersDirect()
            {
                var allDetached = false;
                try
                {
                    allDetached = DetachAllIndependent(solveDetachSteps, out _);
                    if (!allDetached && Interlocked.Exchange(ref solveDetachQueued, 1) == 0)
                    {
                        _pendingUnsub.EnqueueRange(new Func<bool>[] { () => DetachAllIndependent(solveDetachSteps, out _) });
                    }
                }
                finally
                {
                    try
                    {
                        if (Interlocked.Exchange(ref solveScopeReleased, 1) == 0)
                        {
                            ExitRookSolveScope(doc);
                        }
                    }
                    finally
                    {
                        detachTcs.TrySetResult(allDetached);
                    }
                }
                return allDetached;
            }

            bool DetachHandlersOnUiThread()
            {
                try
                {
                    return RunOnUiThreadTracked(DetachHandlersDirect, onLateComplete: null, timeoutMs: 5000);
                }
                catch (UiDispatchInProgressException)
                {
                    // Wait for the already-running UI delegate to finish detaching and exit solve scope.
                    return detachTcs.Task.Wait(5000) && detachTcs.Task.Result;
                }
                catch
                {
                    EnterQuiescenceWork(isUi: true);
                    try
                    {
                        RhinoApp.InvokeOnUiThread(new Action(() =>
                        {
                            try
                            {
                                DetachHandlersDirect();
                            }
                            finally
                            {
                                ExitQuiescenceWork(isUi: true);
                            }
                        }));
                        return detachTcs.Task.Wait(5000) && detachTcs.Task.Result;
                    }
                    catch
                    {
                        ExitQuiescenceWork(isUi: true);
                        return false;
                    }
                }
            }

            (bool? ConcurrentEdit, long? PostEpoch) TryReadPostEpoch(long baselineEpoch)
            {
                try
                {
                    var observed = RunOnUiThreadTracked(() => GetCurrentEpoch(doc), onLateComplete: null, timeoutMs: 5000);
                    return (observed != baselineEpoch, observed);
                }
                catch
                {
                    return (null, null);
                }
            }

            (string SolveState, string? SolId, string? Phase, string? ErrMsg) ClassifyOutcome(Task<Solution> task)
            {
                if (task.IsCanceled)
                {
                    if (!solutionsEnabled) return ("disabled", matchedId?.ToString(), null, null);
                    if (laterStartedId.HasValue) return ("superseded", matchedId?.ToString(), null, null);
                    return ("cancelled", matchedId?.ToString(), null, null);
                }

                if (task.IsFaulted)
                {
                    return ("task_faulted", matchedId?.ToString(), null, faultMsg ?? task.Exception?.GetBaseException().Message);
                }

                if (!task.IsCompletedSuccessfully)
                {
                    return ("indeterminate", matchedId?.ToString(), null, faultMsg);
                }

                var sol = task.Result;
                var solIdStr = sol.Id.ToString();
                var phaseStr = sol.Phase.ToString();
                if (matchedId.HasValue && sol.Id != matchedId.Value)
                {
                    return ("indeterminate", solIdStr, phaseStr, $"Solution ID mismatch ({sol.Id} != {matchedId.Value}).");
                }

                if (sol.Phase == SolutionPhase.Completed)
                {
                    if (startedFired && completedFired)
                    {
                        return ("settled", solIdStr, phaseStr, faultMsg);
                    }
                    if (aboutToStartFired && !startedFired)
                    {
                        return ("no_op", solIdStr, phaseStr, faultMsg);
                    }
                    return ("indeterminate", solIdStr, phaseStr, faultMsg);
                }

                if (sol.Phase == SolutionPhase.Cancelled || cancelledFired || stoppedFired)
                {
                    return (laterStartedId.HasValue ? "superseded" : "cancelled", solIdStr, phaseStr, faultMsg);
                }

                if (sol.Phase == SolutionPhase.Faulted || faultedFired)
                {
                    return ("faulted", solIdStr, phaseStr, faultMsg);
                }

                return ("indeterminate", solIdStr, phaseStr, faultMsg);
            }

            void AttachLateSolveContinuation(Task<Solution> lateTask, long startEpoch, long seq)
            {
                EnterQuiescenceWork(isUi: false);
                _ = lateTask.ContinueWith(completedTask =>
                {
                    try
                    {
                        var detached = DetachHandlersOnUiThread();
                        var (lateState, lateSolId, latePhase, lateErr) = ClassifyOutcome(completedTask);
                        if (!detached)
                        {
                            lateState = "indeterminate";
                            lateErr = string.IsNullOrWhiteSpace(lateErr)
                                ? "UI solve-handler detachment failed or timed out."
                                : $"{lateErr} (UI solve-handler detachment failed or timed out.)";
                        }

                        var (lateConcurrent, latePostEpoch) = TryReadPostEpoch(startEpoch);
                        UpdateLastSolveState(doc.Identity, lateState, seq);
                        onLateCompletion?.Invoke(new SolveSettlementResult(
                            lateState, lateSolId, latePhase, laterStartedId?.ToString(),
                            lateConcurrent, latePostEpoch, TimedOut: false, lateErr));
                    }
                    finally
                    {
                        ExitQuiescenceWork(isUi: false);
                    }
                }, TaskScheduler.Default);
            }

            var uiStartTimeout = Math.Clamp(timeoutMs, 1000, 30_000);
            var startOutcome = RunOnUiThreadTracked<(bool Started, SolveSettlementResult? Blocked, Task<Solution>? Task, long Epoch, long Seq)>(
                () =>
                {
                    var curEpoch = GetCurrentEpoch(doc);
                    preEpoch = curEpoch;
                    if (expectedRhinoSerial.HasValue)
                    {
                        var actualSerial = GetActiveRhinoDocSerialOnUiThread();
                        if (actualSerial != expectedRhinoSerial.Value)
                        {
                            return (false, new SolveSettlementResult(
                                "blocked", null, null, null, null, null, false,
                                $"Request rhino_doc_serial {expectedRhinoSerial.Value} does not match active RhinoDoc serial {actualSerial}.",
                                BlockedStatus: 409,
                                BlockedCode: "rhino_doc_serial_mismatch",
                                BlockedNextAction: "Refresh rhino_sessions / gh2_status and rebind before retrying."),
                                null, curEpoch, 0L);
                        }
                    }

                    if (expectedPreSolveEpoch.HasValue && curEpoch != expectedPreSolveEpoch.Value)
                    {
                        return (false, new SolveSettlementResult(
                            "blocked", null, null, null, null, null, false,
                            $"Document modified before solve started (expected epoch {expectedPreSolveEpoch.Value}, current epoch is {curEpoch}).",
                            BlockedStatus: 409,
                            BlockedCode: "epoch_mismatch",
                            BlockedNextAction: "Refresh gh2_snapshot and retry."),
                            null, curEpoch, 0L);
                    }

                    if (validateTargetsOnUiThread != null)
                    {
                        var polErr = validateTargetsOnUiThread(doc);
                        if (polErr != null)
                        {
                            return (false, new SolveSettlementResult(
                                "policy_blocked", null, null, null, null, null, false,
                                polErr.Value.Message,
                                BlockedStatus: polErr.Value.Status,
                                BlockedCode: polErr.Value.Code,
                                BlockedNextAction: polErr.Value.NextAction),
                                null, curEpoch, 0L);
                        }
                    }

                    solutionsEnabled = SolutionServer.EnableSolutions;
                    Volatile.Write(ref solveSeq, EnterRookSolveScope(doc));
                    doc.Solution.SolutionAboutToStart += onAboutToStart;
                    doc.Solution.SolutionStarted += onStarted;
                    doc.Solution.SolutionCompleted += onCompleted;
                    doc.Solution.SolutionCancelled += onCancelled;
                    doc.Solution.SolutionStopped += onStopped;
                    doc.Solution.SolutionFaulted += onFaulted;

                    callingStart = true;
                    Task<Solution> startedTask;
                    try
                    {
                        startedTask = doc.Solution.Start(opRecord.Cts, SolutionMode.Headless);
                    }
                    catch (Exception startEx)
                    {
                        var detached = DetachHandlersDirect();
                        Volatile.Write(ref startCatchDetached, detached ? 1 : 0);
                        if (!detached)
                        {
                            throw new InvalidOperationException(
                                $"{startEx.Message} (UI solve-handler detachment failed; retry queued.)",
                                startEx);
                        }
                        throw;
                    }
                    finally
                    {
                        callingStart = false;
                    }

                    return (true, null, startedTask, curEpoch, solveSeq);
                },
                onLateComplete: (lateStart, lateStartEx) =>
                {
                    if (lateStartEx != null)
                    {
                        var detached = Volatile.Read(ref startCatchDetached) == 1 &&
                                       (!detachTcs.Task.IsCompleted || detachTcs.Task.Result);
                        var baseEx = (!detached && lateStartEx is InvalidOperationException && lateStartEx.InnerException != null)
                            ? lateStartEx.InnerException
                            : lateStartEx;
                        var settlement = BuildStartExceptionSettlement(baseEx, detached, matchedId?.ToString());
                        var enteredSeq = Volatile.Read(ref solveSeq);
                        if (ShouldUpdateSolveStateOnStartException(enteredSeq))
                        {
                            UpdateLastSolveState(doc.Identity, settlement.SolveState, enteredSeq);
                        }
                        onLateCompletion?.Invoke(settlement);
                        return;
                    }

                    if (!lateStart.Started)
                    {
                        onLateCompletion?.Invoke(lateStart.Blocked ?? new SolveSettlementResult(
                            "failed", null, null, null, null, null, TimedOut: false, "Solve blocked on late UI dispatch."));
                        return;
                    }

                    AttachLateSolveContinuation(lateStart.Task!, lateStart.Epoch, lateStart.Seq);
                },
                timeoutMs: uiStartTimeout);

            if (!startOutcome.Started)
            {
                return startOutcome.Blocked!;
            }

            var solveTask = startOutcome.Task!;
            preEpoch = startOutcome.Epoch;
            solveSeq = startOutcome.Seq;

            bool timedOut;
            try
            {
                var timeoutTask = Task.Delay(Math.Max(1, timeoutMs));
                var winner = Task.WhenAny(solveTask, timeoutTask).GetAwaiter().GetResult();
                timedOut = winner != solveTask;
                if (!timedOut)
                {
                    solveTask.GetAwaiter().GetResult();
                }
            }
            catch (TaskCanceledException)
            {
                var detached = DetachHandlersOnUiThread();
                var canceledState = !detached
                    ? "indeterminate"
                    : (!solutionsEnabled ? "disabled" : (laterStartedId.HasValue ? "superseded" : "cancelled"));
                var detachErr = detached ? null : "UI solve-handler detachment failed or timed out.";
                var (disabledConcurrent, postEpochDisabled) = TryReadPostEpoch(preEpoch);
                UpdateLastSolveState(doc.Identity, canceledState, solveSeq);
                return new SolveSettlementResult(
                    SolveState: canceledState,
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: laterStartedId?.ToString(),
                    ConcurrentEditDuringSolve: disabledConcurrent,
                    PostEpoch: postEpochDisabled,
                    TimedOut: false,
                    ErrorMessage: detachErr);
            }
            catch (Exception ex)
            {
                var detached = DetachHandlersOnUiThread();
                var faultState = detached ? "task_faulted" : "indeterminate";
                var faultMessage = detached ? ex.Message : $"{ex.Message} (UI solve-handler detachment failed or timed out.)";
                var (faultConcurrent, postEpochFault) = TryReadPostEpoch(preEpoch);
                UpdateLastSolveState(doc.Identity, faultState, solveSeq);
                return new SolveSettlementResult(
                    SolveState: faultState,
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: null,
                    ConcurrentEditDuringSolve: faultConcurrent,
                    PostEpoch: postEpochFault,
                    TimedOut: false,
                    ErrorMessage: faultMessage);
            }

            if (timedOut)
            {
                AttachLateSolveContinuation(solveTask, preEpoch, solveSeq);

                return new SolveSettlementResult(
                    SolveState: "timed_out_cancelling",
                    SolutionId: matchedId?.ToString(),
                    Phase: null,
                    SupersededBySolutionId: laterStartedId?.ToString(),
                    ConcurrentEditDuringSolve: null,
                    PostEpoch: null,
                    TimedOut: true,
                    ErrorMessage: $"Solve timed out after {timeoutMs} ms.");
            }

            var (solveState, resultSolId, resultPhase, classifiedErr) = ClassifyOutcome(solveTask);
            var postDetached = DetachHandlersOnUiThread();
            if (!postDetached)
            {
                solveState = "indeterminate";
                classifiedErr = string.IsNullOrWhiteSpace(classifiedErr)
                    ? "UI solve-handler detachment failed or timed out."
                    : $"{classifiedErr} (UI solve-handler detachment failed or timed out.)";
            }
            var (postConcurrent, postEpoch) = TryReadPostEpoch(preEpoch);
            UpdateLastSolveState(doc.Identity, solveState, solveSeq);

            return new SolveSettlementResult(
                SolveState: solveState,
                SolutionId: resultSolId ?? matchedId?.ToString(),
                Phase: resultPhase,
                SupersededBySolutionId: laterStartedId?.ToString(),
                ConcurrentEditDuringSolve: postConcurrent,
                PostEpoch: postEpoch,
                TimedOut: false,
                ErrorMessage: classifiedErr);
        }
    }
}
