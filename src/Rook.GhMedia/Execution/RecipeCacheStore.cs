using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Execution
{
    public sealed record CachedMediaEntry(
        string RecipeHash,
        MediaToken Token,
        DateTimeOffset CachedAtUtc,
        string? ParentSignature = null,
        IReadOnlyDictionary<string, string?>? Metadata = null);

    /// <summary>
    /// Thread- and cross-process-safe RecipeHash -> MediaToken cache backed by
    /// a local JSON file (%LOCALAPPDATA%\Rook\gh-media-cache.json by default),
    /// plus Lazy&lt;Task&gt;-backed in-flight execution coalescing per recipe hash.
    /// </summary>
    public sealed class RecipeCacheStore
    {
        private static readonly Lazy<RecipeCacheStore> _shared =
            new(() => new RecipeCacheStore());

        public static RecipeCacheStore Shared => _shared.Value;

        private sealed class TransientAliasScope
        {
            public readonly ConcurrentDictionary<(RecipeCacheStore Store, string Key), CachedMediaEntry> Entries = new();
        }

        private sealed class ScopePopper : IDisposable
        {
            private readonly TransientAliasScope _scope;
            private readonly TransientAliasScope? _previous;
            private int _disposed;

            public ScopePopper(TransientAliasScope scope, TransientAliasScope? previous)
            {
                _scope = scope;
                _previous = previous;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;
                _scope.Entries.Clear();
                if (ReferenceEquals(_activeAliasScope.Value, _scope))
                    _activeAliasScope.Value = _previous;
            }
        }

        private static readonly AsyncLocal<TransientAliasScope?> _activeAliasScope = new();

        private readonly string _filePath;
        private readonly string _mutexName;
        private readonly object _ioLock = new();
        private readonly ConcurrentDictionary<string, CachedMediaEntry> _entries =
            new(StringComparer.Ordinal);
        // Execution-only provisional aliases mapping planned keys (including |planned: ancestors) to freshly materialized
        // artifacts within an active cascade; never persisted or read during solve-time cache-hit checks.
        private readonly ConcurrentDictionary<string, CachedMediaEntry> _unscopedTransientAliases =
            new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Lazy<Task>> _inFlight =
            new(StringComparer.Ordinal);

        public static IDisposable BeginTransientAliasScope()
        {
            var prev = _activeAliasScope.Value;
            var scope = new TransientAliasScope();
            _activeAliasScope.Value = scope;
            return new ScopePopper(scope, prev);
        }

        public RecipeCacheStore(string? overrideFilePath = null)
        {
            _filePath = string.IsNullOrWhiteSpace(overrideFilePath)
                ? GetDefaultCachePath()
                : overrideFilePath!;
            _mutexName = BuildDeterministicMutexName(_filePath);
            LoadFromDiskLocked();
        }

        private static string BuildDeterministicMutexName(string filePath)
        {
            var normalized = Path.GetFullPath(filePath).ToLowerInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            return @"Local\RookGhMediaCache_" + Convert.ToHexString(hash)[..16];
        }

        public static string GetDefaultCachePath()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();
            return Path.Combine(localAppData, "Rook", "gh-media-cache.json");
        }

        public bool TryGet(string recipeHash, out CachedMediaEntry? entry)
            => TryGet(recipeHash, verifyFilesExist: true, out entry);

        public bool TryGetForExecution(string recipeHash, out CachedMediaEntry? entry)
        {
            if (TryGet(recipeHash, out entry) && entry != null)
                return true;

            if (!string.IsNullOrWhiteSpace(recipeHash))
            {
                var scope = _activeAliasScope.Value;
                if (scope != null
                    && scope.Entries.TryGetValue((this, recipeHash), out entry)
                    && entry != null)
                {
                    if (TryValidateMedia(ref entry))
                        return true;

                    scope.Entries.TryRemove((this, recipeHash), out _);
                }
                else if (scope == null
                    && _unscopedTransientAliases.TryGetValue(recipeHash, out entry)
                    && entry != null)
                {
                    if (TryValidateMedia(ref entry))
                        return true;

                    _unscopedTransientAliases.TryRemove(recipeHash, out _);
                }
            }

            entry = null;
            return false;
        }

        public void PutTransientAlias(
            string provisionalKey,
            MediaToken token,
            string? parentSignature = null,
            IReadOnlyDictionary<string, string?>? metadata = null)
        {
            if (string.IsNullOrWhiteSpace(provisionalKey) || token == null)
                return;

            var normalized = string.IsNullOrWhiteSpace(token.RecipeHash)
                ? token with { RecipeHash = provisionalKey }
                : token;
            var copiedMetadata = CopyMetadata(metadata);
            var aliasEntry = new CachedMediaEntry(
                provisionalKey,
                normalized,
                DateTimeOffset.UtcNow,
                parentSignature,
                copiedMetadata);

            var scope = _activeAliasScope.Value;
            if (scope != null)
                scope.Entries[(this, provisionalKey)] = aliasEntry;
            else
                _unscopedTransientAliases[provisionalKey] = aliasEntry;
        }

        public void ClearTransientAliases()
        {
            var scope = _activeAliasScope.Value;
            if (scope != null)
                scope.Entries.Clear();
            else
                _unscopedTransientAliases.Clear();
        }

        public bool TryGet(string recipeHash, bool verifyFilesExist, out CachedMediaEntry? entry)
        {
            if (string.IsNullOrWhiteSpace(recipeHash))
            {
                entry = null;
                return false;
            }

            if (!_entries.TryGetValue(recipeHash, out entry))
            {
                LoadFromDiskLocked();
                if (!_entries.TryGetValue(recipeHash, out entry))
                    return false;
            }

            if (verifyFilesExist && entry != null && !TryValidateMedia(ref entry))
            {
                Remove(recipeHash);
                entry = null;
                return false;
            }

            return entry != null;
        }

        private static bool TryValidateMedia(ref CachedMediaEntry entry)
        {
            var token = entry.Token;
            if (!string.IsNullOrWhiteSpace(token.FilePath) && !File.Exists(token.FilePath))
                return false;
            if (string.IsNullOrWhiteSpace(token.PreviewImagePath) || File.Exists(token.PreviewImagePath))
                return true;

            // Losing a display-only preview/poster must not invalidate a verified or materialized recipe whose full-res blob exists.
            bool isValidVideoRecipe = token.Kind == MediaKind.Video
                && !string.IsNullOrWhiteSpace(token.FilePath)
                && (token.IsMaterialized || !string.IsNullOrWhiteSpace(token.ContentSha256));
            bool isValidImageRecipe = token.Kind == MediaKind.Image
                && token.IsMaterialized
                && !string.IsNullOrWhiteSpace(token.FilePath)
                && File.Exists(token.FilePath);
            if (!isValidVideoRecipe && !isValidImageRecipe)
                return false;

            entry = entry with { Token = token.WithoutMissingPreview() };
            return true;
        }

        public void Put(
            string recipeHash,
            MediaToken token,
            string? parentSignature = null,
            IReadOnlyDictionary<string, string?>? metadata = null)
        {
            if (string.IsNullOrWhiteSpace(recipeHash))
                throw new ArgumentException("RecipeHash must be non-empty.", nameof(recipeHash));
            if (token == null)
                throw new ArgumentNullException(nameof(token));

            var normalized = string.IsNullOrWhiteSpace(token.RecipeHash)
                ? token with { RecipeHash = recipeHash }
                : token;
            var copiedMetadata = CopyMetadata(metadata);
            var entry = new CachedMediaEntry(recipeHash, normalized, DateTimeOffset.UtcNow, parentSignature, copiedMetadata);
            _entries[recipeHash] = entry;
            MergeAndSaveToDisk(upserts: new[] { entry }, removals: null);
        }

        private static IReadOnlyDictionary<string, string?>? CopyMetadata(IReadOnlyDictionary<string, string?>? metadata)
        {
            if (metadata == null || metadata.Count == 0)
                return null;
            return new Dictionary<string, string?>(metadata, StringComparer.Ordinal);
        }

        public bool Remove(string recipeHash)
        {
            if (!_entries.TryRemove(recipeHash, out _))
                return false;
            MergeAndSaveToDisk(upserts: null, removals: new[] { recipeHash });
            return true;
        }

        /// <summary>
        /// Coalesces concurrent execution requests for the same key using
        /// LazyThreadSafetyMode.ExecutionAndPublication so work() runs strictly once.
        /// </summary>
        public async Task RunCoalescedAsync(string key, Func<Task> work)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                await work().ConfigureAwait(false);
                return;
            }

            var lazy = _inFlight.GetOrAdd(
                key,
                _ => new Lazy<Task>(work, LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                await lazy.Value.ConfigureAwait(false);
            }
            finally
            {
                _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, lazy));
            }
        }

        public int Count => _entries.Count;

        private void LoadFromDiskLocked()
        {
            WithCrossProcessMutex(() =>
            {
                try
                {
                    if (!File.Exists(_filePath))
                        return;
                    var json = File.ReadAllText(_filePath);
                    var items = JsonSerializer.Deserialize<List<CachedMediaEntry>>(json);
                    if (items == null)
                        return;
                    foreach (var item in items)
                    {
                        if (!string.IsNullOrWhiteSpace(item.RecipeHash) && item.Token != null)
                        {
                            _entries.AddOrUpdate(
                                item.RecipeHash,
                                item,
                                (_, existing) => item.CachedAtUtc >= existing.CachedAtUtc ? item : existing);
                        }
                    }
                }
                catch
                {
                }
            });
        }

        private void MergeAndSaveToDisk(
            IReadOnlyList<CachedMediaEntry>? upserts,
            IReadOnlyList<string>? removals)
        {
            WithCrossProcessMutex(() =>
            {
                try
                {
                    var dir = Path.GetDirectoryName(_filePath);
                    if (!string.IsNullOrWhiteSpace(dir))
                        Directory.CreateDirectory(dir);

                    var merged = new Dictionary<string, CachedMediaEntry>(StringComparer.Ordinal);
                    if (File.Exists(_filePath))
                    {
                        try
                        {
                            var existingJson = File.ReadAllText(_filePath);
                            var existingItems = JsonSerializer.Deserialize<List<CachedMediaEntry>>(existingJson);
                            if (existingItems != null)
                            {
                                foreach (var item in existingItems)
                                {
                                    if (!string.IsNullOrWhiteSpace(item.RecipeHash) && item.Token != null)
                                        merged[item.RecipeHash] = item;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }

                    if (removals != null)
                    {
                        foreach (var r in removals)
                            merged.Remove(r);
                    }

                    if (upserts != null)
                    {
                        foreach (var u in upserts)
                            merged[u.RecipeHash] = u;
                    }

                    foreach (var kvp in merged)
                    {
                        _entries.TryAdd(kvp.Key, kvp.Value);
                    }

                    var json = JsonSerializer.Serialize(new List<CachedMediaEntry>(merged.Values), new JsonSerializerOptions
                    {
                        WriteIndented = true,
                    });
                    var tmpPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, _filePath, overwrite: true);
                }
                catch
                {
                }
            });
        }

        private void WithCrossProcessMutex(Action action)
        {
            lock (_ioLock)
            {
                using var mutex = new Mutex(initiallyOwned: false, name: _mutexName);
                bool acquired = false;
                try
                {
                    try
                    {
                        acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                    }
                    catch (AbandonedMutexException)
                    {
                        acquired = true;
                    }

                    if (!acquired)
                        return;

                    action();
                }
                finally
                {
                    if (acquired)
                    {
                        try { mutex.ReleaseMutex(); } catch { }
                    }
                }
            }
        }
    }
}
