using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Client
{
    public interface IRookMediaClient
    {
        Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default);
        Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default);
        Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
            byte[] imageBytes,
            string kind = "mask",
            string role = "image",
            IReadOnlyList<Guid>? parentIds = null,
            IReadOnlyDictionary<string, object?>? metadata = null,
            CancellationToken ct = default);
        Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(
            string filePath,
            string kind = "imported_image",
            IReadOnlyDictionary<string, object?>? metadata = null,
            string? expectedSha256 = null,
            CancellationToken ct = default);
        Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default);

        Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default);
        Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default);
        Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default);
        Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default);
        Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default);
        Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default);

        Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default);
        Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default);
        Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default);
        Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default);
        Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default);
        Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default);
    }
}
