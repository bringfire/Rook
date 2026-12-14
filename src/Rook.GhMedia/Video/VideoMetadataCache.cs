using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Video
{
    internal sealed record VideoProbeAndHashResult(
        string FullPath,
        string Sha256,
        VideoProbeResult Probe,
        string? PosterPath);

    /// <summary>
    /// Waiter-isolated shared async probe &amp; full streaming SHA-256 verification cache.
    /// Operations are published into the active table before starting so finally ALWAYS removes
    /// the exact inserted entry, and cascade waiters recover transparently if an earlier UI
    /// waiter drops out before execution starts waiting.
    /// </summary>
    internal sealed class VideoMetadataCache : IDisposable
    {
        public static VideoMetadataCache Shared { get; } = new();

        private sealed record OperationKey(string NormalizedPath, long Length, long LastWriteTicks, Guid CoalescingScopeId);

        internal sealed class SharedProbeHandle
        {
            private readonly VideoMetadataCache _cache;
            private readonly string _validatedFullPath;
            private readonly bool _generatePoster;
            private readonly SharedProbeOperation _op;

            internal SharedProbeHandle(
                VideoMetadataCache cache,
                string validatedFullPath,
                bool generatePoster,
                SharedProbeOperation op)
            {
                _cache = cache;
                _validatedFullPath = validatedFullPath;
                _generatePoster = generatePoster;
                _op = op;
            }

            public async Task<VideoProbeAndHashResult> WaitAsync(CancellationToken waiterCt)
            {
                try
                {
                    return await _op.WaitAsync(waiterCt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!waiterCt.IsCancellationRequested)
                {
                    // An earlier sole UI waiter dropped out in the window before this cascade waiter registered;
                    // transparently start/join a fresh operation for this waiter instead of failing Run.
                    return await _cache.VerifyProbeAndPosterAsync(
                        _validatedFullPath,
                        _generatePoster,
                        waiterCt,
                        coalescingScopeId: Guid.NewGuid()).ConfigureAwait(false);
                }
            }
        }

        internal sealed class SharedProbeOperation
        {
            private readonly object _lock = new();
            private readonly CancellationTokenSource _lifetimeCts = new();
            private Task<VideoProbeAndHashResult>? _task;
            private int _activeWaiters;
            private bool _completed;

            public Task<VideoProbeAndHashResult> EnsureStarted(Func<CancellationToken, Task<VideoProbeAndHashResult>> starter)
            {
                lock (_lock)
                {
                    _task ??= starter(_lifetimeCts.Token);
                    return _task;
                }
            }

            public async Task<VideoProbeAndHashResult> WaitAsync(CancellationToken waiterCt)
            {
                Task<VideoProbeAndHashResult>? task;
                lock (_lock)
                {
                    if (_task == null)
                        throw new InvalidOperationException("SharedProbeOperation was awaited before starting.");
                    if (_lifetimeCts.IsCancellationRequested && !_completed)
                        throw new OperationCanceledException("SharedProbeOperation was cancelled before waiter attached.");
                    _activeWaiters++;
                    task = _task;
                }

                try
                {
                    return await task.WaitAsync(waiterCt).ConfigureAwait(false);
                }
                finally
                {
                    bool shouldCancel = false;
                    lock (_lock)
                    {
                        _activeWaiters--;
                        if (_activeWaiters <= 0 && !_completed)
                            shouldCancel = true;
                    }
                    if (shouldCancel)
                    {
                        try { _lifetimeCts.Cancel(); } catch { }
                    }
                }
            }

            public void MarkCompleted()
            {
                lock (_lock) { _completed = true; }
            }
        }

        private readonly ConcurrentDictionary<OperationKey, SharedProbeOperation> _inFlight = new();
        private volatile bool _disposed;

        internal int InFlightCount => _inFlight.Count;
        internal Func<string, CancellationToken, Task<VideoProbeAndHashResult>>? TestProbeOverride { get; set; }

        public SharedProbeHandle StartVerifyProbeAndPoster(
            string validatedFullPath,
            bool generatePoster,
            Guid coalescingScopeId)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(VideoMetadataCache));

            var info = new FileInfo(validatedFullPath);
            if (!info.Exists || info.Length <= 0)
                throw new FileNotFoundException($"Video file not found or empty: '{validatedFullPath}'.", validatedFullPath);

            var key = new OperationKey(
                validatedFullPath.ToLowerInvariant(),
                info.Length,
                info.LastWriteTimeUtc.Ticks,
                coalescingScopeId);

            var op = _inFlight.GetOrAdd(key, _ => new SharedProbeOperation());
            op.EnsureStarted(innerCt => ExecuteProbeAndHashAsync(key, op, validatedFullPath, generatePoster, innerCt));

            return new SharedProbeHandle(this, validatedFullPath, generatePoster, op);
        }

        public Task<VideoProbeAndHashResult> VerifyProbeAndPosterAsync(
            string validatedFullPath,
            bool generatePoster,
            CancellationToken ct,
            Guid? coalescingScopeId = null)
        {
            ct.ThrowIfCancellationRequested();
            var handle = StartVerifyProbeAndPoster(validatedFullPath, generatePoster, coalescingScopeId ?? Guid.NewGuid());
            return handle.WaitAsync(ct);
        }

        private async Task<VideoProbeAndHashResult> ExecuteProbeAndHashAsync(
            OperationKey key,
            SharedProbeOperation op,
            string fullPath,
            bool generatePoster,
            CancellationToken ct)
        {
            try
            {
                if (TestProbeOverride != null)
                {
                    var overridden = await TestProbeOverride(fullPath, ct).ConfigureAwait(false);
                    op.MarkCompleted();
                    return overridden;
                }

                using var heldRead = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var sha256 = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(heldRead, ct).ConfigureAwait(false);
                var probe = await FfmpegVideoService.ProbeAsync(fullPath, ct).ConfigureAwait(false);

                string? posterPath = null;
                if (generatePoster)
                {
                    var posterKey = $"poster_{sha256[..16]}";
                    var framesDir = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "frames");
                    var existingPoster = FfmpegVideoService.ResolveSafeChildPath(framesDir, $"{FfmpegVideoService.HashKeyForPath(posterKey)}.png");
                    if (File.Exists(existingPoster) && new FileInfo(existingPoster).Length > 0)
                    {
                        posterPath = existingPoster;
                    }
                    else
                    {
                        try
                        {
                            var previewRes = await FfmpegVideoService.ExtractPreviewPngAsync(
                                fullPath,
                                probe,
                                VideoExtractMode.Normalized,
                                0.0,
                                posterKey,
                                ct).ConfigureAwait(false);
                            posterPath = previewRes.CachedPreviewPngPath;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch
                        {
                            posterPath = null;
                        }
                    }
                }

                op.MarkCompleted();
                return new VideoProbeAndHashResult(fullPath, sha256, probe, posterPath);
            }
            finally
            {
                _inFlight.TryRemove(new KeyValuePair<OperationKey, SharedProbeOperation>(key, op));
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _inFlight.Clear();
        }
    }
}
