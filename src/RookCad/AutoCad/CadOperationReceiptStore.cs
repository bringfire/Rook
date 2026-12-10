using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal sealed class CadOperationReceiptStore
    {
        public const int RetainedCapacity = 256;
        public static readonly TimeSpan RetentionTtl = TimeSpan.FromMinutes(15);

        private static readonly JsonSerializerOptions FingerprintJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        };

        private readonly object sync = new object();
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly LinkedList<string> completedLru = new LinkedList<string>();
        private readonly Func<DateTimeOffset> clock;

        public CadOperationReceiptStore()
            : this(() => DateTimeOffset.UtcNow)
        {
        }

        internal CadOperationReceiptStore(Func<DateTimeOffset> clock)
        {
            this.clock = clock ?? throw new ArgumentNullException(nameof(clock));
            HostSessionId = Guid.NewGuid().ToString("D");
        }

        public string HostSessionId { get; }

        internal enum ReservationStatus
        {
            Reserved,
            Replay,
            InFlight,
            Conflict,
        }

        internal sealed class ReservationResult
        {
            public ReservationStatus Status { get; init; }

            public string OperationId { get; init; } = string.Empty;

            public CadApiResponse? ImmediateResponse { get; init; }
        }

        private sealed class Entry
        {
            public string OperationId { get; init; } = string.Empty;

            public string Op { get; init; } = string.Empty;

            public string Fingerprint { get; init; } = string.Empty;

            public string State { get; set; } = "queued";

            public string Outcome { get; set; } = "not_started";

            public bool Retryable { get; set; }

            public int HttpStatus { get; set; } = 202;

            public string? ErrorCode { get; set; }

            public string? Message { get; set; }

            public string? ResultSummary { get; set; }

            public DateTimeOffset StartedUtc { get; set; }

            public DateTimeOffset UpdatedUtc { get; set; }

            public DateTimeOffset? CompletedUtc { get; set; }

            public DateTimeOffset? ExpiresUtc { get; set; }

            public CadApiResponse? CachedResponse { get; set; }

            public LinkedListNode<string>? CompletedNode { get; set; }

            public bool IsActive =>
                string.Equals(State, "queued", StringComparison.Ordinal) ||
                string.Equals(State, "running", StringComparison.Ordinal);
        }

        public static string ComputeFingerprint(string op, object canonicalParams)
        {
            var payload = new
            {
                op,
                parameters = canonicalParams,
            };
            var json = JsonSerializer.Serialize(payload, FingerprintJsonOptions);
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(json));
            return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
        }

        public ReservationResult ReserveOrLookup(string op, string? requestedOperationId, string fingerprint)
        {
            var operationId = string.IsNullOrWhiteSpace(requestedOperationId)
                ? Guid.NewGuid().ToString("N")
                : requestedOperationId!.Trim();
            var now = clock();

            lock (sync)
            {
                PruneExpiredLocked(now);

                if (entries.TryGetValue(operationId, out var existing))
                {
                    if (!string.Equals(existing.Op, op, StringComparison.Ordinal) ||
                        !string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal))
                    {
                        return new ReservationResult
                        {
                            Status = ReservationStatus.Conflict,
                            OperationId = operationId,
                            ImmediateResponse = CadApiResponse.Fail(
                                CadErrorCode.OperationIdConflict,
                                $"Operation ID '{operationId}' was already used with a different operation or request parameters in this session.",
                                409,
                                retryable: false,
                                outcome: "not_started",
                                operationId: operationId,
                                hostSessionId: HostSessionId,
                                recommendedNextStep: "Reuse the exact original request parameters or supply a fresh operationId."),
                        };
                    }

                    if (existing.IsActive)
                    {
                        return new ReservationResult
                        {
                            Status = ReservationStatus.InFlight,
                            OperationId = operationId,
                            ImmediateResponse = CadApiResponse.Fail(
                                CadErrorCode.OperationInFlight,
                                $"CAD operation '{op}' with operationId '{operationId}' is currently {existing.State} on the AutoCAD UI thread.",
                                504,
                                retryable: false,
                                outcome: "indeterminate",
                                operationId: operationId,
                                hostSessionId: HostSessionId,
                                recommendedNextStep: "Do NOT retry immediately; poll rookcad_operation_receipt with operationId to inspect completion."),
                        };
                    }

                    if (!existing.IsActive)
                    {
                        TouchCompletedLocked(existing);
                    }

                    return new ReservationResult
                    {
                        Status = ReservationStatus.Replay,
                        OperationId = operationId,
                        ImmediateResponse = existing.CachedResponse
                            ?? CadApiResponse.Fail(
                                CadErrorCode.InternalError,
                                $"Receipt '{operationId}' is completed without a cached response.",
                                500,
                                retryable: false,
                                outcome: existing.Outcome,
                                operationId: operationId,
                                hostSessionId: HostSessionId),
                    };
                }

                var entry = new Entry
                {
                    OperationId = operationId,
                    Op = op,
                    Fingerprint = fingerprint,
                    State = "queued",
                    Outcome = "indeterminate",
                    Retryable = false,
                    HttpStatus = 504,
                    StartedUtc = now,
                    UpdatedUtc = now,
                };
                entries[operationId] = entry;

                return new ReservationResult
                {
                    Status = ReservationStatus.Reserved,
                    OperationId = operationId,
                };
            }
        }

        public void MarkRunning(string operationId)
        {
            var now = clock();
            lock (sync)
            {
                if (!entries.TryGetValue(operationId, out var entry))
                {
                    return;
                }

                entry.State = "running";
                entry.Outcome = "indeterminate";
                entry.Retryable = false;
                entry.HttpStatus = 504;
                entry.UpdatedUtc = now;
            }
        }

        public void ReleaseNotStarted(string operationId)
        {
            lock (sync)
            {
                if (!entries.TryGetValue(operationId, out var entry))
                {
                    return;
                }

                if (string.Equals(entry.State, "queued", StringComparison.Ordinal))
                {
                    if (entry.CompletedNode != null)
                    {
                        completedLru.Remove(entry.CompletedNode);
                        entry.CompletedNode = null;
                    }

                    entries.Remove(operationId);
                }
            }
        }

        public void CompleteSuccess(string operationId, CadApiResponse response, string resultSummary)
        {
            var now = clock();
            lock (sync)
            {
                if (!entries.TryGetValue(operationId, out var entry))
                {
                    return;
                }

                entry.State = "committed";
                entry.Outcome = "committed";
                entry.Retryable = false;
                entry.HttpStatus = response.HttpStatus;
                entry.ErrorCode = null;
                entry.Message = null;
                entry.ResultSummary = TruncateReceiptText(resultSummary, 512);
                entry.UpdatedUtc = now;
                entry.CompletedUtc = now;
                entry.ExpiresUtc = now.Add(RetentionTtl);
                entry.CachedResponse = response;

                TrackCompletedLocked(entry);
                PruneExpiredAndOverflowLocked(now);
            }
        }

        public void CompleteFailure(
            string operationId,
            CadApiResponse response,
            string errorCode,
            string outcome,
            string? resultSummary = null)
        {
            var now = clock();
            lock (sync)
            {
                if (!entries.TryGetValue(operationId, out var entry))
                {
                    return;
                }

                var policy = response.ErrorCode.GetErrorPolicy();
                var boundedMessage = TruncateReceiptText(response.Message, 1024) ?? string.Empty;
                var boundedDetails = BoundReceiptDetails(response.Data);
                var boundedSurviving = BoundSurvivingPaths(response.SurvivingPaths);
                var boundedResponse = CadApiResponse.Fail(
                    response.ErrorCode,
                    boundedMessage,
                    response.HttpStatus,
                    details: boundedDetails,
                    retryable: response.Retryable ?? policy.Retryable,
                    outcome: outcome,
                    operationId: response.OperationId ?? entry.OperationId,
                    hostSessionId: response.HostSessionId ?? HostSessionId,
                    autocadErrorStatus: response.AutocadErrorStatus,
                    recommendedNextStep: TruncateReceiptText(response.RecommendedNextStep, 512),
                    survivingPaths: boundedSurviving);
                entry.State = "failed";
                entry.Outcome = outcome;
                entry.Retryable = boundedResponse.Retryable ?? policy.Retryable;
                entry.HttpStatus = response.HttpStatus;
                entry.ErrorCode = errorCode;
                entry.Message = boundedMessage;
                entry.ResultSummary = TruncateReceiptText(resultSummary ?? boundedMessage, 512);
                entry.UpdatedUtc = now;
                entry.CompletedUtc = now;
                entry.ExpiresUtc = now.Add(RetentionTtl);
                entry.CachedResponse = boundedResponse;

                TrackCompletedLocked(entry);
                PruneExpiredAndOverflowLocked(now);
            }
        }

        public CadApiResponse Lookup(string? operationId)
        {
            var now = clock();
            lock (sync)
            {
                PruneExpiredLocked(now);

                if (string.IsNullOrWhiteSpace(operationId))
                {
                    var items = new List<CadOperationReceiptSummaryItem>();
                    var activeCount = 0;
                    var completedCount = 0;

                    var ordered = new List<Entry>(entries.Values);
                    ordered.Sort((a, b) => b.UpdatedUtc.CompareTo(a.UpdatedUtc));

                    foreach (var e in ordered)
                    {
                        if (e.IsActive)
                        {
                            activeCount++;
                        }
                        else
                        {
                            completedCount++;
                        }

                        items.Add(new CadOperationReceiptSummaryItem
                        {
                            OperationId = e.OperationId,
                            Op = e.Op,
                            State = e.State,
                            Outcome = e.Outcome,
                            ErrorCode = e.ErrorCode,
                            UpdatedUtc = e.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture),
                            ResultSummary = e.ResultSummary,
                        });
                    }

                    return CadApiResponse.Ok(new CadOperationReceiptListResponse
                    {
                        HostSessionId = HostSessionId,
                        Kept = RetainedCapacity,
                        RetainedTtlSeconds = (int)RetentionTtl.TotalSeconds,
                        ActiveCount = activeCount,
                        CompletedCount = completedCount,
                        Receipts = items,
                    });
                }

                var key = operationId!.Trim();
                if (!entries.TryGetValue(key, out var found))
                {
                    var boundedKey = TruncateReceiptText(key, 128);
                    return CadApiResponse.Fail(
                        CadErrorCode.OperationReceiptNotFound,
                        $"No receipt for operationId '{boundedKey}' exists in AutoCAD session '{HostSessionId}'.",
                        404,
                        retryable: false,
                        outcome: "unknown_or_expired",
                        operationId: key,
                        hostSessionId: HostSessionId,
                        recommendedNextStep:
                        "No receipt exists in this AutoCAD session (expired after 15 minutes or host restarted). " +
                        "Call rookcad_dwg_health / rookcad_xrefs to inspect host state before issuing a new operation.");
                }

                if (!found.IsActive)
                {
                    TouchCompletedLocked(found);
                }

                var policy = found.CachedResponse != null && !found.CachedResponse.Success
                    ? found.CachedResponse.ErrorCode.GetErrorPolicy()
                    : default;

                return CadApiResponse.Ok(new CadOperationReceiptResponse
                {
                    HostSessionId = HostSessionId,
                    OperationId = found.OperationId,
                    Op = found.Op,
                    State = found.State,
                    Outcome = found.Outcome,
                    Retryable = found.Retryable,
                    HttpStatus = found.HttpStatus,
                    ErrorCode = found.ErrorCode,
                    Message = found.Message,
                    StartedUtc = found.StartedUtc.ToString("O", CultureInfo.InvariantCulture),
                    UpdatedUtc = found.UpdatedUtc.ToString("O", CultureInfo.InvariantCulture),
                    CompletedUtc = found.CompletedUtc?.ToString("O", CultureInfo.InvariantCulture),
                    ExpiresUtc = found.ExpiresUtc?.ToString("O", CultureInfo.InvariantCulture),
                    RecommendedNextStep = found.CachedResponse?.Success == false
                        ? (found.CachedResponse.RecommendedNextStep ?? policy.RecommendedNextStep)
                        : found.CachedResponse?.RecommendedNextStep,
                    AutocadErrorStatus = found.CachedResponse?.AutocadErrorStatus,
                    Details = found.CachedResponse?.Success == false
                        ? found.CachedResponse.Data
                        : null,
                    SurvivingPaths = found.CachedResponse?.SurvivingPaths,
                    ResultData = found.CachedResponse?.Data,
                });
            }
        }

        private static object? BoundReceiptDetails(object? details)
        {
            if (details == null)
            {
                return null;
            }

            try
            {
                var json = JsonSerializer.Serialize(details, FingerprintJsonOptions);
                if (Encoding.UTF8.GetByteCount(json) <= 2048)
                {
                    return details;
                }

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var trimmed = new Dictionary<string, object?>();
                    foreach (var key in new[]
                    {
                        "operationIndex",
                        "op",
                        "handle",
                        "targetErrorCode",
                        "liveRhinoCommitted",
                        "rollbackIncomplete",
                        "documentSerialNumber",
                        "bundleId",
                        "manifestPath",
                        "failedFile",
                    })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var val))
                        {
                            trimmed[key] = JsonSerializer.Deserialize<object>(val.GetRawText(), FingerprintJsonOptions);
                        }
                    }

                    if (trimmed.Count > 0)
                    {
                        return trimmed;
                    }
                }
            }
            catch
            {
                // Best-effort details bounding.
            }

            return new Dictionary<string, object?> { ["truncated"] = true };
        }

        private static object? BoundSurvivingPaths(object? survivingPaths)
        {
            if (survivingPaths == null)
            {
                return null;
            }

            try
            {
                var json = JsonSerializer.Serialize(survivingPaths, FingerprintJsonOptions);
                if (Encoding.UTF8.GetByteCount(json) <= 4096)
                {
                    return survivingPaths;
                }

                using var doc = JsonDocument.Parse(json);
                var locator = new Dictionary<string, object?> { ["truncated"] = true };
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "manifestPath", "stageRoot", "totalPlanned", "publishedCount", "failedIndex", "manifestStale", "failedFile" })
                    {
                        if (doc.RootElement.TryGetProperty(key, out var val))
                        {
                            locator[key] = JsonSerializer.Deserialize<object>(val.GetRawText(), FingerprintJsonOptions);
                        }
                    }
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    locator["entryCount"] = doc.RootElement.GetArrayLength();
                    if (doc.RootElement.GetArrayLength() > 0)
                    {
                        locator["firstEntry"] = JsonSerializer.Deserialize<object>(doc.RootElement[0].GetRawText(), FingerprintJsonOptions);
                    }
                }

                return locator;
            }
            catch
            {
                return new Dictionary<string, object?> { ["truncated"] = true };
            }
        }

        private void TouchCompletedLocked(Entry entry)
        {
            if (entry.IsActive)
            {
                return;
            }

            if (entry.CompletedNode != null)
            {
                completedLru.Remove(entry.CompletedNode);
                entry.CompletedNode = completedLru.AddLast(entry.OperationId);
            }
        }

        internal static string? TruncateReceiptText(string? value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || value!.Length <= maxChars)
            {
                return value;
            }

            return value.Substring(0, maxChars) + "...";
        }

        private void TrackCompletedLocked(Entry entry)
        {
            if (entry.CompletedNode != null)
            {
                completedLru.Remove(entry.CompletedNode);
            }

            entry.CompletedNode = completedLru.AddLast(entry.OperationId);
        }

        private void PruneExpiredLocked(DateTimeOffset now)
        {
            var node = completedLru.First;
            while (node != null)
            {
                var next = node.Next;
                if (entries.TryGetValue(node.Value, out var entry) &&
                    !entry.IsActive &&
                    entry.ExpiresUtc.HasValue &&
                    entry.ExpiresUtc.Value <= now)
                {
                    completedLru.Remove(node);
                    entry.CompletedNode = null;
                    entries.Remove(node.Value);
                }

                node = next;
            }
        }

        private void PruneExpiredAndOverflowLocked(DateTimeOffset now)
        {
            PruneExpiredLocked(now);
            while (completedLru.Count > RetainedCapacity && completedLru.First != null)
            {
                var oldest = completedLru.First;
                completedLru.RemoveFirst();
                if (entries.TryGetValue(oldest.Value, out var entry))
                {
                    entry.CompletedNode = null;
                    if (!entry.IsActive)
                    {
                        entries.Remove(oldest.Value);
                    }
                }
            }
        }
    }
}
