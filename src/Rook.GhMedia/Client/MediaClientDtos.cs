using System;
using System.Collections.Generic;

namespace Rook.GhMedia.Client
{
    public sealed record ArtifactRefDto(
        Guid ArtifactId,
        string Role = "image");

    public sealed record ArtifactEnvelopeDto(
        Guid ArtifactId,
        string Kind,
        string? FilePath,
        IReadOnlyDictionary<string, string> RolePaths,
        IReadOnlyList<Guid> ParentIds,
        IReadOnlyDictionary<string, string?> Metadata);

    public sealed record CameraSpecDto(
        string Projection,
        double[] Location,
        double[] Direction,
        double[] Up,
        double[] Frustum,
        double AxialTargetDistance,
        double LensMm);

    public sealed record ViewportCaptureRequestDto(
        string? ViewName = null,
        string? DisplayMode = null,
        int? Width = null,
        int? Height = null,
        bool? ZoomExtents = null,
        uint? DocumentSerialNumber = null,
        string? ViewId = null,
        CameraSpecDto? Camera = null,
        bool? PreferDetachedDraw = null);

    public sealed record DepthCaptureRequestDto(
        string? ViewName = null,
        int? MaxEdge = null,
        int? Width = null,
        int? Height = null,
        uint? DocumentSerialNumber = null,
        string? ViewId = null,
        CameraSpecDto? Camera = null,
        bool RequireZBuffer = false);

    public sealed record ImageEstimateRequestDto(
        string Model,
        string? Prompt = null,
        string? Resolution = null,
        string? AspectRatio = null,
        int? Seed = null,
        ArtifactRefDto? InputImage = null,
        IReadOnlyList<ArtifactRefDto>? ReferenceImages = null,
        ArtifactRefDto? MaskImage = null,
        string? Operation = null,
        bool Transparent = false,
        int? NumLayers = null);

    public sealed record ImageJobStartRequestDto(
        string Model,
        string Prompt,
        string? Resolution = null,
        string? AspectRatio = null,
        int? Seed = null,
        ArtifactRefDto? InputImage = null,
        IReadOnlyList<ArtifactRefDto>? ReferenceImages = null,
        ArtifactRefDto? MaskImage = null,
        string? Operation = null,
        string? QuoteFingerprint = null,
        decimal? MaxEstimatedCostUsd = null,
        bool Transparent = false,
        int? NumLayers = null);

    public sealed record VideoEstimateRequestDto(
        string Model,
        string Mode,
        int DurationSeconds,
        string Resolution,
        string AspectRatio,
        string? Prompt = null,
        ArtifactRefDto? StartFrame = null,
        ArtifactRefDto? EndFrame = null,
        IReadOnlyList<ArtifactRefDto>? ReferenceFrames = null,
        int? Seed = null,
        string? Operation = null,
        string? SourceFraming = null)
    {
        public string? PersonGeneration { get; init; }
    }

    public sealed record VideoJobStartRequestDto(
        string Model,
        string Mode,
        int DurationSeconds,
        string Resolution,
        string AspectRatio,
        string? Prompt = null,
        ArtifactRefDto? StartFrame = null,
        ArtifactRefDto? EndFrame = null,
        IReadOnlyList<ArtifactRefDto>? ReferenceFrames = null,
        int? Seed = null,
        string? Operation = null,
        string? QuoteFingerprint = null,
        string? EstimateFingerprint = null,
        decimal? MaxEstimatedCostUsd = null,
        string? SourceFraming = null)
    {
        public string? PersonGeneration { get; init; }
    }

    public sealed record MediaEstimateDto(
        bool Supported,
        decimal? DollarsUsd,
        decimal? MaximumEstimatedCostUsd,
        string? QuoteFingerprint,
        string? EstimateFingerprint,
        string? Model)
    {
        public string? ClipUploadNote { get; init; }
        public string? PrimaryProvider { get; init; }
        public string? RouteNote { get; init; }

        internal decimal? EstimatedMaximum => MaximumEstimatedCostUsd ?? DollarsUsd;
        internal static string ProviderLabel(string provider) => provider switch
        {
            "gemini" or "veo" => "Google AI Studio",
            "fal" => "fal.ai",
            _ => provider
        };

        internal string? QuotedProvider => PrimaryProvider is { Length: > 0 } provider ? ProviderLabel(provider) : null;

        internal void EnsureWithinPlan(decimal? plannedMaximumUsd)
        {
            if (!Supported)
                throw new RookMediaClientException($"Model '{Model}' is unavailable. Choose an available model before running.");
            if (plannedMaximumUsd.HasValue &&
                (EstimatedMaximum is not decimal current || current > plannedMaximumUsd.Value))
                throw new RookMediaClientException("The new estimate exceeds the planned price or is unavailable. Review the estimate and run again.");
        }
    }

    public sealed record JobSubmitDto(
        Guid JobId,
        string State);

    public sealed record JobStatusDto(
        Guid JobId,
        string State,
        double? PercentComplete,
        string? Message,
        Guid? ResultArtifactId,
        string? ErrorMessage)
    {
        public bool IsTerminal => State is "complete" or "error" or "cancelled" or "interrupted";
        public bool IsSuccess => State is "complete";
    }

    public sealed record JobResultDto(
        Guid JobId,
        string State,
        Guid ResultArtifactId,
        IReadOnlyDictionary<string, string> RelativeFiles);

    public sealed class RookMediaClientException : Exception
    {
        public int? HttpStatus { get; }
        public string? ErrorCode { get; }

        public RookMediaClientException(string message, int? httpStatus = null, string? errorCode = null, Exception? inner = null)
            : base(message, inner)
        {
            HttpStatus = httpStatus;
            ErrorCode = errorCode;
        }
    }

    public enum ModelAvailabilityState
    {
        Ready = 0,
        MissingCredentials = 1,
        CredentialStoreError = 2,
        EndpointUnavailable = 3,
        Unknown = 4,
    }

    public sealed record ImageModelInfoDto(
        string ModelId,
        string ProviderName,
        string? ModelAlias,
        string? DisplayName,
        ModelAvailabilityState Availability,
        string? AvailabilityDetail,
        IReadOnlyList<string> Resolutions,
        IReadOnlyList<string> AspectRatios,
        IReadOnlyList<string> SupportedOptions,
        int MaxReferenceImages,
        bool IsPreferredAlias = false);

    public sealed record VideoModelInfoDto(
        string ModelId,
        string ProviderName,
        string? ModelAlias,
        string? DisplayName,
        string? PricingKind,
        ModelAvailabilityState Availability,
        string? AvailabilityDetail,
        IReadOnlyList<string> Resolutions,
        IReadOnlyList<int> Durations,
        IReadOnlyList<string> AspectRatios,
        IReadOnlyList<string> Modes,
        IReadOnlyList<string> SourceVideoModes,
        IReadOnlyList<string> Must8sWith,
        bool SupportsReferenceImages,
        int MaxReferenceImages,
        bool IsPreferredAlias = false);
}
