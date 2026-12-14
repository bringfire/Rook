using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    public sealed class ArtifactOnlyVideoMediaResolver : IMediaResolver
    {
        private readonly ArtifactStore _store;
        private readonly VideoPreparationResources _resources;
        private readonly Func<Artifact, bool>? _videoArtifactIsVisible;
        private readonly Func<Artifact, bool>? _imageArtifactIsVisible;
        private readonly Func<string, Stream> _openSource;
        public ArtifactOnlyVideoMediaResolver(ArtifactStore store) : this(store, VideoPreparationResources.Shared) { }
        internal ArtifactOnlyVideoMediaResolver(ArtifactStore store, VideoPreparationResources resources,
            Func<Artifact, bool>? videoArtifactIsVisible = null, Func<string, Stream>? openSource = null,
            Func<Artifact, bool>? imageArtifactIsVisible = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store)); _resources = resources;
            _videoArtifactIsVisible = videoArtifactIsVisible;
            _imageArtifactIsVisible = imageArtifactIsVisible;
            _openSource = openSource ?? (path => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan));
        }

        public Task<MediaResolutionResult> ResolveAllAsync(IReadOnlyList<MediaRef> refs, CancellationToken ct)
            => refs is null ? Task.FromResult(MediaResolutionResult.Fail(Invalid("Media refs are null.", "MediaRef")))
                : ResolveCompatibilityAsync(refs.Where(r => r != null).Select(r => ("MediaRef", r)), ct);

        internal Task<MediaResolutionResult> ResolveMediaAsync(VideoGenerationRequest request, CancellationToken ct)
            => ResolveCompatibilityAsync(VideoPreparedMediaSnapshot.References(request), ct);

        private async Task<MediaResolutionResult> ResolveCompatibilityAsync(IEnumerable<(string Role, MediaRef Ref)> roles, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var preflight = CancellationTokenSource.CreateLinkedTokenSource(ct);
            preflight.CancelAfter(TimeSpan.FromSeconds(15));
            VideoPreparationLease? lease = null;
            try
            {
                lease = await _resources.AcquireAsync(preflight.Token).ConfigureAwait(false);
                var result = await ResolveCoreAsync(roles.ToArray(), lease, preflight.Token).ConfigureAwait(false);
                if (result.Error != null) return MediaResolutionResult.Fail(result.Error);
                using var snapshot = result.Snapshot!;
                var copy = snapshot.ToResolvedMedia(lease);
                copy.OwnPhase(lease); lease = null;
                return MediaResolutionResult.OkOwned(copy.Media, copy);
            }
            catch (VideoPreparationBusyException) { return MediaResolutionResult.Fail(VideoSourcePreparationErrors.Busy("media")); }
            finally { lease?.Dispose(); }
        }

        internal Task<VideoSourceSnapshotResult> ResolveSnapshotAsync(VideoGenerationRequest request, VideoPreparationLease lease, CancellationToken ct)
            => ResolveCoreAsync(VideoPreparedMediaSnapshot.References(request).ToArray(), lease, ct);

        private async Task<VideoSourceSnapshotResult> ResolveCoreAsync(IReadOnlyList<(string Role, MediaRef Ref)> roles,
            VideoPreparationLease lease, CancellationToken ct)
        {
            var sources = new Dictionary<MediaRef, VideoResolvedSource>();
            bool transferred = false;
            string field = "media";
            try
            {
                foreach (var slot in roles)
                {
                    field = slot.Role; var reference = slot.Ref;
                    ct.ThrowIfCancellationRequested();
                    if (sources.ContainsKey(reference)) continue;
                    if (Locate(reference, field, out var path, out var mime) is { } error)
                        return new(null, error);
                    using var file = _openSource(path);
                    long initialLength = file.Length;
                    var read = await BoundedVideoSourceReader.ReadAsync(file, initialLength, field, lease, ct).ConfigureAwait(false);
                    if (read.Error != null) return new(null, read.Error);
                    sources.Add(reference, new(read.Buffer!, mime));
                }
                var snapshot = VideoPreparedMediaSnapshot.FromOwned(roles, sources);
                transferred = true; return new(snapshot, null);
            }
            catch (OperationCanceledException) { throw; }
            catch (VideoPreparationBusyException) { return new(null, VideoSourcePreparationErrors.Busy(field)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return new(null, VideoSourcePreparationErrors.Create("source_changed", field)); }
            catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException or InvalidOperationException or NotSupportedException)
            { return new(null, Invalid("Video source could not be resolved. Choose an existing artifact.", field)); }
            finally { if (!transferred) foreach (var source in sources.Values) source.Buffer.Dispose(); }
        }
        // Estimates run repeatedly while the form changes. Check the same published
        // artifact and role as submission, without loading or hashing whole frames.
        internal GenerationError? CheckEstimateFrames(VideoGenerationRequest request, long frameLimit, CancellationToken ct)
        {
            string field = "media";
            long total = 0;
            var checkedRefs = new HashSet<MediaRef>();
            try
            {
                foreach (var slot in VideoPreparedMediaSnapshot.References(request))
                {
                    ct.ThrowIfCancellationRequested();
                    field = slot.Role;
                    if (!checkedRefs.Add(slot.Ref)) continue;
                    if (Locate(slot.Ref, field, out var path, out var mime) is { } error) return error;
                    using var file = _openSource(path);
                    long length = file.Length;
                    if (length > frameLimit)
                        return Invalid($"This model accepts frames up to {frameLimit / (1024 * 1024)} MiB each. Choose a smaller image.", field);
                    if (!VideoPreparationLimits.Fits(length, total, field))
                        return VideoSourcePreparationErrors.Create("source_input_too_large", field);
                    total += length;
                    using var reader = new BinaryReader(file);
                    if (!ImageMimeDetector.IsPngJpegOrWebp(mime) || ImageMimeDetector.Detect(reader.ReadBytes(12)) != mime)
                        return Invalid("Choose a PNG, JPEG or WebP frame matching its file type.", field);
                }
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or KeyNotFoundException
                or ArgumentException or InvalidOperationException or NotSupportedException)
            { return Invalid("Video source could not be read. Choose an existing artifact.", field); }
        }

        private GenerationError? Locate(MediaRef reference, string field, out string path, out string mime)
        {
            path = mime = "";
            if (reference.Kind != MediaRefKind.Artifact)
                return Invalid("Path-kind MediaRef is not supported in V1b. Path validation is V2's adapter-boundary responsibility. Use an artifact reference.", field);
            if (reference.ArtifactId is not { } id || id == Guid.Empty)
                return Invalid("An artifact reference is required.", field);
            bool video = field == "source_video";
            if (video && reference.Role != VideoMediaRoles.Video)
                return Invalid("Choose the video role of an MP4 artifact.", field);
            if (!video && !IsAllowedImageRole(reference.Role))
                return Invalid("Use an image sidecar role: image, input_image, start_frame, end_frame, or layer_<n>.", field);
            var artifact = _store.Get(id);
            bool visible = artifact != null
                && !_store.HasDeletingMarker(id)
                && _store.HasRequiredBlobFiles(artifact)
                && (VideoPublicationService.IsAffectedArtifact(artifact)
                    ? _videoArtifactIsVisible?.Invoke(artifact) == true
                    : (_imageArtifactIsVisible == null || _imageArtifactIsVisible(artifact)));
            if (!visible)
                return Invalid("Video source is unavailable. Choose media from a durably completed job.", field);
            path = _store.GetBlobAbsolutePath(id, reference.Role);
            mime = MimeTypeFromExtension(path);
            if (video && mime != "video/mp4")
                return Invalid("An MP4 video artifact is required.", field);
            if (!video && !mime.StartsWith("image/", StringComparison.Ordinal))
                return Invalid("The source resolved to non-image media. Video source refs must resolve to image blobs.", field);
            return null;
        }

        private static bool IsAllowedImageRole(string? role) =>
            role is "image" or "input_image" or "start_frame" or "end_frame"
            || (role != null
                && role.StartsWith("layer_", StringComparison.Ordinal)
                && role.Length > 6
                && role.Skip(6).All(char.IsDigit));
        private static GenerationError Invalid(string message, string field) => new(GenerationErrorCode.InvalidRequest, message, false, field);
        private static string MimeTypeFromExtension(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".webp" => "image/webp",
            ".gif" => "image/gif", ".mp4" => "video/mp4", _ => "application/octet-stream"
        };
    }
}
