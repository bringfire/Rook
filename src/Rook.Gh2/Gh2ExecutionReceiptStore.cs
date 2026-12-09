using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Rook.Gh2.GraphRoots;

namespace Rook.Gh2
{
    /// <summary>
    /// Durable receipt store backing Phase 3.2 bake idempotency &amp; recovery:
    /// - 256-entry in-memory LRU cache of full ExecutionReceipt payloads
    /// - Atomic pending receipt files under &lt;data_dir&gt;/pending-receipts/&lt;execution_id&gt;.json
    /// - Append-only committed-executions.jsonl ledger so execution_id replay survives ack + Rhino restart
    /// </summary>
    public enum ExecutionClaimStatus
    {
        Claimed,
        AlreadyCompleted,
        AlreadyClaimed,
    }

    public sealed class Gh2ExecutionReceiptStore
    {
        public const int MaxMemoryReceipts = 256;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private readonly string _dataDir;
        private readonly string _pendingDir;
        private readonly string _committedLedgerPath;
        private readonly string _mutexName;
        private readonly int _mutexTimeoutMs;
        private readonly object _sync = new();

        private readonly Dictionary<string, (ExecutionReceipt Receipt, LinkedListNode<string> LruNode)> _lruMap =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly LinkedList<string> _lruOrder = new();

        private readonly Dictionary<string, CommittedExecutionSummary> _committedCache =
            new(StringComparer.OrdinalIgnoreCase);
        private long _committedWriteTicks;
        private long _committedLength = -1;

        public string DataDirectory => _dataDir;
        public string PendingDirectory => _pendingDir;
        public string CommittedLedgerPath => _committedLedgerPath;

        public Gh2ExecutionReceiptStore(string dataDir)
            : this(dataDir, 5000)
        {
        }

        public Gh2ExecutionReceiptStore(string dataDir, int mutexTimeoutMs)
        {
            if (string.IsNullOrWhiteSpace(dataDir))
                throw new ArgumentException("dataDir must be non-empty.", nameof(dataDir));

            _dataDir = Path.GetFullPath(dataDir);
            _pendingDir = Path.Combine(_dataDir, "pending-receipts");
            _committedLedgerPath = Path.Combine(_dataDir, "committed-executions.jsonl");
            _mutexTimeoutMs = Math.Max(1, mutexTimeoutMs);
            var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_committedLedgerPath.ToUpperInvariant())));
            _mutexName = @"Local\RookGh2CommittedExec_" + hashHex[..16];
        }

        public string RecordCompleted(ExecutionReceipt receipt)
        {
            ArgumentNullException.ThrowIfNull(receipt);
            var execKey = NormalizeExecutionId(receipt.ExecutionId);
            var summary = receipt.ToCommittedSummary();

            var pendingPath = WritePendingReceiptAtomic(execKey, receipt);
            AppendCommittedSummary(summary);
            try
            {
                var intentPath = GetIntentPath(execKey);
                if (File.Exists(intentPath))
                    File.Delete(intentPath);
            }
            catch
            {
            }
            CacheReceiptInLru(execKey, receipt);
            return Path.GetFullPath(pendingPath);
        }

        public ExecutionClaimStatus TryClaimExecution(
            string executionId,
            string operationId,
            out ExecutionReceipt? existingReceipt,
            out CommittedExecutionSummary? existingSummary)
        {
            var execKey = NormalizeExecutionId(executionId);
            ExecutionReceipt? foundReceipt = null;
            CommittedExecutionSummary? foundSummary = null;
            var status = ExecutionClaimStatus.Claimed;

            WithCrossProcessMutex(_mutexTimeoutMs, () =>
            {
                if (TryLookupCompletedCore(execKey, throwOnLedgerReadError: true, out foundReceipt, out foundSummary))
                {
                    status = ExecutionClaimStatus.AlreadyCompleted;
                    return;
                }

                Directory.CreateDirectory(_pendingDir);
                var intentPath = GetIntentPath(execKey);
                if (File.Exists(intentPath))
                {
                    status = ExecutionClaimStatus.AlreadyClaimed;
                    return;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    executionId = execKey,
                    operationId,
                    createdUtc = DateTimeOffset.UtcNow.ToString("O"),
                }, GraphRootsJson.Portable);
                using var fs = new FileStream(intentPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var bytes = Utf8NoBom.GetBytes(payload);
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
                status = ExecutionClaimStatus.Claimed;
            });

            existingReceipt = foundReceipt;
            existingSummary = foundSummary;
            return status;
        }

        public void ReleaseExecutionIntent(string executionId)
        {
            if (!TryNormalizeExecutionId(executionId, out var execKey))
                return;

            try
            {
                WithCrossProcessMutex(_mutexTimeoutMs, () =>
                {
                    var intentPath = GetIntentPath(execKey);
                    if (File.Exists(intentPath))
                        File.Delete(intentPath);
                });
            }
            catch
            {
                try
                {
                    var intentPath = GetIntentPath(execKey);
                    if (File.Exists(intentPath))
                        File.Delete(intentPath);
                }
                catch
                {
                }
            }
        }

        public void CacheReceiptInMemoryOnly(ExecutionReceipt receipt)
        {
            ArgumentNullException.ThrowIfNull(receipt);
            var execKey = NormalizeExecutionId(receipt.ExecutionId);
            CacheReceiptInLru(execKey, receipt);
        }

        public bool TryLookupCompleted(
            string executionId,
            out ExecutionReceipt? fullReceipt,
            out CommittedExecutionSummary? summary)
        {
            fullReceipt = null;
            summary = null;
            if (!TryNormalizeExecutionId(executionId, out var execKey))
            {
                return false;
            }

            return TryLookupCompletedCore(execKey, throwOnLedgerReadError: false, out fullReceipt, out summary);
        }

        private bool TryLookupCompletedCore(
            string execKey,
            bool throwOnLedgerReadError,
            out ExecutionReceipt? fullReceipt,
            out CommittedExecutionSummary? summary)
        {
            fullReceipt = null;
            summary = null;

            lock (_sync)
            {
                if (_lruMap.TryGetValue(execKey, out var cached))
                {
                    _lruOrder.Remove(cached.LruNode);
                    _lruOrder.AddFirst(cached.LruNode);
                    fullReceipt = cached.Receipt;
                    summary = cached.Receipt.ToCommittedSummary();
                    return true;
                }
            }

            var pendingPath = GetPendingReceiptPath(execKey);
            if (File.Exists(pendingPath))
            {
                try
                {
                    var raw = File.ReadAllText(pendingPath, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<ExecutionReceipt>(raw, GraphRootsJson.Portable);
                    if (parsed != null && string.Equals(NormalizeExecutionId(parsed.ExecutionId), execKey, StringComparison.OrdinalIgnoreCase))
                    {
                        CacheReceiptInLru(execKey, parsed);
                        fullReceipt = parsed;
                        summary = parsed.ToCommittedSummary();
                        return true;
                    }
                }
                catch
                {
                    // Fall through to committed ledger if pending file was unreadable/corrupt
                }
            }

            RefreshCommittedCacheIfNeeded(throwOnReadError: throwOnLedgerReadError);
            lock (_sync)
            {
                if (_committedCache.TryGetValue(execKey, out var found))
                {
                    summary = found;
                    return true;
                }
            }

            return false;
        }

        public bool Acknowledge(string executionId)
        {
            if (!TryNormalizeExecutionId(executionId, out var execKey))
            {
                return false;
            }

            var pendingPath = GetPendingReceiptPath(execKey);
            var intentPath = GetIntentPath(execKey);
            try
            {
                RefreshCommittedCacheIfNeeded();
                bool hasDurableSummary;
                lock (_sync)
                {
                    hasDurableSummary = _committedCache.ContainsKey(execKey);
                }

                if (!File.Exists(pendingPath))
                {
                    if (!hasDurableSummary)
                        return false;
                    try
                    {
                        if (File.Exists(intentPath))
                            File.Delete(intentPath);
                    }
                    catch
                    {
                    }
                    return true;
                }

                // Guarantee durable replay summary exists on disk BEFORE deleting the pending receipt.
                if (!hasDurableSummary)
                {
                    var raw = File.ReadAllText(pendingPath, Encoding.UTF8);
                    var parsed = JsonSerializer.Deserialize<ExecutionReceipt>(raw, GraphRootsJson.Portable);
                    if (parsed == null)
                        return false;
                    AppendCommittedSummary(parsed.ToCommittedSummary());
                }

                File.Delete(pendingPath);
                try
                {
                    if (File.Exists(intentPath))
                        File.Delete(intentPath);
                }
                catch
                {
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public string EnsurePendingFileForOverflow(ExecutionReceipt receipt)
        {
            ArgumentNullException.ThrowIfNull(receipt);
            var execKey = NormalizeExecutionId(receipt.ExecutionId);
            return Path.GetFullPath(WritePendingReceiptAtomic(execKey, receipt));
        }

        public string? GetPendingReceiptPathIfExists(string executionId)
        {
            if (!TryNormalizeExecutionId(executionId, out var execKey))
            {
                return null;
            }

            var pendingPath = GetPendingReceiptPath(execKey);
            return File.Exists(pendingPath) ? Path.GetFullPath(pendingPath) : null;
        }

        private string GetPendingReceiptPath(string normalizedExecutionId) =>
            Path.Combine(_pendingDir, $"{normalizedExecutionId}.json");

        private string GetIntentPath(string normalizedExecutionId) =>
            Path.Combine(_pendingDir, $"{normalizedExecutionId}.intent");

        private string WritePendingReceiptAtomic(string normalizedExecutionId, ExecutionReceipt receipt)
        {
            Directory.CreateDirectory(_pendingDir);
            var target = GetPendingReceiptPath(normalizedExecutionId);
            var temp = Path.Combine(_pendingDir, $"{normalizedExecutionId}.{Guid.NewGuid():N}.tmp");
            var json = JsonSerializer.Serialize(receipt, GraphRootsJson.Portable);
            File.WriteAllText(temp, json, Utf8NoBom);
            File.Move(temp, target, overwrite: true);
            return target;
        }

        private void CacheReceiptInLru(string execKey, ExecutionReceipt receipt)
        {
            lock (_sync)
            {
                if (_lruMap.TryGetValue(execKey, out var existing))
                {
                    _lruOrder.Remove(existing.LruNode);
                    _lruOrder.AddFirst(existing.LruNode);
                    _lruMap[execKey] = (receipt, existing.LruNode);
                }
                else
                {
                    var node = new LinkedListNode<string>(execKey);
                    _lruOrder.AddFirst(node);
                    _lruMap[execKey] = (receipt, node);
                    while (_lruOrder.Count > MaxMemoryReceipts && _lruOrder.Last != null)
                    {
                        var lastKey = _lruOrder.Last.Value;
                        _lruOrder.RemoveLast();
                        _lruMap.Remove(lastKey);
                    }
                }
            }
        }

        private void AppendCommittedSummary(CommittedExecutionSummary summary)
        {
            var execKey = NormalizeExecutionId(summary.ExecutionId);
            RefreshCommittedCacheIfNeeded();
            lock (_sync)
            {
                if (_committedCache.ContainsKey(execKey))
                {
                    return;
                }
            }

            WithCrossProcessMutex(_mutexTimeoutMs, () =>
            {
                Directory.CreateDirectory(_dataDir);
                LoadCommittedLockedOrUnlocked();
                lock (_sync)
                {
                    if (_committedCache.ContainsKey(execKey))
                    {
                        return;
                    }
                }

                var line = JsonSerializer.Serialize(summary, GraphRootsJson.Portable) + "\n";
                using (var fs = new FileStream(_committedLedgerPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
                {
                    if (fs.Length > 0)
                    {
                        fs.Seek(-1, SeekOrigin.End);
                        var lastByte = fs.ReadByte();
                        fs.Seek(0, SeekOrigin.End);
                        if (lastByte != '\n')
                        {
                            fs.WriteByte((byte)'\n');
                        }
                    }
                    else
                    {
                        fs.Seek(0, SeekOrigin.End);
                    }
                    var bytes = Utf8NoBom.GetBytes(line);
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                var info = new FileInfo(_committedLedgerPath);
                lock (_sync)
                {
                    _committedCache[execKey] = summary;
                    if (info.Exists)
                    {
                        _committedWriteTicks = info.LastWriteTimeUtc.Ticks;
                        _committedLength = info.Length;
                    }
                }
            });
        }

        private void RefreshCommittedCacheIfNeeded(bool throwOnReadError = false)
        {
            try
            {
                var info = new FileInfo(_committedLedgerPath);
                if (!info.Exists)
                {
                    return;
                }

                lock (_sync)
                {
                    if (_committedLength == info.Length && _committedWriteTicks == info.LastWriteTimeUtc.Ticks)
                    {
                        return;
                    }
                }

                LoadCommittedLockedOrUnlocked(throwOnReadError);
            }
            catch
            {
                if (throwOnReadError)
                    throw;
            }
        }

        private void LoadCommittedLockedOrUnlocked(bool throwOnReadError = false)
        {
            try
            {
                var info = new FileInfo(_committedLedgerPath);
                if (!info.Exists)
                {
                    return;
                }

                var parsedEntries = new Dictionary<string, CommittedExecutionSummary>(StringComparer.OrdinalIgnoreCase);
                using (var fs = new FileStream(_committedLedgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(fs, Encoding.UTF8))
                {
                    string? line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            var entry = JsonSerializer.Deserialize<CommittedExecutionSummary>(line, GraphRootsJson.Portable);
                            if (entry != null && TryNormalizeExecutionId(entry.ExecutionId, out var key))
                            {
                                parsedEntries[key] = entry;
                            }
                        }
                        catch
                        {
                        }
                    }
                }

                lock (_sync)
                {
                    foreach (var kv in parsedEntries)
                    {
                        _committedCache[kv.Key] = kv.Value;
                    }
                    _committedWriteTicks = info.LastWriteTimeUtc.Ticks;
                    _committedLength = info.Length;
                }
            }
            catch
            {
                if (throwOnReadError)
                    throw;
            }
        }

        private void WithCrossProcessMutex(int timeoutMs, Action action)
        {
            Mutex? mutex = null;
            var acquired = false;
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
                if (!acquired)
                {
                    throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for committed-executions mutex '{_mutexName}'.");
                }
                action();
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

        private static string NormalizeExecutionId(string executionId)
        {
            if (!TryNormalizeExecutionId(executionId, out var normalized))
                throw new ArgumentException($"Invalid executionId '{executionId}'.", nameof(executionId));
            return normalized;
        }

        private static bool TryNormalizeExecutionId(string? raw, out string normalized)
        {
            normalized = "";
            if (string.IsNullOrWhiteSpace(raw) || !Guid.TryParse(raw, out var g) || g == Guid.Empty)
            {
                return false;
            }
            normalized = g.ToString("D");
            return true;
        }
    }
}
