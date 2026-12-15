using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rhino.Display;

namespace Rook.GhMedia.Client
{
    public readonly record struct CatalogSnapshotMeta(
        DateTimeOffset? FetchedUtc,
        bool IsFromLiveServer,
        bool IsStale,
        bool IsRefreshing,
        long RefreshGeneration);

    /// <summary>
    /// Thread-safe, non-blocking model &amp; Rhino display-mode catalog cache shared across
    /// Grasshopper picker controls and right-click component menus.
    /// Image and video catalogs use independent <see cref="CatalogCacheSlot{T}"/> instances
    /// so failures or refreshes on one catalog never clobber the other.
    /// </summary>
    public sealed class RookPickerCatalogService : IDisposable
    {
        public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(3);

        public static readonly IReadOnlyList<string> OfflineDisplayModes = new[]
        {
            "Wireframe",
            "Shaded",
            "Rendered",
            "Ghosted",
            "X-Ray",
            "Technical",
            "Artistic",
            "Pen",
            "Arctic",
            "Monochrome",
            "Raytraced",
        };

        private static readonly string[] CommonGeminiAspects =
        {
            "1:1", "1:4", "4:1", "1:8", "8:1",
            "2:3", "3:2", "3:4", "4:3", "4:5", "5:4",
            "9:16", "16:9", "21:9",
        };

        public static readonly IReadOnlyList<ImageModelInfoDto> OfflineImageModels = new ImageModelInfoDto[]
        {
            new("nano-banana-3", "gemini", "nano-banana-3", "Nano Banana 3 (Preferred)", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K", "8K" }, CommonGeminiAspects, new[] { "background", "output_format", "thinking_level" }, 8, IsPreferredAlias: true),
            new("nano-banana-3-layer-decomposition", "gemini", "nano-banana-3-layer-decomposition", "Nano Banana 3 Layers (Preferred)", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K" }, CommonGeminiAspects, new[] { "num_layers", "thinking_level" }, 0, IsPreferredAlias: true),
            new("auto", "fal", "auto", "Auto (Flux 2 / Nano Banana 2)", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K" }, new[] { "1:1", "4:3", "3:4", "16:9", "9:16" }, Array.Empty<string>(), 8, IsPreferredAlias: true),
            new("gemini-3.1-flash-image", "gemini", "nano-banana-2", "Nano Banana 2", ModelAvailabilityState.Unknown, null, new[] { "512", "1K", "2K", "4K" }, CommonGeminiAspects, Array.Empty<string>(), 8),
            new("gemini-3-pro-image", "gemini", "nano-banana-pro", "Nano Banana Pro", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K" }, CommonGeminiAspects, Array.Empty<string>(), 8),
            new("gemini-nano-banana-3", "gemini", "nano-banana-3", "Nano Banana 3", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K", "8K" }, CommonGeminiAspects, new[] { "background", "output_format", "thinking_level" }, 8),
            new("gemini-nano-banana-3/layer-decomposition", "gemini", "nano-banana-3-layer-decomposition", "Nano Banana 3 Layer Decomposition", ModelAvailabilityState.Unknown, null, new[] { "1K", "2K", "4K" }, CommonGeminiAspects, new[] { "num_layers", "thinking_level" }, 0),
            new("google/nano-banana-3/upsample", "fal", null, "Nano Banana 3 Upsample", ModelAvailabilityState.Unknown, null, new[] { "2K", "4K", "8K" }, Array.Empty<string>(), Array.Empty<string>(), 1),
            new("fal-ai/flux-2", "fal", null, "FLUX.2 (fal.ai)", ModelAvailabilityState.Unknown, null, new[] { "1K" }, new[] { "1:1", "4:3", "3:4", "16:9", "9:16" }, Array.Empty<string>(), 0),
            new("fal-ai/nano-banana-2", "fal", null, "Nano Banana 2 (fal.ai)", ModelAvailabilityState.Unknown, null, new[] { "0.5K", "1K", "2K", "4K" }, CommonGeminiAspects, Array.Empty<string>(), 8),
            new("fal-ai/flux/schnell", "fal", null, "FLUX.1 Schnell", ModelAvailabilityState.Unknown, null, new[] { "1K" }, new[] { "1:1", "4:3", "3:4", "16:9", "9:16" }, Array.Empty<string>(), 0),
            new("openai/gpt-image-2/edit", "fal", null, "GPT Image 2 Edit", ModelAvailabilityState.Unknown, null, new[] { "auto" }, new[] { "match_input_image" }, Array.Empty<string>(), 0),
            new("openai/gpt-image-2.6/flare", "fal", null, "GPT Image 2.6 Flare", ModelAvailabilityState.Unknown, null, Array.Empty<string>(), Array.Empty<string>(), new[] { "image_size" }, 0),
            new("openai/gpt-image-2.6/sunburst", "fal", null, "GPT Image 2.6 Sunburst", ModelAvailabilityState.Unknown, null, Array.Empty<string>(), Array.Empty<string>(), new[] { "image_size" }, 0),
        };

        public static readonly IReadOnlyList<VideoModelInfoDto> OfflineVideoModels = new VideoModelInfoDto[]
        {
            new("fal-ai/veo3.1/fast", "fal", null, "Veo 3.1 Fast (fal.ai)", null, ModelAvailabilityState.Unknown, null, new[] { "720p", "1080p", "4k" }, new[] { 4, 6, 8 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp" }, Array.Empty<string>(), new[] { "1080p", "4k" }, false, 0),
            new("omni", "gemini", "omni", "Gemini Omni (Preferred)", null, ModelAvailabilityState.Unknown, null, new[] { "360p", "720p", "1080p", "4k" }, new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp", "edit", "extend" }, new[] { "edit", "extend" }, Array.Empty<string>(), true, 10, IsPreferredAlias: true),
            new("gemini-omni-1.2-flash", "gemini", "omni", "Gemini Omni 1.2 Flash", null, ModelAvailabilityState.Unknown, null, new[] { "360p", "720p", "1080p", "4k" }, new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp", "edit", "extend" }, new[] { "edit", "extend" }, Array.Empty<string>(), true, 10),
            new("google/gemini-omni-flash/v1.2", "fal", "omni", "Gemini Omni Flash v1.2 (fal.ai)", null, ModelAvailabilityState.Unknown, null, new[] { "360p", "720p", "1080p", "4k" }, new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp", "edit", "extend" }, new[] { "edit", "extend" }, Array.Empty<string>(), true, 10),
            new("fal-ai/veo3.1/lite", "fal", null, "Veo 3.1 Lite (fal.ai)", null, ModelAvailabilityState.Unknown, null, new[] { "720p", "1080p" }, new[] { 4, 6, 8 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp" }, Array.Empty<string>(), new[] { "1080p" }, false, 0),
            new("vertex_ai/veo-3.1-fast-generate-001", "vertex_ai", null, "Vertex AI Veo 3.1 Fast", null, ModelAvailabilityState.Unknown, null, new[] { "720p", "1080p" }, new[] { 4, 6, 8 }, new[] { "16:9", "9:16" }, new[] { "t2v", "i2v", "interp" }, Array.Empty<string>(), new[] { "1080p", "reference_images" }, true, 3),
            new("fal-ai/kling-video/v3/standard/image-to-video", "fal", null, "Kling v3 Standard Image to Video", null, ModelAvailabilityState.Unknown, null, new[] { "auto" }, new[] { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "auto" }, new[] { "i2v", "interp" }, Array.Empty<string>(), Array.Empty<string>(), false, 0),
            new("bytedance/seedance-2.0/image-to-video", "fal", null, "Seedance 2.0 Image to Video", null, ModelAvailabilityState.Unknown, null, new[] { "480p", "720p", "1080p" }, new[] { 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "16:9", "9:16", "1:1", "4:3", "3:4", "21:9" }, new[] { "i2v", "interp" }, Array.Empty<string>(), Array.Empty<string>(), false, 0),
            new("fal-ai/pixverse/v6", "fal", null, "PixVerse v6 Text to Video", null, ModelAvailabilityState.Unknown, null, new[] { "360p", "540p", "720p", "1080p" }, Enumerable.Range(1, 15).ToArray(), new[] { "16:9", "9:16", "1:1", "4:3", "3:4", "2:3", "3:2", "21:9" }, new[] { "t2v" }, Array.Empty<string>(), Array.Empty<string>(), false, 0),
            new("fal-ai/wan/v2.7/text-to-video", "fal", null, "Wan 2.7 Text to Video", null, ModelAvailabilityState.Unknown, null, new[] { "720p", "1080p" }, new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 }, new[] { "16:9", "9:16", "1:1", "4:3", "3:4" }, new[] { "t2v" }, Array.Empty<string>(), Array.Empty<string>(), false, 0),
        };

        private sealed class CatalogCacheSlot<T>
        {
            public readonly object Sync = new();
            public IReadOnlyList<T> Items;
            public DateTimeOffset? FetchedUtc;
            public DateTimeOffset? NextRetryAllowedUtc;
            public int ConsecutiveFailures;
            public bool IsFromLiveServer;
            public bool IsStale;
            public long RefreshGeneration;
            public Task? InFlightRefresh;
            public CancellationTokenSource? InFlightCts;

            public CatalogCacheSlot(IReadOnlyList<T> fallbackItems)
            {
                Items = fallbackItems;
            }
        }

        private static readonly Lazy<RookPickerCatalogService> SharedLazy = new(() => new RookPickerCatalogService());
        public static RookPickerCatalogService Shared => SharedLazy.Value;

        private readonly Func<IRookMediaClient> _clientFactory;
        private readonly bool _ownsDefaultClient;
        private readonly Func<IReadOnlyList<string>> _displayModeProvider;
        private readonly Func<DateTimeOffset> _utcNow;
        private readonly TimeSpan _ttl;
        private readonly TimeSpan _timeout;
        private readonly CatalogCacheSlot<ImageModelInfoDto> _imageSlot;
        private readonly CatalogCacheSlot<VideoModelInfoDto> _videoSlot;
        private RookMediaHttpClient? _lazyOwnedClient;
        private bool _disposed;

        internal Func<IReadOnlyList<string>>? TestDisplayModesOverride { get; set; }

        public event EventHandler? ImageCatalogUpdated;
        public event EventHandler? VideoCatalogUpdated;

        public RookPickerCatalogService()
            : this(client: null, displayModeProvider: null, utcNow: null, ttl: null, timeout: null)
        {
        }

        internal RookPickerCatalogService(
            IRookMediaClient? client,
            Func<IReadOnlyList<string>>? displayModeProvider = null,
            Func<DateTimeOffset>? utcNow = null,
            TimeSpan? ttl = null,
            TimeSpan? timeout = null)
        {
            if (client != null)
            {
                _clientFactory = () => client;
                _ownsDefaultClient = false;
            }
            else
            {
                _clientFactory = GetOrCreateDefaultHttpClient;
                _ownsDefaultClient = true;
            }

            _displayModeProvider = displayModeProvider ?? QueryRhinoDisplayModes;
            _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
            _ttl = ttl ?? DefaultCacheTtl;
            _timeout = timeout ?? DefaultRequestTimeout;
            _imageSlot = new CatalogCacheSlot<ImageModelInfoDto>(OfflineImageModels);
            _videoSlot = new CatalogCacheSlot<VideoModelInfoDto>(OfflineVideoModels);
        }

        private RookMediaHttpClient GetOrCreateDefaultHttpClient()
        {
            if (_lazyOwnedClient != null)
                return _lazyOwnedClient;

            var created = new RookMediaHttpClient();
            var prior = Interlocked.CompareExchange(ref _lazyOwnedClient, created, null);
            if (prior != null)
            {
                created.Dispose();
                return prior;
            }
            return created;
        }

        public void Dispose()
        {
            _disposed = true;
            CancelSlot(_imageSlot);
            CancelSlot(_videoSlot);
            if (_ownsDefaultClient)
            {
                var owned = Interlocked.Exchange(ref _lazyOwnedClient, null);
                owned?.Dispose();
            }
        }

        private static void CancelSlot<T>(CatalogCacheSlot<T> slot)
        {
            CancellationTokenSource? cts;
            lock (slot.Sync)
            {
                cts = slot.InFlightCts;
                slot.InFlightCts = null;
                slot.InFlightRefresh = null;
                slot.RefreshGeneration++;
            }
            try { cts?.Cancel(); } catch { }
            try { cts?.Dispose(); } catch { }
        }

        public IReadOnlyList<ImageModelInfoDto> GetImageCatalogSnapshot(out CatalogSnapshotMeta meta)
        {
            var (items, m, shouldStart) = ReadSlot(_imageSlot);
            meta = m;
            if (shouldStart)
            {
                var task = StartSlotRefresh(_imageSlot, FetchImagesAsync, () => ImageCatalogUpdated?.Invoke(this, EventArgs.Empty), force: false);
                meta = meta with { IsRefreshing = !task.IsCompleted };
            }
            return items;
        }

        public IReadOnlyList<VideoModelInfoDto> GetVideoCatalogSnapshot(out CatalogSnapshotMeta meta)
        {
            var (items, m, shouldStart) = ReadSlot(_videoSlot);
            meta = m;
            if (shouldStart)
            {
                var task = StartSlotRefresh(_videoSlot, FetchVideosAsync, () => VideoCatalogUpdated?.Invoke(this, EventArgs.Empty), force: false);
                meta = meta with { IsRefreshing = !task.IsCompleted };
            }
            return items;
        }

        public Task ForceRefreshImageAsync()
            => StartSlotRefresh(_imageSlot, FetchImagesAsync, () => ImageCatalogUpdated?.Invoke(this, EventArgs.Empty), force: true);

        public Task ForceRefreshVideoAsync()
            => StartSlotRefresh(_videoSlot, FetchVideosAsync, () => VideoCatalogUpdated?.Invoke(this, EventArgs.Empty), force: true);

        public IReadOnlyList<string> GetDisplayModes()
        {
            try
            {
                var provider = TestDisplayModesOverride ?? _displayModeProvider;
                var raw = provider();
                if (raw != null && raw.Count > 0)
                {
                    var deduped = new List<string>(raw.Count);
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var name in raw)
                    {
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        var trimmed = name.Trim();
                        if (seen.Add(trimmed))
                            deduped.Add(trimmed);
                    }
                    if (deduped.Count > 0)
                        return deduped;
                }
            }
            catch
            {
                // Headless or unavailable display table falls back cleanly below.
            }

            return OfflineDisplayModes;
        }

        private (IReadOnlyList<T> Items, CatalogSnapshotMeta Meta, bool ShouldStartRefresh) ReadSlot<T>(CatalogCacheSlot<T> slot)
        {
            var now = _utcNow();
            lock (slot.Sync)
            {
                bool isRefreshing = slot.InFlightRefresh != null && !slot.InFlightRefresh.IsCompleted;
                bool isExpired = !slot.FetchedUtc.HasValue || (now - slot.FetchedUtc.Value) >= _ttl;
                bool inBackoff = slot.NextRetryAllowedUtc.HasValue && now < slot.NextRetryAllowedUtc.Value;
                bool shouldStart = !_disposed && !isRefreshing && isExpired && !inBackoff;
                var meta = new CatalogSnapshotMeta(
                    slot.FetchedUtc,
                    slot.IsFromLiveServer,
                    slot.IsStale,
                    isRefreshing,
                    slot.RefreshGeneration);
                return (slot.Items, meta, shouldStart);
            }
        }

        private Task StartSlotRefresh<T>(
            CatalogCacheSlot<T> slot,
            Func<CancellationToken, Task<IReadOnlyList<T>>> fetcher,
            Action notifyUpdated,
            bool force)
        {
            if (_disposed)
                return Task.CompletedTask;

            long generation;
            CancellationTokenSource cts;
            CancellationTokenSource? oldCts = null;

            lock (slot.Sync)
            {
                if (_disposed)
                    return Task.CompletedTask;

                if (!force && slot.InFlightRefresh != null && !slot.InFlightRefresh.IsCompleted)
                    return slot.InFlightRefresh;

                if (force)
                    slot.NextRetryAllowedUtc = null;

                generation = ++slot.RefreshGeneration;
                oldCts = slot.InFlightCts;
                cts = new CancellationTokenSource(_timeout);
                slot.InFlightCts = cts;

                var task = Task.Run(async () =>
                {
                    try
                    {
                        var fetched = await fetcher(cts.Token).ConfigureAwait(false);
                        if (_disposed) return;

                        bool committed = false;
                        lock (slot.Sync)
                        {
                            if (_disposed || slot.RefreshGeneration != generation)
                                return;

                            if (fetched != null && fetched.Count > 0)
                            {
                                slot.Items = fetched;
                                slot.FetchedUtc = _utcNow();
                                slot.ConsecutiveFailures = 0;
                                slot.NextRetryAllowedUtc = null;
                                slot.IsFromLiveServer = true;
                                slot.IsStale = false;
                                committed = true;
                            }
                            else
                            {
                                RecordFailureBackoff(slot);
                            }
                        }

                        if (committed)
                            notifyUpdated();
                    }
                    catch
                    {
                        if (_disposed) return;
                        lock (slot.Sync)
                        {
                            if (!_disposed && slot.RefreshGeneration == generation)
                            {
                                RecordFailureBackoff(slot);
                            }
                        }
                    }
                    finally
                    {
                        lock (slot.Sync)
                        {
                            if (slot.RefreshGeneration == generation)
                            {
                                slot.InFlightRefresh = null;
                                if (ReferenceEquals(slot.InFlightCts, cts))
                                    slot.InFlightCts = null;
                            }
                        }
                        try { cts.Dispose(); } catch { }
                    }
                });

                slot.InFlightRefresh = task;
            }

            if (oldCts != null)
            {
                try { oldCts.Cancel(); } catch { }
                try { oldCts.Dispose(); } catch { }
            }

            return slot.InFlightRefresh ?? Task.CompletedTask;
        }

        private void RecordFailureBackoff<T>(CatalogCacheSlot<T> slot)
        {
            slot.IsStale = true;
            slot.ConsecutiveFailures++;
            int shift = Math.Min(3, Math.Max(0, slot.ConsecutiveFailures - 1));
            int delaySeconds = Math.Min(30, 5 * (1 << shift));
            slot.NextRetryAllowedUtc = _utcNow() + TimeSpan.FromSeconds(delaySeconds);
        }

        private Task<IReadOnlyList<ImageModelInfoDto>> FetchImagesAsync(CancellationToken ct)
            => _clientFactory().ListImageModelInfosAsync(ct);

        private Task<IReadOnlyList<VideoModelInfoDto>> FetchVideosAsync(CancellationToken ct)
            => _clientFactory().ListVideoModelInfosAsync(ct);

        private static IReadOnlyList<string> QueryRhinoDisplayModes()
        {
            var modes = DisplayModeDescription.GetDisplayModes();
            if (modes == null || modes.Length == 0)
                return OfflineDisplayModes;

            var list = new List<string>(modes.Length);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in modes)
            {
                if (m == null) continue;
                var name = !string.IsNullOrWhiteSpace(m.EnglishName) ? m.EnglishName : m.LocalName;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var trimmed = name.Trim();
                if (seen.Add(trimmed))
                    list.Add(trimmed);
            }
            return list.Count > 0 ? list : OfflineDisplayModes;
        }
    }
}
