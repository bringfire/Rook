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
}
