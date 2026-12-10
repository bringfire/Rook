using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Tokens;

namespace Rook.GhMedia.Execution
{
    public enum MediaNodePhase
    {
        Idle = 0,
        Cached = 1,
        Stale = 2,
        Estimating = 3,
        Queued = 4,
        Running = 5,
        Frozen = 6,
        Error = 7,
    }

    /// <summary>
    /// Mutable runtime state owned by each media GH component for UI rendering,
    /// Data Tree paging, cancellation, and UI-thread-owned GDI+ thumbnail swapping.
    /// </summary>
    public sealed class MediaNodeRuntimeState : IDisposable
    {
        private Bitmap? _thumbnail;
        private string? _loadedThumbIdentity;
        private int _thumbLoadVersion;
        private volatile bool _disposed;

        public MediaNodePhase Phase { get; set; } = MediaNodePhase.Idle;
        public string StatusText { get; set; } = "Idle";
        public string? ModelBadge { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public int UncachedCount { get; set; }
        public int CurrentPageIndex { get; set; }
        public bool IsFrozen { get; set; }
        public IReadOnlyList<MediaToken> OutputTokens { get; set; } = Array.Empty<MediaToken>();

        public MediaToken? SelectedToken
        {
            get
            {
                var list = OutputTokens;
                if (list.Count == 0) return null;
                var idx = Math.Clamp(CurrentPageIndex, 0, list.Count - 1);
                return list[idx];
            }
        }

        public void StepPage(int delta)
        {
            if (OutputTokens.Count <= 1) return;
            var next = (CurrentPageIndex + delta) % OutputTokens.Count;
            if (next < 0) next += OutputTokens.Count;
            CurrentPageIndex = next;
        }

        /// <summary>
        /// Must be called on the UI thread (GH_Canvas paint thread).
        /// Swaps and disposes bitmaps exclusively on the UI thread so Render never races Dispose.
        /// </summary>
        public Bitmap? GetThumbnailForUiThread() => _disposed ? null : _thumbnail;

        public void EnsureThumbnailLoadedAsync(
            string? imagePath,
            Action<Action> invokeOnUiThread,
            Action onUpdated,
            string? contentIdentity = null)
        {
            if (_disposed) return;

            if (string.IsNullOrWhiteSpace(imagePath))
            {
                var version = Interlocked.Increment(ref _thumbLoadVersion);
                invokeOnUiThread(() =>
                {
                    if (_disposed || version != Volatile.Read(ref _thumbLoadVersion))
                        return;

                    bool hadPreview = _thumbnail != null || _loadedThumbIdentity != null;
                    _loadedThumbIdentity = null;
                    _thumbnail?.Dispose();
                    _thumbnail = null;
                    if (hadPreview)
                        onUpdated();
                });
                return;
            }

            string thumbIdentity = string.IsNullOrWhiteSpace(contentIdentity)
                ? imagePath!
                : $"{imagePath}|{contentIdentity}";

            if (string.Equals(_loadedThumbIdentity, thumbIdentity, StringComparison.OrdinalIgnoreCase))
            {
                // Invalidate any slower in-flight load (e.g. rapid A -> B -> A paging before B finishes).
                Interlocked.Increment(ref _thumbLoadVersion);
                return;
            }

            var loadVersion = Interlocked.Increment(ref _thumbLoadVersion);
            _ = Task.Run(() =>
            {
                Bitmap? loaded = null;
                try
                {
                    if (!File.Exists(imagePath))
                        return;

                    loaded = Rook.GhMedia.Imaging.ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                        imagePath!, maxEdge: 512);
                }
                catch
                {
                    loaded?.Dispose();
                    loaded = null;
                }

                invokeOnUiThread(() =>
                {
                    if (_disposed || loadVersion != Volatile.Read(ref _thumbLoadVersion))
                    {
                        loaded?.Dispose();
                        return;
                    }

                    _loadedThumbIdentity = thumbIdentity;
                    _thumbnail?.Dispose();
                    _thumbnail = loaded;
                    onUpdated();
                });
            });
        }

        public void Dispose()
        {
            _disposed = true;
            Interlocked.Increment(ref _thumbLoadVersion);
            _thumbnail?.Dispose();
            _thumbnail = null;
            _loadedThumbIdentity = null;
        }
    }
}
