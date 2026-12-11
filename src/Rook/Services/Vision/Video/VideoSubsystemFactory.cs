using System;
using System.Collections.Generic;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Artifacts;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image.Vertex;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    /// <summary>
    /// Bundle of the long-lived video subsystem instances. The
    /// <see cref="Manager"/> is the typed concrete (not the interface) so
    /// the composition root can <see cref="IDisposable.Dispose"/> it on
    /// plugin shutdown without a runtime cast.
    /// </summary>
    internal sealed record VideoSubsystemBundle(
        VideoJobManager Manager,
        IVideoProviderRegistry Registry,
        IVideoCostEstimator Estimator,
        IVideoSidecarBackfillService SidecarBackfill,
        VideoFramingPreparationService Framing,
        IMediaResolver MediaResolver);

    /// <summary>
    /// Pure composition for the video subsystem. Stateless; the same
    /// inputs always produce a fresh independent bundle. Held by
    /// <see cref="RookSubsystemRoot"/> behind a <see cref="Lazy{T}"/> so
    /// callers that never touch video (image-only paths) don't pay the
    /// build cost.
    ///
    /// V1c-shipped invariants the build relies on:
    ///   - <see cref="VeoCapabilities.Models"/> is a non-empty static map.
    ///   - <see cref="DefaultVideoProviderRegistry"/> validates registrations
    ///     at construction; a malformed VeoCapabilities throws here, not later.
    ///   - <see cref="ArtifactOnlyVideoMediaResolver"/> rejects path-kind
    ///     refs by design (V2 HTTP adapter is the other rejection point;
    ///     defense-in-depth).
    /// </summary>
    internal static class VideoSubsystemFactory
    {
        /// <param name="ledger">
        /// Optional ledger override. Production callers pass null and get
        /// the default <see cref="JsonlVideoJobLedger"/> at
        /// <c>%APPDATA%\Rook\video\job-ledger.jsonl</c>. Test callers
        /// inject an in-memory or temp-path ledger to keep production
        /// state untouched (see Codex review of step 2 follow-ups —
        /// reconcile MUST NOT append to the shared user file from tests).
        /// </param>
        public static VideoSubsystemBundle Build(
            IGenerationSecretStore generationSecrets,
            ArtifactStore artifactStore,
            IVideoJobLedger? ledger = null,
            IVideoSidecarBackfillService? sidecarBackfill = null,
            IVertexAccessTokenSource? vertexAccessTokenSource = null,
            FalCatalogSnapshot? catalog = null, FalConfiguredExecutor? configuredExecutor = null,
            FalAdapterRegistry? adapters = null, FalExecutionRecovery? configuredRecovery = null,
            IReadOnlyList<FalCatalogDiagnostic>? catalogDiagnostics = null,
            Func<Artifact, bool>? imageArtifactIsVisible = null)
        {
            if (generationSecrets is null)
                throw new ArgumentNullException(nameof(generationSecrets));
            if (artifactStore is null) throw new ArgumentNullException(nameof(artifactStore));

            var registry = new DefaultVideoProviderRegistry(
                VisionProviderRegistrations.CreateVideoRegistrations(
                    () => generationSecrets.GetSecret(GenerationSecretKeys.GeminiApiKey),
                    () => generationSecrets.GetSecret(GenerationSecretKeys.FalApiKey),
                    vertexAccessTokenSource, catalog, configuredExecutor, adapters), catalog, catalogDiagnostics);

            VideoJobManager? manager = null;
            var mediaResolver = new ArtifactOnlyVideoMediaResolver(artifactStore, VideoPreparationResources.Shared,
                artifact => manager?.IsArtifactVisible(artifact) == true,
                imageArtifactIsVisible: imageArtifactIsVisible);
            var framing = new VideoFramingPreparationService(mediaResolver, new VideoFramingCache());
            var actualLedger = ledger ?? new JsonlVideoJobLedger();
            var estimator = new VideoCostEstimator();
            var clock = new SystemVideoJobClock();
            var coordinator = new VideoSubmissionCoordinator(registry, new Fal.FalVeoBindingCatalog(), generationSecrets);
            var routeQuotes = new VideoRouteQuoteService(coordinator, mediaResolver, clock, framing);

            manager = new VideoJobManager(
                registry: registry,
                mediaResolver: mediaResolver,
                ledger: actualLedger,
                estimator: estimator,
                artifactStore: artifactStore,
                clock: clock, idGenerator: null, pollInterval: null, maxConcurrentJobs: VideoJobManager.DefaultMaxConcurrentJobs,
                materializer: null, coordinator: coordinator, routeQuotes: routeQuotes, configuredRecovery: configuredRecovery);

            var actualSidecarBackfill = sidecarBackfill
                ?? new VideoSidecarBackfillService(
                    artifactStore,
                    new VideoPosterSidecarProducer(artifactStore),
                    new VideoFrameSidecarProducer(artifactStore),
                    videoArtifactIsVisible: manager.IsArtifactVisible);

            return new VideoSubsystemBundle(
                manager,
                registry,
                estimator,
                actualSidecarBackfill,
                framing, mediaResolver);
        }
    }
}
