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

    public enum RookTokenReadiness
    {
        Pending = 0,
        VerifyingLocal = 1,
        VerifiedLocal = 2,
        Materialized = 3,
    }

    public static class RookTokenReadinessClassifier
    {
        public static RookTokenReadiness Classify(MediaToken? token)
        {
            if (token == null)
                return RookTokenReadiness.Pending;

            if (token.IsMaterialized)
                return RookTokenReadiness.Materialized;

            if (token.Kind == MediaKind.Video && !string.IsNullOrWhiteSpace(token.FilePath))
            {
                if (!string.IsNullOrWhiteSpace(token.ContentSha256))
                    return RookTokenReadiness.VerifiedLocal;

                if (string.Equals(token.ArtifactKind, "imported_video", StringComparison.OrdinalIgnoreCase))
                    return RookTokenReadiness.VerifyingLocal;
            }

            return RookTokenReadiness.Pending;
        }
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
        private long _selectionGeneration;
        private volatile bool _disposed;

        public MediaNodePhase Phase { get; set; } = MediaNodePhase.Idle;
        public string StatusText { get; set; } = "Idle";
        public string? ModelBadge { get; set; }
        public decimal? EstimatedCostUsd { get; set; }
        public int UncachedCount { get; set; }
        public int CurrentPageIndex { get; set; }
        public bool IsFrozen { get; set; }
        public IReadOnlyList<MediaToken> OutputTokens { get; set; } = Array.Empty<MediaToken>();
        internal Task? TestLastThumbnailLoadTask { get; private set; }
        public long CurrentSelectionGeneration => Volatile.Read(ref _selectionGeneration);
        internal string? DisplayedBitmapIdentity => _disposed ? null : _loadedThumbIdentity;

        public long BeginSelectionGeneration() => Interlocked.Increment(ref _selectionGeneration);

        public static string BuildPreviewContentIdentity(MediaToken token)
        {
            if (token == null) throw new ArgumentNullException(nameof(token));
            return string.Join(
                "|",
                token.RecipeHash,
                token.ArtifactId?.ToString("D") ?? "none",
                token.Kind.ToString(),
                token.Role ?? string.Empty,
                token.ContentSha256 ?? string.Empty,
                token.PreviewImagePath ?? string.Empty);
        }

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

        public int SetOutputTokens(IReadOnlyList<MediaToken> tokens, int? preferredPageIndex = null)
        {
            var list = tokens ?? Array.Empty<MediaToken>();
            OutputTokens = list;
            int maxIdx = Math.Max(0, list.Count - 1);
            CurrentPageIndex = Math.Clamp(preferredPageIndex ?? CurrentPageIndex, 0, maxIdx);
            return CurrentPageIndex;
        }

        public void StepPage(int delta)
        {
            if (OutputTokens.Count <= 1) return;
            var next = (CurrentPageIndex + delta) % OutputTokens.Count;
            if (next < 0) next += OutputTokens.Count;
            CurrentPageIndex = next;
        }

        /// <summary>
        /// Must be called strictly on the UI thread to swap the preview bitmap immediately
        /// (e.g., 60 FPS scrubber drag filmstrip preview) while invalidating older async loads.
        /// </summary>
        public void SetImmediatePreviewBitmapForUiThread(
            Bitmap? ownedClone,
            string? contentIdentity,
            long? expectedSelectionGeneration = null)
        {
            if (_disposed
                || (expectedSelectionGeneration.HasValue && expectedSelectionGeneration.Value != Volatile.Read(ref _selectionGeneration)))
            {
                ownedClone?.Dispose();
                return;
            }

            Interlocked.Increment(ref _thumbLoadVersion);
            _loadedThumbIdentity = contentIdentity;
            _thumbnail?.Dispose();
            _thumbnail = ownedClone;
        }

        public void ClearDisplayedBitmapIfIdentityDiffers(
            string? targetContentIdentity,
            Action<Action> invokeOnUiThread,
            Action onUpdated,
            long expectedSelectionGeneration)
        {
            if (_disposed)
                return;

            invokeOnUiThread(() =>
            {
                if (_disposed || expectedSelectionGeneration != Volatile.Read(ref _selectionGeneration))
                    return;

                bool matches = !string.IsNullOrWhiteSpace(targetContentIdentity)
                    && _loadedThumbIdentity != null
                    && (_loadedThumbIdentity.Equals(targetContentIdentity, StringComparison.OrdinalIgnoreCase)
                        || _loadedThumbIdentity.EndsWith("|" + targetContentIdentity, StringComparison.OrdinalIgnoreCase));
                if (matches)
                    return;

                bool hadPreview = _thumbnail != null || _loadedThumbIdentity != null;
                _loadedThumbIdentity = null;
                _thumbnail?.Dispose();
                _thumbnail = null;
                if (hadPreview)
                    onUpdated();
            });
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
            string? contentIdentity = null,
            int? strictMaxBytes = null,
            int? strictMaxHeaderEdge = null,
            long? expectedSelectionGeneration = null,
            Action<bool>? onCompleted = null)
        {
            if (_disposed)
            {
                onCompleted?.Invoke(false);
                return;
            }
            if (expectedSelectionGeneration.HasValue && expectedSelectionGeneration.Value != Volatile.Read(ref _selectionGeneration))
            {
                onCompleted?.Invoke(false);
                return;
            }

            bool MatchesSelection()
                => !_disposed && (!expectedSelectionGeneration.HasValue || expectedSelectionGeneration.Value == Volatile.Read(ref _selectionGeneration));

            if (string.IsNullOrWhiteSpace(imagePath))
            {
                var version = Interlocked.Increment(ref _thumbLoadVersion);
                invokeOnUiThread(() =>
                {
                    if (!MatchesSelection() || version != Volatile.Read(ref _thumbLoadVersion))
                    {
                        onCompleted?.Invoke(false);
                        return;
                    }

                    bool hadPreview = _thumbnail != null || _loadedThumbIdentity != null;
                    _loadedThumbIdentity = null;
                    _thumbnail?.Dispose();
                    _thumbnail = null;
                    if (hadPreview)
                        onUpdated();
                    onCompleted?.Invoke(true);
                });
                return;
            }

            string thumbIdentity = string.IsNullOrWhiteSpace(contentIdentity)
                ? imagePath!
                : $"{imagePath}|{contentIdentity}";

            if (string.Equals(_loadedThumbIdentity, thumbIdentity, StringComparison.OrdinalIgnoreCase))
            {
                // Invalidate any slower in-flight load (e.g. rapid A -> B -> A paging before B finishes).
                bool active = MatchesSelection();
                if (active)
                    Interlocked.Increment(ref _thumbLoadVersion);
                onCompleted?.Invoke(active);
                return;
            }

            var loadVersion = Interlocked.Increment(ref _thumbLoadVersion);
            TestLastThumbnailLoadTask = Task.Run(() =>
            {
                if (!MatchesSelection())
                {
                    invokeOnUiThread(() => onCompleted?.Invoke(false));
                    return;
                }

                Bitmap? loaded = null;
                try
                {
                    if (File.Exists(imagePath))
                    {
                        if (strictMaxBytes.HasValue && strictMaxHeaderEdge.HasValue)
                        {
                            var ext = Path.GetExtension(imagePath!).TrimStart('.').ToLowerInvariant();
                            string formatHint = ext is "jpg" or "jpeg" ? "jpeg" : "png";
                            loaded = Rook.GhMedia.Video.FfmpegVideoService.LoadValidatedImageFromSingleStream(
                                imagePath!,
                                formatHint,
                                strictMaxBytes.Value,
                                strictMaxHeaderEdge.Value,
                                strictMaxHeaderEdge.Value);
                        }
                        else
                        {
                            loaded = Rook.GhMedia.Imaging.ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                                imagePath!, maxEdge: 512);
                        }
                    }
                }
                catch
                {
                    loaded?.Dispose();
                    loaded = null;
                }

                invokeOnUiThread(() =>
                {
                    if (!MatchesSelection() || loadVersion != Volatile.Read(ref _thumbLoadVersion))
                    {
                        loaded?.Dispose();
                        onCompleted?.Invoke(false);
                        return;
                    }

                    bool hadPrevious = _thumbnail != null || _loadedThumbIdentity != null;
                    if (loaded != null)
                    {
                        _loadedThumbIdentity = thumbIdentity;
                        _thumbnail?.Dispose();
                        _thumbnail = loaded;
                        onUpdated();
                        onCompleted?.Invoke(true);
                    }
                    else
                    {
                        _loadedThumbIdentity = null;
                        _thumbnail?.Dispose();
                        _thumbnail = null;
                        if (hadPrevious)
                            onUpdated();
                        onCompleted?.Invoke(false);
                    }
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
