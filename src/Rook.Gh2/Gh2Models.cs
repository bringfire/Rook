using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rook.Gh2
{
    public static class Gh2Json
    {
        public static readonly JsonSerializerOptions Options = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

        public static int Utf8ByteCount(string value) => Encoding.UTF8.GetByteCount(value);

        public static string ComputeSha256Hex(string value)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }

    public sealed record Gh2Result(int StatusCode, string ResponseJson);

    public sealed record Gh2ErrorPayload(
        string Error,
        string Message,
        bool Changed,
        string NextAction,
        string? OperationId = null,
        object? Details = null);

    public sealed record Gh2IndeterminateErrorPayload(
        string Error,
        string Message,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] bool? Changed,
        string NextAction,
        string? OperationId = null,
        object? Details = null);

    public static class Gh2Responses
    {
        public const int DefaultMaxBytes = 262_144;
        public const int MinMaxBytes = 4_096;
        public const int MaxAllowedBytes = 900_000;
        public const int DefaultTimeoutMs = 30_000;
        public const int MinTimeoutMs = 100;
        public const int MaxTimeoutMs = 105_000;

        public static int NormalizeMaxBytes(int? requested, int nativeCapacityBytes)
        {
            var cap = Math.Min(MaxAllowedBytes, nativeCapacityBytes > 0 ? nativeCapacityBytes : MaxAllowedBytes);
            var target = requested ?? DefaultMaxBytes;
            if (target < MinMaxBytes) target = MinMaxBytes;
            if (target > cap) target = cap;
            return target;
        }

        public static int NormalizeTimeoutMs(int? requested)
        {
            var target = requested ?? DefaultTimeoutMs;
            if (target < MinTimeoutMs) target = MinTimeoutMs;
            if (target > MaxTimeoutMs) target = MaxTimeoutMs;
            return target;
        }

        public static Gh2Result Ok(object data, int statusCode = 200)
        {
            var envelope = new { success = true, data };
            return new Gh2Result(statusCode, Gh2Json.Serialize(envelope));
        }

        public static Gh2Result Error(
            int statusCode,
            string errorCode,
            string message,
            string nextAction,
            bool changed = false,
            string? operationId = null,
            object? details = null)
        {
            var payload = new Gh2ErrorPayload(errorCode, message, changed, nextAction, operationId, details);
            var envelope = new { success = false, data = payload };
            return new Gh2Result(statusCode, Gh2Json.Serialize(envelope));
        }

        public static Gh2Result ErrorIndeterminateChange(
            int statusCode,
            string errorCode,
            string message,
            string nextAction,
            string? operationId = null,
            object? details = null)
        {
            var payload = new Gh2IndeterminateErrorPayload(errorCode, message, null, nextAction, operationId, details);
            var envelope = new { success = false, data = payload };
            return new Gh2Result(statusCode, Gh2Json.Serialize(envelope));
        }

        /// <summary>
        /// Builds a cursor-paged JSON response where every serialized envelope (including
        /// counts, nextCursor, and serializedUtf8Bytes) is strictly &lt;= maxBytes.
        /// Returns 413 response_item_exceeds_byte_budget if the first item alone cannot fit.
        /// </summary>
        public static Gh2Result BuildPagedEnvelope<TItem>(
            int maxBytes,
            IReadOnlyList<TItem> items,
            int startOffset,
            string hostGenerationId,
            string cursorKind,
            string versionKey,
            string filterHash,
            Func<IReadOnlyList<TItem>, int, int, string?, int, Dictionary<string, object?>> buildData)
            => BuildPagedEnvelopeWindow(
                maxBytes,
                items,
                sliceBaseOffset: 0,
                totalItemCount: items.Count,
                startOffset,
                hostGenerationId,
                cursorKind,
                versionKey,
                filterHash,
                buildData);

        /// <summary>
        /// Builds a cursor-paged JSON response from a pre-sliced window [sliceBaseOffset .. sliceBaseOffset + windowItems.Count)
        /// of a larger collection of size totalItemCount, keeping the serialized envelope strictly &lt;= maxBytes.
        /// </summary>
        public static Gh2Result BuildPagedEnvelopeWindow<TItem>(
            int maxBytes,
            IReadOnlyList<TItem> windowItems,
            int sliceBaseOffset,
            int totalItemCount,
            int startOffset,
            string hostGenerationId,
            string cursorKind,
            string versionKey,
            string filterHash,
            Func<IReadOnlyList<TItem>, int, int, string?, int, Dictionary<string, object?>> buildData)
        {
            if (sliceBaseOffset < 0 || totalItemCount < 0 || startOffset < 0 || startOffset > totalItemCount)
            {
                return Error(
                    409,
                    "stale_cursor",
                    $"Cursor offset {startOffset} is out of range for {totalItemCount} item(s).",
                    "Re-run the query without a cursor to start from offset 0.");
            }

            var windowEnd = Math.Min(totalItemCount, sliceBaseOffset + windowItems.Count);
            if (startOffset < totalItemCount && (startOffset < sliceBaseOffset || startOffset >= windowEnd))
            {
                return Error(
                    409,
                    "stale_cursor",
                    $"Cursor offset {startOffset} is outside window [{sliceBaseOffset}..{windowEnd}).",
                    "Re-run the query without a cursor to start from offset 0.");
            }

            var included = new List<TItem>();
            for (var i = startOffset; i < windowEnd; i++)
            {
                var candidate = windowItems[i - sliceBaseOffset];
                included.Add(candidate);

                var nextOffset = i + 1;
                var nextCursor = nextOffset < totalItemCount
                    ? Gh2Cursor.Encode(new Gh2CursorToken(hostGenerationId, cursorKind, versionKey, filterHash, nextOffset))
                    : null;
                var remaining = totalItemCount - nextOffset;

                var candidateJson = MeasureEnvelope(buildData(included, remaining, included.Count, nextCursor, 0), buildData, included, remaining, nextCursor);
                if (Gh2Json.Utf8ByteCount(candidateJson) > maxBytes)
                {
                    included.RemoveAt(included.Count - 1);
                    if (included.Count == 0)
                    {
                        return Error(
                            413,
                            "response_item_exceeds_byte_budget",
                            $"Single item at offset {i} exceeds max_bytes={maxBytes}.",
                            $"Raise max_bytes up to {MaxAllowedBytes}, lower max_items_per_twig, or narrow filters/selectors.");
                    }

                    var finalNextOffset = startOffset + included.Count;
                    var finalCursor = finalNextOffset < totalItemCount
                        ? Gh2Cursor.Encode(new Gh2CursorToken(hostGenerationId, cursorKind, versionKey, filterHash, finalNextOffset))
                        : null;
                    var finalRemaining = totalItemCount - finalNextOffset;
                    var finalJson = MeasureEnvelope(buildData(included, finalRemaining, included.Count, finalCursor, 0), buildData, included, finalRemaining, finalCursor);
                    return new Gh2Result(200, finalJson);
                }
            }

            var endNextOffset = startOffset + included.Count;
            var endRemaining = Math.Max(0, totalItemCount - endNextOffset);
            var endCursor = endNextOffset < totalItemCount
                ? Gh2Cursor.Encode(new Gh2CursorToken(hostGenerationId, cursorKind, versionKey, filterHash, endNextOffset))
                : null;
            var completeJson = MeasureEnvelope(buildData(included, endRemaining, included.Count, endCursor, 0), buildData, included, endRemaining, endCursor);
            if (Gh2Json.Utf8ByteCount(completeJson) > maxBytes)
            {
                return Error(
                    413,
                    "response_item_exceeds_byte_budget",
                    $"Response envelope ({Gh2Json.Utf8ByteCount(completeJson)} bytes) exceeds max_bytes={maxBytes}.",
                    $"Raise max_bytes up to {MaxAllowedBytes} or omit heavy optional sections.");
            }
            return new Gh2Result(200, completeJson);
        }

        private static string MeasureEnvelope<TItem>(
            Dictionary<string, object?> _,
            Func<IReadOnlyList<TItem>, int, int, string?, int, Dictionary<string, object?>> buildData,
            IReadOnlyList<TItem> included,
            int remaining,
            string? nextCursor)
        {
            var pass1 = Gh2Json.Serialize(new { success = true, data = buildData(included, remaining, included.Count, nextCursor, 0) });
            var len1 = Gh2Json.Utf8ByteCount(pass1);
            var pass2 = Gh2Json.Serialize(new { success = true, data = buildData(included, remaining, included.Count, nextCursor, len1) });
            var len2 = Gh2Json.Utf8ByteCount(pass2);
            if (len2 == len1)
            {
                return pass2;
            }
            return Gh2Json.Serialize(new { success = true, data = buildData(included, remaining, included.Count, nextCursor, len2) });
        }
    }

    public sealed record Gh2CursorToken(
        string HostGenerationId,
        string Kind,
        string VersionKey,
        string FilterHash,
        int Offset);

    public static class Gh2Cursor
    {
        public static string Encode(Gh2CursorToken token)
        {
            var json = Gh2Json.Serialize(token);
            var bytes = Encoding.UTF8.GetBytes(json);
            return Convert.ToBase64String(bytes)
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        public static bool TryDecodeAndValidate(
            string? cursor,
            string expectedHostGenerationId,
            string expectedKind,
            string expectedVersionKey,
            string expectedFilterHash,
            out Gh2CursorToken? token,
            out string? refusalReason)
        {
            token = null;
            refusalReason = null;

            if (string.IsNullOrWhiteSpace(cursor))
            {
                token = new Gh2CursorToken(expectedHostGenerationId, expectedKind, expectedVersionKey, expectedFilterHash, 0);
                return true;
            }

            try
            {
                var padded = cursor.Replace('-', '+').Replace('_', '/');
                switch (padded.Length % 4)
                {
                    case 2: padded += "=="; break;
                    case 3: padded += "="; break;
                }
                var bytes = Convert.FromBase64String(padded);
                var parsed = JsonSerializer.Deserialize<Gh2CursorToken>(bytes, Gh2Json.Options);
                if (parsed == null)
                {
                    refusalReason = "Malformed cursor payload.";
                    return false;
                }

                if (!string.Equals(parsed.HostGenerationId, expectedHostGenerationId, StringComparison.Ordinal))
                {
                    refusalReason = "Cursor was created on a different Rhino host generation.";
                    return false;
                }

                if (!string.Equals(parsed.Kind, expectedKind, StringComparison.Ordinal))
                {
                    refusalReason = $"Cursor kind '{parsed.Kind}' does not match '{expectedKind}'.";
                    return false;
                }

                if (!string.Equals(parsed.VersionKey, expectedVersionKey, StringComparison.Ordinal))
                {
                    refusalReason = "Document or catalogue state has changed since the cursor was issued.";
                    return false;
                }

                if (!string.Equals(parsed.FilterHash, expectedFilterHash, StringComparison.Ordinal))
                {
                    refusalReason = "Query selectors or filters differ from the cursor's original query.";
                    return false;
                }

                if (parsed.Offset < 0)
                {
                    refusalReason = "Cursor offset is negative.";
                    return false;
                }

                token = parsed;
                return true;
            }
            catch (Exception ex)
            {
                refusalReason = $"Invalid cursor encoding: {ex.Message}";
                return false;
            }
        }
    }

    /// <summary>
    /// Single shared wall-clock deadline threaded across UI-thread acquisition,
    /// solve execution, and post-solve checks so timeouts never stack.
    /// </summary>
    public sealed class Gh2Deadline
    {
        private readonly Stopwatch _stopwatch;

        private Gh2Deadline(int totalTimeoutMs, Stopwatch stopwatch)
        {
            TotalTimeoutMs = Math.Max(1, totalTimeoutMs);
            _stopwatch = stopwatch;
        }

        public int TotalTimeoutMs { get; }

        public int ElapsedMs => (int)Math.Min(int.MaxValue, _stopwatch.ElapsedMilliseconds);

        public int RemainingMs => Math.Max(0, TotalTimeoutMs - ElapsedMs);

        public bool IsExpired => RemainingMs <= 0;

        public int CapMs(int maxCapMs)
        {
            if (maxCapMs <= 0)
            {
                return 0;
            }
            return Math.Min(maxCapMs, RemainingMs);
        }

        public static Gh2Deadline Start(int totalTimeoutMs)
            => new(totalTimeoutMs, Stopwatch.StartNew());
    }

    public sealed record PersistedNullRhinoBinding(
        Guid ParamId,
        string PathStr,
        int LeafIndex,
        Guid RhinoId);

    public sealed record PersistedNullRhinoBindingLeaf(
        string PathStr,
        int LeafIndex,
        Guid RhinoId);

    public sealed record PersistedNullRhinoUndoDeltaEntry(
        string NodeKey,
        string? FallbackRecordKey,
        Guid ParamId,
        List<PersistedNullRhinoBindingLeaf> Before,
        List<PersistedNullRhinoBindingLeaf> After);

    /// <summary>
    /// Thread-safe shadow cache preserving per-leaf MetaData bindings for null leaves (e.g. TwigAllNulls
    /// or empty PersistentData after .ghz round-trip) so live Rhino Undo/Replace and reopen survive cleanly.
    /// </summary>
    public static class Gh2PreservedNullBindingStore
    {
        public const string PreservedNullBindingsCustomValueKey = "Rook.PreservedNullRhinoBindings.v1";
        public const string PreservedNullBindingUndoDeltasCustomValueKey = "Rook.PreservedNullRhinoUndoDeltas.v1";

        private static readonly object Sync = new();
        private static readonly Dictionary<(Guid RootDocId, Guid ParamId), Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>> ByDocParam = new();

        public static bool TryGet(Guid rootDocId, Guid paramId, string pathStr, int leafIndex, out object? meta)
        {
            meta = null;
            if (rootDocId == Guid.Empty || paramId == Guid.Empty)
            {
                return false;
            }
            lock (Sync)
            {
                if (ByDocParam.TryGetValue((rootDocId, paramId), out var entries) &&
                    entries.TryGetValue((pathStr, leafIndex), out var found))
                {
                    meta = found.Meta;
                    return true;
                }
            }
            return false;
        }

        public static List<(string PathStr, int LeafIndex, object Meta, Guid RhinoId)> GetEntriesForParam(Guid rootDocId, Guid paramId)
        {
            if (rootDocId == Guid.Empty || paramId == Guid.Empty)
            {
                return new List<(string, int, object, Guid)>();
            }
            lock (Sync)
            {
                if (!ByDocParam.TryGetValue((rootDocId, paramId), out var entries) || entries.Count == 0)
                {
                    return new List<(string, int, object, Guid)>();
                }
                return entries
                    .OrderBy(kv => kv.Key.PathStr, StringComparer.Ordinal)
                    .ThenBy(kv => kv.Key.LeafIndex)
                    .Select(kv => (kv.Key.PathStr, kv.Key.LeafIndex, kv.Value.Meta, kv.Value.RhinoId))
                    .ToList();
            }
        }

        public static Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> GetEntriesSnapshot(Guid rootDocId, Guid paramId)
        {
            if (rootDocId == Guid.Empty || paramId == Guid.Empty)
            {
                return new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>();
            }
            lock (Sync)
            {
                if (!ByDocParam.TryGetValue((rootDocId, paramId), out var entries) || entries.Count == 0)
                {
                    return new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>();
                }
                return new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(entries);
            }
        }

        public static List<Guid> GetBoundRhinoGuidsForDocument(Guid rootDocId, IReadOnlySet<Guid>? activeParamIds = null)
        {
            if (rootDocId == Guid.Empty)
            {
                return new List<Guid>();
            }
            lock (Sync)
            {
                var set = new HashSet<Guid>();
                foreach (var kv in ByDocParam)
                {
                    if (kv.Key.RootDocId == rootDocId &&
                        (activeParamIds == null || activeParamIds.Contains(kv.Key.ParamId)))
                    {
                        foreach (var e in kv.Value.Values)
                        {
                            if (e.RhinoId != Guid.Empty)
                            {
                                set.Add(e.RhinoId);
                            }
                        }
                    }
                }
                return set.ToList();
            }
        }

        public static void Set(Guid rootDocId, Guid paramId, Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)> entries)
        {
            if (rootDocId == Guid.Empty || paramId == Guid.Empty)
            {
                return;
            }
            lock (Sync)
            {
                if (entries.Count == 0)
                {
                    ByDocParam.Remove((rootDocId, paramId));
                }
                else
                {
                    ByDocParam[(rootDocId, paramId)] = new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>(entries);
                }
            }
        }

        public static void ClearParam(Guid rootDocId, Guid paramId)
        {
            if (rootDocId == Guid.Empty || paramId == Guid.Empty)
            {
                return;
            }
            lock (Sync)
            {
                ByDocParam.Remove((rootDocId, paramId));
            }
        }

        public static void ClearDocument(Guid rootDocId)
        {
            if (rootDocId == Guid.Empty)
            {
                return;
            }
            lock (Sync)
            {
                var toRemove = ByDocParam
                    .Where(kv => kv.Key.RootDocId == rootDocId)
                    .Select(kv => kv.Key)
                    .ToList();
                foreach (var k in toRemove)
                {
                    ByDocParam.Remove(k);
                }
            }
        }

        public static void ClearAll()
        {
            lock (Sync)
            {
                ByDocParam.Clear();
            }
        }

        public static List<PersistedNullRhinoBinding> ExportForDocument(Guid rootDocId, IReadOnlySet<Guid>? activeParamIds = null)
        {
            if (rootDocId == Guid.Empty)
            {
                return new List<PersistedNullRhinoBinding>();
            }
            lock (Sync)
            {
                var result = new List<PersistedNullRhinoBinding>();
                foreach (var kv in ByDocParam)
                {
                    if (kv.Key.RootDocId != rootDocId ||
                        (activeParamIds != null && !activeParamIds.Contains(kv.Key.ParamId)))
                    {
                        continue;
                    }
                    foreach (var entry in kv.Value)
                    {
                        if (entry.Value.RhinoId != Guid.Empty)
                        {
                            result.Add(new PersistedNullRhinoBinding(kv.Key.ParamId, entry.Key.PathStr, entry.Key.LeafIndex, entry.Value.RhinoId));
                        }
                    }
                }
                result.Sort((a, b) =>
                {
                    var cmp = a.ParamId.CompareTo(b.ParamId);
                    if (cmp != 0) return cmp;
                    cmp = string.CompareOrdinal(a.PathStr, b.PathStr);
                    if (cmp != 0) return cmp;
                    return a.LeafIndex.CompareTo(b.LeafIndex);
                });
                return result;
            }
        }

        public static string? SerializeDocumentBindings(Guid rootDocId, IReadOnlySet<Guid>? activeParamIds = null)
        {
            var list = ExportForDocument(rootDocId, activeParamIds);
            return list.Count == 0 ? null : Gh2Json.Serialize(list);
        }

        public static List<PersistedNullRhinoBinding> DeserializeBindings(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<PersistedNullRhinoBinding>();
            }
            try
            {
                var parsed = JsonSerializer.Deserialize<List<PersistedNullRhinoBinding>>(json, Gh2Json.Options);
                if (parsed == null || parsed.Count == 0)
                {
                    return new List<PersistedNullRhinoBinding>();
                }
                return parsed
                    .Where(b => b != null && b.ParamId != Guid.Empty && b.RhinoId != Guid.Empty && b.LeafIndex >= 0 && !string.IsNullOrWhiteSpace(b.PathStr))
                    .ToList();
            }
            catch
            {
                return new List<PersistedNullRhinoBinding>();
            }
        }

        public static string? SerializeUndoDeltas(IReadOnlyList<PersistedNullRhinoUndoDeltaEntry> entries)
        {
            if (entries == null || entries.Count == 0)
            {
                return null;
            }
            return Gh2Json.Serialize(entries);
        }

        public static List<PersistedNullRhinoUndoDeltaEntry> DeserializeUndoDeltas(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new List<PersistedNullRhinoUndoDeltaEntry>();
            }
            try
            {
                var parsed = JsonSerializer.Deserialize<List<PersistedNullRhinoUndoDeltaEntry>>(json, Gh2Json.Options);
                if (parsed == null || parsed.Count == 0)
                {
                    return new List<PersistedNullRhinoUndoDeltaEntry>();
                }
                return parsed
                    .Where(e => e != null &&
                                (!string.IsNullOrWhiteSpace(e.NodeKey) || !string.IsNullOrWhiteSpace(e.FallbackRecordKey)) &&
                                e.ParamId != Guid.Empty &&
                                e.Before != null &&
                                e.After != null)
                    .ToList();
            }
            catch
            {
                return new List<PersistedNullRhinoUndoDeltaEntry>();
            }
        }
    }

    /// <summary>
    /// O(1) bidirectional index from active Rhino object GUIDs to referencing root GH2 document identities
    /// so unrelated Rhino Add/Delete/Undelete events bypass GH2 document/parameter traversal cleanly.
    /// </summary>
    public static class Gh2BoundRhinoGuidIndex
    {
        private static readonly object Sync = new();
        private static readonly Dictionary<Guid, HashSet<Guid>> DocToGuids = new();
        private static readonly Dictionary<Guid, HashSet<Guid>> GuidToDocs = new();

        public static void SetDocumentBindings(Guid rootDocId, IEnumerable<Guid> rhinoGuids)
        {
            if (rootDocId == Guid.Empty)
            {
                return;
            }

            var nextSet = new HashSet<Guid>(rhinoGuids.Where(g => g != Guid.Empty));
            lock (Sync)
            {
                if (DocToGuids.TryGetValue(rootDocId, out var oldSet))
                {
                    foreach (var oldGuid in oldSet)
                    {
                        if (!nextSet.Contains(oldGuid) && GuidToDocs.TryGetValue(oldGuid, out var docs))
                        {
                            docs.Remove(rootDocId);
                            if (docs.Count == 0)
                            {
                                GuidToDocs.Remove(oldGuid);
                            }
                        }
                    }
                }

                if (nextSet.Count == 0)
                {
                    DocToGuids.Remove(rootDocId);
                    return;
                }

                DocToGuids[rootDocId] = nextSet;
                foreach (var g in nextSet)
                {
                    if (!GuidToDocs.TryGetValue(g, out var docs))
                    {
                        docs = new HashSet<Guid>();
                        GuidToDocs[g] = docs;
                    }
                    docs.Add(rootDocId);
                }
            }
        }

        public static void RemoveDocument(Guid rootDocId)
        {
            if (rootDocId == Guid.Empty)
            {
                return;
            }
            lock (Sync)
            {
                if (!DocToGuids.Remove(rootDocId, out var oldSet))
                {
                    return;
                }
                foreach (var g in oldSet)
                {
                    if (GuidToDocs.TryGetValue(g, out var docs))
                    {
                        docs.Remove(rootDocId);
                        if (docs.Count == 0)
                        {
                            GuidToDocs.Remove(g);
                        }
                    }
                }
            }
        }

        public static void ClearAll()
        {
            lock (Sync)
            {
                DocToGuids.Clear();
                GuidToDocs.Clear();
            }
        }

        public static bool TryGetDocsReferencing(Guid rhinoGuid, out List<Guid> rootDocIds)
        {
            rootDocIds = null!;
            if (rhinoGuid == Guid.Empty)
            {
                return false;
            }
            lock (Sync)
            {
                if (!GuidToDocs.TryGetValue(rhinoGuid, out var docs) || docs.Count == 0)
                {
                    return false;
                }
                rootDocIds = docs.ToList();
                return true;
            }
        }
    }
}
