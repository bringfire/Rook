using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rook.Artifacts;
using Rook.Services.Vision;
using Rook.Services.Vision.Director;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Image.Fal;
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Replicate;
using Rook.Services.Vision.Image.Vertex;
using Rook.Services.Vision.Video;

namespace Rook.Handlers
{
    internal sealed class ImageGenerationWorkItemResult
    {
        private ImageGenerationWorkItemResult(
            ImageGenerationWorkItem? workItem,
            ApiResponse? failure)
        {
            WorkItem = workItem;
            Failure = failure;
        }

        public ImageGenerationWorkItem? WorkItem { get; }
        public ApiResponse? Failure { get; }
        public bool Success => WorkItem is not null;

        public static ImageGenerationWorkItemResult Ok(ImageGenerationWorkItem workItem)
            => new(workItem, null);

        public static ImageGenerationWorkItemResult Fail(ApiResponse failure)
            => new(null, failure);
    }

    internal sealed class ImageGenerationWorkItem
    {
        public ImageGenerationWorkItem(
            ImageGenerationRequest request,
            ResolvedImageModel resolvedModel,
            IReadOnlyDictionary<MediaRef, ResolvedMedia> resolvedMedia,
            IReadOnlyList<Guid> parentArtifactIds)
        {
            Request = request;
            ResolvedModel = resolvedModel;
            ResolvedMedia = resolvedMedia;
            ParentArtifactIds = parentArtifactIds;
        }

        public ImageGenerationRequest Request { get; }
        public ResolvedImageModel ResolvedModel { get; }
        public IReadOnlyDictionary<MediaRef, ResolvedMedia> ResolvedMedia { get; }
        public IReadOnlyList<Guid> ParentArtifactIds { get; }
    }

    /// <summary>
    /// Single validation boundary for the /vision/* routes. Dispatched
    /// through the <c>vision_dispatch</c> bridge callback (ABI v14). Native
    /// owns the <c>op</c> discriminator — callers cannot override it from
    /// the HTTP body because <c>VisionHandler.cpp</c> overwrites any caller
    /// <c>op</c> field with the route-specific value before forwarding.
    ///
    /// Threading model: three entry points.
    /// <list type="bullet">
    ///   <item><see cref="Dispatch"/> (sync, UI thread) runs on Rhino's UI
    ///         thread via <c>ExecuteApiResponseCallback</c> — used for
    ///         <c>capture_depth</c> because depth capture touches the
    ///         Rhino viewport and must be on the UI thread.</item>
    ///   <item><see cref="DispatchAsync"/> (async, threadpool) runs off
    ///         the UI thread via <c>ExecuteAsyncApiResponseCallback</c> —
    ///         used for <c>generate</c> / <c>enhance_prompt</c> because
    ///         they are network-bound, do not touch Rhino state, and
    ///         blocking the UI thread for 30–60 s during Gemini calls is
    ///         unacceptable.</item>
    ///   <item><see cref="DispatchOffUi"/> (sync, threadpool) runs off
    ///         the UI thread via <c>ExecuteOffUiApiResponseCallback</c> —
    ///         used for the artifact-management ops
    ///         (<c>list_artifacts</c>, <c>get_artifact</c>,
    ///         <c>approve_artifact</c>, <c>delete_artifact</c>,
    ///         <c>consume_approved</c>). These touch only the on-disk
    ///         artifact store; running them off the UI thread prevents
    ///         a large store from starving Rhino during disk scans or
    ///         recursive directory deletes.</item>
    /// </list>
    /// The bridge trampoline peeks the <c>op</c> and selects the correct
    /// dispatcher. Unknown ops are rejected before dispatcher selection.
    ///
    /// Secret hygiene: the Gemini API key is read from
    /// <see cref="VisionSecretStore"/> (DPAPI-wrapped). It is never logged,
    /// never included in response envelopes or error messages, and never
    /// written to artifact metadata. Provider error text is passed through
    /// <see cref="GenericizeProviderError"/> before surfacing.
    /// </summary>
    public class VisionHandler
    {
        private readonly Func<Artifact, bool>? _videoArtifactIsVisible;
        private readonly Func<Artifact, bool>? _imageArtifactIsVisible;
        private readonly Func<Artifact, string?, bool>? _imageArtifactIsVisibleWithDir;
        private bool IsPublishedVideoVisible(Artifact artifact) =>
            IsPublishedVideoVisible(artifact, artifactDir: null);

        private bool IsPublishedVideoVisible(Artifact artifact, string? artifactDir)
        {
            if (artifact is null) return false;
            if (artifactDir != null)
            {
                if (!ArtifactStore.HasRequiredBlobFilesInDirectory(artifact, artifactDir))
                    return false;
            }
            else if (_artifactStore.HasDeletingMarker(artifact.Id) || !_artifactStore.HasRequiredBlobFiles(artifact))
            {
                return false;
            }
            if (VideoPublicationService.IsAffectedArtifact(artifact))
            {
                try { return _videoArtifactIsVisible?.Invoke(artifact) ?? false; } catch { return false; }
            }
            if (_imageArtifactIsVisibleWithDir != null)
            {
                try { return _imageArtifactIsVisibleWithDir(artifact, artifactDir); } catch { return false; }
            }
            if (_imageArtifactIsVisible == null) return true;
            try { return _imageArtifactIsVisible(artifact); } catch { return false; }
        }
        internal sealed class ImageGenerationWorkItemOptions
        {
            public static readonly ImageGenerationWorkItemOptions SyncGenerate = new(
                allowPromptOnlyAsyncTextToImage: false);
            public static readonly ImageGenerationWorkItemOptions AsyncImageJob = new(
                allowPromptOnlyAsyncTextToImage: true);

            private ImageGenerationWorkItemOptions(bool allowPromptOnlyAsyncTextToImage)
            {
                AllowPromptOnlyAsyncTextToImage = allowPromptOnlyAsyncTextToImage;
            }

            public bool AllowPromptOnlyAsyncTextToImage { get; }
        }

        public const string ArtifactKindGeneratedImage = "generated_image";
        public const string ArtifactKindEnhancedPrompt = "enhanced_prompt";
        public const string ArtifactKindDepthMap = "depth_map";
        public const string ArtifactKindCapturedViewport = "captured_viewport";
        public const string ArtifactKindImportedImage = "imported_image";
        public const string ArtifactKindMask = "mask";
        internal const long MaxImportImageBytes = 31_457_280; // 30 MiB

        // Thumbnail dimensions used by `open_image_picker` to keep the
        // bridge response under the 1 MB response-buffer ceiling.
        internal const int ThumbnailMaxEdge = 512;
        internal const long ThumbnailMaxBytes = 512 * 1024;

        // Ops exposed exclusively on the in-process JS bridge
        // (VisionWebSurface). Not routed by the native trampoline —
        // `NativeGhBridgeRegistrar.HandleVisionDispatch` rejects anything
        // outside its own allowlist, so these never become agent-reachable.
        // Documented here so future edits stay aware of the split.
        //
        //   set_api_key             (off-UI)  — widens the secret-setting surface
        //                                        over HTTP; UI-only.
        //   get_settings_overview   (off-UI)  — UI composition, not an agent signal.
        //   test_api_key            (async)   — network probe for UI feedback.
        //   preview_viewport        (UI)      — transient source preview for
        //                                        Vision; does not create an
        //                                        artifact.
        //   save_viewport_preview (off-UI)    — persist the displayed capture for
        //                                        configured image jobs.
        //   list_views              (UI)      — view enumeration for the UI's
        //                                        viewport selector.
        //   open_image_picker       (UI)      — opens an OS file dialog; no
        //                                        agent affordance.

        internal const int MaxPromptLength = 16_000;
        internal const int MaxContextLength = 4_000;
        internal const long MaxInputImageBytes = 10L * 1024 * 1024; // 10 MB per file (legacy routes)
        internal const long MaxConfiguredInputImageBytes = 30L * 1024 * 1024; // 30 MiB per file (configured fal media limit)
        internal const int MaxReferenceImages = 8;
        // Rook's aggregate memory guard for inline inputs before Base64 and JSON expansion.
        internal const long MaxAggregateImageBytes = 15L * 1024 * 1024;
        internal const long MaxConfiguredAggregateImageBytes = 64L * 1024 * 1024; // 64 MiB bundle ceiling (configured fal routes)
        internal const int MaxDepthMaxEdge = 4096;
        internal const int DefaultDepthMaxEdge = 1024;

        // list_artifacts bounds. The bridge response buffer is a fixed
        // 1 MB (GrasshopperProxyHandler.cpp). Full artifact envelopes
        // include metadata dictionaries that may carry multi-KB prompts;
        // an unbounded list easily exceeds the buffer and drops into the
        // same silent-oversize failure class PR-5a fixed for blobs. The
        // hard max is enforced below any value a caller can set; the
        // default applies when no limit is supplied.
        internal const int DefaultListLimit = 100;
        internal const int MaxListLimit = 500;

        internal static readonly string[] AllowedResolutions =
            { "512", "1K", "2K", "4K" };

        internal static readonly string[] CommonResolutions =
            { "1K", "2K", "4K" };

        internal static readonly string[] AllowedAspectRatios =
        {
            "1:1", "1:4", "4:1", "1:8", "8:1",
            "2:3", "3:2", "3:4", "4:3", "4:5", "5:4",
            "9:16", "16:9", "21:9",
        };

        private readonly ArtifactStore _artifactStore;
        private readonly VisionSecretStore _secrets;
        private readonly IGenerationSecretStore? _generationSecrets;
        private readonly PromptEnhancer _enhancer;
        private readonly ViewportHandler _viewportHandler;
        private sealed record ViewportPreview(string Id, Lazy<ApiResponse> Saved);
        private volatile ViewportPreview? _viewportPreview;
        private readonly IImageProviderRegistry _imageProviderRegistry;
        private readonly ImageArtifactMaterializer _imageArtifactMaterializer;
        private readonly ImageSubmissionExecutor _imageSubmissionExecutor;
        private readonly ProviderCredentialMetadataCatalog _credentialMetadata;

        internal Func<string, CancellationToken, Task<ProviderSecretValidationResult>>
            FalCredentialProbeAsync { get; set; } = DefaultFalCredentialProbeAsync;

        public VisionHandler()
            : this(new ArtifactStore(), new DpapiGenerationSecretStore(),
                   new PromptEnhancer(),
                   new ViewportHandler())
        { }

        internal VisionHandler(
            ArtifactStore artifactStore,
            VisionSecretStore secrets,
            PromptEnhancer enhancer,
            ViewportHandler viewportHandler,
            IImageProviderRegistry? imageProviderRegistry = null,
            ImageArtifactMaterializer? imageArtifactMaterializer = null,
            ImageSubmissionExecutor? imageSubmissionExecutor = null,
            Func<Artifact, bool>? videoArtifactIsVisible = null,
            Func<Artifact, bool>? imageArtifactIsVisible = null,
            Func<Artifact, string?, bool>? imageArtifactIsVisibleWithDir = null)
            : this(
                artifactStore,
                secrets,
                generationSecrets: null,
                enhancer,
                viewportHandler,
                imageProviderRegistry,
                imageArtifactMaterializer, imageSubmissionExecutor: imageSubmissionExecutor,
                videoArtifactIsVisible: videoArtifactIsVisible, imageArtifactIsVisible: imageArtifactIsVisible,
                imageArtifactIsVisibleWithDir: imageArtifactIsVisibleWithDir)
        { }

        internal VisionHandler(
            ArtifactStore artifactStore,
            IGenerationSecretStore generationSecrets,
            PromptEnhancer enhancer,
            ViewportHandler viewportHandler,
            IImageProviderRegistry? imageProviderRegistry = null,
            ImageArtifactMaterializer? imageArtifactMaterializer = null,
            ImageSubmissionExecutor? imageSubmissionExecutor = null,
            Func<Artifact, bool>? videoArtifactIsVisible = null,
            Func<Artifact, bool>? imageArtifactIsVisible = null,
            Func<Artifact, string?, bool>? imageArtifactIsVisibleWithDir = null)
            : this(
                artifactStore,
                new VisionSecretStore(generationSecrets),
                generationSecrets,
                enhancer,
                viewportHandler,
                imageProviderRegistry,
                imageArtifactMaterializer, imageSubmissionExecutor: imageSubmissionExecutor,
                videoArtifactIsVisible: videoArtifactIsVisible, imageArtifactIsVisible: imageArtifactIsVisible,
                imageArtifactIsVisibleWithDir: imageArtifactIsVisibleWithDir)
        { }

        private VisionHandler(
            ArtifactStore artifactStore,
            VisionSecretStore secrets,
            IGenerationSecretStore? generationSecrets,
            PromptEnhancer enhancer,
            ViewportHandler viewportHandler,
            IImageProviderRegistry? imageProviderRegistry,
            ImageArtifactMaterializer? imageArtifactMaterializer,
            ProviderCredentialMetadataCatalog? credentialMetadata = null,
            ImageSubmissionExecutor? imageSubmissionExecutor = null,
            Func<Artifact, bool>? videoArtifactIsVisible = null,
            Func<Artifact, bool>? imageArtifactIsVisible = null,
            Func<Artifact, string?, bool>? imageArtifactIsVisibleWithDir = null)
        {
            _artifactStore = artifactStore ?? throw new ArgumentNullException(nameof(artifactStore));
            _videoArtifactIsVisible = videoArtifactIsVisible;
            _imageArtifactIsVisible = imageArtifactIsVisible;
            _imageArtifactIsVisibleWithDir = imageArtifactIsVisibleWithDir;
            _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
            _generationSecrets = generationSecrets;
            _enhancer = enhancer ?? throw new ArgumentNullException(nameof(enhancer));
            _viewportHandler = viewportHandler ?? throw new ArgumentNullException(nameof(viewportHandler));
            _imageArtifactMaterializer = imageArtifactMaterializer ?? new ImageArtifactMaterializer();
            _credentialMetadata = credentialMetadata
                ?? VisionProviderRegistrations.CreateCredentialMetadata();
            _imageProviderRegistry = imageProviderRegistry
                ?? new DefaultImageProviderRegistry(
                    VisionProviderRegistrations.CreateImageRegistrations(
                        GetGeminiApiKey,
                        GetFalApiKey,
                        GetReplicateApiToken));
            _imageSubmissionExecutor = imageSubmissionExecutor ?? new ImageSubmissionExecutor(_imageProviderRegistry,
                () => CredentialStatusSecretStore.HasSecret(GenerationSecretKeys.FalApiKey));
        }

        private string? GetGeminiApiKey()
        {
            if (_generationSecrets is not null)
                return _generationSecrets.GetSecret(GenerationSecretKeys.GeminiApiKey);
            return _secrets.GetGeminiApiKey();
        }

        private string? GetFalApiKey()
        {
            if (_generationSecrets is not null)
                return _generationSecrets.GetSecret(GenerationSecretKeys.FalApiKey);
            return null;
        }

        private string? GetReplicateApiToken()
        {
            if (_generationSecrets is not null)
                return _generationSecrets.GetSecret(GenerationSecretKeys.ReplicateApiToken);
            return null;
        }

        // ─── Synchronous dispatcher (capture_depth only) ────────────────

        /// <summary>
        /// Sync entry point. Only handles <c>capture_depth</c> — the
        /// network-bound ops use <see cref="DispatchAsync"/> instead.
        /// Any other op is rejected as a defensive guard; the bridge
        /// trampoline is the primary gate.
        /// </summary>
        public ApiResponse Dispatch(string? body)
        {
            Dictionary<string, JsonElement> args;
            try
            {
                args = ParseObjectBody(body);
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
            {
                return Fail("Vision request missing required 'op' discriminator.");
            }

            try
            {
                return op switch
                {
                    "capture_depth" => CaptureDepth(args),
                    "capture_viewport" => CaptureViewport(args),
                    "preview_viewport" => PreviewViewport(args),
                    "list_views" => ListViews(args),
                    "open_image_picker" => OpenImagePicker(args),
                    "get_presentation_diagnostics" => Ok(
                        Rook.UI.Web.WebSurfacePresentationRegistry.DumpAll()),
                    // Accepted-and-scheduled semantics: returns immediately;
                    // the async gapped toggle runs fire-and-forget on the
                    // UI thread; outcomes are recorded in the ring and read
                    // via a follow-up dump.
                    "repair_presentation" => Ok(
                        Rook.UI.Web.WebSurfacePresentationRegistry.ScheduleRepairAll(
                            "operator-repair")),
                    "generate" or "enhance_prompt" or "test_api_key"
                        or "test_provider_secret" => Fail(
                        $"op '{op}' must be routed through the async dispatcher, not the sync dispatcher."),
                    "list_artifacts" or "get_artifact" or "approve_artifact"
                        or "delete_artifact" or "consume_approved"
                        or "save_viewport_preview" or "import_image"
                        or "import_image_artifact"
                        or "publish_director_video"
                        or "set_api_key" or "get_settings_overview"
                        or "set_provider_secret" or "clear_provider_secret"
                        or "list_image_models"
                        or "open_artifacts_folder" or "reveal_artifact_file" => Fail(
                        $"op '{op}' must be routed through the off-UI dispatcher, not the sync UI-thread dispatcher."),
                    _ => Fail($"Unknown vision op '{op}'."),
                };
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Fail(ex.Message);
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Vision: unhandled error in op '{op}': {ex.GetType().Name}: {ex.Message}");
                return Fail($"Vision op '{op}' failed. See Rhino command line for details.");
            }
        }

        // ─── Off-UI sync dispatcher (artifact-management ops) ───────────

        /// <summary>
        /// Off-UI sync entry point. Handles the artifact-management ops
        /// (<c>list_artifacts</c>, <c>get_artifact</c>,
        /// <c>approve_artifact</c>, <c>delete_artifact</c>,
        /// <c>consume_approved</c>, <c>open_artifacts_folder</c>,
        /// <c>reveal_artifact_file</c>) — all
        /// disk/shell-only, no Rhino state, no network. Runs on the
        /// threadpool so a large artifact store doesn't stall the Rhino
        /// UI thread during scans/deletes.
        /// Any other op is rejected as a defensive guard; the bridge
        /// trampoline is the primary gate.
        /// </summary>
        public ApiResponse DispatchOffUi(string? body)
        {
            Dictionary<string, JsonElement> args;
            try
            {
                args = ParseObjectBody(body);
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
            {
                return Fail("Vision request missing required 'op' discriminator.");
            }

            try
            {
                return op switch
                {
                    "list_artifacts" => ListArtifacts(args),
                    "get_artifact" => GetArtifact(args),
                    "approve_artifact" => ApproveArtifact(args),
                    "delete_artifact" => DeleteArtifact(args),
                    "consume_approved" => ConsumeApproved(args),
                    "save_viewport_preview" => SaveViewportPreview(args),
                    "import_image" => ImportImage(args),
                    "import_image_artifact" => ImportImageArtifact(args),
                    "publish_director_video" => PublishDirectorVideo(args),
                    "set_api_key" => SetApiKey(args),
                    "set_media_provider" => SetMediaProvider(args),
                    "set_provider_secret" => SetProviderSecret(args),
                    "clear_provider_secret" => ClearProviderSecret(args),
                    "get_settings_overview" => GetSettingsOverview(args),
                    "list_image_models" => ListImageModels(args),
                    "open_artifacts_folder" => OpenArtifactsFolder(args),
                    "reveal_artifact_file" => RevealArtifactFile(args),
                    "capture_depth" or "capture_viewport" or "preview_viewport"
                        or "list_views" or "open_image_picker" => Fail(
                        $"op '{op}' must be routed through the sync UI-thread dispatcher, not the off-UI dispatcher."),
                    "generate" or "enhance_prompt" or "test_api_key"
                        or "test_provider_secret" => Fail(
                        $"op '{op}' must be routed through the async dispatcher, not the off-UI dispatcher."),
                    _ => Fail($"Unknown vision op '{op}'."),
                };
            }
            catch (KeyNotFoundException ex)
            {
                // Artifact-lookup misses — distinct from bad input. The
                // response still lands as success=false with the message
                // the bridge maps to a 400 status code. v1 does not have
                // a separate 404 semantic; the `data` field carries the
                // distinction.
                return Fail(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }
            catch (InvalidDataException ex)
            {
                return Fail(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Fail(ex.Message);
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Vision: unhandled error in op '{op}': {ex.GetType().Name}: {ex.Message}");
                return Fail($"Vision op '{op}' failed. See Rhino command line for details.");
            }
        }

        // ─── Async dispatcher (generate + enhance_prompt) ───────────────

        /// <summary>
        /// Async entry point. Handles the network-bound ops. Accepts a
        /// <see cref="CancellationToken"/> that fires on bridge timeout —
        /// the outbound Gemini request is cancelled rather than left to
        /// spend API quota past the deadline.
        /// </summary>
        public Task<ApiResponse> DispatchAsync(string? body, CancellationToken cancellationToken = default) =>
            DispatchAsync(body, cancellationToken, new ImageExecutionContext());

        internal async Task<ApiResponse> DispatchAsync(string? body, CancellationToken cancellationToken,
            ImageExecutionContext imageContext)
        {
            Dictionary<string, JsonElement> args;
            try
            {
                args = ParseObjectBody(body);
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
            {
                return Fail("Vision request missing required 'op' discriminator.");
            }

            try
            {
                return op switch
                {
                    "generate" => await GenerateAsync(args, cancellationToken, imageContext).ConfigureAwait(false),
                    "enhance_prompt" => await EnhancePromptAsync(args, cancellationToken).ConfigureAwait(false),
                    "test_api_key" => await TestApiKeyAsync(args, cancellationToken).ConfigureAwait(false),
                    "test_provider_secret" => await TestProviderSecretAsync(args, cancellationToken).ConfigureAwait(false),
                    "capture_depth" or "capture_viewport" or "preview_viewport"
                        or "list_views" or "open_image_picker" => Fail(
                        $"op '{op}' must be routed through the sync dispatcher, not the async dispatcher."),
                    "list_artifacts" or "get_artifact" or "approve_artifact"
                        or "delete_artifact" or "consume_approved"
                        or "save_viewport_preview" or "import_image"
                        or "import_image_artifact"
                        or "publish_director_video"
                        or "set_api_key" or "get_settings_overview"
                        or "set_provider_secret" or "clear_provider_secret"
                        or "list_image_models"
                        or "open_artifacts_folder" or "reveal_artifact_file" => Fail(
                        $"op '{op}' must be routed through the off-UI dispatcher, not the async dispatcher."),
                    _ => Fail($"Unknown vision op '{op}'."),
                };
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Fail(ex.Message);
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Vision: unhandled error in op '{op}': {ex.GetType().Name}: {ex.Message}");
                return Fail($"Vision op '{op}' failed. See Rhino command line for details.");
            }
        }

        // ─── op: generate (async) ───────────────────────────────────────

        internal Task<ApiResponse> GenerateAsync(Dictionary<string, JsonElement> args, CancellationToken cancellationToken) =>
            GenerateAsync(args, cancellationToken, new ImageExecutionContext());

        internal async Task<ApiResponse> GenerateAsync(Dictionary<string, JsonElement> args,
            CancellationToken cancellationToken, ImageExecutionContext imageContext)
        {
            var workResult = BuildImageGenerationWorkItem(args);
            if (!workResult.Success)
                return workResult.Failure!;
            var work = workResult.WorkItem!;

            ApiResponse Failure(GenerationError error, string legacy) =>
                ImageFailureProjection.FromExecution(error, imageContext) ?? Fail(legacy);
            try
            {
                var execution = await _imageSubmissionExecutor.SubmitAsync(work.Request, work.ResolvedModel,
                    work.ResolvedMedia, imageContext, cancellationToken).ConfigureAwait(false);
                var submit = execution.Outcome;
                var effectiveModel = execution.Execution.EffectiveModel ?? work.ResolvedModel;
                var effectiveRequest = execution.Execution.EffectiveRequest ?? work.Request;
                cancellationToken.ThrowIfCancellationRequested();

                if (submit is FailedSubmitOutcome failedSubmit)
                {
                    if (IsGeminiMissingApiKey(failedSubmit.Error)
                        || IsFalMissingApiKey(failedSubmit.Error))
                        return Failure(failedSubmit.Error, failedSubmit.Error.Message);

                    return Failure(failedSubmit.Error, "Image generation failed. " +
                        GenericizeProviderError(failedSubmit.Error.Message));
                }

                if (submit is not SyncSubmitOutcome sync)
                {
                    return Fail("Image generation failed. Provider returned an async job.");
                }

                if (sync.Result is FailedResultOutcome failedResult)
                {
                    return Failure(failedResult.Error, "Image generation failed. " +
                        GenericizeProviderError(failedResult.Error.Message));
                }

                if (sync.Result is not SuccessResultOutcome success)
                {
                    return Fail("Image generation failed. Provider returned an unknown result shape.");
                }

                var providerArtifact = success.Envelope.Artifacts
                    .FirstOrDefault(a => string.Equals(
                        a.Role,
                        ImageMediaRoles.Image,
                        StringComparison.Ordinal))
                    ?? success.Envelope.Artifacts.FirstOrDefault();
                if (providerArtifact is null)
                {
                    return Fail("Image generation failed. Provider result did not contain an image artifact.");
                }

                imageContext.SetPhase(ImageExecutionPhase.Materialization);
                var materialized = await ImageSubmissionExecutor.AwaitAsync(_imageArtifactMaterializer
                    .MaterializeAsync(providerArtifact, cancellationToken), cancellationToken).ConfigureAwait(false);
                if (!materialized.Success || materialized.Bytes is null)
                {
                    var error = materialized.Error ?? new GenerationError(GenerationErrorCode.ExecutionFailed,
                        "Image artifact could not be materialized.", false);
                    return Failure(error, "Image generation failed. " + GenericizeProviderError(error.Message));
                }

                var imageBytes = materialized.Bytes;
                var mimeType = materialized.MimeType ?? "image/png";
                var extension = ExtensionForMime(mimeType);
                var generatedAt = DateTime.Now;
                var providerModel = effectiveModel.ProviderName == "fal" && ImageRoutingCodec.IsFalModel(effectiveModel.ModelId)
                    ? effectiveModel.ModelId : MetadataString(success.Envelope.EnvelopeMetadata, "modelVersion")
                    ?? MetadataString(providerArtifact.ProviderMetadata, "model")
                    ?? work.ResolvedModel.ModelId;

                var metadata = new Dictionary<string, JsonNode?>
                {
                    ["prompt"] = work.Request.Prompt,
                    ["model"] = providerModel,
                    ["resolution"] = effectiveRequest.Resolution,
                    ["aspect_ratio"] = string.IsNullOrEmpty(effectiveRequest.AspectRatio)
                        ? "auto"
                        : effectiveRequest.AspectRatio,
                    ["mime_type"] = mimeType,
                    ["generated_at"] = generatedAt.ToString("o"),
                    ["reference_count"] = work.Request.ReferenceImages?.Count ?? 0,
                };

                imageContext.SetPhase(ImageExecutionPhase.Publication);
                ImageFailureProjection.AddArtifactRouting(metadata, imageContext.Snapshot());
                if (effectiveModel.ProviderName == "fal" && ImageRoutingCodec.IsFalModel(effectiveModel.ModelId))
                    metadata["provider"] = "fal";
                cancellationToken.ThrowIfCancellationRequested();
                var publicationGuard = effectiveModel.Provider as IGenerationPublicationGuard;
                if (publicationGuard is not null)
                {
                    var error = await publicationGuard.ValidatePublicationAsync(
                        success.Envelope.EnvelopeMetadata, cancellationToken).ConfigureAwait(false);
                    if (error is not null) return Fail(error.Message);
                }
                if (success.Envelope.EnvelopeMetadata.TryGetValue("vertex_binding", out var binding))
                    metadata["vertex_binding"] = binding.DeepClone();

                var blob = new BlobInput("image", imageBytes, extension);
                var artifact = _artifactStore.Create(
                    kind: ArtifactKindGeneratedImage,
                    blobs: new[] { blob },
                    parentIds: work.ParentArtifactIds,
                    metadata: metadata);

                try
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (publicationGuard is not null)
                    {
                        var error = await publicationGuard.ValidatePublicationAsync(
                            success.Envelope.EnvelopeMetadata, cancellationToken).ConfigureAwait(false);
                        if (error is not null)
                        {
                            _artifactStore.Delete(artifact.Id);
                            return Fail(error.Message);
                        }
                    }
                    return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
                }
                catch
                {
                    _artifactStore.Delete(artifact.Id);
                    throw;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                imageContext.SetCredentialFailure(null); imageContext.SetPhase(ImageExecutionPhase.Interruption);
                return Failure(new GenerationError(GenerationErrorCode.Interrupted, "Image generation interrupted.", false),
                    "Image generation interrupted.");
            }
            catch (Exception)
            {
                var structured = ImageFailureProjection.FromExecution(new GenerationError(
                    GenerationErrorCode.ExecutionFailed, "Image generation failed during materialization or publication.", false), imageContext);
                if (structured != null) return structured;
                throw;
            }
        }

        internal ImageGenerationWorkItemResult BuildImageGenerationWorkItem(
            Dictionary<string, JsonElement> args)
            => BuildImageGenerationWorkItem(
                args,
                ImageGenerationWorkItemOptions.SyncGenerate);

        internal ImageGenerationWorkItemResult BuildImageGenerationWorkItem(
            Dictionary<string, JsonElement> args,
            ImageGenerationWorkItemOptions options)
        {
            if (options is null) throw new ArgumentNullException(nameof(options));

            args = ResolveImageAlias(args);
            var modelInput = GetStringArg(args, "model");
            var model = string.IsNullOrWhiteSpace(modelInput)
                ? GeminiImageCapabilities.ResolveShortName(modelInput)
                : modelInput!.Trim();
            var resolutionInput = GetStringArg(args, "resolution");
            var aspectRatio = NormalizeAspectRatioForProvider(
                GetStringArg(args, "aspect_ratio"));

            if (!_imageProviderRegistry.TryResolve(model, out var resolvedModel))
            {
                model = GeminiImageCapabilities.ResolveShortName(modelInput);
                if (!_imageProviderRegistry.TryResolve(model, out resolvedModel))
                    return ImageGenerationWorkItemResult.Fail(new ApiResponse
                    {
                        Success = false, HttpStatus = 400,
                        Data = new Dictionary<string, object?> { ["code"] = "model_unavailable", ["field"] = "model", ["message"] = $"Unknown or unavailable image model '{model}'." }
                    });
            }
            if (resolvedModel.Provider is IConfiguredGenerationProvider ||
                (GeminiImageCapabilities.IsNanoBanana3(resolvedModel.ModelId) && !options.AllowPromptOnlyAsyncTextToImage))
                return ImageGenerationWorkItemResult.Fail(new ApiResponse
                {
                    Success = false, HttpStatus = 400,
                    Data = new Dictionary<string, object?> { ["code"] = "image_job_required", ["field"] = "model", ["message"] = "Use image_estimate and confirmed image_generate_start for this model." }
                });
            var prompt = resolvedModel.ModelId == GeminiImageCapabilities.NanoBanana3Layers &&
                string.IsNullOrWhiteSpace(GetStringArg(args, "prompt")) ? "" : RequireString(args, "prompt", MaxPromptLength);
            if (args.TryGetValue("seed", out var seedEl)
                && seedEl.ValueKind != JsonValueKind.Null
                && seedEl.ValueKind != JsonValueKind.Undefined)
            {
                throw new ArgumentException("Field 'seed' is not supported by this image model.");
            }
            if (args.TryGetValue("duration_seconds", out var durationEl)
                && durationEl.ValueKind != JsonValueKind.Null
                && durationEl.ValueKind != JsonValueKind.Undefined)
            {
                throw new ArgumentException("Field 'duration_seconds' is not supported by image models.");
            }
            string? requestedOperation = null;
            if (args.TryGetValue("operation", out var operationEl)
                && operationEl.ValueKind != JsonValueKind.Null
                && operationEl.ValueKind != JsonValueKind.Undefined)
            {
                if (operationEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("'operation' must be a string.");
                requestedOperation = operationEl.GetString()!.Trim();
                if (requestedOperation is not ("text_to_image" or "image_to_image"))
                {
                    throw new ArgumentException(
                        $"Unsupported operation '{requestedOperation}'; expected 'text_to_image' or 'image_to_image'.");
                }
            }
            var mediaLimits = MediaLimitsForModel(resolvedModel);

            var hasMediaField = args.TryGetValue("media", out var mediaEl);
            var hasInputArtifactField =
                args.TryGetValue("input_image", out var inputArtifactEl);
            JsonElement inputImageEl = default;
            var hasLegacyInputImageField =
                !hasInputArtifactField
                && args.TryGetValue("input_image_path", out inputImageEl);
            var hasArtifactReferencesField =
                args.TryGetValue("reference_images", out var artifactRefsEl);
            JsonElement refsEl = default;
            var hasLegacyReferencesField =
                !hasArtifactReferencesField
                && args.TryGetValue("reference_image_paths", out refsEl);

            if (hasMediaField && (hasInputArtifactField || hasLegacyInputImageField
                || hasArtifactReferencesField || hasLegacyReferencesField))
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Cannot combine 'media' with legacy input_image or reference_image fields."));
            }

            var hasInputImage = false;
            var allowPromptOnly = options.AllowPromptOnlyAsyncTextToImage
                && resolvedModel.Capability.SupportsTextToImage;
            if (string.Equals(requestedOperation, "text_to_image", StringComparison.Ordinal))
            {
                if (!resolvedModel.Capability.SupportsTextToImage)
                {
                    return ImageGenerationWorkItemResult.Fail(
                        Fail("Selected image model does not support text_to_image."));
                }
                if (!options.AllowPromptOnlyAsyncTextToImage)
                {
                    return ImageGenerationWorkItemResult.Fail(
                        Fail("Synchronous view rendering requires an input image and does not support 'text_to_image'."));
                }
            }
            else if (string.Equals(requestedOperation, "image_to_image", StringComparison.Ordinal))
            {
                if (!resolvedModel.Capability.SupportsImageToImage)
                {
                    return ImageGenerationWorkItemResult.Fail(
                        Fail("Selected image model does not support image_to_image."));
                }
                allowPromptOnly = false;
            }

            long aggregateBytes = 0;
            MediaRef? inputRef = null;
            IReadOnlyList<MediaRef>? referenceRefs = null;
            if (hasMediaField)
            {
                var parsedMedia = ParseLegacyMediaEntries(mediaEl);
                inputRef = parsedMedia.InputRef;
                hasInputImage = inputRef is not null;
                if (parsedMedia.ReferenceRefs.Count > 0)
                {
                    if (resolvedModel.Capability.MaxReferenceImages == 0)
                    {
                        return ImageGenerationWorkItemResult.Fail(
                            Fail("Selected image model does not support reference images."));
                    }
                    if (parsedMedia.ReferenceRefs.Count > resolvedModel.Capability.MaxReferenceImages)
                    {
                        throw new ArgumentException(
                            $"media reference_image count exceeds the limit of {resolvedModel.Capability.MaxReferenceImages}.");
                    }
                    referenceRefs = parsedMedia.ReferenceRefs;
                }
            }
            else if (hasInputArtifactField)
            {
                inputRef = ParseImageArtifactMediaRef(
                    inputArtifactEl,
                    "input_image",
                    ImageMediaRoles.InputImage);
                hasInputImage = true;
            }
            else if (hasLegacyInputImageField)
            {
                hasInputImage = inputImageEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(inputImageEl.GetString());
            }

            if (hasLegacyInputImageField && !hasInputImage)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Missing or non-string field 'input_image_path'."));
            }

            if (!hasInputImage && !allowPromptOnly)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail(hasMediaField
                        ? "Missing required 'primary_image' entry in 'media'."
                        : "Missing or non-string field 'input_image_path'."));
            }

            var resolution = string.IsNullOrWhiteSpace(resolutionInput)
                ? DefaultResolutionForCapability(resolvedModel.Capability)
                : resolutionInput!;
            if (aspectRatio is null && !hasInputImage && allowPromptOnly)
            {
                aspectRatio = DefaultPromptOnlyAspectRatioForCapability(
                    resolvedModel.Capability);
            }

            if (hasInputImage && !resolvedModel.Capability.SupportsImageToImage)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Selected image model does not support source image input."));
            }

            if (!hasMediaField && hasArtifactReferencesField
                && resolvedModel.Capability.MaxReferenceImages == 0)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Selected image model does not support reference_images."));
            }

            if (!hasMediaField && hasLegacyReferencesField
                && resolvedModel.Capability.MaxReferenceImages == 0)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Selected image model does not support reference_image_paths."));
            }

            // Track aggregate raw bytes across primary + all references
            // to enforce the active model's aggregate byte cap. Base64 expansion happens
            // downstream — we cap BEFORE encoding to avoid exceeding
            // Gemini's practical inline-payload limit.
            if (!hasMediaField && hasLegacyInputImageField && hasInputImage)
            {
                var inputImagePath = inputImageEl.GetString()!;
                if (!File.Exists(inputImagePath))
                {
                    throw new ArgumentException(
                        $"input_image_path does not exist: '{inputImagePath}'.");
                }
                var info = new FileInfo(inputImagePath);
                if (info.Length > mediaLimits.SingleBytes)
                {
                    throw new ArgumentException(
                        $"input_image_path exceeds size limit of {mediaLimits.SingleBytes} bytes " +
                        $"({info.Length} bytes).");
                }
                aggregateBytes = info.Length;
                inputRef = MediaRef.ForPath(inputImagePath, ImageMediaRoles.InputImage);
            }

            if (!hasMediaField && hasArtifactReferencesField)
            {
                if (artifactRefsEl.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("'reference_images' must be an array.");

                if (artifactRefsEl.GetArrayLength() > resolvedModel.Capability.MaxReferenceImages)
                {
                    throw new ArgumentException(
                        $"reference_images exceeds the limit of {resolvedModel.Capability.MaxReferenceImages}.");
                }

                var list = new List<MediaRef>();
                var idx = 0;
                foreach (var el in artifactRefsEl.EnumerateArray())
                {
                    list.Add(ParseImageArtifactMediaRef(
                        el,
                        $"reference_images[{idx}]",
                        ImageMediaRoles.ReferenceImage));
                    idx++;
                }
                referenceRefs = list;
            }
            else if (hasLegacyReferencesField
                && refsEl.ValueKind == JsonValueKind.Array)
            {
                if (refsEl.GetArrayLength() > resolvedModel.Capability.MaxReferenceImages)
                {
                    throw new ArgumentException(
                        $"reference_image_paths exceeds the limit of {resolvedModel.Capability.MaxReferenceImages}.");
                }
                var list = new List<MediaRef>();
                foreach (var el in refsEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String)
                        throw new ArgumentException("reference_image_paths entries must be strings.");
                    var path = el.GetString()!;
                    if (!File.Exists(path))
                        throw new ArgumentException($"reference_image_paths entry not found: '{path}'.");
                    var refInfo = new FileInfo(path);
                    if (refInfo.Length > mediaLimits.SingleBytes)
                        throw new ArgumentException($"reference image exceeds size limit: '{path}'.");
                    aggregateBytes += refInfo.Length;
                    if (aggregateBytes > mediaLimits.AggregateBytes)
                    {
                        throw new ArgumentException(
                            $"Aggregate image payload exceeds {mediaLimits.AggregateBytes} bytes " +
                            $"({aggregateBytes} bytes so far). Reduce the number or size of " +
                            "reference images.");
                    }
                    var mediaRef = MediaRef.ForPath(path, ImageMediaRoles.ReferenceImage);
                    list.Add(mediaRef);
                }
                referenceRefs = list;
            }

            if (string.Equals(requestedOperation, "text_to_image", StringComparison.Ordinal)
                && (hasInputImage || (referenceRefs is { Count: > 0 })))
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail("Operation 'text_to_image' cannot include input_image or reference_image media."));
            }

            var optionsJson = new JsonObject();
            if (args.TryGetValue("options", out var optionsEl)
                && optionsEl.ValueKind != JsonValueKind.Null
                && optionsEl.ValueKind != JsonValueKind.Undefined)
            {
                if (optionsEl.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("'options' must be a JSON object.");
                optionsJson = JsonNode.Parse(optionsEl.GetRawText())!.AsObject();
            }
            var optionsResult = resolvedModel.OptionsCodec.Deserialize(optionsJson);
            if (!optionsResult.Success || optionsResult.Options is null)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail(optionsResult.Error?.Message
                        ?? "Image provider options could not be decoded."));
            }

            var mediaRefs = new List<MediaRef>();
            if (inputRef is not null) mediaRefs.Add(inputRef);
            if (referenceRefs is not null) mediaRefs.AddRange(referenceRefs);
            var mediaResolution = ResolveImageMediaRefs(
                mediaRefs,
                mediaLimits.SingleBytes,
                mediaLimits.AggregateBytes);
            if (!mediaResolution.Success)
            {
                return ImageGenerationWorkItemResult.Fail(
                    Fail(mediaResolution.Error?.Message
                        ?? "Image media resolution failed."));
            }

            if (string.Equals(resolvedModel.ModelId, Services.Vision.Image.Fal.FalImageCapabilities.GptImage2Edit, StringComparison.Ordinal))
            {
                var sourcePayload = Services.Vision.Image.Fal.FalGptImage2EditSourcePayload.FromResolvedMedia(
                    mediaResolution.Resolved!);
                if (sourcePayload.Error is { } sourceError)
                {
                    return ImageGenerationWorkItemResult.Fail(Fail(sourceError.Message));
                }
            }
            else if ((string.Equals(resolvedModel.ProviderName, Services.Vision.Image.Fal.FalImageCapabilities.ProviderName, StringComparison.Ordinal)
                && ImageRoutingCodec.IsFalModel(resolvedModel.ModelId))
                || string.Equals(resolvedModel.ProviderName, Services.Vision.Image.Gemini.GeminiImageCapabilities.ProviderName, StringComparison.Ordinal)
                || string.Equals(resolvedModel.ProviderName, "vertex_ai", StringComparison.Ordinal))
            {
                foreach (var item in mediaResolution.Resolved!.Values)
                {
                    if (!ImageMimeDetector.IsPngJpegOrWebp(item.MimeType))
                    {
                        return ImageGenerationWorkItemResult.Fail(
                            Fail($"Model '{resolvedModel.ModelId}' only supports PNG, JPEG, or WebP media; got '{item.MimeType}'."));
                    }
                }
            }

            var imageRequest = new ImageGenerationRequest(
                Model: resolvedModel.ModelId,
                Prompt: prompt,
                Resolution: resolution,
                AspectRatio: aspectRatio ?? "",
                NumberOfImages: 1,
                ReferenceImages: referenceRefs,
                Options: optionsResult.Options);

            if (resolvedModel.Provider is ReplicateImageProvider
                && string.Equals(resolvedModel.ModelId, ReplicateImageCapabilities.Flux2Pro, StringComparison.Ordinal))
            {
                var replicateSource = ReplicateImageSourcePayload.FromResolvedMedia(
                    imageRequest,
                    mediaResolution.Resolved!);
                if (replicateSource.Error is { } replicateError)
                {
                    return ImageGenerationWorkItemResult.Fail(Fail(replicateError.Message));
                }
            }

            var validation = resolvedModel.OptionsCodec.Validate(
                imageRequest, imageRequest.Options, resolvedModel.Capability);
            if (!validation.Success)
            {
                if (resolvedModel.ProviderName == "fal" && ImageRoutingCodec.IsFalModel(resolvedModel.ModelId))
                    return ImageGenerationWorkItemResult.Fail(new ApiResponse { Success = false, HttpStatus = 400,
                        Data = ImageFailureProjection.Build(new GenerationError(GenerationErrorCode.InvalidRequest,
                            validation.Message ?? "Image provider request is invalid.", false, validation.Field),
                            resolvedModel.ProviderName, resolvedModel.ModelId, new(null, null), ImageFalDispatchState.NotStarted) });
                return ImageGenerationWorkItemResult.Fail(
                    Fail(validation.Message ?? "Image provider request is invalid."));
            }

            return ImageGenerationWorkItemResult.Ok(
                new ImageGenerationWorkItem(
                    imageRequest,
                    resolvedModel,
                    mediaResolution.Resolved!,
                    CollectParentArtifactIds(mediaRefs)));
        }

        private static (long SingleBytes, long AggregateBytes) MediaLimitsForModel(
            ResolvedImageModel resolvedModel)
        {
            if (resolvedModel is null)
                throw new ArgumentNullException(nameof(resolvedModel));

            if (string.Equals(
                    resolvedModel.ProviderName,
                    ReplicateImageCapabilities.ProviderName,
                    StringComparison.Ordinal)
                && string.Equals(
                    resolvedModel.ModelId,
                    ReplicateImageCapabilities.Flux2Pro,
                    StringComparison.Ordinal))
            {
                var safety = ReplicateImageCapabilities.Flux2ProMediaPolicy.Safety;
                return (
                    safety.MaxSingleReadBytes,
                    safety.MaxAggregateReadBytes);
            }

            // The inline models may use the full existing bundle budget for a single
            // image. The fal routes can send larger originals by expiring CDN URL.
            if (resolvedModel.ProviderName == "fal" && (ImageRoutingCodec.IsFalModel(resolvedModel.ModelId)
                || resolvedModel.ModelId == FalImageCapabilities.GptImage2Edit))
                return (MaxConfiguredInputImageBytes, MaxConfiguredAggregateImageBytes);
            if (resolvedModel.ModelId == VertexImageProvider.ModelKey ||
                resolvedModel.ProviderName == "gemini" && ImageRoutingCodec.FalModel(resolvedModel.ModelId) != null)
                return (MaxAggregateImageBytes, MaxAggregateImageBytes);

            return (MaxInputImageBytes, MaxAggregateImageBytes);
        }

        // Full model ids represent explicit provider choices. Only short names
        // follow the saved preference, then the configured provider order.
        internal Dictionary<string, JsonElement> ResolveImageAlias(Dictionary<string, JsonElement> args)
        {
            var alias = GetStringArg(args, "model")?.Trim() ?? "";
            if (!GeminiImageCapabilities.ShortNameToId.TryGetValue(alias, out var direct) ||
                _imageProviderRegistry.TryResolve(alias, out _))
                return args;

            var preference = _secrets.ProviderPreference;
            bool Available(string provider) => BuildCredentialStatusForProvider(provider).Availability
                is not (ProviderCredentialAvailability.MissingRequiredSecret or ProviderCredentialAvailability.InvalidCredential);

            bool google = Available("gemini"), fal = Available("fal");
            if (!GeminiImageCapabilities.IsNanoBanana3(direct))
            {
                // Select the configured transport before applying its media size limits.
                if (direct == GeminiImageCapabilities.NanoBanana2 && (preference == "vertex_ai" || !google && !fal)
                    && _imageProviderRegistry.TryResolve(VertexImageProvider.ModelKey, out var vertex)
                    && vertex.Provider is VertexImageProvider provider && provider.HasConfiguredAccount())
                    return WithModel(VertexImageProvider.ModelKey);
                if (!fal || (google && preference != "fal")) return WithModel(direct);
                var legacy = WithModel(ImageRoutingCodec.FalModel(direct)!);
                if (direct == GeminiImageCapabilities.NanoBanana2 && GetStringArg(args, "resolution") == "512")
                    legacy["resolution"] = JsonSerializer.SerializeToElement("0.5K");
                return legacy;
            }

            var falId = ImageRoutingCodec.FalModel(direct)!;
            if (fal && _imageProviderRegistry is DefaultImageProviderRegistry { Catalog: { } catalog }
                && _imageProviderRegistry.TryResolve(falId, out var configured)
                && configured.Provider is IConfiguredGenerationProvider)
            {
                var routed = WithModel(falId);
                if (!routed.ContainsKey("operation"))
                {
                    var hasMedia = routed.TryGetValue("media", out var media) && media.ValueKind == JsonValueKind.Array && media.GetArrayLength() > 0;
                    routed["operation"] = JsonSerializer.SerializeToElement(hasMedia ? "image_to_image" : "text_to_image");
                }
                // Validate options against the same contracts as estimation, before
                // resolving any blobs. A single available route reports its own errors.
                if (!google) return routed;
                var falValid = FalConfiguredRequestParser.Parse(FalConfiguredRequestParser.ToJson(routed), catalog, "image").Success;
                if (falValid && (preference == "fal" || !GoogleSupportsImageSettings(args, direct)))
                    return routed;
            }
            if (args.ContainsKey("quote_fingerprint"))
                throw new ArgumentException("The selected provider changed. Request a new image estimate before submitting.");
            return WithModel(direct);

            Dictionary<string, JsonElement> WithModel(string id) =>
                new(args) { ["model"] = JsonSerializer.SerializeToElement(id) };
        }

        private bool GoogleSupportsImageSettings(Dictionary<string, JsonElement> args, string id)
        {
            if (!_imageProviderRegistry.TryResolve(id, out var google) ||
                args.TryGetValue("seed", out var seed) && seed.ValueKind != JsonValueKind.Null)
                return false;
            var options = new JsonObject();
            if (args.TryGetValue("options", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.Object) return false;
                options = JsonNode.Parse(value.GetRawText())!.AsObject();
            }
            var decoded = google.OptionsCodec.Deserialize(options);
            if (!decoded.Success || decoded.Options == null) return false;
            List<MediaRef>? references = null;
            if (args.TryGetValue("media", out var media))
            {
                try { references = ParseLegacyMediaEntries(media).ReferenceRefs; }
                catch (ArgumentException) { return false; }
            }
            var request = new ImageGenerationRequest(id, GetStringArg(args, "prompt") ?? "",
                GetStringArg(args, "resolution") ?? "", NormalizeAspectRatioForProvider(GetStringArg(args, "aspect_ratio")) ?? "",
                1, references, decoded.Options);
            return google.OptionsCodec.Validate(request, request.Options, google.Capability).Success;
        }

        internal IImageProviderRegistry ImageRegistry => _imageProviderRegistry;
        internal MediaResolutionResult ResolveConfiguredImageMedia(IReadOnlyList<MediaRef> refs)
            => new ArtifactImageMediaResolver(
                    _artifactStore,
                    MaxConfiguredInputImageBytes,
                    MaxConfiguredAggregateImageBytes,
                    preserveArtifactRoles: true,
                    isArtifactVisible: IsPublishedVideoVisible)
                .ResolveAllAsync(refs, CancellationToken.None).GetAwaiter().GetResult();

        private MediaResolutionResult ResolveImageMediaRefs(
            IReadOnlyList<MediaRef> refs,
            long maxSingleImageBytes,
            long maxAggregateImageBytes)
            => new ArtifactImageMediaResolver(
                    _artifactStore,
                    maxSingleImageBytes,
                    maxAggregateImageBytes,
                    isArtifactVisible: IsPublishedVideoVisible)
                .ResolveAllAsync(refs, CancellationToken.None)
                .GetAwaiter().GetResult();

        private static IReadOnlyList<Guid> CollectParentArtifactIds(
            IEnumerable<MediaRef> refs)
            => refs
                .Where(r => r.Kind == MediaRefKind.Artifact
                    && r.ArtifactId is { } id
                    && id != Guid.Empty)
                .Select(r => r.ArtifactId!.Value)
                .Distinct()
                .ToList();

        private static string DefaultResolutionForCapability(ImageCapability capability)
        {
            if (string.Equals(capability.Id, GeminiImageCapabilities.NanoBanana2,
                    StringComparison.Ordinal)
                || string.Equals(capability.Id, GeminiImageCapabilities.DefaultShortName,
                    StringComparison.Ordinal))
            {
                return "1K";
            }

            return capability.Resolutions.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r))
                ?? "1K";
        }

        private static string? DefaultPromptOnlyAspectRatioForCapability(
            ImageCapability capability)
            => capability.AspectRatios.FirstOrDefault(r =>
                !string.IsNullOrWhiteSpace(r)
                && !r.Equals("match_input_image", StringComparison.OrdinalIgnoreCase));

        private static MediaRef ParseImageArtifactMediaRef(
            JsonElement el,
            string fieldPath,
            string runtimeRole)
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new ArgumentException($"'{fieldPath}' must be a JSON object.");

            string? kind = null;
            if (el.TryGetProperty("kind", out var kindEl)
                && kindEl.ValueKind == JsonValueKind.String)
            {
                kind = kindEl.GetString();
            }

            if (string.IsNullOrEmpty(kind))
                throw new ArgumentException(
                    $"'{fieldPath}.kind' is required and must be a string.");

            if (!string.Equals(kind, "artifact_id", StringComparison.Ordinal))
                throw new ArgumentException(
                    $"'{fieldPath}.kind' must be 'artifact_id', got '{kind}'.");

            string? rawId = null;
            if (el.TryGetProperty("artifact_id", out var idEl)
                && idEl.ValueKind == JsonValueKind.String)
            {
                rawId = idEl.GetString();
            }

            if (string.IsNullOrEmpty(rawId)
                || !Guid.TryParseExact(rawId, "D", out var artifactId)
                || artifactId == Guid.Empty)
            {
                throw new ArgumentException(
                    $"'{fieldPath}.artifact_id' must be a non-empty GUID in 'D' format.");
            }

            string? role = null;
            if (el.TryGetProperty("role", out var roleEl)
                && roleEl.ValueKind == JsonValueKind.String)
            {
                role = roleEl.GetString();
            }

            if (!string.Equals(role, ImageMediaRoles.Image, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"'{fieldPath}.role' is required and must be 'image'.");
            }

            return MediaRef.ForArtifact(artifactId, runtimeRole);
        }

        private static (MediaRef? InputRef, List<MediaRef> ReferenceRefs) ParseLegacyMediaEntries(
            JsonElement mediaEl)
        {
            if (mediaEl.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'media' must be a JSON array.");

            MediaRef? inputRef = null;
            var referenceRefs = new List<MediaRef>();
            var index = 0;
            foreach (var entry in mediaEl.EnumerateArray())
            {
                var path = $"media[{index}]";
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"'{path}' must be a JSON object.");

                foreach (var prop in entry.EnumerateObject())
                {
                    if (prop.Name is not ("semantic_role" or "artifact_id" or "artifact_role"))
                        throw new ArgumentException($"'{path}' contains unsupported property '{prop.Name}'.");
                }

                string? semanticRole = null;
                if (entry.TryGetProperty("semantic_role", out var srEl)
                    && srEl.ValueKind == JsonValueKind.String)
                {
                    semanticRole = srEl.GetString();
                }
                if (string.IsNullOrWhiteSpace(semanticRole))
                    throw new ArgumentException($"'{path}.semantic_role' is required and must be a string.");

                string? rawId = null;
                if (entry.TryGetProperty("artifact_id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.String)
                {
                    rawId = idEl.GetString();
                }
                if (string.IsNullOrEmpty(rawId)
                    || !Guid.TryParseExact(rawId, "D", out var artifactId)
                    || artifactId == Guid.Empty)
                {
                    throw new ArgumentException($"'{path}.artifact_id' must be a non-empty GUID in 'D' format.");
                }

                if (entry.TryGetProperty("artifact_role", out var arEl)
                    && arEl.ValueKind != JsonValueKind.Undefined
                    && arEl.ValueKind != JsonValueKind.Null)
                {
                    if (arEl.ValueKind != JsonValueKind.String
                        || !string.Equals(arEl.GetString(), ImageMediaRoles.Image, StringComparison.Ordinal))
                    {
                        throw new ArgumentException($"'{path}.artifact_role' must be 'image' for this model.");
                    }
                }

                if (string.Equals(semanticRole, "primary_image", StringComparison.Ordinal))
                {
                    if (inputRef is not null)
                        throw new ArgumentException("Duplicate 'primary_image' entry in 'media'.");
                    inputRef = MediaRef.ForArtifact(artifactId, ImageMediaRoles.InputImage);
                }
                else if (string.Equals(semanticRole, "reference_image", StringComparison.Ordinal))
                {
                    referenceRefs.Add(MediaRef.ForArtifact(artifactId, ImageMediaRoles.ReferenceImage));
                }
                else
                {
                    throw new ArgumentException(
                        $"'{path}.semantic_role' must be 'primary_image' or 'reference_image', got '{semanticRole}'.");
                }

                index++;
            }

            return (inputRef, referenceRefs);
        }

        // ─── op: enhance_prompt (async) ─────────────────────────────────

        internal async Task<ApiResponse> EnhancePromptAsync(
            Dictionary<string, JsonElement> args, CancellationToken cancellationToken)
        {
            var prompt = RequireString(args, "prompt", MaxPromptLength);
            var context = GetStringArg(args, "context");
            if (context != null && context.Length > MaxContextLength)
            {
                throw new ArgumentException(
                    $"context exceeds maximum length of {MaxContextLength}.");
            }

            var result = await _enhancer.EnhanceWithFallbackAsync(
                GetGeminiApiKey(), GetFalApiKey, prompt, context, cancellationToken).ConfigureAwait(false);

            if (!result.Success || string.IsNullOrEmpty(result.EnhancedPrompt))
            {
                return Fail(
                    result.Error ?? "Prompt enhancement failed.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            var metadata = new Dictionary<string, JsonNode?>
            {
                ["original_prompt"] = prompt,
                ["context"] = context,
                ["provider"] = result.Provider,
                ["model"] = result.Model,
                ["fallback_used"] = result.FallbackUsed,
                ["fallback_reason"] = result.FallbackReason,
                // Surface the enhanced text in metadata so bridge consumers
                // can read it without a secondary fetch against the blob
                // (CSP `connect-src 'none'` blocks XHR/fetch against the
                // virtual host; image tags still work for blob roles but
                // not for text). The blob on disk remains authoritative;
                // this is a convenience field for the UI and for agents
                // pulling the artifact envelope.
                ["enhanced_prompt"] = result.EnhancedPrompt!,
            };

            var blob = new BlobInput(
                "prompt",
                Encoding.UTF8.GetBytes(result.EnhancedPrompt!),
                "json");

            var artifact = _artifactStore.Create(
                kind: ArtifactKindEnhancedPrompt,
                blobs: new[] { blob },
                metadata: metadata);

            return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
        }

        // ─── op: test_api_key (async) ───────────────────────────────────

        /// <summary>
        /// UI-only check against Google's model directory. A candidate key is
        /// used only for this check and never updates the saved key's catalog.
        /// </summary>
        internal async Task<ApiResponse> TestApiKeyAsync(
            Dictionary<string, JsonElement> args, CancellationToken cancellationToken)
        {
            string? apiKey = GetStringArg(args, "api_key");
            if (string.IsNullOrEmpty(apiKey))
            {
                try
                {
                    apiKey = _secrets.GetGeminiApiKey();
                }
                catch (InvalidOperationException ex)
                {
                    return Fail(ex.Message);
                }
                if (string.IsNullOrEmpty(apiKey))
                {
                    return Fail(
                        "No API key provided or stored. Pass 'api_key' to test a " +
                        "candidate key, or configure one via set_api_key first.");
                }
            }

            var result = await TestGeminiProviderSecretAsync(
                apiKey!, cancellationToken).ConfigureAwait(false);
            if (string.Equals(result.ValidationState, "valid", StringComparison.Ordinal))
            {
                return Ok(new Dictionary<string, object?> { ["ok"] = true });
            }
            return Fail(result.Message ?? "API key test failed.");
        }

        internal async Task<ApiResponse> TestProviderSecretAsync(
            Dictionary<string, JsonElement> args, CancellationToken cancellationToken)
        {
            var (metadata, requirement, error) = ResolveProviderSecret(args);
            if (error is not null) return Fail(error);

            var hasCandidate = args.ContainsKey("candidate_value");
            string? value;
            if (hasCandidate)
            {
                value = GetStringArg(args, "candidate_value");
            }
            else
            {
                if (!TryGetProviderSecretStore(out var secretStore, out var storeError))
                    return Fail(storeError);
                value = secretStore!.GetSecret(requirement!.Key);
            }

            if (hasCandidate && string.IsNullOrWhiteSpace(value))
                return Fail("Credential value must be non-empty.");

            if (!hasCandidate && string.IsNullOrEmpty(value))
            {
                return Fail(
                    $"No stored credential for provider '{metadata!.ProviderName}' key '{requirement!.Key}'.");
            }

            if (string.IsNullOrWhiteSpace(value))
                return Fail("Credential value must be non-empty.");

            if (string.Equals(metadata!.ProviderName, "gemini", StringComparison.Ordinal)
                && string.Equals(requirement!.Key, GenerationSecretKeys.GeminiApiKey, StringComparison.Ordinal))
            {
                var result = await TestGeminiProviderSecretAsync(
                    value!, cancellationToken, remember: !hasCandidate).ConfigureAwait(false);
                return Ok(ProviderSecretTestEnvelope(
                    "gemini",
                    GenerationSecretKeys.GeminiApiKey,
                    result.ValidationState,
                    result.Message));
            }

            if (string.Equals(metadata.ProviderName, "fal", StringComparison.Ordinal)
                && string.Equals(requirement!.Key, GenerationSecretKeys.FalApiKey, StringComparison.Ordinal))
            {
                return await TestFalProviderSecretAsync(value!, cancellationToken).ConfigureAwait(false);
            }

            if (string.Equals(metadata.ProviderName, "tripo", StringComparison.Ordinal)
                && string.Equals(requirement!.Key, GenerationSecretKeys.TripoApiKey, StringComparison.Ordinal))
            {
                var result = await TestTripoProviderSecretAsync(value!, cancellationToken).ConfigureAwait(false);
                return Ok(ProviderSecretTestEnvelope(
                    "tripo",
                    GenerationSecretKeys.TripoApiKey,
                    result.ValidationState,
                    result.Message));
            }

            return Ok(ProviderSecretTestEnvelope(
                metadata.ProviderName,
                requirement!.Key,
                "inconclusive",
                "No provider-specific validation probe is available."));
        }

        private static readonly HttpClient ModelDirectory = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        internal HttpClient GeminiDirectoryClient { get; set; } = ModelDirectory;
        private static readonly HttpClient TripoBalanceDefaultClient = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 1 * 1024 * 1024,
        };
        internal HttpClient TripoBalanceClient { get; set; } = TripoBalanceDefaultClient;
        private volatile string? _lastGoogleCatalog;

        // Listing a model is advisory. It does not establish a project's paid tier or quota.
        private async Task<ProviderSecretValidationResult> TestGeminiProviderSecretAsync(
            string apiKey, CancellationToken cancellationToken, bool remember = false)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get,
                    "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1000");
                request.Headers.Add("x-goog-api-key", apiKey);
                using var response = await GeminiDirectoryClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var root = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false)) as JsonObject;
                if (!response.IsSuccessStatusCode && GoogleCredentialErrors.IsRejectedKey(response.StatusCode, root?["error"] as JsonObject))
                    return ProviderSecretValidationResult.Invalid("Google rejected the API key.");
                if (response.IsSuccessStatusCode && root?["models"] is JsonArray models && models.Count > 0
                    && root["nextPageToken"] == null)
                {
                    var ids = new HashSet<string>(models.OfType<JsonObject>()
                        .Select(m => m["name"]?.GetValue<string>() ?? ""), StringComparer.Ordinal);
                    var supported = new[] { GeminiImageCapabilities.NanoBanana2, GeminiImageCapabilities.NanoBananaPro,
                        GeminiImageCapabilities.NanoBanana3, OmniCapabilities.ModelId };
                    var listed = supported.Where(id => ids.Contains("models/" + id)).Select(id =>
                        id == OmniCapabilities.ModelId ? "Omni 1.2 Flash" : GeminiImageCapabilities.Models[id].Name);
                    var summary = string.Join(", ", listed);
                    if (summary.Length == 0) summary = "No supported Rook media models listed";
                    if (remember) _lastGoogleCatalog = summary;
                    return ProviderSecretValidationResult.Valid("Google accepted the key. " + summary + ". Generation access depends on the project.");
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException or FormatException)
            {
                // Never return a raw response or request header to the panel.
            }
            var cached = remember ? _lastGoogleCatalog : null;
            return ProviderSecretValidationResult.Inconclusive("Could not verify the Google model list." +
                (cached == null ? "" : " Last successful check: " + cached + "."));
        }

        private async Task<ProviderSecretValidationResult> TestTripoProviderSecretAsync(
            string apiKey, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://openapi.tripo3d.ai/v3/account/balance");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                using var response = await TripoBalanceClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
                var statusCode = (int)response.StatusCode;
                if (statusCode == 401 || statusCode == 403)
                    return ProviderSecretValidationResult.Invalid("Tripo rejected the API key.");
                if (statusCode >= 300 && statusCode <= 399)
                    return ProviderSecretValidationResult.Inconclusive("Tripo balance endpoint returned an unexpected redirect.");
                if (!response.IsSuccessStatusCode)
                    return ProviderSecretValidationResult.Inconclusive("Could not verify the Tripo API key.");

                var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                if (JsonNode.Parse(body) is not JsonObject root)
                    return ProviderSecretValidationResult.Inconclusive("Tripo returned an unexpected balance response.");

                if (root.TryGetPropertyValue("code", out var codeNode) && codeNode is JsonValue cv)
                {
                    if (!cv.TryGetValue<int>(out var codeInt) || codeInt != 0)
                        return ProviderSecretValidationResult.Inconclusive("Tripo returned an unexpected balance response.");
                }

                if (root["data"] is not JsonObject data
                    || !TryReadFiniteDouble(data["balance"], out var balance))
                {
                    return ProviderSecretValidationResult.Inconclusive("Tripo returned an unexpected balance response.");
                }

                var summary = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    "Tripo accepted the key. Balance: {0:F2} credits.",
                    balance);
                if (TryReadFiniteDouble(data["frozen"], out var frozen) && frozen > 0d)
                {
                    summary += string.Format(
                        System.Globalization.CultureInfo.InvariantCulture,
                        " Frozen: {0:F2} credits.",
                        frozen);
                }

                return ProviderSecretValidationResult.Valid(summary);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException or FormatException)
            {
                return ProviderSecretValidationResult.Inconclusive("Could not verify the Tripo API key.");
            }
        }

        private static bool TryReadFiniteDouble(JsonNode? node, out double value)
        {
            value = 0;
            if (node is not JsonValue jv) return false;
            if (!jv.TryGetValue<double>(out var parsed))
            {
                if (!jv.TryGetValue<decimal>(out var dec)) return false;
                parsed = (double)dec;
            }
            if (double.IsNaN(parsed) || double.IsInfinity(parsed)) return false;
            value = parsed;
            return true;
        }

        private async Task<ApiResponse> TestFalProviderSecretAsync(
            string apiKey,
            CancellationToken cancellationToken)
        {
            var result = await FalCredentialProbeAsync(
                apiKey, cancellationToken).ConfigureAwait(false);
            return Ok(ProviderSecretTestEnvelope(
                "fal",
                GenerationSecretKeys.FalApiKey,
                result.ValidationState,
                result.Message));
        }

        private static Task<ProviderSecretValidationResult> DefaultFalCredentialProbeAsync(
            string apiKey,
            CancellationToken cancellationToken)
        {
            _ = apiKey;
            _ = cancellationToken;
            return Task.FromResult(ProviderSecretValidationResult.Inconclusive(
                "fal credential could not be proven without running generation work."));
        }

        internal readonly struct ProviderSecretValidationResult
        {
            private ProviderSecretValidationResult(
                string validationState,
                string? message)
            {
                ValidationState = validationState;
                Message = message;
            }

            public string ValidationState { get; }
            public string? Message { get; }

            public static ProviderSecretValidationResult Valid(string? message = null)
                => new("valid", message);

            public static ProviderSecretValidationResult Invalid(string? message = null)
                => new("invalid", message);

            public static ProviderSecretValidationResult Inconclusive(string? message = null)
                => new("inconclusive", message);
        }

        private static Dictionary<string, object?> ProviderSecretTestEnvelope(
            string providerName,
            string secretKey,
            string validationState,
            string? message)
            => new()
            {
                ["provider_name"] = providerName,
                ["secret_key"] = secretKey,
                ["validation_state"] = validationState,
                ["message"] = string.IsNullOrEmpty(message) ? null : message,
            };

        // ─── op: capture_depth (sync — UI thread) ───────────────────────

        internal ApiResponse CaptureDepth(Dictionary<string, JsonElement> args)
        {
            var maxEdge = GetIntArg(args, "max_edge") ?? DefaultDepthMaxEdge;
            if (maxEdge < 100 || maxEdge > MaxDepthMaxEdge)
            {
                throw new ArgumentException(
                    $"max_edge must be between 100 and {MaxDepthMaxEdge}.");
            }

            var width = GetIntArg(args, "width");
            var height = GetIntArg(args, "height");
            if ((width.HasValue && (width.Value < ViewportHandler.MinDimension || width.Value > ViewportHandler.MaxDimension))
                || (height.HasValue && (height.Value < ViewportHandler.MinDimension || height.Value > ViewportHandler.MaxDimension)))
            {
                throw new ArgumentException(
                    $"width and height must be between {ViewportHandler.MinDimension} and {ViewportHandler.MaxDimension}.");
            }
            Size? targetSize = width.HasValue && height.HasValue
                ? new Size(width.Value, height.Value)
                : null;

            // Fast path: when RookNative pre-populated a real CRhinoZBuffer metric depth
            // buffer on the main thread, convert and store it directly without mutating display modes.
            var nativeGrayB64 = GetStringArg(args, "native_depth_gray8_base64");
            var nativeW = GetIntArg(args, "native_depth_width");
            var nativeH = GetIntArg(args, "native_depth_height");
            if (!string.IsNullOrWhiteSpace(nativeGrayB64) && nativeW is > 0 && nativeH is > 0)
            {
                var nativeBytes = Convert.FromBase64String(nativeGrayB64!);
                var expectedLen = checked(nativeW.Value * nativeH.Value);
                if (nativeBytes.Length != expectedLen)
                {
                    throw new ArgumentException(
                        $"native_depth_gray8_base64 byte length ({nativeBytes.Length}) does not match {nativeW.Value}x{nativeH.Value}.");
                }

                using var nativeBmp = BuildGrayscaleBitmapFromBytes(
                    nativeBytes, nativeW.Value, nativeH.Value, targetSize, maxEdge);
                byte[] nativePngBytes;
                using (var ms = new MemoryStream())
                {
                    nativeBmp.Save(ms, ImageFormat.Png);
                    nativePngBytes = ms.ToArray();
                }

                var nativeMeta = new Dictionary<string, JsonNode?>
                {
                    ["resolved_mode"] = "zbuffer_metric",
                    ["depth_source"] = "zbuffer_metric",
                    ["width"] = nativeBmp.Width,
                    ["height"] = nativeBmp.Height,
                    ["max_edge"] = maxEdge,
                };
                if (args.TryGetValue("native_depth_near", out var nearEl) && nearEl.TryGetDouble(out var nearVal))
                    nativeMeta["near_depth"] = nearVal;
                if (args.TryGetValue("native_depth_far", out var farEl) && farEl.TryGetDouble(out var farVal))
                    nativeMeta["far_depth"] = farVal;
                if (GetIntArg(args, "native_depth_valid_pixels") is { } vpCount)
                    nativeMeta["valid_pixels"] = vpCount;
                if (GetStringArg(args, "native_depth_units") is { Length: > 0 } units)
                    nativeMeta["units"] = units;
                if (GetBoolArg(args, "native_depth_invert") is { } invertVal)
                    nativeMeta["orientation"] = invertVal ? "near_white_far_black" : "near_black_far_white";
                if (GetStringArg(args, "native_depth_applied_camera_hash") is { Length: > 0 } depthCamHash)
                    nativeMeta["applied_camera_hash"] = depthCamHash;
                if (args.TryGetValue("native_depth_clip_near", out var cnEl) && cnEl.TryGetDouble(out var cnVal))
                    nativeMeta["clip_near"] = cnVal;
                if (args.TryGetValue("native_depth_clip_far", out var cfEl) && cfEl.TryGetDouble(out var cfVal))
                    nativeMeta["clip_far"] = cfVal;
                var resolvedView = GetStringArg(args, "native_depth_resolved_view") ?? GetStringArg(args, "view") ?? GetStringArg(args, "view_name");
                if (!string.IsNullOrWhiteSpace(resolvedView))
                    nativeMeta["view_name"] = resolvedView!.Trim();

                var nativeBlob = new BlobInput("image", nativePngBytes, "png");
                var nativeArtifact = _artifactStore.Create(
                    kind: ArtifactKindDepthMap,
                    blobs: new[] { nativeBlob },
                    metadata: nativeMeta);

                return Ok(ArtifactEnvelope(nativeArtifact));
            }

            if (GetBoolArg(args, "require_zbuffer") == true || args.ContainsKey("camera"))
            {
                return new ApiResponse
                {
                    Success = false,
                    HttpStatus = 422,
                    Data = "Native CRhinoZBuffer depth capture is required for aligned camera passes and was unavailable.",
                };
            }

            var doc = DocumentContext.GetDocument();
            if (doc == null)
            {
                return Fail("No active document.");
            }

            var viewName = GetStringArg(args, "view") ?? GetStringArg(args, "view_name");
            var viewId = GetStringArg(args, "view_id");
            if (!CameraOverrideHelper.TryResolveTargetViewport(
                    doc,
                    viewId,
                    out var view,
                    out var resolvedViewport,
                    out var targetDetail)
                || view == null || resolvedViewport == null)
            {
                if (!string.IsNullOrWhiteSpace(viewId))
                {
                    return new ApiResponse
                    {
                        Success = false,
                        HttpStatus = 400,
                        Data = "Requested viewport or detail is no longer available.",
                    };
                }
                return Fail("No active view available.");
            }

            var targetPageView = view as Rhino.Display.RhinoPageView;
            bool savedPageWasActive = targetPageView?.PageIsActive ?? false;
            Guid savedActiveDetailId = targetPageView?.ActiveDetailId ?? Guid.Empty;
            bool activeDetailChanged = false;
            var targetViewport = resolvedViewport;
            string targetViewportIdStr = resolvedViewport.Id.ToString("D");
            string savedViewName = string.Empty;
            ulong nativeSnapshotHandle = 0;
            bool liveViewportMutated = false;
            bool restoreFailed = false;
            string? restoreError = null;
            DepthMapResult? depth = null;
            ApiResponse? earlyError = null;

            ApiResponse? ExecuteDepthCore()
            {
                if (!CameraOverrideHelper.TryActivateAndReacquireTargetViewport(
                        view,
                        resolvedViewport,
                        targetDetail,
                        out targetViewport,
                        out activeDetailChanged,
                        out var focusErr))
                {
                    return new ApiResponse
                    {
                        Success = false,
                        HttpStatus = 422,
                        Data = focusErr ?? "Failed activating pinned layout detail viewport.",
                    };
                }

                targetViewportIdStr = targetViewport.Id.ToString("D");
                savedViewName = targetViewport.Name;

                bool viewNeedsChange = !string.IsNullOrWhiteSpace(viewName)
                    && !string.Equals(targetViewport.Name, viewName!.Trim(), StringComparison.OrdinalIgnoreCase);

                if (viewNeedsChange)
                {
                    if (!CameraOverrideHelper.TryPushViewportSnapshotNoHistory(
                            doc.RuntimeSerialNumber,
                            targetViewportIdStr,
                            out nativeSnapshotHandle,
                            out var snapErr))
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            HttpStatus = 500,
                            Data = snapErr ?? "Failed snapshotting live viewport before depth capture.",
                        };
                    }
                    liveViewportMutated = true;
                    ViewportHandler.ApplyViewName(doc, view, targetViewport, viewName, updateConstructionPlane: false);
                }
                else if (activeDetailChanged)
                {
                    view.Redraw();
                }

                depth = DepthMapGenerator.GenerateDepthMap(
                    view,
                    maxEdge,
                    targetSize,
                    targetViewport,
                    isDetailViewport: targetDetail != null);
                return null;
            }

            try
            {
                earlyError = ExecuteDepthCore();
            }
            finally
            {
                if (nativeSnapshotHandle != 0)
                {
                    try
                    {
                        int popRc = CameraOverrideHelper.PopViewportSnapshotNoHistory(nativeSnapshotHandle);
                        if (popRc == 0)
                            popRc = CameraOverrideHelper.PopViewportSnapshotNoHistory(nativeSnapshotHandle);
                        if (popRc != 1)
                        {
                            if (liveViewportMutated)
                            {
                                restoreFailed = true;
                                restoreError = popRc == -1
                                    ? "Target viewport closed before live depth capture state could be restored."
                                    : "Failed restoring live viewport projection and lock state after depth capture.";
                            }
                            else if (popRc == 0)
                            {
                                // Only unmutated snapshots may be discarded on pop failure; retain recovery state on live mutation.
                                CameraOverrideHelper.TryDiscardViewportSnapshot(nativeSnapshotHandle);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (liveViewportMutated)
                        {
                            restoreFailed = true;
                            restoreError = $"Failed restoring live viewport state after depth capture: {ex.Message}";
                        }
                        else
                        {
                            CameraOverrideHelper.TryDiscardViewportSnapshot(nativeSnapshotHandle);
                        }
                    }
                }

                if (liveViewportMutated)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(savedViewName) && targetViewport.Name != savedViewName)
                            targetViewport.Name = savedViewName;
                    }
                    catch { }
                }

                if (activeDetailChanged && targetPageView != null)
                {
                    if (!CameraOverrideHelper.TryRestorePageDetailFocus(
                            targetPageView,
                            savedPageWasActive,
                            savedActiveDetailId,
                            out var focusRestoreErr))
                    {
                        restoreFailed = true;
                        restoreError ??= focusRestoreErr;
                    }
                }

                if (liveViewportMutated || activeDetailChanged)
                {
                    try { view.Redraw(); } catch { }
                }
            }

            if (restoreFailed)
            {
                depth?.Dispose();
                return new ApiResponse
                {
                    Success = false,
                    HttpStatus = 500,
                    Data = restoreError ?? "Failed restoring live viewport state after depth capture.",
                };
            }

            if (earlyError != null)
            {
                depth?.Dispose();
                return earlyError;
            }

            using var depthOwner = depth;
            if (depthOwner == null || depthOwner.Bitmap == null)
            {
                return Fail(
                    $"Depth-map capture produced no bitmap (resolved mode: {depthOwner?.ResolvedMode ?? "none"}).");
            }

            byte[] pngBytes;
            using (var ms = new MemoryStream())
            {
                depthOwner.Bitmap.Save(ms, ImageFormat.Png);
                pngBytes = ms.ToArray();
            }

            var metadata = new Dictionary<string, JsonNode?>
            {
                ["resolved_mode"] = depthOwner.ResolvedMode,
                ["depth_source"] = "arctic_fallback",
                ["width"] = depthOwner.Width,
                ["height"] = depthOwner.Height,
                ["max_edge"] = maxEdge,
                ["view_id"] = targetViewportIdStr,
            };
            if (!string.IsNullOrWhiteSpace(viewName))
                metadata["view_name"] = viewName!.Trim();

            var blob = new BlobInput("image", pngBytes, "png");
            var artifact = _artifactStore.Create(
                kind: ArtifactKindDepthMap,
                blobs: new[] { blob },
                metadata: metadata);

            return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
        }

        internal static Bitmap BuildGrayscaleBitmapFromBytes(
            byte[] gray,
            int width,
            int height,
            Size? targetSize,
            int maxEdge)
        {
            var src = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            var rect = new Rectangle(0, 0, width, height);
            var data = src.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int stride = data.Stride;
                var row = new byte[width * 3];
                for (int y = 0; y < height; y++)
                {
                    int srcOffset = y * width;
                    for (int x = 0; x < width; x++)
                    {
                        byte v = gray[srcOffset + x];
                        int dst = x * 3;
                        row[dst] = v;
                        row[dst + 1] = v;
                        row[dst + 2] = v;
                    }
                    Marshal.Copy(row, 0, IntPtr.Add(data.Scan0, y * stride), row.Length);
                }
            }
            finally
            {
                src.UnlockBits(data);
            }

            Size destSize;
            if (targetSize is { Width: > 0, Height: > 0 } explicitSize)
            {
                destSize = new Size(
                    Math.Max(ViewportHandler.MinDimension, Math.Min(ViewportHandler.MaxDimension, explicitSize.Width)),
                    Math.Max(ViewportHandler.MinDimension, Math.Min(ViewportHandler.MaxDimension, explicitSize.Height)));
            }
            else
            {
                var scale = Math.Min(maxEdge / (float)width, maxEdge / (float)height);
                scale = Math.Min(scale, 1.0f);
                destSize = new Size(
                    Math.Max(1, (int)(width * scale)),
                    Math.Max(1, (int)(height * scale)));
            }

            if (destSize.Width == width && destSize.Height == height)
                return src;

            try
            {
                var resized = new Bitmap(destSize.Width, destSize.Height, PixelFormat.Format24bppRgb);
                using (var g = Graphics.FromImage(resized))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(src, new Rectangle(0, 0, destSize.Width, destSize.Height));
                }
                return resized;
            }
            finally
            {
                src.Dispose();
            }
        }

        // ─── op: capture_viewport (sync — UI thread) ────────────────────

        /// <summary>
        /// Wrap the Tier 3 viewport capture (shipped in #94) in the artifact
        /// flow. Forwards parameters to <see cref="ViewportHandler.CaptureTier3"/>
        /// with <c>captureBackend="tier3"</c> injected, reads the produced PNG
        /// from disk, writes it into the artifact store under kind
        /// <see cref="ArtifactKindCapturedViewport"/>, and returns an envelope.
        /// Mirrors <see cref="CaptureDepth"/>'s artifact-creating shape.
        ///
        /// Parameter mapping — snake_case here to camelCase on the Viewport
        /// contract, so the VisionHandler surface stays uniformly snake_case:
        /// <list type="bullet">
        ///   <item><c>view_id</c> → <c>viewId</c></item>
        ///   <item><c>view_name</c> → <c>view</c></item>
        ///   <item><c>display_mode</c> → <c>displayMode</c></item>
        ///   <item><c>zoom_extents</c> → <c>zoomExtents</c></item>
        ///   <item><c>raytraced_converge</c> → <c>raytracedConverge</c></item>
        ///   <item><c>raytraced_timeout_ms</c> → <c>raytracedTimeoutMs</c></item>
        ///   <item><c>width</c>, <c>height</c> pass through unchanged</item>
        /// </list>
        ///
        /// <para>Exposed on <c>POST /vision/capture-viewport</c> via <c>vision_dispatch</c>.</para>
        /// </summary>
        internal ApiResponse CaptureViewport(Dictionary<string, JsonElement> args)
        {
            var captureResp = CaptureViewportToTemp(args);
            if (!captureResp.Success) return captureResp;
            return StoreViewport((Dictionary<string, object?>)captureResp.Data!, DateTimeOffset.UtcNow, keepPreview: false);
        }

        private ApiResponse StoreViewport(Dictionary<string, object?> data, DateTimeOffset capturedAt, bool keepPreview)
        {
            var filePath = (string)data["filePath"]!;

            byte[] pngBytes;
            try
            {
                pngBytes = File.ReadAllBytes(filePath);
            }
            catch (Exception ex)
            {
                return Fail($"Tier 3 viewport PNG could not be read: {ex.Message}");
            }

            var metadata = new Dictionary<string, JsonNode?>();
            if (data.TryGetValue("viewId", out var vi) && vi is string viStr)
                metadata["view_id"] = JsonValue.Create(viStr);
            if (data.TryGetValue("viewName", out var vn) && vn is string vnStr)
                metadata["view_name"] = JsonValue.Create(vnStr);
            if (data.TryGetValue("displayMode", out var dm) && dm is string dmStr)
                metadata["display_mode"] = JsonValue.Create(dmStr);
            if (data.TryGetValue("resolvedDisplayMode", out var rdm) && rdm is string rdmStr)
                metadata["resolved_display_mode"] = JsonValue.Create(rdmStr);
            if (data.TryGetValue("appliedCameraHash", out var ach) && ach is string achStr)
                metadata["applied_camera_hash"] = JsonValue.Create(achStr);
            if (data.TryGetValue("clipNear", out var cn) && cn is double cnVal)
                metadata["clip_near"] = JsonValue.Create(cnVal);
            if (data.TryGetValue("clipFar", out var cf) && cf is double cfVal)
                metadata["clip_far"] = JsonValue.Create(cfVal);
            if (data.TryGetValue("width", out var w) && w is int wInt)
                metadata["width"] = JsonValue.Create(wInt);
            if (data.TryGetValue("height", out var h) && h is int hInt)
                metadata["height"] = JsonValue.Create(hInt);
            if (data.TryGetValue("captureBackend", out var cb) && cb is string cbStr)
                metadata["capture_backend"] = JsonValue.Create(cbStr);
            if (data.TryGetValue("raytracedSamples", out var rs) && rs is int rsInt)
                metadata["raytraced_samples"] = JsonValue.Create(rsInt);
            metadata["captured_at"] = JsonValue.Create(capturedAt.ToString("o"));

            var blob = new BlobInput("image", pngBytes, "png");
            var artifact = _artifactStore.Create(
                kind: ArtifactKindCapturedViewport,
                blobs: new[] { blob },
                metadata: metadata);

            // A displayed preview must remain available to the panel and path-based models.
            if (!keepPreview)
            {
                try { File.Delete(filePath); }
                catch { /* Best-effort cleanup of the Tier 3 temp file. */ }
            }

            return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
        }

        // ─── op: preview_viewport (sync — UI thread) ───────────────────

        /// <summary>
        /// Capture a viewport for Vision's source preview without creating
        /// a durable artifact. The returned <c>file_path</c> can be passed
        /// directly to <c>generate</c>; <c>preview_url</c> is served by
        /// <see cref="UI.Vision.VisionWebSurface"/> from the temp folder.
        /// </summary>
        internal ApiResponse PreviewViewport(Dictionary<string, JsonElement> args)
        {
            var captureResp = CaptureViewportToTemp(args);
            if (!captureResp.Success) return captureResp;
            return CreateViewportPreview((Dictionary<string, object?>)captureResp.Data!);
        }

        internal ApiResponse CreateViewportPreview(Dictionary<string, object?> data)
        {
            var filePath = (string)data["filePath"]!;
            var fileName = Path.GetFileName(filePath);
            var capturedAt = DateTimeOffset.UtcNow;
            // Configured models need an artifact. Save only on demand, once per
            // preview, using the original capture rather than a path from the UI.
            var preview = new ViewportPreview(Guid.NewGuid().ToString("N"),
                new Lazy<ApiResponse>(() => StoreViewport(data, capturedAt, keepPreview: true)));
            _viewportPreview = preview;

            return Ok(new Dictionary<string, object?>
            {
                ["preview_id"] = preview.Id,
                ["file_path"] = filePath,
                ["preview_url"] = $"/viewport-preview/{fileName}",
                ["width"] = data.TryGetValue("width", out var w) ? w : null,
                ["height"] = data.TryGetValue("height", out var h) ? h : null,
                ["view_id"] = data.TryGetValue("viewId", out var vi) ? vi : null,
                ["view_name"] = data.TryGetValue("viewName", out var vn) ? vn : null,
                ["display_mode"] = data.TryGetValue("displayMode", out var dm) ? dm : null,
                ["capture_backend"] = data.TryGetValue("captureBackend", out var cb) ? cb : null,
                ["captured_at"] = capturedAt.ToString("o"),
            });
        }

        private ApiResponse SaveViewportPreview(Dictionary<string, JsonElement> args)
        {
            var preview = _viewportPreview;
            if (preview == null || preview.Id != GetStringArg(args, "preview_id"))
                return Fail("The viewport preview has changed. Capture the viewport again.");
            return preview.Saved.Value;
        }

        private ApiResponse CaptureViewportToTemp(Dictionary<string, JsonElement> args)
        {
            var forward = new JsonObject { ["captureBackend"] = "tier3" };
            CopyIntArg(args, "width", forward, "width");
            CopyIntArg(args, "height", forward, "height");
            CopyStringArg(args, "view_id", forward, "viewId");
            CopyStringArg(args, "view_name", forward, "view");
            CopyStringArg(args, "display_mode", forward, "displayMode");
            CopyBoolArg(args, "zoom_extents", forward, "zoomExtents");
            CopyBoolArg(args, "raytraced_converge", forward, "raytracedConverge");
            CopyIntArg(args, "raytraced_timeout_ms", forward, "raytracedTimeoutMs");
            if (args.TryGetValue("camera", out var camEl))
                forward["camera"] = JsonNode.Parse(camEl.GetRawText());
            CopyBoolArg(args, "prefer_detached_draw", forward, "preferDetachedDraw");

            var viewportResp = _viewportHandler.CaptureTier3(forward.ToJsonString());
            if (!viewportResp.Success)
            {
                return viewportResp;
            }

            if (viewportResp.Data is not Dictionary<string, object?> data
                || !data.TryGetValue("filePath", out var filePathObj)
                || filePathObj is not string filePath
                || string.IsNullOrEmpty(filePath))
            {
                return Fail("Tier 3 viewport capture returned no file path.");
            }

            return Ok(data);
        }

        // ─── op: list_views (sync — UI thread) ──────────────────────────

        /// <summary>
        /// Enumerate the active document's viewports and named views for the
        /// VisionTab's viewport selector. Active-doc only; named views are
        /// flagged but returned in a separate bucket so the UI can style
        /// them differently.
        ///
        /// Standard projections (Top/Front/Right/Perspective/etc.) are NOT
        /// synthesized here — the UI's selector lifted from SA_Banana
        /// populates from this list alone, and the per-viewport
        /// <c>view.ActiveViewport.Name</c> already covers "Top" / "Front" in
        /// the standard four-view layout. If a future UI revision wants a
        /// pinned standard-view list, add a <c>standard_views</c> bucket.
        ///
        /// UI-only op: not registered on the native trampoline.
        /// </summary>
        internal ApiResponse ListViews(Dictionary<string, JsonElement> args)
        {
            var doc = DocumentContext.GetDocument();
            if (doc == null)
            {
                return Fail("No active document.");
            }

            var views = new List<Dictionary<string, object?>>();
            var active = doc.Views.ActiveView;
            foreach (var view in doc.Views)
            {
                if (view == null) continue;
                var vp = view.ActiveViewport;
                views.Add(new Dictionary<string, object?>
                {
                    ["id"] = view.RuntimeSerialNumber.ToString(),
                    ["name"] = vp.Name ?? "(unnamed)",
                    ["is_active"] = active != null && ReferenceEquals(view, active),
                    ["width"] = vp.Size.Width,
                    ["height"] = vp.Size.Height,
                    ["projection"] = vp.IsPerspectiveProjection ? "perspective" : "parallel",
                });
            }

            var namedViews = new List<Dictionary<string, object?>>();
            for (int i = 0; i < doc.NamedViews.Count; i++)
            {
                namedViews.Add(new Dictionary<string, object?>
                {
                    ["name"] = doc.NamedViews[i].Name ?? "(unnamed)",
                });
            }

            return Ok(new Dictionary<string, object?>
            {
                ["views"] = views,
                ["named_views"] = namedViews,
            });
        }

        // ─── op: open_image_picker (sync — UI thread) ───────────────────

        /// <summary>
        /// Open an Eto <c>OpenFileDialog</c> and return the selected image
        /// path(s) plus a JPEG thumbnail base64 for each, so the UI can
        /// render a preview without a second round-trip or access to the
        /// raw file bytes over the bridge's 1 MB response buffer.
        ///
        /// Threading: runs on Rhino's UI thread because
        /// <c>OpenFileDialog.ShowDialog</c> requires it. During the dialog
        /// every HTTP request through the native server serializes behind
        /// the Rhino UI thread (the fundamental concurrency constraint —
        /// see CLAUDE.md). A user who stalls on the dialog stalls Rhino.
        /// This is an accepted v1 ceiling; a future STA-thread variant
        /// could decouple but adds apartment-affinity risk with Eto + Rhino
        /// panels.
        ///
        /// UI-only op: not registered on the native trampoline. Agents
        /// cannot drive a file dialog.
        ///
        /// Args: <c>{ "multi": bool (default false) }</c>. Returns
        /// <c>{ "paths": [{ "path", "thumbnail_base64", "thumbnail_mime_type",
        ///    "width", "height", "mime_type" }] }</c>. The array is empty when
        /// the user cancels the dialog. Files that fail thumbnail generation
        /// still land in the array with <c>thumbnail_base64 = null</c>.
        /// </summary>
        internal ApiResponse OpenImagePicker(Dictionary<string, JsonElement> args)
        {
            var multi = GetBoolArg(args, "multi") ?? false;

            string[] pickedPaths;
            try
            {
                pickedPaths = ShowOpenDialog(multi);
            }
            catch (Exception ex)
            {
                return Fail($"File picker failed: {ex.Message}");
            }

            var results = new List<Dictionary<string, object?>>();
            foreach (var path in pickedPaths)
            {
                results.Add(BuildPickedImageEntry(path));
            }

            return Ok(new Dictionary<string, object?> { ["paths"] = results });
        }

        /// <summary>
        /// Extracted for unit-testability: build the per-path payload, with
        /// thumbnail and metadata. Safe to call off-UI because it only
        /// touches the file system and in-memory bitmaps.
        /// </summary>
        internal static Dictionary<string, object?> BuildPickedImageEntry(string path)
        {
            var entry = new Dictionary<string, object?>
            {
                ["path"] = path,
                ["thumbnail_base64"] = null,
                ["thumbnail_mime_type"] = null,
                ["width"] = null,
                ["height"] = null,
                ["mime_type"] = GuessImageMimeFromExtension(path),
            };

            if (!File.Exists(path)) return entry;

            try
            {
                using var src = Image.FromFile(path);
                entry["width"] = src.Width;
                entry["height"] = src.Height;

                using var thumb = ResizeToFit(src, ThumbnailMaxEdge, ThumbnailMaxEdge);
                using var ms = new MemoryStream();
                // JPEG at Q75 keeps a 512×512 preview well under the
                // 1 MB bridge buffer (typically < 80 KB).
                var jpegEncoder = GetEncoder(ImageFormat.Jpeg);
                if (jpegEncoder != null)
                {
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(
                        System.Drawing.Imaging.Encoder.Quality, 75L);
                    thumb.Save(ms, jpegEncoder, ep);
                }
                else
                {
                    thumb.Save(ms, ImageFormat.Jpeg);
                }
                var bytes = ms.ToArray();
                if (bytes.LongLength <= ThumbnailMaxBytes)
                {
                    entry["thumbnail_base64"] = Convert.ToBase64String(bytes);
                    entry["thumbnail_mime_type"] = "image/jpeg";
                }
                else
                {
                    // Defensive: a 512×512 JPEG at Q75 over the buffer
                    // threshold is nearly impossible, but a contrived
                    // 16-bit grayscale-with-alpha source could surprise us.
                    // Logging the overflow keeps the failure loud.
                    RhinoApp.WriteLine(
                        $"Rook Vision: thumbnail exceeded {ThumbnailMaxBytes} bytes for '{path}'; omitting preview bytes.");
                }
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Vision: thumbnail generation failed for '{path}': {ex.Message}");
            }

            return entry;
        }

        private static string[] ShowOpenDialog(bool multi)
        {
            var dlg = new Eto.Forms.OpenFileDialog
            {
                MultiSelect = multi,
                Title = multi ? "Select images" : "Select an image",
            };
            dlg.Filters.Add(new Eto.Forms.FileFilter(
                "Images", ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"));
            dlg.Filters.Add(new Eto.Forms.FileFilter("All files", ".*"));

            var result = dlg.ShowDialog(null);
            if (result != Eto.Forms.DialogResult.Ok)
            {
                return Array.Empty<string>();
            }
            if (multi)
            {
                return dlg.Filenames?.ToArray() ?? Array.Empty<string>();
            }
            return string.IsNullOrEmpty(dlg.FileName)
                ? Array.Empty<string>()
                : new[] { dlg.FileName };
        }

        private static string GuessImageMimeFromExtension(string path)
            => ImageMimeDetector.FromExtension(path);

        private static Bitmap ResizeToFit(Image src, int maxW, int maxH)
        {
            double scale = Math.Min((double)maxW / src.Width, (double)maxH / src.Height);
            if (scale >= 1.0 || scale <= 0.0)
            {
                // Small enough to embed as-is; copy into a fresh bitmap so
                // the caller's `using` doesn't dispose the source too early.
                return new Bitmap(src);
            }
            int w = Math.Max(1, (int)(src.Width * scale));
            int h = Math.Max(1, (int)(src.Height * scale));
            var dst = new Bitmap(w, h);
            using var g = Graphics.FromImage(dst);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            g.DrawImage(src, 0, 0, w, h);
            return dst;
        }

        private static ImageCodecInfo? GetEncoder(ImageFormat format)
        {
            foreach (var codec in ImageCodecInfo.GetImageEncoders())
            {
                if (codec.FormatID == format.Guid) return codec;
            }
            return null;
        }

        // ─── op: publish_director_video (off-UI) ───────────────────────

        internal ApiResponse PublishDirectorVideo(Dictionary<string, JsonElement> args)
        {
            var json = new JsonObject();
            foreach (var kvp in args)
            {
                json[kvp.Key] = JsonNode.Parse(kvp.Value.GetRawText());
            }

            var publisher = new DirectorVideoPublisher(_artifactStore);
            return publisher.Publish(json);
        }

        // ─── op: import_image_artifact (off-UI) ──────────────────────────

        private static readonly HashSet<string> AllowedImportKinds =
            new(StringComparer.Ordinal)
            {
                ArtifactKindMask,
                ArtifactKindImportedImage,
                ArtifactKindCapturedViewport,
            };

        private const int MaxImportParentIds = 32;
        private const int MaxImportMetadataBytes = 8192;
        private const int MaxDecodedImageEdge = 8192;
        private static readonly int MaxImportBase64Length = ((int)(MaxInputImageBytes / 3) + 1) * 4 + 4;

        /// <summary>
        /// Register an inline base64 PNG/JPEG/WEBP image (e.g. a geometric
        /// mask rendered by Grasshopper or a local image input) as an
        /// immutable artifact in <see cref="ArtifactStore"/>.
        /// </summary>
        internal ApiResponse ImportImageArtifact(Dictionary<string, JsonElement> args)
        {
            var rawBase64 = RequireString(args, "image_base64", MaxImportBase64Length);
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(rawBase64);
            }
            catch (FormatException)
            {
                return Fail("Field 'image_base64' is not valid base64.");
            }

            if (bytes.Length == 0)
                return Fail("Decoded image payload is empty.");
            if (bytes.Length > MaxInputImageBytes)
                return Fail($"Decoded image payload exceeds {MaxInputImageBytes} bytes ({bytes.Length} bytes).");

            var mime = ImageMimeDetector.Detect(bytes);
            if (!ImageMimeDetector.IsPngJpegOrWebp(mime))
                return Fail("Unsupported image bytes; expected PNG, JPEG, or WEBP.");

            if (!TryValidateDecodedImageDimensions(bytes, mime, out var validationError))
                return Fail(validationError!);

            var ext = mime switch
            {
                "image/png" => "png",
                "image/jpeg" => "jpg",
                "image/webp" => "webp",
                _ => "bin",
            };

            var kind = GetStringArg(args, "kind") ?? ArtifactKindImportedImage;
            if (!AllowedImportKinds.Contains(kind))
                return Fail($"Unsupported artifact kind '{kind}'. Allowed: mask, imported_image, captured_viewport.");

            var role = GetStringArg(args, "role") ?? ImageMediaRoles.Image;
            if (!string.Equals(role, ImageMediaRoles.Image, StringComparison.Ordinal)
                && !string.Equals(role, ArtifactKindMask, StringComparison.Ordinal))
            {
                return Fail($"Unsupported image role '{role}'. Allowed: image, mask.");
            }

            List<Guid>? parentIds = null;
            if (args.TryGetValue("parent_ids", out var parentsEl))
            {
                if (parentsEl.ValueKind != JsonValueKind.Array)
                    return Fail("Field 'parent_ids' must be an array of GUID strings.");
                if (parentsEl.GetArrayLength() > MaxImportParentIds)
                    return Fail($"Field 'parent_ids' exceeds maximum of {MaxImportParentIds} entries.");
                parentIds = new List<Guid>(parentsEl.GetArrayLength());
                foreach (var item in parentsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String
                        || !Guid.TryParseExact(item.GetString(), "D", out var pid)
                        || pid == Guid.Empty)
                    {
                        return Fail("Each entry in 'parent_ids' must be a non-empty GUID in 'D' format.");
                    }
                    parentIds.Add(pid);
                }
            }

            Dictionary<string, JsonNode?>? metadata = null;
            if (args.TryGetValue("metadata", out var metaEl))
            {
                if (metaEl.ValueKind != JsonValueKind.Object)
                    return Fail("Field 'metadata' must be a JSON object.");
                var rawMeta = metaEl.GetRawText();
                if (Encoding.UTF8.GetByteCount(rawMeta) > MaxImportMetadataBytes)
                    return Fail($"Field 'metadata' exceeds {MaxImportMetadataBytes} UTF-8 bytes.");
                metadata = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var prop in metaEl.EnumerateObject())
                {
                    metadata[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                }
            }

            metadata ??= new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            metadata["imported_at"] = JsonValue.Create(DateTimeOffset.UtcNow.ToString("o"));
            metadata["mime_type"] = JsonValue.Create(mime);

            var blob = new BlobInput(role, bytes, ext);
            var artifact = _artifactStore.Create(
                kind: kind,
                blobs: new[] { blob },
                parentIds: parentIds,
                metadata: metadata);

            return Ok(ArtifactEnvelope(artifact));
        }

        private static bool TryValidateDecodedImageDimensions(
            byte[] bytes,
            string mime,
            out string? error)
        {
            error = null;
            if (!TryReadImageHeaderDimensions(bytes, mime, out var headerW, out var headerH, out error))
                return false;

            if (headerW < 1 || headerH < 1 || headerW > MaxDecodedImageEdge || headerH > MaxDecodedImageEdge)
            {
                error = $"Image dimensions {headerW}x{headerH} exceed allowed 1..{MaxDecodedImageEdge} bounds.";
                return false;
            }

            if (string.Equals(mime, "image/webp", StringComparison.Ordinal))
                return true;

            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var img = System.Drawing.Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
                if (img.Width < 1 || img.Height < 1 || img.Width > MaxDecodedImageEdge || img.Height > MaxDecodedImageEdge)
                {
                    error = $"Decoded image dimensions {img.Width}x{img.Height} exceed allowed 1..{MaxDecodedImageEdge} bounds.";
                    return false;
                }
                return true;
            }
            catch (Exception)
            {
                error = "Image payload could not be decoded as a valid PNG or JPEG.";
                return false;
            }
        }

        private static bool TryReadImageHeaderDimensions(
            byte[] bytes,
            string mime,
            out int width,
            out int height,
            out string? error)
        {
            width = 0;
            height = 0;
            error = null;

            switch (mime)
            {
                case "image/png":
                {
                    // PNG signature (8) + IHDR length (4) + "IHDR" (4) + width (4) + height (4) = 24 bytes.
                    if (bytes.Length < 24 || bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R')
                    {
                        error = "Truncated or malformed PNG IHDR header.";
                        return false;
                    }
                    uint w = ((uint)bytes[16] << 24) | ((uint)bytes[17] << 16) | ((uint)bytes[18] << 8) | bytes[19];
                    uint h = ((uint)bytes[20] << 24) | ((uint)bytes[21] << 16) | ((uint)bytes[22] << 8) | bytes[23];
                    if (w > int.MaxValue || h > int.MaxValue)
                    {
                        error = "Image dimensions exceed integer limits.";
                        return false;
                    }
                    width = (int)w;
                    height = (int)h;
                    return true;
                }
                case "image/jpeg":
                {
                    int pos = 2;
                    while (pos + 4 <= bytes.Length)
                    {
                        if (bytes[pos] != 0xFF)
                        {
                            pos++;
                            continue;
                        }
                        while (pos < bytes.Length && bytes[pos] == 0xFF) pos++;
                        if (pos >= bytes.Length) break;
                        byte marker = bytes[pos++];
                        if (marker == 0xD8 || marker == 0xD9 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                            continue;
                        if (pos + 2 > bytes.Length) break;
                        int segLen = (bytes[pos] << 8) | bytes[pos + 1];
                        if (segLen < 2 || pos + segLen > bytes.Length)
                        {
                            error = "Truncated or malformed JPEG segment.";
                            return false;
                        }
                        bool isSof = marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                        if (isSof)
                        {
                            if (segLen < 7 || pos + 7 > bytes.Length)
                            {
                                error = "Truncated JPEG frame header.";
                                return false;
                            }
                            height = (bytes[pos + 3] << 8) | bytes[pos + 4];
                            width = (bytes[pos + 5] << 8) | bytes[pos + 6];
                            return true;
                        }
                        pos += segLen;
                    }
                    error = "JPEG image missing frame dimensions header.";
                    return false;
                }
                case "image/webp":
                {
                    if (bytes.Length < 20)
                    {
                        error = "Truncated WEBP image payload.";
                        return false;
                    }
                    uint riffSize = BitConverter.ToUInt32(bytes, 4);
                    if (riffSize + 8L > bytes.Length)
                    {
                        error = "Truncated WEBP image payload.";
                        return false;
                    }
                    // Inspect first chunk at offset 12.
                    if (bytes[12] == 'V' && bytes[13] == 'P' && bytes[14] == '8' && bytes[15] == 'X')
                    {
                        if (bytes.Length < 30) { error = "Truncated WEBP VP8X header."; return false; }
                        uint chunkSize = BitConverter.ToUInt32(bytes, 16);
                        if (chunkSize < 10 || 20L + chunkSize > bytes.Length) { error = "Truncated WEBP VP8X chunk."; return false; }
                        width = 1 + (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16));
                        height = 1 + (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16));

                        // Verify at least one image-bearing chunk (VP8, VP8L, or ANMF) exists inside the RIFF extent.
                        long riffEnd = 8L + riffSize;
                        long pos = 20L + chunkSize + (chunkSize & 1L);
                        bool hasImageChunk = false;
                        while (pos + 8L <= riffEnd)
                        {
                            string tag = Encoding.ASCII.GetString(bytes, (int)pos, 4);
                            uint subLen = BitConverter.ToUInt32(bytes, (int)pos + 4);
                            long payloadEnd = pos + 8L + subLen;
                            if (payloadEnd > riffEnd)
                            {
                                error = "Truncated WEBP sub-chunk.";
                                return false;
                            }
                            if ((tag == "VP8 " || tag == "VP8L" || tag == "ANMF") && subLen > 0)
                            {
                                hasImageChunk = true;
                                break;
                            }
                            pos = payloadEnd + (subLen & 1L);
                        }
                        if (!hasImageChunk)
                        {
                            error = "WEBP VP8X container contains no image-bearing chunk.";
                            return false;
                        }
                        return true;
                    }
                    if (bytes[12] == 'V' && bytes[13] == 'P' && bytes[14] == '8' && bytes[15] == 'L')
                    {
                        if (bytes.Length < 25 || bytes[20] != 0x2F) { error = "Truncated or malformed WEBP VP8L header."; return false; }
                        uint chunkSize = BitConverter.ToUInt32(bytes, 16);
                        if (chunkSize < 5 || 20L + chunkSize > bytes.Length) { error = "Truncated WEBP VP8L chunk."; return false; }
                        uint bits = BitConverter.ToUInt32(bytes, 21);
                        width = 1 + (int)(bits & 0x3FFF);
                        height = 1 + (int)((bits >> 14) & 0x3FFF);
                        return true;
                    }
                    if (bytes[12] == 'V' && bytes[13] == 'P' && bytes[14] == '8' && bytes[15] == ' ')
                    {
                        if (bytes.Length < 30 || bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
                        {
                            error = "Truncated or malformed WEBP VP8 header.";
                            return false;
                        }
                        uint chunkSize = BitConverter.ToUInt32(bytes, 16);
                        if (chunkSize < 10 || 20L + chunkSize > bytes.Length) { error = "Truncated WEBP VP8 chunk."; return false; }
                        width = (bytes[26] | (bytes[27] << 8)) & 0x3FFF;
                        height = (bytes[28] | (bytes[29] << 8)) & 0x3FFF;
                        return true;
                    }
                    error = "Unsupported or malformed WEBP chunk header.";
                    return false;
                }
                default:
                    error = "Unsupported image MIME type.";
                    return false;
            }
        }

        // ─── op: list_artifacts (off-UI) ────────────────────────────────

        /// <summary>
        /// List artifacts with optional filters. Optional <c>kind</c>
        /// (exact match) and <c>approved</c> (boolean; matches
        /// <c>flags.approved</c>). Optional <c>limit</c> caps the result
        /// count; a value above <see cref="MaxListLimit"/> is rejected
        /// (the response must fit within the bridge's 1 MB buffer).
        /// When no limit is supplied, <see cref="DefaultListLimit"/>
        /// applies. Always returns the store's canonical ordering
        /// (newest <c>CreatedAt</c> first, <c>Id</c> ascending tie-break).
        /// The response includes an <c>applied_limit</c> field so callers
        /// can detect truncation by comparing it to <c>count</c>.
        /// </summary>
        internal ApiResponse ListArtifacts(Dictionary<string, JsonElement> args)
        {
            var kindFilter = GetStringArg(args, "kind");
            if (kindFilter != null && string.IsNullOrWhiteSpace(kindFilter))
            {
                throw new ArgumentException("'kind' filter must be non-empty when specified.");
            }

            var approvedFilter = GetBoolArg(args, "approved");

            var rawLimit = GetIntArg(args, "limit");
            int appliedLimit;
            if (!rawLimit.HasValue)
            {
                appliedLimit = DefaultListLimit;
            }
            else if (rawLimit.Value <= 0)
            {
                throw new ArgumentException(
                    $"'limit' must be a positive integer (got {rawLimit.Value}).");
            }
            else if (rawLimit.Value > MaxListLimit)
            {
                throw new ArgumentException(
                    $"'limit' exceeds maximum of {MaxListLimit} (got {rawLimit.Value}). " +
                    "The bridge response buffer is bounded; paginate by requesting " +
                    "smaller slices or filter by kind/approved.");
            }
            else
            {
                appliedLimit = rawLimit.Value;
            }

            IEnumerable<(Artifact Artifact, string Directory)> results = _artifactStore.ListWithDirectories();

            if (kindFilter != null)
            {
                results = results.Where(x =>
                    string.Equals(x.Artifact.Kind, kindFilter, StringComparison.Ordinal));
            }

            if (approvedFilter.HasValue)
            {
                results = results.Where(x => IsApproved(x.Artifact) == approvedFilter.Value);
            }

            results = results.Where(x => IsPublishedVideoVisible(x.Artifact, x.Directory)).Take(appliedLimit);

            // Compact summary — NOT the full envelope. Drops `metadata`
            // (which can carry a 16 KB prompt on a generated_image) and
            // `file_path` (which requires a per-artifact directory scan
            // to resolve). Under worst-case 100 × 16 KB metadata, the
            // full envelope would exceed the bridge's 1 MB response
            // buffer even at the default limit. Consumers that need
            // metadata or the absolute file path call
            // GET /vision/artifacts/{id} for the full envelope.
            var summaries = new List<Dictionary<string, object?>>();
            foreach (var entry in results)
            {
                summaries.Add(ArtifactListSummary(RefreshIfProvisionalImage(entry.Artifact, entry.Directory), entry.Directory));
            }

            return Ok(new Dictionary<string, object?>
            {
                ["artifacts"] = summaries,
                ["count"] = summaries.Count,
                ["applied_limit"] = appliedLimit,
            });
        }

        /// <summary>
        /// Compact list-response entry. Contains only the fields a UI or
        /// agent needs to drive selection / filtering. Deliberately omits
        /// <c>metadata</c> (unbounded size) and <c>file_path</c> (per-item
        /// directory scan). Full detail is available via the get-artifact
        /// route.
        /// </summary>
        private Artifact RefreshIfProvisionalImage(Artifact artifact, string? artifactDir = null)
        {
            if (artifact.Kind == ArtifactKindGeneratedImage
                && artifact.Flags.TryGetValue("image_publication", out var pubNode)
                && string.Equals(pubNode?.ToString(), "provisional", StringComparison.Ordinal))
            {
                return (artifactDir != null
                    ? _artifactStore.TryReadArtifactInDirectory(artifactDir)
                    : _artifactStore.Get(artifact.Id)) ?? artifact;
            }
            return artifact;
        }

        private static readonly string[] PackageListSummaryFields =
        {
            "parent_package_id",
            "root_package_id",
            "operation",
            "topology",
            "job_id",
        };

        private Dictionary<string, object?> ArtifactListSummary(Artifact artifact, string? artifactDir = null)
        {
            var summary = new Dictionary<string, object?>
            {
                ["artifact_id"] = artifact.Id.ToString("D"),
                ["kind"] = artifact.Kind,
                ["created_at"] = artifact.CreatedAt.ToString("o"),
                ["files"] = BuildFilesList(artifact, artifactDir),
                ["parent_ids"] = artifact.ParentIds,
                ["flags"] = artifact.Flags,
            };

            if (string.Equals(
                    artifact.Kind,
                    Rook.Services.Reconstruction.ReconstructionArtifactKinds.Package,
                    StringComparison.Ordinal)
                && artifact.Metadata is { Count: > 0 })
            {
                foreach (var field in PackageListSummaryFields)
                {
                    if (artifact.Metadata.TryGetValue(field, out var node)
                        && node is JsonValue jv
                        && jv.TryGetValue<string>(out var value)
                        && !string.IsNullOrWhiteSpace(value))
                    {
                        summary[field] = value;
                    }
                }
            }

            return summary;
        }

        // ─── op: get_artifact (off-UI) ──────────────────────────────────

        /// <summary>
        /// Fetch one artifact by id. v1 returns path + metadata only — no
        /// inline blob bytes. Callers read the file at
        /// <c>file_path</c>/<c>files[].path</c> directly. The
        /// <c>include_blob</c> flag is deliberately absent; adding it
        /// would reintroduce the 1 MB bridge buffer hazard.
        /// </summary>
        internal ApiResponse GetArtifact(Dictionary<string, JsonElement> args)
        {
            var id = RequireArtifactId(args);
            var artifact = _artifactStore.Get(id);
            if (artifact is null || !IsPublishedVideoVisible(artifact))
            {
                throw new KeyNotFoundException($"Artifact '{id:D}' not found.");
            }
            return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
        }

        // ─── op: approve_artifact (off-UI) ──────────────────────────────

        /// <summary>
        /// Set <c>flags.approved = true</c> on an existing artifact.
        /// Idempotent — approving an already-approved artifact is a
        /// successful no-op-shaped call. No unset/disapprove affordance
        /// in v1; if a consumer needs to withdraw approval, delete the
        /// artifact.
        /// </summary>
        internal ApiResponse ApproveArtifact(Dictionary<string, JsonElement> args)
        {
            var id = RequireArtifactId(args);
            var existing = _artifactStore.Get(id);
            if (existing is null || !IsPublishedVideoVisible(existing))
                throw new KeyNotFoundException($"Artifact '{id:D}' not found.");
            // Single-flag schema: { approved: true }. No approved_at, no
            // approved_by — single-user local tool.
            var updated = _artifactStore.SetFlag(id, "approved", JsonValue.Create(true)!);
            return Ok(ArtifactEnvelope(updated));
        }

        // ─── op: delete_artifact (off-UI) ───────────────────────────────

        /// <summary>
        /// Hard-delete an artifact (directory + blobs + manifest). Mirrors
        /// <see cref="ArtifactStore.Create"/>'s inverse.
        ///
        /// Lineage semantics: <c>parent_ids</c> on other artifacts that
        /// referenced the deleted id are left dangling. Lineage is
        /// best-effort history, not referential integrity — a missing
        /// parent is not corruption, it's just a record whose ancestor
        /// has been cleaned up. No cascade, no refcount, no soft-delete
        /// in v1.
        /// </summary>
        internal ApiResponse DeleteArtifact(Dictionary<string, JsonElement> args)
        {
            var id = RequireArtifactId(args);
            try
            {
                if (!_artifactStore.Delete(id))
                {
                    throw new KeyNotFoundException($"Artifact '{id:D}' not found.");
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file in the artifact is held open by another process
                // (issue #241 follow-up). Pre-fix this surfaced only as an
                // "unhandled error" command-line log while the gallery
                // showed nothing.
                return Fail(
                    "Artifact is in use — a preview or another application "
                    + "may be holding one of its files open. Close it and "
                    + "try deleting again.");
            }
            return Ok(new Dictionary<string, object?>
            {
                ["artifact_id"] = id.ToString("D"),
                ["deleted"] = true,
            });
        }

        // ─── op: consume_approved (off-UI) ──────────────────────────────

        /// <summary>
        /// Agent-facing entry point for "give me the most recent approved
        /// concept." Scope is GLOBAL in v1 — the manifest schema does not
        /// carry document/session context, so filtering beyond
        /// <c>kind</c>/<c>since</c> is not available. Callers that need
        /// session-scoped consume must stash a session identifier in
        /// <c>metadata</c> and wait for a future schema extension.
        ///
        /// Default filter: <c>kind == "generated_image"</c> and
        /// <c>flags.approved == true</c>. The kind default is deliberate
        /// — the 2D→3D handoff consumes a concept image, not a depth map
        /// or an enhanced prompt. Callers can override via the request
        /// body.
        ///
        /// Sort: <c>CreatedAt</c> descending, <c>Id</c> descending as a
        /// deterministic tie-breaker so polling does not race on equal
        /// timestamps.
        ///
        /// Returns <c>{ artifact: null }</c> when nothing matches. That
        /// is a steady state the agent polls, not an error.
        /// </summary>
        internal ApiResponse ConsumeApproved(Dictionary<string, JsonElement> args)
        {
            var kindFilter = GetStringArg(args, "kind") ?? ArtifactKindGeneratedImage;
            if (string.IsNullOrWhiteSpace(kindFilter))
            {
                throw new ArgumentException("'kind' filter must be non-empty when specified.");
            }

            DateTimeOffset? sinceFilter = null;
            if (args.TryGetValue("since", out var sinceEl))
            {
                if (sinceEl.ValueKind != JsonValueKind.String)
                {
                    throw new ArgumentException("'since' filter must be an ISO 8601 string with explicit offset.");
                }
                var sinceStr = sinceEl.GetString()!;
                // Reuse the store's manifest-date invariant: require an
                // explicit Z or ±HH:MM offset before handing off to
                // DateTimeOffset.TryParse (which, on its own, silently
                // interprets offset-less strings as local time).
                if (!ArtifactStore.Iso8601WithOffsetPattern.IsMatch(sinceStr))
                {
                    throw new ArgumentException(
                        $"'since' value '{sinceStr}' is not ISO 8601 with explicit offset (Z or ±HH:MM).");
                }
                if (!DateTimeOffset.TryParse(
                        sinceStr,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.RoundtripKind,
                        out var parsed))
                {
                    throw new ArgumentException(
                        $"'since' value '{sinceStr}' is not a valid ISO 8601 datetime.");
                }
                sinceFilter = parsed;
            }

            var match = _artifactStore.ListWithDirectories()
                .Where(x => string.Equals(x.Artifact.Kind, kindFilter, StringComparison.Ordinal))
                .Where(x => IsApproved(x.Artifact))
                .Where(x => !sinceFilter.HasValue || x.Artifact.CreatedAt >= sinceFilter.Value)
                .OrderByDescending(x => x.Artifact.CreatedAt)
                .ThenByDescending(x => x.Artifact.Id)
                .Where(x => IsPublishedVideoVisible(x.Artifact, x.Directory))
                .Select(x => x.Artifact)
                .FirstOrDefault();

            return Ok(new Dictionary<string, object?>
            {
                ["artifact"] = match is null ? null : (object)ArtifactEnvelope(match),
            });
        }

        // ─── op: import_image (off-UI) ──────────────────────────────────

        internal ApiResponse ImportImage(Dictionary<string, JsonElement> args)
        {
            var rawPath = RequireString(args, "file_path", 4096);
            if (!IsFullyQualifiedLocalPath(rawPath))
            {
                throw new ArgumentException("'file_path' must be an absolute local path.");
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch (Exception ex) when (ex is NotSupportedException or PathTooLongException)
            {
                throw new ArgumentException("'file_path' is not a valid local path.", ex);
            }

            if (!IsFullyQualifiedLocalPath(fullPath))
            {
                throw new ArgumentException("'file_path' must be an absolute local path.");
            }

            var driveRoot = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(driveRoot)
                || new DriveInfo(driveRoot).DriveType == DriveType.Network)
            {
                throw new ArgumentException("Network drives are not permitted for local image import.");
            }

            RejectImportReparsePoints(fullPath);

            if (Directory.Exists(fullPath))
                throw new ArgumentException("'file_path' must point to a file, not a directory.");

            if (!File.Exists(fullPath))
                throw new ArgumentException($"Image file not found: '{rawPath}'.");

            byte[] bytes;
            using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (stream.CanSeek)
                {
                    if (stream.Length <= 0)
                        throw new ArgumentException("Image file is empty.");
                    if (stream.Length > MaxImportImageBytes)
                    {
                        throw new ArgumentException(
                            $"Image file exceeds maximum import size of {MaxImportImageBytes} bytes ({stream.Length} bytes).");
                    }
                }

                using var memory = new MemoryStream();
                var buffer = new byte[8192];
                int read;
                while (memory.Length <= MaxImportImageBytes
                    && (read = stream.Read(
                        buffer,
                        0,
                        (int)Math.Min(buffer.Length, (MaxImportImageBytes + 1) - memory.Length))) > 0)
                {
                    memory.Write(buffer, 0, read);
                }

                if (memory.Length == 0)
                    throw new ArgumentException("Image file is empty.");
                if (memory.Length > MaxImportImageBytes)
                {
                    throw new ArgumentException(
                        $"Image file exceeds maximum import size of {MaxImportImageBytes} bytes.");
                }

                bytes = memory.ToArray();
            }

            if (args.TryGetValue("expected_sha256", out var expShaEl)
                && expShaEl.ValueKind != JsonValueKind.Null
                && expShaEl.ValueKind != JsonValueKind.Undefined)
            {
                if (expShaEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("'expected_sha256' must be a string.");
                var expectedSha = (expShaEl.GetString() ?? string.Empty).Trim();
                if (expectedSha.Length > 0)
                {
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    var actualSha = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", string.Empty).ToLowerInvariant();
                    if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            HttpStatus = 409,
                            Data = $"Source image changed on disk since solve (expected {expectedSha}, got {actualSha}). Re-solve before importing.",
                        };
                    }
                }
            }

            var mimeType = ImageMimeDetector.Detect(bytes, fullPath);
            if (mimeType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif"))
            {
                throw new ArgumentException(
                    "Unsupported or unrecognized image format; expected PNG, JPEG, WebP, or GIF.");
            }

            if (!ImageDimensions.TryRead(bytes, mimeType, out var dimensions))
            {
                throw new ArgumentException(
                    "Image file is truncated or structurally incomplete; expected a valid PNG, JPEG, WebP, or GIF image.");
            }

            const long maxImportImagePixels = 67_108_864L;
            if (dimensions.PixelCount > maxImportImagePixels)
            {
                throw new ArgumentException(
                    $"Image dimensions exceed maximum supported import resolution ({maxImportImagePixels} pixels).");
            }

            if (!ImageDimensions.HasValidStructure(bytes, mimeType))
            {
                throw new ArgumentException(
                    "Image file is truncated or structurally incomplete; expected a valid PNG, JPEG, WebP, or GIF image.");
            }

            ValidateDecodedImageFrame(bytes, mimeType, dimensions);

            string? label = null;
            if (args.TryGetValue("label", out var labelEl)
                && labelEl.ValueKind != JsonValueKind.Null
                && labelEl.ValueKind != JsonValueKind.Undefined)
            {
                if (labelEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("'label' must be a string.");
                label = labelEl.GetString();
                if (string.IsNullOrWhiteSpace(label))
                    throw new ArgumentException("'label' must be non-empty when provided.");
                if (label!.Length > 256)
                    throw new ArgumentException("'label' exceeds maximum length of 256.");
            }

            string? note = null;
            if (args.TryGetValue("note", out var noteEl)
                && noteEl.ValueKind != JsonValueKind.Null
                && noteEl.ValueKind != JsonValueKind.Undefined)
            {
                if (noteEl.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("'note' must be a string.");
                note = noteEl.GetString();
                if (string.IsNullOrWhiteSpace(note))
                    throw new ArgumentException("'note' must be non-empty when provided.");
                if (note!.Length > 2000)
                    throw new ArgumentException("'note' exceeds maximum length of 2000.");
            }

            var metadata = new Dictionary<string, JsonNode?>
            {
                ["mime_type"] = mimeType,
                ["byte_size"] = bytes.LongLength,
                ["source_filename"] = Path.GetFileName(fullPath),
                ["imported_at"] = DateTimeOffset.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                ["width"] = dimensions.Width,
                ["height"] = dimensions.Height,
            };
            if (label is not null) metadata["label"] = label;
            if (note is not null) metadata["note"] = note;

            if (args.TryGetValue("metadata", out var metaEl)
                && metaEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in metaEl.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(prop.Name) || metadata.ContainsKey(prop.Name))
                        continue;

                    switch (prop.Value.ValueKind)
                    {
                        case JsonValueKind.String:
                            var s = prop.Value.GetString();
                            if (s != null && s.Length <= 512)
                                metadata[prop.Name] = s;
                            break;
                        case JsonValueKind.Number:
                            if (prop.Value.TryGetInt64(out var lVal))
                                metadata[prop.Name] = lVal;
                            else if (prop.Value.TryGetDouble(out var dVal) && !double.IsNaN(dVal) && !double.IsInfinity(dVal))
                                metadata[prop.Name] = dVal;
                            break;
                        case JsonValueKind.True:
                            metadata[prop.Name] = true;
                            break;
                        case JsonValueKind.False:
                            metadata[prop.Name] = false;
                            break;
                    }
                }
            }

            var blob = new BlobInput(ImageMediaRoles.Image, bytes, ExtensionForMime(mimeType));
            var artifact = _artifactStore.Create(
                kind: ArtifactKindImportedImage,
                blobs: new[] { blob },
                parentIds: null,
                metadata: metadata);

            return Ok(ArtifactEnvelope(RefreshIfProvisionalImage(artifact)));
        }

        private static bool IsFullyQualifiedLocalPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            var value = path!;
            if (value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
                return false;

            return value.Length >= 3
                && ((value[0] >= 'A' && value[0] <= 'Z') || (value[0] >= 'a' && value[0] <= 'z'))
                && value[1] == ':'
                && (value[2] == '\\' || value[2] == '/');
        }

        private static void RejectImportReparsePoints(string fullPath)
        {
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                throw new ArgumentException("'file_path' must be an absolute local path.");

            var current = root!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            FileAttributes rootAttrs;
            try { rootAttrs = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { rootAttrs = 0; }
            if ((rootAttrs & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Reparse points are not permitted in imported image paths.");

            var relative = fullPath.Substring(root.Length);
            var parts = relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);
            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                FileAttributes attrs;
                try { attrs = File.GetAttributes(current); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("Reparse points are not permitted in imported image paths.");
            }
        }

        private static void ValidateDecodedImageFrame(
            byte[] bytes,
            string mimeType,
            ImageDimensions expected)
        {
            if (string.Equals(mimeType, "image/webp", StringComparison.Ordinal))
            {
                if (!WicWebpValidator.Validate(bytes, expected, out var webpError))
                {
                    throw new ArgumentException(
                        webpError ?? "Image pixel data could not be decoded.");
                }
                return;
            }

            int decodedWidth;
            int decodedHeight;
            try
            {
                using var ms = new MemoryStream(bytes, writable: false);
                using var img = System.Drawing.Image.FromStream(
                    ms,
                    useEmbeddedColorManagement: false,
                    validateImageData: true);
                decodedWidth = img.Width;
                decodedHeight = img.Height;
            }
            catch (Exception ex) when (ex is ArgumentException
                or System.Runtime.InteropServices.ExternalException
                or OutOfMemoryException)
            {
                throw new ArgumentException("Image pixel data could not be decoded.", ex);
            }

            if (decodedWidth != expected.Width || decodedHeight != expected.Height)
            {
                throw new ArgumentException(
                    "Image pixel data dimensions do not match its header.");
            }
        }

        // ─── op: set_api_key (off-UI) ───────────────────────────────────

        /// <summary>
        /// Persist a Gemini API key via <see cref="VisionSecretStore"/>
        /// (DPAPI-wrapped, CurrentUser scope). Never logs the key, never
        /// echoes it in the response. Returns <c>has_api_key=true</c> and
        /// a short preview so the UI can show "sk-...xyz1" without
        /// holding the plaintext.
        ///
        /// UI-only op: not registered on the native trampoline. Agents
        /// must not be able to plant a key through the HTTP surface.
        /// </summary>
        internal ApiResponse SetApiKey(Dictionary<string, JsonElement> args)
        {
            var apiKey = RequireString(args, "api_key", 1024);
            try
            {
                _secrets.SetGeminiApiKey(apiKey);
                _lastGoogleCatalog = null;
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }

            return Ok(new Dictionary<string, object?>
            {
                ["has_api_key"] = true,
                // Same preview the store persists — consumers can
                // display it immediately without a follow-up
                // `get_settings_overview` round-trip.
                ["api_key_preview"] = VisionSecretStore.BuildPreview(apiKey),
            });
        }

        // ─── op: set_provider_secret / clear_provider_secret (off-UI) ───

        internal ApiResponse SetProviderSecret(Dictionary<string, JsonElement> args)
        {
            var (metadata, requirement, error) = ResolveProviderSecret(args);
            if (error is not null) return Fail(error);
            if (!TryGetProviderSecretStore(out var secretStore, out var storeError))
                return Fail(storeError);

            var value = RequireString(args, "value", 4096);
            if (string.IsNullOrWhiteSpace(value))
                return Fail("Credential value must be non-empty.");

            try
            {
                secretStore!.SetSecret(requirement!.Key, value);
                if (requirement.Key == GenerationSecretKeys.GeminiApiKey) _lastGoogleCatalog = null;
            }
            catch (ArgumentException ex)
            {
                return Fail(ex.Message);
            }

            return Ok(ProviderSecretMutationEnvelope(
                secretStore,
                metadata!.ProviderName,
                requirement.Key));
        }

        internal ApiResponse ClearProviderSecret(Dictionary<string, JsonElement> args)
        {
            var (metadata, requirement, error) = ResolveProviderSecret(args);
            if (error is not null) return Fail(error);
            if (!TryGetProviderSecretStore(out var secretStore, out var storeError))
                return Fail(storeError);

            secretStore!.RemoveSecret(requirement!.Key);
            if (requirement.Key == GenerationSecretKeys.GeminiApiKey) _lastGoogleCatalog = null;
            return Ok(ProviderSecretMutationEnvelope(
                secretStore,
                metadata!.ProviderName,
                requirement.Key));
        }

        private bool TryGetProviderSecretStore(
            out IGenerationSecretStore? secretStore,
            out string error)
        {
            if (_generationSecrets is not null)
            {
                secretStore = _generationSecrets;
                error = "";
                return true;
            }

            secretStore = null;
            error = "Provider secret operations require the generation secret store.";
            return false;
        }

        private (ProviderCredentialMetadata? Metadata, ProviderSecretRequirement? Requirement, string? Error)
            ResolveProviderSecret(Dictionary<string, JsonElement> args)
        {
            var providerName = RequireString(args, "provider_name", 128);
            var secretKey = RequireString(args, "secret_key", 256);

            if (!_credentialMetadata.TryGetProvider(providerName, out var metadata))
                return (null, null, $"Unknown provider '{providerName}'.");

            foreach (var requirement in metadata!.SecretRequirements)
            {
                if (string.Equals(requirement.Key, secretKey, StringComparison.Ordinal))
                    return (metadata, requirement, null);
            }

            return (
                metadata,
                null,
                $"Secret key '{secretKey}' is not declared by provider '{providerName}'.");
        }

        private static Dictionary<string, object?> ProviderSecretMutationEnvelope(
            IGenerationSecretStore secretStore,
            string providerName,
            string secretKey)
            => new()
            {
                ["provider_name"] = providerName,
                ["secret_key"] = secretKey,
                ["has_secret"] = secretStore.HasSecret(secretKey),
                ["preview"] = secretStore.GetPreview(secretKey),
            };

        // ─── op: get_settings_overview (off-UI) ─────────────────────────

        /// <summary>
        /// Composite read for the Settings view: whether a key is
        /// configured (cheap — no decrypt), the default generation model,
        /// and the artifact count. No inputs.
        ///
        /// UI-only op: not registered on the native trampoline. Agents
        /// have no use for a UI-composed overview.
        /// </summary>
        internal ApiResponse SetMediaProvider(Dictionary<string, JsonElement> args)
        {
            _secrets.ProviderPreference = RequireString(args, "provider", 24);
            return Ok(new Dictionary<string, object?> { ["media_provider"] = _secrets.ProviderPreference });
        }

        internal ApiResponse GetSettingsOverview(Dictionary<string, JsonElement> args)
        {
            var overview = new Dictionary<string, object?>
            {
                ["media_provider"] = _secrets.ProviderPreference,
                ["has_api_key"] = _secrets.HasGeminiApiKey(),
                // api_key_preview is the first-4…last-4 obscured form
                // of the stored key, read directly from the settings
                // file without decrypting the DPAPI ciphertext. The
                // Settings UI uses it as an input placeholder ("AIza…
                // xyz1") so it's visually obvious the key persists
                // across sessions — matching SA_Banana's behavior.
                // Null when no key is stored, or when the settings
                // file predates the preview field (next save rebuilds).
                ["api_key_preview"] = _secrets.GetApiKeyPreview(),
                // default_model is the short name the UI dropdown uses,
                // not the full Gemini ID — UI matches option values
                // against this to set the selected entry.
                ["default_model"] = GeminiImageCapabilities.DefaultShortName,
                // Full catalog so the UI can rebuild dropdowns without
                // hard-coding model IDs alongside the backend. Mirrors
                // SA_Banana's hardcoded pair: paid-tier only. Free-tier
                // models are deliberately absent — API keys can't use
                // them, so listing them would generate only 429s.
                ["available_models"] = GeminiImageCapabilities.AvailableModels,
                ["provider_credentials"] = BuildProviderCredentialSummaries(),
                ["allowed_resolutions"] = CommonResolutions,
                ["default_model_supported_resolutions"] =
                    SupportedResolutionsForModel(GeminiImageCapabilities.DefaultModel),
                ["supported_resolutions_by_model"] =
                    SupportedResolutionsByModelShortName(),
                ["allowed_aspect_ratios"] = AllowedAspectRatios,
            };

            try
            {
                var artifacts = _artifactStore.List();
                overview["artifact_count"] = artifacts.Count;
                overview["artifact_counts_by_kind"] = BuildArtifactCountsByKind(artifacts);
            }
            catch (Exception ex)
            {
                // List() throws if the store has duplicate UUIDs across
                // day buckets (corruption). Report the count as null and
                // surface the reason on the Rhino command line, but don't
                // fail the whole overview call — Settings still needs to
                // render so the user can fix the key.
                RhinoApp.WriteLine($"Rook Vision: settings overview artifact_count failed: {ex.Message}");
                overview["artifact_count"] = null;
                overview["artifact_counts_by_kind"] = null;
            }

            return Ok(overview);
        }

        private List<Dictionary<string, object?>> BuildProviderCredentialSummaries()
        {
            var summaries = new List<Dictionary<string, object?>>();
            foreach (var provider in _credentialMetadata.EnumerateProviders())
            {
                var status = ProviderCredentialStatusBuilder.Build(
                    provider.ProviderName,
                    provider.SecretRequirements,
                    CredentialStatusSecretStore);

                summaries.Add(ProviderCredentialStatusToObj(status));
            }

            return summaries;
        }

        private IGenerationSecretStore CredentialStatusSecretStore
            => _generationSecrets ?? new LegacyGeminiGenerationSecretStatusStore(_secrets);

        private static Dictionary<string, object?> ProviderCredentialStatusToObj(
            ProviderCredentialStatus status)
        {
            var secrets = new List<Dictionary<string, object?>>(status.Secrets.Count);
            foreach (var secret in status.Secrets)
                secrets.Add(ProviderSecretStatusToObj(secret));

            return new Dictionary<string, object?>
            {
                ["provider_name"] = status.ProviderName,
                ["availability"] = CredentialAvailabilityToString(status.Availability),
                ["message"] = status.Message,
                ["secrets"] = secrets,
            };
        }

        private static Dictionary<string, object?> ProviderSecretStatusToObj(
            ProviderSecretStatus status)
            => new()
            {
                ["key"] = status.Requirement.Key,
                ["display_name"] = status.Requirement.DisplayName,
                ["is_required"] = status.Requirement.IsRequired,
                ["is_sensitive"] = status.Requirement.IsSensitive,
                ["presence"] = status.Presence == ProviderSecretPresence.Present
                    ? "present"
                    : "missing",
                ["validation_state"] = SecretValidationStateToString(status.ValidationState),
                ["preview"] = status.Preview,
                ["message"] = status.Message,
            };

        private static string CredentialAvailabilityToString(
            ProviderCredentialAvailability availability)
            => availability switch
            {
                ProviderCredentialAvailability.MissingRequiredSecret => "missing_required_secret",
                ProviderCredentialAvailability.InvalidCredential => "invalid_credential",
                ProviderCredentialAvailability.Available => "available",
                ProviderCredentialAvailability.AvailableButUnverified => "available_but_unverified",
                ProviderCredentialAvailability.AvailableWithInconclusiveValidation =>
                    "available_with_inconclusive_validation",
                _ => availability.ToString().ToLowerInvariant(),
            };

        private static string SecretValidationStateToString(
            ProviderSecretValidationState state)
            => state switch
            {
                ProviderSecretValidationState.NotAttempted => "not_attempted",
                ProviderSecretValidationState.Valid => "valid",
                ProviderSecretValidationState.Invalid => "invalid",
                ProviderSecretValidationState.Inconclusive => "inconclusive",
                _ => state.ToString().ToLowerInvariant(),
            };

        private sealed class LegacyGeminiGenerationSecretStatusStore
            : IGenerationSecretStore
        {
            private readonly VisionSecretStore _legacy;

            public LegacyGeminiGenerationSecretStatusStore(VisionSecretStore legacy)
            {
                _legacy = legacy ?? throw new ArgumentNullException(nameof(legacy));
            }

            public string? GetSecret(string secretKey)
                => string.Equals(
                    secretKey,
                    GenerationSecretKeys.GeminiApiKey,
                    StringComparison.Ordinal)
                    ? _legacy.GetGeminiApiKey()
                    : null;

            public void SetSecret(string secretKey, string value)
                => throw new NotSupportedException(
                    "Legacy credential status adapter is read-only.");

            public void RemoveSecret(string secretKey)
                => throw new NotSupportedException(
                    "Legacy credential status adapter is read-only.");

            public bool HasSecret(string secretKey)
                => string.Equals(
                    secretKey,
                    GenerationSecretKeys.GeminiApiKey,
                    StringComparison.Ordinal)
                    && _legacy.HasGeminiApiKey();

            public string? GetPreview(string secretKey)
                => string.Equals(
                    secretKey,
                    GenerationSecretKeys.GeminiApiKey,
                    StringComparison.Ordinal)
                    ? _legacy.GetApiKeyPreview()
                    : null;
        }

        internal ApiResponse ListImageModels(Dictionary<string, JsonElement> args)
        {
            _ = args;
            var descriptors = _imageProviderRegistry.EnumerateAllModels();
            var models = new List<Dictionary<string, object?>>(descriptors.Count);
            foreach (var descriptor in descriptors)
                models.Add(ImageModelDescriptorToObj(descriptor));

            return Ok(new Dictionary<string, object?>
            {
                ["models"] = models,
                ["catalog_diagnostics"] = FalConfiguredRequestParser.ProjectDiagnostics((_imageProviderRegistry as DefaultImageProviderRegistry)?.CatalogDiagnostics),
            });
        }

        private Dictionary<string, object?> ImageModelDescriptorToObj(
            ImageModelDescriptor descriptor)
        {
            var credentialStatus = BuildCredentialStatusForProvider(
                descriptor.ProviderName);
            var result = new Dictionary<string, object?>
            {
                ["model_id"] = descriptor.ModelId,
                ["provider_name"] = descriptor.ProviderName,
                ["pricing_source"] = descriptor.PricingSource,
                ["submission_mode"] =
                    ImageSubmissionModeToString(descriptor.SubmissionMode),
                ["requires_quote_confirmation"] = descriptor.Operations != null
                    || (_imageProviderRegistry.TryResolve(descriptor.ModelId, out var resolvedModel)
                        && resolvedModel.Provider is IConfiguredGenerationProvider),
                ["credential_availability"] =
                    CredentialAvailabilityToString(credentialStatus.Availability),
                ["credential_message"] = credentialStatus.Message,
                ["capability"] = ImageCapabilityToObj(descriptor.Capability),
            };
            if (descriptor.ProviderName == "gemini")
            {
                result["model_alias"] = GeminiImageCapabilities.ShortNameForMessage(descriptor.ModelId);
                if (GeminiImageCapabilities.IsNanoBanana3(descriptor.ModelId))
                    result["supported_options"] = descriptor.ModelId == GeminiImageCapabilities.NanoBanana3Layers
                        ? new[] { "num_layers", "thinking_level" }
                        : new[] { "background", "output_format", "thinking_level" };
            }
            if (descriptor.Operations != null) result["operations"] = descriptor.Operations.Select(o => o.ToJson()).ToArray();
            var mapped = descriptor.ProviderName == "gemini" ? ImageRoutingCodec.FalModel(descriptor.ModelId) : null;
            if (mapped != null && _imageProviderRegistry.TryResolve(mapped, out var fallback) && fallback.ProviderName == "fal")
            {
                var status = BuildCredentialStatusForProvider("fal");
                result["fallback_available"] = new Dictionary<string, object?>
                {
                    ["provider_name"] = "fal", ["model_id"] = mapped,
                    ["credential_availability"] = CredentialAvailabilityToString(status.Availability),
                    ["credential_message"] = status.Message
                };
            }
            return result;
        }

        private static string ImageSubmissionModeToString(ImageSubmissionMode mode)
            => mode switch
            {
                ImageSubmissionMode.Sync => "sync",
                ImageSubmissionMode.AsyncImageJob => "async_image_job",
                _ => throw new ArgumentOutOfRangeException(
                    nameof(mode),
                    mode,
                    "Unsupported image submission mode."),
            };

        private ProviderCredentialStatus BuildCredentialStatusForProvider(
            string providerName)
        {
            if (!_credentialMetadata.TryGetProvider(providerName, out var metadata))
            {
                return new ProviderCredentialStatus(
                    providerName,
                    ProviderCredentialAvailability.AvailableButUnverified,
                    Array.Empty<ProviderSecretStatus>(),
                    null);
            }

            return ProviderCredentialStatusBuilder.Build(
                metadata!.ProviderName,
                metadata.SecretRequirements,
                CredentialStatusSecretStore);
        }

        private static Dictionary<string, object?> ImageCapabilityToObj(
            ImageCapability capability)
            => new()
            {
                ["id"] = capability.Id,
                ["name"] = capability.Name,
                ["status"] = capability.Status,
                ["modality"] = capability.Modality,
                ["sub_capabilities"] = capability.SubCapabilities,
                ["resolutions"] = capability.Resolutions,
                ["aspect_ratios"] = capability.AspectRatios,
                ["max_reference_images"] = capability.MaxReferenceImages,
                ["supports_image_to_image"] = capability.SupportsImageToImage,
                ["supports_text_to_image"] = capability.SupportsTextToImage,
            };

        internal static Dictionary<string, int> BuildArtifactCountsByKind(
            IEnumerable<Artifact> artifacts)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [ArtifactKindGeneratedImage] = 0,
                [ArtifactKindCapturedViewport] = 0,
                [ArtifactKindEnhancedPrompt] = 0,
                [ArtifactKindDepthMap] = 0,
            };

            foreach (var artifact in artifacts)
            {
                if (artifact == null || string.IsNullOrEmpty(artifact.Kind))
                    continue;

                if (!counts.ContainsKey(artifact.Kind))
                    counts[artifact.Kind] = 0;
                counts[artifact.Kind]++;
            }

            return counts;
        }

        // ─── op: open_artifacts_folder (off-UI) ─────────────────────────

        /// <summary>
        /// Open the Vision artifact root in Explorer. The path is not
        /// caller-controlled; it always resolves to
        /// <see cref="RookPaths.ArtifactsRoot"/>.
        /// </summary>
        internal ApiResponse OpenArtifactsFolder(Dictionary<string, JsonElement> args)
        {
            _ = args;
            var folder = RookPaths.ArtifactsRoot;
            Directory.CreateDirectory(folder);

            using var shellProcess = Process.Start(BuildOpenFolderStartInfo(folder));

            return Ok(new Dictionary<string, object?>
            {
                ["path"] = folder,
                ["opened"] = true,
            });
        }

        // ─── op: reveal_artifact_file (off-UI) ───────────────────────────

        /// <summary>
        /// Reveal a specific artifact blob in Explorer. The caller supplies
        /// the artifact id and role; the path itself is resolved through the
        /// artifact store so callers cannot pass arbitrary filesystem paths.
        /// </summary>
        internal ApiResponse RevealArtifactFile(Dictionary<string, JsonElement> args)
        {
            string filePath;
            try
            {
                var id = RequireArtifactId(args);
                var artifact = _artifactStore.Get(id);
                if (artifact is null || !IsPublishedVideoVisible(artifact))
                    return Fail(RevealFileUnavailableMessage);
                filePath = ResolveArtifactFilePathForReveal(_artifactStore, args);
            }
            catch (Exception ex) when (TryMapRevealArtifactFileException(ex, out var message))
            {
                return Fail(message!);
            }

            using var shellProcess = Process.Start(BuildRevealFileStartInfo(filePath));

            return Ok(new Dictionary<string, object?>
            {
                ["path"] = Path.GetFullPath(filePath),
                ["opened"] = true,
            });
        }

        internal static ProcessStartInfo BuildOpenFolderStartInfo(string folderPath)
            => new()
            {
                FileName = Path.GetFullPath(folderPath),
                UseShellExecute = true,
            };

        internal static ProcessStartInfo BuildRevealFileStartInfo(string filePath)
            => new()
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{Path.GetFullPath(filePath)}\"",
            };

        /// <summary>
        /// Public wrapper used by the VisionTab UI (and any in-process
        /// caller that already has a dispatcher context). Agents route
        /// through the bridge's <c>approve_artifact</c> op instead.
        /// </summary>
        public Artifact SetApproved(Guid artifactId, bool approved)
            => _artifactStore.SetFlag(artifactId, "approved", JsonValue.Create(approved)!);

        // ─── artifact-management helpers ────────────────────────────────

        internal static Guid RequireArtifactId(Dictionary<string, JsonElement> args)
        {
            if (!args.TryGetValue("artifact_id", out var el) || el.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException("Missing or non-string field 'artifact_id'.");
            }
            var raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException("Field 'artifact_id' must be non-empty.");
            }
            if (!Guid.TryParseExact(raw, "D", out var id))
            {
                throw new ArgumentException(
                    $"Field 'artifact_id' is not a valid GUID: '{raw}'.");
            }
            return id;
        }

        internal const string RevealFileUnavailableMessage =
            "Image file is no longer available on disk.";

        internal static string RequireNonEmptyString(
            Dictionary<string, JsonElement> args, string field)
        {
            if (!args.TryGetValue(field, out var el) || el.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Missing or non-string field '{field}'.");
            }

            var raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
            {
                throw new ArgumentException($"Field '{field}' must be non-empty.");
            }

            return raw;
        }

        internal static string ResolveArtifactFilePathForReveal(
            ArtifactStore artifactStore,
            Dictionary<string, JsonElement> args)
        {
            if (artifactStore is null)
            {
                throw new ArgumentNullException(nameof(artifactStore));
            }

            var id = RequireArtifactId(args);
            var role = RequireNonEmptyString(args, "role");
            return artifactStore.GetBlobAbsolutePath(id, role);
        }

        /// <summary>
        /// Maps reveal-time exceptions to the user-facing UX message,
        /// or signals "not mine" so the caller propagates the original.
        /// Only <see cref="KeyNotFoundException"/> (artifact id or role
        /// missing in manifest) and <see cref="FileNotFoundException"/>
        /// (manifest references a blob that no longer exists on disk)
        /// map to <see cref="RevealFileUnavailableMessage"/> — both
        /// share the same user remediation. Traversal/integrity
        /// (<c>InvalidDataException</c>) and bad-input
        /// (<c>ArgumentException</c>) deliberately do NOT map; they
        /// surface their real messages so integrity violations and
        /// contract bugs are visible.
        /// </summary>
        internal static bool TryMapRevealArtifactFileException(
            Exception ex,
            out string? message)
        {
            if (ex is KeyNotFoundException or FileNotFoundException)
            {
                message = RevealFileUnavailableMessage;
                return true;
            }

            message = null;
            return false;
        }

        internal static bool IsApproved(Artifact artifact)
        {
            if (!artifact.Flags.TryGetValue("approved", out var node) || node is null)
                return false;
            try { return node.GetValue<bool>(); }
            catch { return false; }
        }

        // ─── validation helpers ─────────────────────────────────────────

        internal static void ValidateResolution(string resolution)
            => ValidateResolution(resolution, GeminiImageCapabilities.DefaultModel);

        internal static void ValidateResolution(string resolution, string model)
        {
            if (string.IsNullOrEmpty(resolution)) return;
            var upper = resolution.ToUpperInvariant();
            var allowedResolutions = SupportedResolutionsForModel(model);
            foreach (var allowed in allowedResolutions)
            {
                if (upper == allowed) return;
            }
            throw new ArgumentException(
                $"resolution must be one of: {string.Join(", ", allowedResolutions)} " +
                $"for model '{ModelShortNameForMessage(model)}'.");
        }

        internal static string? NormalizeAspectRatio(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var value = raw!.Trim();
            if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
            if (value.Equals("current", StringComparison.OrdinalIgnoreCase)) return null;

            foreach (var allowed in AllowedAspectRatios)
            {
                if (value == allowed) return value;
            }

            throw new ArgumentException(
                "aspect_ratio must be 'auto' or one of: " +
                string.Join(", ", AllowedAspectRatios) + ".");
        }

        private static string? NormalizeAspectRatioForProvider(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var value = raw!.Trim();
            if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
            if (value.Equals("current", StringComparison.OrdinalIgnoreCase)) return null;
            return value;
        }

        internal static string[] SupportedResolutionsForModel(string model)
        {
            model = GeminiImageCapabilities.ResolveRetiredId(model);
            if (model is GeminiImageCapabilities.NanoBanana3 or "nano-banana-3")
                return GeminiImageCapabilities.Models[GeminiImageCapabilities.NanoBanana3].Resolutions.ToArray();
            if (string.Equals(model, GeminiImageCapabilities.NanoBanana2,
                    StringComparison.Ordinal)
                || string.Equals(model, GeminiImageCapabilities.DefaultShortName,
                    StringComparison.Ordinal))
            {
                return AllowedResolutions;
            }

            return new[] { "1K", "2K", "4K" };
        }

        internal static Dictionary<string, string[]> SupportedResolutionsByModelShortName()
        {
            return new Dictionary<string, string[]>
            {
                ["nano-banana-2"] =
                    SupportedResolutionsForModel(GeminiImageCapabilities.NanoBanana2),
                ["nano-banana-3"] = SupportedResolutionsForModel(GeminiImageCapabilities.NanoBanana3),
                ["nano-banana-3-layer-decomposition"] = SupportedResolutionsForModel(GeminiImageCapabilities.NanoBanana3Layers),
                ["nano-banana-pro"] =
                    SupportedResolutionsForModel(GeminiImageCapabilities.NanoBananaPro),
            };
        }

        private static string ModelShortNameForMessage(string model)
        {
            if (string.Equals(model, GeminiImageCapabilities.NanoBananaPro,
                    StringComparison.Ordinal))
                return "nano-banana-pro";
            if (string.Equals(model, GeminiImageCapabilities.NanoBanana2,
                    StringComparison.Ordinal))
                return "nano-banana-2";
            return model;
        }

        private static string? MetadataString(
            IReadOnlyDictionary<string, JsonNode> metadata,
            string key)
        {
            if (!metadata.TryGetValue(key, out var node) || node is null)
                return null;
            try { return node.GetValue<string>(); }
            catch { return null; }
        }

        /// <summary>
        /// Map MIME type to a file extension for artifact storage. Gemini
        /// can return PNG, JPEG, or WebP; storing all as ".png" would hide
        /// the actual format behind a misleading extension. The raw bytes
        /// are preserved — no decode/re-encode — so the extension must
        /// reflect the content. Unknown MIMEs fall back to "png" and a
        /// warning is logged.
        /// </summary>
        internal static string ExtensionForMime(string? mimeType)
        {
            var norm = (mimeType ?? "").Trim().ToLowerInvariant();
            switch (norm)
            {
                case "image/png": return "png";
                case "image/jpeg":
                case "image/jpg": return "jpg";
                case "image/webp": return "webp";
                case "image/gif": return "gif";
                case "image/bmp": return "bmp";
                default:
                    RhinoApp.WriteLine(
                        $"Rook Vision: unknown image MIME '{mimeType}', " +
                        "storing as .png (bytes unmodified).");
                    return "png";
            }
        }

        /// <summary>
        /// Strip anything that looks like an API key query parameter from
        /// the provider error text before surfacing it externally. Guards
        /// against accidental key leaks through echoed request URLs.
        /// </summary>
        internal static string GenericizeProviderError(string? raw)
        {
            if (string.IsNullOrEmpty(raw)) return "(no detail)";
            var sanitized = System.Text.RegularExpressions.Regex.Replace(
                raw!, @"[?&]key=[^\s&""]+", "$0".Substring(0, 1) + "key=REDACTED",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (sanitized.Length > 500)
            {
                sanitized = sanitized.Substring(0, 500) + "... [truncated]";
            }
            return sanitized;
        }

        private static bool IsGeminiMissingApiKey(GenerationError error)
        {
            return error.Code == GenerationErrorCode.DependencyUnavailable
                && error.Message.StartsWith(
                    "Gemini API key is not configured.",
                    StringComparison.Ordinal);
        }

        private static bool IsFalMissingApiKey(GenerationError error)
        {
            return error.Code == GenerationErrorCode.DependencyUnavailable
                && error.Message.StartsWith(
                    "fal API key is not configured.",
                    StringComparison.Ordinal);
        }

        internal static Dictionary<string, JsonElement> ParseObjectBody(string? body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return new Dictionary<string, JsonElement>();
            }
            Dictionary<string, JsonElement>? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body!);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Invalid JSON body: {ex.Message}");
            }
            return parsed ?? new Dictionary<string, JsonElement>();
        }

        internal static string RequireString(
            Dictionary<string, JsonElement> args, string name, int maxLength)
        {
            if (!args.TryGetValue(name, out var el) || el.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"Missing or non-string field '{name}'.");
            }
            var value = el.GetString();
            if (string.IsNullOrEmpty(value))
            {
                throw new ArgumentException($"Field '{name}' must be non-empty.");
            }
            if (value!.Length > maxLength)
            {
                throw new ArgumentException(
                    $"Field '{name}' exceeds maximum length of {maxLength}.");
            }
            return value!;
        }

        private static string? GetStringArg(
            Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var el)) return null;
            if (el.ValueKind == JsonValueKind.String) return el.GetString();
            return null;
        }

        private static int? GetIntArg(
            Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var el)) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var v))
                return v;
            return null;
        }

        internal static bool? GetBoolArg(
            Dictionary<string, JsonElement> args, string name)
        {
            if (!args.TryGetValue(name, out var el)) return null;
            return el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }

        // ─── snake_case → camelCase arg forwarding ──────────────────────
        //
        // VisionHandler uses snake_case uniformly; ViewportHandler (and a
        // handful of other forwarded handlers) use camelCase. Copy* helpers
        // preserve types while renaming keys on the way out.

        private static void CopyStringArg(
            Dictionary<string, JsonElement> src, string srcKey,
            JsonObject dst, string dstKey)
        {
            if (src.TryGetValue(srcKey, out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                dst[dstKey] = el.GetString();
            }
        }

        private static void CopyIntArg(
            Dictionary<string, JsonElement> src, string srcKey,
            JsonObject dst, string dstKey)
        {
            if (src.TryGetValue(srcKey, out var el)
                && el.ValueKind == JsonValueKind.Number
                && el.TryGetInt32(out var v))
            {
                dst[dstKey] = v;
            }
        }

        private static void CopyBoolArg(
            Dictionary<string, JsonElement> src, string srcKey,
            JsonObject dst, string dstKey)
        {
            if (src.TryGetValue(srcKey, out var el))
            {
                if (el.ValueKind == JsonValueKind.True) dst[dstKey] = true;
                else if (el.ValueKind == JsonValueKind.False) dst[dstKey] = false;
            }
        }

        private Dictionary<string, object?> ArtifactEnvelope(Artifact artifact)
        {
            string? dir = null;
            try { dir = _artifactStore.TryFindFinalizedDir(artifact.Id); } catch { }
            string? filePath = null;
            if (dir != null && artifact.Files.Count > 0)
            {
                try
                {
                    filePath = ArtifactStore.TryResolveBlobPath(dir, artifact.Files[0]);
                }
                catch
                {
                    // If path can't be resolved, the ID is still returned.
                }
            }

            return new Dictionary<string, object?>
            {
                ["artifact_id"] = artifact.Id.ToString("D"),
                ["kind"] = artifact.Kind,
                ["created_at"] = artifact.CreatedAt.ToString("o"),
                ["file_path"] = filePath,
                ["files"] = BuildFilesList(artifact, dir),
                ["parent_ids"] = artifact.ParentIds,
                ["metadata"] = artifact.Metadata,
                // Approval and any other persisted flags must be visible to
                // route consumers — without this the approve response and
                // the get/list/consume envelopes cannot carry observable
                // approval state, forcing callers to re-read the manifest.
                ["flags"] = artifact.Flags,
            };
        }

        private List<Dictionary<string, object?>> BuildFilesList(Artifact artifact, string? artifactDir = null)
        {
            string? dir = artifactDir;
            if (dir == null)
            {
                try { dir = _artifactStore.TryFindFinalizedDir(artifact.Id); } catch { }
            }
            var result = new List<Dictionary<string, object?>>();
            foreach (var f in artifact.Files)
            {
                long? sizeBytes = null;
                try
                {
                    var absPath = dir == null ? null : ArtifactStore.TryResolveBlobPath(dir, f);
                    if (absPath == null && ArtifactStore.IsOptionalVideoPoster(artifact, f))
                        continue;
                    if (absPath != null)
                        sizeBytes = new FileInfo(absPath).Length;
                }
                catch
                {
                    // Legacy/missing blobs surface null rather than failing envelope serialization.
                }
                result.Add(new Dictionary<string, object?>
                {
                    ["role"] = f.Role,
                    ["path"] = f.Path,
                    ["size_bytes"] = sizeBytes,
                });
            }
            return result;
        }

        private static ApiResponse Fail(string message)
            => new() { Success = false, Data = message };

        private static ApiResponse Ok(object data)
            => new() { Success = true, Data = data };
    }
}
