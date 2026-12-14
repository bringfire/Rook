using System;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Framing;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Vertex;

// Both Generation.JobPricing (modality-neutral; used by typed pricing
// model outputs) and Video.JobPricing (durable ledger record type) exist
// in PR-2's coexistence period. The HTTP boundary projects the ledger
// shape, so unqualified `JobPricing` here MUST resolve to the video one.
using JobPricing = Rook.Services.Vision.Video.JobPricing;

namespace Rook.Handlers
{
    /// <summary>
    /// Single validation boundary for the V2 video routes. Dispatched
    /// through the <c>vision_dispatch</c> bridge callback (ABI v14)
    /// alongside the image-side <see cref="VisionHandler"/>; the
    /// trampoline (<c>NativeGhBridgeRegistrar.HandleVisionDispatch</c>)
    /// peeks the long-form op string and routes to the appropriate
    /// dispatcher on this handler.
    ///
    /// Threading model:
    /// <list type="bullet">
    ///   <item><see cref="DispatchAsync"/> — async, threadpool. Used by
    ///         <c>submit_video_job</c> / <c>cancel_video_job</c>.
    ///         <c>SubmitAsync</c> resolves media bytes (disk reads) and
    ///         kicks off a background task; <c>CancelAsync</c> makes a
    ///         provider HTTP call. 180 s ceiling matches the
    ///         async-bridge timeout in the trampoline.</item>
    ///   <item><see cref="DispatchOffUi"/> — sync, threadpool. Used by
    ///         <c>get_video_job</c> / <c>get_video_job_result</c> /
    ///         <c>estimate_video_job</c>. Reads from the in-memory cache
    ///         + ledger; pure-CPU pricing. 30 s ceiling.</item>
    /// </list>
    ///
    /// HTTP status mapping is explicit per <see cref="VideoErrorCode"/>
    /// — <c>InvalidRequest</c> → 400, <c>UnsupportedMedia</c> → 415,
    /// <c>DependencyUnavailable</c> → 503, <c>ExecutionFailed</c> → 500,
    /// <c>Cancelled</c> / <c>Interrupted</c> → 200 (terminal-state read
    /// is a successful read). Status is determined by the code, not by
    /// <see cref="VideoJobError.Retryable"/>: a retryable
    /// <c>ExecutionFailed</c> is still 500.
    ///
    /// V2 contract: HTTP submit/estimate accept artifact_id media refs
    /// only. Path-kind refs are rejected at <see cref="ParseMediaRef"/>
    /// with <c>InvalidRequest</c> + <c>field:"kind"</c>. The domain
    /// still represents path refs, but V2's adapter boundary is the
    /// rejection point and <see cref="ArtifactOnlyVideoMediaResolver"/>
    /// is the defense-in-depth layer.
    /// </summary>
    public class VideoOpHandler
    {
        public const string OpSubmit = "submit_video_job";
        public const string OpStatus = "get_video_job";
        public const string OpCancel = "cancel_video_job";
        public const string OpResult = "get_video_job_result";
        public const string OpEstimate = "estimate_video_job";
        // Panel-only: no native HTTP route or MCP tool.
        public const string OpPreviewFraming = "preview_video_framing";

        // V3 introduced these as bridge-only read ops (VisionWebSurface
        // .OpRoutes only). PR-V4 promotes them to native HTTP + MCP
        // parity per the parity rule: every video op now has a native
        // route, an MCP tool, and a bridge op. The C# handler arm is
        // unchanged — V4 just lights up the trampoline allowlist
        // entry and the C++ route handler.
        public const string OpListJobs = "list_video_jobs";
        public const string OpListModels = "list_video_models";

        /// <summary>
        /// Default <c>limit</c> for <see cref="OpListJobs"/> when the
        /// caller omits the field. Mirrors <c>list_artifacts</c>'s
        /// default-100/hard-max-500 shape but smaller — the queue panel
        /// scope is "active + recent" not full history.
        /// </summary>
        public const int DefaultListJobsLimit = 50;

        private readonly IMediaResolver? _mediaResolver;
        private readonly VideoPreparationResources _configuredResources;
        private readonly IVideoJobManager _manager;
        private readonly IVideoProviderRegistry _registry;
        private readonly IVideoCostEstimator _estimator;
        internal VideoFramingPreparationService? Framing { get; }

        public VideoOpHandler(
            IVideoJobManager manager,
            IVideoProviderRegistry registry,
            IVideoCostEstimator estimator)
            : this(manager, registry, estimator, null) { }
        internal VideoOpHandler(IVideoJobManager manager, IVideoProviderRegistry registry, IVideoCostEstimator estimator,
            VideoFramingPreparationService? framing, IMediaResolver? configuredMediaResolver = null, VideoPreparationResources? configuredResources = null)
        {
            _mediaResolver = configuredMediaResolver;
            _configuredResources = configuredResources ?? VideoPreparationResources.Shared;
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _estimator = estimator ?? throw new ArgumentNullException(nameof(estimator));
            Framing = framing;
        }

        // ─── Async dispatcher (submit, cancel) ───────────────────────────

        public async Task<ApiResponse> DispatchAsync(
            string? body, CancellationToken cancellationToken = default)
        {
            Dictionary<string, JsonElement> args;
            try { args = ParseObjectBody(body); }
            catch (ArgumentException ex)
            {
                return FailInvalidRequest(ex.Message);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
                return FailInvalidRequest("Video request missing required 'op' discriminator.");

            try
            {
                return op switch
                {
                    OpSubmit => await SubmitAsync(args, cancellationToken).ConfigureAwait(false),
                    OpCancel => await CancelAsync(args, cancellationToken).ConfigureAwait(false),
                    OpPreviewFraming => await PreviewFramingAsync(args, cancellationToken).ConfigureAwait(false),
                    OpStatus or OpResult or OpEstimate or OpListJobs or OpListModels => FailInvalidRequest(
                        $"op '{op}' must be routed through the off-UI dispatcher, not the async dispatcher."),
                    _ => FailInvalidRequest($"Unknown video op '{op}'."),
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Video: unhandled error in async op '{op}': {ex.GetType().Name}: {ex.Message}");
                return FailExecutionFailed($"Video op '{op}' failed unexpectedly.");
            }
        }

        // ─── Off-UI sync dispatcher (status, result, estimate) ───────────

        public ApiResponse DispatchOffUi(string? body)
        {
            using var ceiling = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return DispatchOffUi(body, ceiling.Token);
        }

        internal ApiResponse DispatchOffUi(string? body, CancellationToken cancellationToken)
        {
            Dictionary<string, JsonElement> args;
            try { args = ParseObjectBody(body); }
            catch (ArgumentException ex)
            {
                return FailInvalidRequest(ex.Message);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
                return FailInvalidRequest("Video request missing required 'op' discriminator.");

            try
            {
                return op switch
                {
                    OpStatus => GetStatus(args),
                    OpResult => GetResult(args),
                    OpEstimate => Estimate(args, cancellationToken),
                    OpListJobs => ListJobs(args),
                    OpListModels => ListModels(),
                    OpSubmit or OpCancel or OpPreviewFraming => FailInvalidRequest(
                        $"op '{op}' must be routed through the async dispatcher, not the off-UI dispatcher."),
                    _ => FailInvalidRequest($"Unknown video op '{op}'."),
                };
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Video: unhandled error in off-UI op '{op}': {ex.GetType().Name}: {ex.Message}");
                return FailExecutionFailed($"Video op '{op}' failed unexpectedly.");
            }
        }

        // ─── Per-op handlers ─────────────────────────────────────────────

        private async Task<ApiResponse> SubmitAsync(
            Dictionary<string, JsonElement> args, CancellationToken ct)
        {
            args = ResolveVideoAlias(args);
            JobSubmitResult result;
            if (IsConfigured(args)) return await SubmitConfiguredAsync(args, ct).ConfigureAwait(false);
            if (ConfirmedManager is { } confirmed && VideoSubmissionCoordinator.IsAffectedModel(GetStringArg(args, "model") ?? ""))
            {
                var (intent, intentError) = ParseRequestIntent(args);
                if (intentError != null) return FailWithError(intentError);
                var (confirmation, confirmationError) = ParseConfirmation(args);
                if (confirmationError != null) return FailWithError(confirmationError);
                if (intent!.Request.SourceFraming != null && (confirmation!.EstimateFingerprint == null || confirmation.MaxEstimatedCostUsd == null))
                    return FailWithError(new GenerationError(GenerationErrorCode.InvalidRequest, "Framed video requires a fresh estimate fingerprint and numeric cost cap.", false, "estimate_fingerprint"));
                result = await confirmed.SubmitConfirmedAsync(intent!, confirmation!, ct).ConfigureAwait(false);
            }
            else
            {
                var (request, parseErr) = ParseGenerationRequest(args);
                if (parseErr != null) return FailWithError(parseErr);
                result = await _manager.SubmitAsync(request!, ct).ConfigureAwait(false);
            }

            if (result.GenerationError is not null)
                return FailWithError(result.GenerationError, result.Execution);

            return Ok(WithExecution(result.Execution, new Dictionary<string, object?>
            {
                ["job_id"] = result.JobId!.Value.ToString("D"),
                ["state"] = StateToString(result.State),
            }));
        }

        private bool IsConfigured(Dictionary<string, JsonElement> args) =>
            _registry.TryResolve(GetStringArg(args, "model") ?? "", out var model) && model.Provider is IConfiguredGenerationProvider;
        private Task<ApiResponse> SubmitConfiguredAsync(Dictionary<string, JsonElement> args, CancellationToken ct) => ConfiguredAsync(args, true, ct);
        private async Task<ApiResponse> ConfiguredAsync(Dictionary<string, JsonElement> args, bool submit, CancellationToken ct)
        {
            var catalog = (_registry as DefaultVideoProviderRegistry)?.Catalog;
            if (catalog == null) return FailWithError(BadField("model", "Configured model catalog is unavailable."));
            var raw = FalConfiguredRequestParser.ToJson(args);
            var parsed = FalConfiguredRequestParser.Parse(raw, catalog, "video");
            if (!parsed.Success) return FalConfiguredRequestParser.Failure(parsed);
            FalSubmitConfirmation? confirmation = null;
            if (submit && FalSubmitConfirmation.TryParse(raw, out confirmation) is { } error) return FailWithError(error);
            if (_mediaResolver == null || submit && _manager is not IConfiguredVideoJobManager)
                return FailWithError(new GenerationError(GenerationErrorCode.DependencyUnavailable, "Configured video service is unavailable.", false));
            var request = parsed.Request!;
            FalMediaSnapshot snapshot;
            using (var resolved = await _mediaResolver.ResolveAllAsync(request.Media.Select(m => m.Input.Source).Distinct().ToArray(), ct).ConfigureAwait(false))
            {
                if (!resolved.Success) return FailWithError(resolved.Error!);
                snapshot = FalMediaSnapshot.Capture(request, resolved.Resolved!, _configuredResources);
            }
            if (snapshot.ValidationError is { } invalid) { snapshot.Dispose(); return FailWithError(invalid); }
            if (!submit)
            {
                using (snapshot)
                {
                    var quote = new FalQuoteService().Estimate(request, snapshot);
                    return quote.Success ? Ok(quote.Quote!.ToJson()) : FailWithError(quote.Error!);
                }
            }
            // The legacy Int32 shell is a compatibility carrier only; canonical raw controls drive pricing and payloads.
            var fields = request.EffectiveRequestFields;
            var mode = request.Binding.OperationId == "text_to_video" ? VideoMode.T2V : request.Binding.OperationId == "image_to_video" ? VideoMode.I2V : VideoMode.Interp;
            var shell = new VideoGenerationRequest(request.Binding.ModelId, mode, 0,
                FalConfiguredRequestParser.String(fields["resolution"]) ?? "", FalConfiguredRequestParser.String(fields["aspect_ratio"]) ?? "",
                FalConfiguredRequestParser.String(fields["prompt"]), null, null, null, null, new FalModelOptions(parsed.Input!, request.Binding.OperationId), 1);
            var result = await ((IConfiguredVideoJobManager)_manager).SubmitConfiguredAsync(shell, request, snapshot, null, ct, confirmation).ConfigureAwait(false);
            if (result.GenerationError != null) return FailWithError(result.GenerationError, result.Execution);
            return Ok(WithExecution(result.Execution, new Dictionary<string, object?> { ["job_id"] = result.JobId!.Value.ToString("D"), ["state"] = StateToString(result.State) }));
        }

        private async Task<ApiResponse> CancelAsync(
            Dictionary<string, JsonElement> args, CancellationToken ct)
        {
            if (!TryParseJobId(args, out var jobId, out var parseErr))
                return FailWithError(parseErr!);

            var result = await _manager.CancelAsync(jobId, ct).ConfigureAwait(false);

            var response = result.Error != null ? FailWithError(result.Error, result.Execution)
                : Ok(WithExecution(result.Execution, new Dictionary<string, object?> { ["job_id"] = jobId.ToString("D"), ["state"] = StateToString(result.State) }));
            var data = (Dictionary<string, object?>)response.Data!;
            if (result.ConfiguredCancellation != null) { data["job_id"] = jobId.ToString("D"); data["state"] = StateToString(result.State); }
            FalConfiguredRequestParser.AddCancellation(data, result.ConfiguredCancellation);
            return response;
        }

        private ApiResponse GetStatus(Dictionary<string, JsonElement> args)
        {
            if (!TryParseJobId(args, out var jobId, out var parseErr))
                return FailWithError(parseErr!);

            var result = _manager.GetStatusAsync(jobId, default)
                .GetAwaiter().GetResult();

            // Outer-failure semantics: only InvalidRequest at this level
            // means the operation failed (e.g., unknown jobId). Other
            // error codes (Cancelled, Interrupted, ExecutionFailed)
            // accompany terminal-state reads and ride inside a successful
            // response — the caller wanted the state and got it.
            if (result.Error is { Code: VideoErrorCode.InvalidRequest })
                return FailWithError(result.Error, result.Execution);

            return Ok(WithExecution(result.Execution, new Dictionary<string, object?>
            {
                ["job_id"] = jobId.ToString("D"),
                ["state"] = StateToString(result.State),
                ["progress"] = result.Progress is null ? null : ProgressToObj(result.Progress),
                ["result_artifact_id"] = result.ResultArtifactId?.ToString("D"),
                ["error"] = result.Error is null ? null : ErrorToObj(result.Error),
            }));
        }

        private ApiResponse GetResult(Dictionary<string, JsonElement> args)
        {
            if (!TryParseJobId(args, out var jobId, out var parseErr))
                return FailWithError(parseErr!);

            var result = _manager.FetchResultAsync(jobId, default)
                .GetAwaiter().GetResult();

            if (result.Error is not null)
                return FailWithError(result.Error, result.Execution);

            var files = new List<Dictionary<string, object?>>(result.Files!.Count);
            foreach (var f in result.Files!)
            {
                files.Add(new Dictionary<string, object?>
                {
                    ["role"] = f.Role,
                    ["path"] = f.Path,
                });
            }

            return Ok(WithExecution(result.Execution, new Dictionary<string, object?>
            {
                ["job_id"] = jobId.ToString("D"),
                ["state"] = StateToString(result.State),
                ["result_artifact_id"] = result.ResultArtifactId!.Value.ToString("D"),
                ["files"] = files,
            }));
        }

        private async Task<ApiResponse> PreviewFramingAsync(Dictionary<string, JsonElement> args, CancellationToken ct)
        {
            if (Framing == null) return FailWithError(VideoSourcePreparationErrors.Busy("source_framing"));
            string model = GetStringArg(args, "model") ?? "";
            if (!_registry.TryResolve(model, out _) || !VideoSubmissionCoordinator.IsAffectedModel(model)) return FailWithError(BadField("model", "Framing supports Veo 3.1 image-to-video and interpolation."));
            if (!TryParseMode(GetStringArg(args, "mode") ?? "", out var mode) || mode is not (VideoMode.I2V or VideoMode.Interp)) return FailWithError(BadField("mode", "Framing preview requires i2v or interp."));
            var sources = new List<VideoFramingSourceSlot>();
            foreach (var role in mode == VideoMode.Interp ? new[] { "start_frame", "end_frame" } : new[] { "start_frame" })
            {
                var (element, error) = GetOptionalObject(args, role);
                if (error != null) return FailWithError(error);
                if (element == null) return FailWithError(BadField(role, "Choose the source image to preview framing."));
                var (reference, invalid) = ParseMediaRef(element.Value, role);
                if (invalid != null) return FailWithError(invalid);
                sources.Add(new(role, reference!));
            }
            if (mode == VideoMode.I2V && args.ContainsKey("end_frame") || args.ContainsKey("reference_frames")) return FailWithError(BadField("sources", "Supply only the start/end frames required by this preview mode."));
            var result = await Framing.PreviewAsync(new(model, mode, sources, GetStringArg(args, "resolution") ?? "", GetStringArg(args, "aspect_ratio") ?? ""), ct).ConfigureAwait(false);
            if (result.Error != null) return FailWithError(result.Error);
            object Variant(VideoFramingPreviewVariant value) => new Dictionary<string, object?> {
                ["success"] = value.Success, ["error"] = value.Error == null ? null : ErrorToObj(value.Error),
                ["slots"] = value.Slots.Select(slot => new Dictionary<string, object?> {
                    ["role"] = slot.Role, ["preview_id"] = slot.PreviewId.ToString("D"), ["preview_role"] = "image",
                    ["preview_url"] = $"/blob/{slot.PreviewId:D}/image", ["sha256"] = slot.Sha256,
                    ["width"] = slot.Width, ["height"] = slot.Height, ["original_width"] = slot.OriginalWidth,
                    ["original_height"] = slot.OriginalHeight, ["upscaled"] = slot.Upscaled }).ToArray()
            };
            return Ok(new Dictionary<string, object?> { ["fit"] = Variant(result.Fit!), ["fill"] = Variant(result.Fill!) });
        }

        private static Dictionary<string, JsonElement> ResolveVideoAlias(Dictionary<string, JsonElement> args)
        {
            var id = GetStringArg(args, "model");
            if (id is not ("omni" or "gemini-omni-1.1-flash")) return args;
            var preferFal = id == "omni" && Services.Vision.VisionSecretStore.ReadProviderPreference(new RookSettingsStore()) == "fal";
            return new Dictionary<string, JsonElement>(args) {
                ["model"] = JsonSerializer.SerializeToElement(preferFal ? FalOmniProviderRegistration.ModelId : OmniCapabilities.ModelId)
            };
        }

        private ApiResponse Estimate(Dictionary<string, JsonElement> args, CancellationToken ct)
        {
            args = ResolveVideoAlias(args);
            if (IsConfigured(args)) return ConfiguredAsync(args, false, ct).GetAwaiter().GetResult();
            if (ConfirmedManager is { } confirmed && VideoSubmissionCoordinator.IsAffectedModel(GetStringArg(args, "model") ?? ""))
            {
                var (intent, parseError) = ParseRequestIntent(args);
                if (parseError != null) return FailWithError(parseError);
                var quoting = confirmed.QuoteAsync(intent!, ct);
                quoting.Wait(ct);
                var quoted = quoting.GetAwaiter().GetResult();
                if (quoted.Error != null) return FailWithError(quoted.Error);
                var quote = quoted.Quote!;
                var quotedEstimate = quote.PrimaryEstimate;
                // Explain local compatibility checks on the response copy only.
                // The canonical quote and its confirmation fingerprint stay unchanged.
                var snapshot = quote.CanonicalSnapshot;
                var routes = snapshot["candidates"]!.AsArray();
                for (int i = 0; i < routes.Count; i++)
                    if (quote.Candidates[i].EligibilityError is { } error)
                        routes[i]!["incompatible_reason"] = error.Message;
                var response = new Dictionary<string, object?> {
                    ["dollars_usd"] = quotedEstimate.DollarsUsd, ["model"] = quotedEstimate.Model,
                    ["resolution"] = quotedEstimate.Resolution, ["duration_seconds"] = quotedEstimate.DurationSeconds,
                    ["number_of_videos"] = quotedEstimate.NumberOfVideos, ["pricing"] = PricingToObj(quotedEstimate.Pricing),
                    ["estimate_fingerprint"] = quote.EstimateFingerprint,
                    ["maximum_estimated_cost_usd"] = quote.MaximumEstimatedCostUsd,
                    ["candidate_routes"] = routes,
                    ["primary_provider"] = quote.Candidates.First(c => c.Model.ModelId == quotedEstimate.Model).Model.ProviderName,
                    ["source_preparation"] = quote.SourcePreparation,
                };
                if (snapshot["clip_upload_note"] is JsonValue note) response["clip_upload_note"] = note.GetValue<string>();
                return Ok(response);
            }
            var (request, parseErr) = ParseGenerationRequest(args);
            if (parseErr is not null) return FailWithError(parseErr);

            if (!_registry.TryResolve(request!.Model, out var model))
            {
                return FailWithError(new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: $"Unknown model: '{request.Model}'.",
                    Retryable: false,
                    Field: nameof(VideoGenerationRequest.Model)));
            }

            var result = _estimator.Estimate(model, request);
            if (!result.Success)
                return FailWithError(result.Error!);

            long frameLimit = request.Model switch
            {
                FalVideoCapabilities.SeedanceI2v => FalVideoProvider.SeedanceMaxSourceFrameBytes,
                FalVideoCapabilities.KlingV3StandardI2v => FalVideoProvider.KlingMaxSourceFrameBytes,
                VertexVeoProvider.ModelKey => VertexVeoProvider.MaxSourceFrameBytes,
                _ => 0
            };
            if (frameLimit > 0 && VideoPreparedMediaSnapshot.References(request).Any())
            {
                if (_mediaResolver is not ArtifactOnlyVideoMediaResolver artifacts)
                    return FailWithError(new GenerationError(GenerationErrorCode.DependencyUnavailable,
                        "Video source validation is unavailable.", false, "media"));
                if (artifacts.CheckEstimateFrames(request, frameLimit, ct) is { } error) return FailWithError(error);
            }

            var estimate = result.Estimate!;
            var breakdown = new List<Dictionary<string, object?>>(estimate.Breakdown.Count);
            foreach (var row in estimate.Breakdown)
            {
                breakdown.Add(new Dictionary<string, object?>
                {
                    ["label"] = row.Label,
                    ["dollars_usd"] = row.DollarsUsd,
                });
            }

            var data = new Dictionary<string, object?>
            {
                ["dollars_usd"] = estimate.DollarsUsd,
                ["model"] = estimate.Model,
                ["resolution"] = estimate.Resolution,
                ["duration_seconds"] = estimate.DurationSeconds,
                ["number_of_videos"] = estimate.NumberOfVideos,
                ["breakdown"] = breakdown,
                ["pricing"] = PricingToObj(estimate.Pricing),
            };
            if (estimate.DollarsUsd is null)
            {
                data["pricing_status"] = "unavailable";
                data["pricing_note"] = request.Model == VertexVeoProvider.ModelKey
                    ? "Billed to your Google Cloud project. Price unavailable."
                    : "Price unavailable.";
            }
            else if (request.Model == FalVideoCapabilities.SeedanceI2v)
            {
                data["pricing_status"] = "estimated";
                data["pricing_note"] = "Based on expected output dimensions. Final token charges may vary.";
            }
            return Ok(data);
        }

        // ─── List ops (PR-V3) ────────────────────────────────────────────

        private ApiResponse ListJobs(Dictionary<string, JsonElement> args)
        {
            // Strict-parse the optional limit. Absent → default; integer
            // ≥1 → used (clamped by the manager); anything else (string,
            // negative, fractional, wrong type) → InvalidRequest with
            // field:"limit". This is intentionally stricter than
            // TryGetInt's "default to 0 on bad input" behavior — the
            // contract for limit is positive integer or absent.
            var (limitParsed, limitErr) = TryGetOptionalPositiveInt(args, "limit");
            if (limitErr is not null) return FailWithError(limitErr);
            var limit = limitParsed ?? DefaultListJobsLimit;

            var result = _manager.ListJobsAsync(limit, default).GetAwaiter().GetResult();

            var jobs = new List<Dictionary<string, object?>>(result.Jobs.Count);
            foreach (var entry in result.Jobs)
                jobs.Add(JobListEntryToObj(entry));

            var warnings = new List<Dictionary<string, object?>>(result.Warnings.Count);
            foreach (var w in result.Warnings)
                warnings.Add(WarningToObj(w));

            return Ok(new Dictionary<string, object?>
            {
                ["jobs"] = jobs,
                ["warnings"] = warnings,
                ["applied_limit"] = result.AppliedLimit,
            });
        }

        private ApiResponse ListModels()
        {
            var descriptors = _registry.EnumerateAllModels();
            var models = new List<Dictionary<string, object?>>(descriptors.Count);
            foreach (var d in descriptors)
                {
                var row = ModelDescriptorToObj(d);
                if (d.Operations != null) row["operations"] = d.Operations.Select(o => o.ToJson()).ToArray();
                if (ConfirmedManager is { } confirmed) foreach (var kv in confirmed.ModelAvailability(d.ModelId)) row[kv.Key] = kv.Value;
                if (row.TryGetValue("availability_reason", out var reason) && reason?.ToString() == "retired")
                    continue; // Still resolve saved identities and job history.
                if (VideoSubmissionCoordinator.IsOmniModel(d.ModelId))
                {
                    row["model_alias"] = "omni";
                    row["source_video_modes"] = new[] { "edit", "extend" };
                    row["pricing_note"] = "Output seconds only. Additional token charges may apply.";
                }
                models.Add(row);
            }

            return Ok(new Dictionary<string, object?>
            {
                ["models"] = models,
                ["catalog_diagnostics"] = FalConfiguredRequestParser.ProjectDiagnostics((_registry as DefaultVideoProviderRegistry)?.CatalogDiagnostics),
            });
        }

        private static Dictionary<string, object?> JobListEntryToObj(JobListEntry entry) =>
            WithExecution(entry.Execution,
            new()
            {
                ["job_id"] = entry.JobId.ToString("D"),
                ["state"] = StateToString(entry.State),
                // ISO 8601 with offset — preserves the persisted invariant.
                // DateTimeOffset.ToString("o") is the round-trip format;
                // callers parse with new Date(...) on the JS side.
                ["updated_at"] = entry.UpdatedAt.ToString("o", CultureInfo.InvariantCulture),
                ["request_summary"] = new Dictionary<string, object?>
                {
                    ["model"] = entry.Summary.Model,
                    ["mode"] = ModeToString(entry.Summary.Mode),
                    ["duration_seconds"] = entry.Summary.DurationSeconds,
                    ["resolution"] = entry.Summary.Resolution,
                    ["aspect_ratio"] = entry.Summary.AspectRatio,
                },
                ["result_artifact_id"] = entry.ResultArtifactId?.ToString("D"),
                ["error"] = entry.Error is null ? null : ErrorToObj(entry.Error),
            });

        private static Dictionary<string, object?> WarningToObj(LedgerWarning w) =>
            // PR-V3 wire shape per signed-off scope: {line, reason, field}.
            // Drop the synthesized Message — `reason` already encodes the
            // same information as a snake_case enum, and the smaller
            // surface keeps the wire contract tight. Domain-side
            // LedgerWarning still carries Message for in-process logging.
            new()
            {
                ["line"] = w.LineNumber,
                ["reason"] = LedgerReasonToString(w.Reason),
                ["field"] = w.FieldPath,
            };

        private static Dictionary<string, object?> ModelDescriptorToObj(VideoModelDescriptor d) =>
            new()
            {
                ["model_id"] = d.ModelId,
                ["provider_name"] = d.ProviderName,
                ["pricing_kind"] = PricingKindToString(d.PricingKind),
                ["pricing_source"] = d.PricingSource,
                ["capability"] = CapabilityToObj(d.Capability),
            };

        private static Dictionary<string, object?> CapabilityToObj(VideoCapability c)
        {
            var modes = new List<string>(c.Modes.Count);
            foreach (var m in c.Modes) modes.Add(ModeToString(m));

            return new Dictionary<string, object?>
            {
                ["id"] = c.Id,
                ["name"] = c.Name,
                ["status"] = c.Status,
                ["resolutions"] = c.Resolutions,
                ["durations"] = c.Durations,
                ["aspect_ratios"] = c.AspectRatios,
                ["modes"] = modes,
                ["supports_reference_images"] = c.SupportsReferenceImages,
                ["max_reference_images"] = c.MaxReferenceImages,
                ["must_8s_with"] = c.Must8sWith,
            };
        }

        private static string ModeToString(VideoMode mode) => mode switch
        {
            VideoMode.T2V => "t2v",
            VideoMode.I2V => "i2v",
            VideoMode.Interp => "interp",
            _ => mode.ToString().ToLowerInvariant(),
        };

        private static string PricingKindToString(PricingKind kind) => kind switch
        {
            PricingKind.PerSecond => "per_second",
            PricingKind.PerGeneration => "per_generation",
            PricingKind.External => "external",
            _ => kind.ToString().ToLowerInvariant(),
        };

        private static string LedgerReasonToString(LedgerReadErrorReason reason) => reason switch
        {
            LedgerReadErrorReason.MalformedJson => "malformed_json",
            LedgerReadErrorReason.UnsupportedSchemaVersion => "unsupported_schema_version",
            LedgerReadErrorReason.UnknownPricingKind => "unknown_pricing_kind",
            LedgerReadErrorReason.MissingRequiredField => "missing_required_field",
            _ => reason.ToString().ToLowerInvariant(),
        };

        private IVideoConfirmedJobManager? ConfirmedManager => _manager is IVideoConfirmedJobManager { ConfirmedRoutingAvailable: true } manager ? manager : null;
        internal (VideoRequestIntent? Intent, GenerationError? Error) ParseRequestIntent(Dictionary<string, JsonElement> args)
        {
            var (request, error) = ParseGenerationRequest(args, normalizeAffected: true);
            if (error != null) return (null, VideoProviderOutcomeAdapters.ToGenerationError(error));
            var supplied = JsonNode.Parse(args["options"].GetRawText())!.AsObject();
            return (VideoRequestIntent.Normalize(request!, supplied), null);
        }
        internal static (VideoSubmitConfirmation? Confirmation, GenerationError? Error) ParseConfirmation(Dictionary<string, JsonElement> args)
        {
            string? fingerprint = null; decimal? cap = null;
            if (args.TryGetValue("estimate_fingerprint", out var fp))
            {
                if (fp.ValueKind != JsonValueKind.String || (fingerprint = fp.GetString()) is null || fingerprint.Length != 67 || !fingerprint.StartsWith("v1:", StringComparison.Ordinal) || fingerprint.Skip(3).Any(c => !Uri.IsHexDigit(c)))
                    return (null, new GenerationError(GenerationErrorCode.InvalidRequest, "Expected a versioned estimate fingerprint.", false, "estimate_fingerprint"));
            }
            if (args.TryGetValue("max_estimated_cost_usd", out var bound))
            {
                if (bound.ValueKind != JsonValueKind.Number || !bound.TryGetDecimal(out var value) || value < 0)
                    return (null, new GenerationError(GenerationErrorCode.InvalidRequest, "Expected a nonnegative numeric cost cap.", false, "max_estimated_cost_usd"));
                cap = value;
            }
            if (fingerprint != null && cap == null) return (null, new GenerationError(GenerationErrorCode.InvalidRequest, "A fingerprint requires a numeric cost cap.", false, "estimate_fingerprint"));
            return (new VideoSubmitConfirmation(fingerprint, cap), null);
        }
        internal static void ProjectExecution(VideoExecutionProjection? execution, Dictionary<string, object?> response)
        { if (execution != null) foreach (var kv in execution.Fields) response[kv.Key] = kv.Value; }
        private static Dictionary<string, object?> WithExecution(VideoExecutionProjection? execution, Dictionary<string, object?> response)
        {
            ProjectExecution(execution, response);
            if (execution?.Fields["source_preparation_error"] is JsonObject preparedError)
            {
                var target = response.TryGetValue("error", out var nested) && nested is Dictionary<string, object?> error
                    ? error : response.ContainsKey("code") ? response : null;
                if (target != null) foreach (string key in new[] { "detail_code", "preparation_detail", "framing_mode", "action" })
                    if (preparedError[key] is JsonValue value && value.TryGetValue<string>(out var text)) target[key] = text;
            }
            return response;
        }

        // ─── Request parsing ─────────────────────────────────────────────

        private static bool TryParseJobId(
            Dictionary<string, JsonElement> args,
            out Guid jobId,
            out VideoJobError? error)
        {
            jobId = Guid.Empty;
            var raw = GetStringArg(args, "job_id");
            if (string.IsNullOrEmpty(raw))
            {
                error = new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: "Missing required 'job_id' field.",
                    Retryable: false,
                    Field: "job_id");
                return false;
            }

            if (!Guid.TryParseExact(raw, "D", out var parsed) || parsed == Guid.Empty)
            {
                error = new VideoJobError(
                    Code: VideoErrorCode.InvalidRequest,
                    Message: $"'job_id' must be a non-empty GUID in 'D' format, got '{raw}'.",
                    Retryable: false,
                    Field: "job_id");
                return false;
            }

            jobId = parsed;
            error = null;
            return true;
        }

        private (VideoGenerationRequest? Request, VideoJobError? Error)
            ParseGenerationRequest(Dictionary<string, JsonElement> args, bool normalizeAffected = false)
        {
            var model = GetStringArg(args, "model");
            if (string.IsNullOrEmpty(model))
                return (null, BadField("model", "Missing required 'model' field."));

            if (!_registry.TryResolve(model!, out var resolvedModel))
            {
                return (null, BadField(
                    "model",
                    $"Unknown model: '{model}'."));
            }

            if (resolvedModel.ProviderName == "veo" && !VideoSubmissionCoordinator.IsGoogleModel(model!)
                && ConfirmedManager != null && VideoSubmissionCoordinator.RetiredVeo(model!, DateTimeOffset.UtcNow))
                return (null, BadField("model", "Google retired this Veo endpoint. Choose Gemini Omni 1.2 Flash for a new generation."));

            var modeStr = GetStringArg(args, "mode") ?? string.Empty;
            if (!TryParseMode(modeStr, out var mode))
                return (null, BadField("mode", $"'mode' must be one of t2v|i2v|interp|edit|extend, got '{modeStr}'."));

            bool videoInput = mode is VideoMode.Edit or VideoMode.Extend;
            if (videoInput && (!VideoSubmissionCoordinator.IsOmniModel(model!) || args.ContainsKey("start_frame")
                || args.ContainsKey("end_frame") || args.ContainsKey("reference_frames") || !args.ContainsKey("source_video")))
                return (null, BadField("source_video", "Omni edit and extend need one source_video artifact and no image frames."));
            if (!videoInput && args.ContainsKey("source_video"))
                return (null, BadField("source_video", "Only Omni edit and extend accept a video source."));

            if (videoInput && args.ContainsKey("aspect_ratio"))
                return (null, BadField("aspect_ratio", "Omit aspect_ratio. The source video determines the output aspect ratio."));
            if (mode == VideoMode.Edit && args.ContainsKey("duration_seconds"))
                return (null, BadField("duration_seconds", "Omit duration_seconds. Edits preserve the source duration."));
            if (!TryGetInt(args, "duration_seconds", out var duration) && mode != VideoMode.Edit)
                return (null, BadField("duration_seconds", "Missing or invalid 'duration_seconds' (must be int)."));

            var resolution = GetStringArg(args, "resolution");
            if (string.IsNullOrEmpty(resolution))
                return (null, BadField("resolution", "Missing required 'resolution' field."));

            // Edits inherit the clip length. Quote the maximum supported input duration.
            if (mode == VideoMode.Edit) duration = 15;
            var aspect = videoInput ? "16:9" : GetStringArg(args, "aspect_ratio");
            if (string.IsNullOrEmpty(aspect))
                return (null, BadField("aspect_ratio", "Missing required 'aspect_ratio' field."));

            var prompt = GetStringArg(args, "prompt"); // optional
            SourceFramingMode? sourceFraming = null;
            if (args.TryGetValue("source_framing", out var framing))
            {
                if (framing.ValueKind != JsonValueKind.String || framing.GetString() is not ("fit" or "fill"))
                    return (null, BadField("source_framing", "'source_framing' must be fit or fill when supplied."));
                sourceFraming = framing.GetString() == "fit" ? SourceFramingMode.Fit : SourceFramingMode.Fill;
            }

            MediaRef? startFrame = null, endFrame = null;
            var startField = videoInput ? "source_video" : "start_frame";
            var (startEl, startErr) = GetOptionalObject(args, startField);
            if (startErr is not null) return (null, startErr);
            if (startEl is JsonElement startE)
            {
                var (mr, mrErr) = ParseMediaRef(startE, startField);
                if (mrErr is not null) return (null, mrErr);
                startFrame = mr;
            }

            var (endEl, endErr) = GetOptionalObject(args, "end_frame");
            if (endErr is not null) return (null, endErr);
            if (endEl is JsonElement endE)
            {
                var (mr, mrErr) = ParseMediaRef(endE, "end_frame");
                if (mrErr is not null) return (null, mrErr);
                endFrame = mr;
            }

            List<MediaRef>? referenceFrames = null;
            var (refsEl, refsErr) = GetOptionalArray(args, "reference_frames");
            if (refsErr is not null) return (null, refsErr);
            if (refsEl is JsonElement refsE)
            {
                referenceFrames = new List<MediaRef>(refsE.GetArrayLength());
                int idx = 0;
                foreach (var item in refsE.EnumerateArray())
                {
                    var (mr, mrErr) = ParseMediaRef(item, $"reference_frames[{idx}]");
                    if (mrErr is not null) return (null, mrErr);
                    referenceFrames.Add(mr!);
                    idx++;
                }
            }

            int? seed = null;
            if (TryGetInt(args, "seed", out var seedVal)) seed = seedVal;

            // Options is required and provider-specific. Resolve the
            // model before decoding so the registry-owned codec is the
            // single authority for the provider's JSON shape.
            var (optionsEl, optionsObjErr) = GetOptionalObject(args, "options");
            if (optionsObjErr is not null) return (null, optionsObjErr);
            if (optionsEl is null)
                return (null, BadField("options",
                    "Missing required 'options' field (typed provider options)."));

            var optionsJson = JsonNode.Parse(optionsEl.Value.GetRawText()) as JsonObject;
            if (optionsJson is null)
                return (null, BadField("options", "'options' must be a JSON object."));

            if (normalizeAffected && resolvedModel.ProviderName == "veo" && VideoSubmissionCoordinator.IsGoogleModel(model!) && !optionsJson.ContainsKey("person_generation"))
                optionsJson["person_generation"] = mode == VideoMode.T2V && (referenceFrames?.Count ?? 0) == 0 && startFrame == null && endFrame == null ? "allow_all" : "allow_adult";
            var decodedOptions = resolvedModel.OptionsCodec.Deserialize(optionsJson);
            if (!decodedOptions.Success)
                return (null, VideoProviderOutcomeAdapters.ToVideoJobError(decodedOptions.Error!));

            int numberOfVideos = 1;
            if (TryGetInt(args, "number_of_videos", out var nVids))
                numberOfVideos = nVids;

            var request = new VideoGenerationRequest(
                Model: model!,
                Mode: mode,
                DurationSeconds: duration,
                Resolution: resolution!,
                AspectRatio: aspect!,
                Prompt: prompt,
                StartFrame: startFrame,
                EndFrame: endFrame,
                ReferenceFrames: referenceFrames,
                Seed: seed,
                Options: decodedOptions.Options!,
                NumberOfVideos: numberOfVideos,
                SourceFraming: sourceFraming);

            if (VideoFramingPreparationService.ValidateUse(request) is { } framingError)
                return (null, VideoProviderOutcomeAdapters.ToVideoJobError(framingError));

            return (request, null);
        }

        /// <summary>
        /// V2 boundary: media refs accepted on the HTTP wire are
        /// artifact_id ONLY. Wire shape per v3.1 D2.1 + scope v3 §4:
        /// <c>{ "kind": "artifact_id", "artifact_id": "&lt;uuid&gt;",
        /// "role": "&lt;role&gt;" }</c>. Path-kind refs are rejected
        /// here with <c>field: "kind"</c> (matches the scope contract
        /// exactly so caller-facing diagnostics are stable). This is
        /// the load-bearing rule — the unauthenticated native HTTP
        /// surface MUST NOT accept arbitrary local paths that could
        /// exfiltrate user images via the Veo provider.
        ///
        /// Field-error naming: the V2 path-kind rejection uses bare
        /// <c>"kind"</c> per the v3 contract; other diagnostic errors
        /// (missing kind, bad GUID, bad role) use the dotted form
        /// <c>"&lt;path&gt;.&lt;subfield&gt;"</c> so callers can
        /// disambiguate which media ref had the problem.
        /// </summary>
        private static (MediaRef? Ref, VideoJobError? Error) ParseMediaRef(
            JsonElement el, string fieldPath)
        {
            if (el.ValueKind != JsonValueKind.Object)
                return (null, BadField(fieldPath,
                    $"'{fieldPath}' must be a JSON object."));

            string? kind = null;
            if (el.TryGetProperty("kind", out var kindEl)
                && kindEl.ValueKind == JsonValueKind.String)
            {
                kind = kindEl.GetString();
            }

            if (string.IsNullOrEmpty(kind))
                return (null, BadField($"{fieldPath}.kind",
                    $"'{fieldPath}.kind' is required and must be a string."));

            // V2 rejection point — bare "kind" field name per scope v3 §4.
            if (string.Equals(kind, "path", StringComparison.Ordinal))
                return (null, BadField("kind",
                    "Path media refs are not supported by the V2 HTTP API. " +
                    "Submit artifact_id refs instead."));

            if (!string.Equals(kind, "artifact_id", StringComparison.Ordinal))
                return (null, BadField($"{fieldPath}.kind",
                    $"'{fieldPath}.kind' must be 'artifact_id', got '{kind}'."));

            // The contract field is "artifact_id" (matches the kind
            // discriminator). Prior versions of this handler read "value"
            // — that was wrong; Codex flagged the schema mismatch.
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
                return (null, BadField($"{fieldPath}.artifact_id",
                    $"'{fieldPath}.artifact_id' must be a non-empty GUID in 'D' format."));
            }

            string? role = null;
            if (el.TryGetProperty("role", out var roleEl)
                && roleEl.ValueKind == JsonValueKind.String)
            {
                role = roleEl.GetString();
            }

            try
            {
                if (fieldPath == "source_video")
                {
                    if (role != null && role != "video") return (null, BadField("source_video.role", "Expected role 'video'."));
                    return (MediaRef.ForArtifact(artifactId, "video"), null);
                }
                var resolvedRole = role ?? VideoMediaRoles.Image;
                if (!IsVideoFrameRole(resolvedRole))
                {
                    return (null, BadField(
                        $"{fieldPath}.role",
                        $"'{fieldPath}.role' must be one of: image, start_frame, end_frame."));
                }

                return (MediaRef.ForArtifact(
                    artifactId,
                    resolvedRole), null);
            }
            catch (ArgumentException ex)
            {
                return (null, BadField($"{fieldPath}.role", ex.Message));
            }
        }

        private static bool IsVideoFrameRole(string role)
            => role == VideoMediaRoles.Image
                || role == VideoMediaRoles.StartFrame
                || role == VideoMediaRoles.EndFrame;

        private static bool TryParseMode(string s, out VideoMode mode)
        {
            switch (s.ToLowerInvariant())
            {
                case "t2v": mode = VideoMode.T2V; return true;
                case "i2v": mode = VideoMode.I2V; return true;
                case "interp": mode = VideoMode.Interp; return true;
                case "edit": mode = VideoMode.Edit; return true;
                case "extend": mode = VideoMode.Extend; return true;
                default: mode = default; return false;
            }
        }

        // ─── Response shaping ────────────────────────────────────────────

        private static string StateToString(VideoJobState state) => state switch
        {
            VideoJobState.Queued => "queued",
            VideoJobState.Submitting => "submitting",
            VideoJobState.Polling => "polling",
            VideoJobState.Downloading => "downloading",
            VideoJobState.Saving => "saving",
            VideoJobState.Complete => "complete",
            VideoJobState.Error => "error",
            VideoJobState.Cancelled => "cancelled",
            VideoJobState.Interrupted => "interrupted",
            _ => state.ToString().ToLowerInvariant(),
        };

        private static string ErrorCodeToString(VideoErrorCode code) =>
            ErrorCodeToString(VideoProviderOutcomeAdapters.ToGenerationError(
                new VideoJobError(code, string.Empty, Retryable: false)).Code);

        private static string ErrorCodeToString(GenerationErrorCode code) => code switch
        {
            GenerationErrorCode.InvalidRequest => "invalid_request",
            GenerationErrorCode.UnsupportedMedia => "unsupported_media",
            GenerationErrorCode.DependencyUnavailable => "dependency_unavailable",
            GenerationErrorCode.ExecutionFailed => "execution_failed",
            GenerationErrorCode.Cancelled => "cancelled",
            GenerationErrorCode.Interrupted => "interrupted",
            GenerationErrorCode.QuotaExceeded => "quota_exceeded",
            GenerationErrorCode.ContentPolicy => "content_policy",
            _ => code.ToString().ToLowerInvariant(),
        };

        private static Dictionary<string, object?> ErrorToObj(VideoJobError err) =>
            ErrorToObj(VideoProviderOutcomeAdapters.ToGenerationError(err));

        private static Dictionary<string, object?> ErrorToObj(GenerationError err)
        {
            var result = new Dictionary<string, object?>
            {
                ["code"] = ErrorCodeToString(err.Code),
                ["message"] = err.Message,
                ["retryable"] = err.Retryable,
                ["field"] = err.Field,
            };
            FalConfiguredRequestParser.AddErrorDetail(result, err);
            if (err.ProviderErrorCode == "vertex_submission_unknown" || err.ProviderErrorCode == "submission_unknown") result["submission_outcome_unknown"] = true;
            if (VideoSourcePreparationErrors.IsLocalCode(err.ProviderErrorCode) || err.ProviderErrorCode is "estimate_stale" or "cost_cap_exceeded" or "submission_unknown" or "persistence_failed" or "secret_access_failed" or "provider_timeout") result["detail_code"] = err.ProviderErrorCode;
            if (VideoSourcePreparationErrors.Extract(err) is { } prepared) foreach (var detail in prepared.Details()) result[detail.Key] = detail.Value.GetValue<string>();
            return result;
        }

        private static Dictionary<string, object?> ProgressToObj(VideoJobProgress p) =>
            new()
            {
                ["pct"] = p.Pct,
                ["stage"] = p.Stage,
                ["message"] = p.Message,
            };

        private static Dictionary<string, object?> PricingToObj(JobPricing p) =>
            new()
            {
                ["kind"] = p.Kind switch
                {
                    PricingKind.PerSecond => "per_second",
                    PricingKind.PerGeneration => "per_generation",
                    PricingKind.External => "external",
                    _ => p.Kind.ToString().ToLowerInvariant(),
                },
                ["currency"] = p.Currency,
                ["quantity"] = p.Quantity,
                ["unit_price_usd"] = p.UnitPriceUsd,
                ["total_usd"] = p.TotalUsd,
                ["pricing_source"] = p.PricingSource,
            };

        // ─── Status mapping (GenerationErrorCode → HTTP) ─────────────────

        /// <summary>
        /// Maps the typed error code to an HTTP status. By code only —
        /// retryable is orthogonal metadata, not part of the status
        /// decision (a retryable ExecutionFailed is still 500).
        /// </summary>
        internal static int MapStatusFromCode(VideoErrorCode code) =>
            MapStatusFromCode(VideoProviderOutcomeAdapters.ToGenerationError(
                new VideoJobError(code, string.Empty, Retryable: false)).Code);

        internal static int MapStatusFromCode(GenerationErrorCode code) => code switch
        {
            GenerationErrorCode.InvalidRequest => 400,
            GenerationErrorCode.UnsupportedMedia => 415,
            GenerationErrorCode.DependencyUnavailable => 503,
            GenerationErrorCode.ExecutionFailed => 500,
            GenerationErrorCode.Cancelled => 200,
            GenerationErrorCode.Interrupted => 200,
            GenerationErrorCode.QuotaExceeded => 429,
            GenerationErrorCode.ContentPolicy => 422,
            _ => 500,
        };

        // ─── Result envelope helpers ─────────────────────────────────────

        private static ApiResponse Ok(object? data) =>
            new() { Success = true, Data = data, HttpStatus = 200 };

        private static ApiResponse FailWithError(VideoJobError err, VideoExecutionProjection? execution = null) =>
            FailWithError(VideoProviderOutcomeAdapters.ToGenerationError(err), execution);

        private static ApiResponse FailWithError(GenerationError err, VideoExecutionProjection? execution = null) =>
            new()
            {
                Success = false,
                Data = WithExecution(execution, ErrorToObj(err)),
                HttpStatus = MapStatusFromCode(err.Code),
            };

        private static ApiResponse FailInvalidRequest(string message) =>
            FailWithError(new VideoJobError(
                Code: VideoErrorCode.InvalidRequest,
                Message: message,
                Retryable: false));

        private static ApiResponse FailExecutionFailed(string message) =>
            FailWithError(new VideoJobError(
                Code: VideoErrorCode.ExecutionFailed,
                Message: message,
                Retryable: false));

        private static VideoJobError BadField(string field, string message) =>
            new(Code: VideoErrorCode.InvalidRequest,
                Message: message,
                Retryable: false,
                Field: field);

        // ─── JSON arg helpers ────────────────────────────────────────────

        private static Dictionary<string, JsonElement> ParseObjectBody(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return new Dictionary<string, JsonElement>();

            try
            {
                using var doc = JsonDocument.Parse(body!);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException(
                        "Video request body must be a JSON object.");

                var dict = new Dictionary<string, JsonElement>();
                foreach (var prop in doc.RootElement.EnumerateObject())
                    dict[prop.Name] = prop.Value.Clone();
                return dict;
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Invalid JSON body: {ex.Message}");
            }
        }

        private static string? GetStringArg(
            Dictionary<string, JsonElement> args, string key)
        {
            if (!args.TryGetValue(key, out var el)) return null;
            return el.ValueKind == JsonValueKind.String ? el.GetString() : null;
        }

        private static bool TryGetInt(
            Dictionary<string, JsonElement> args, string key, out int value)
        {
            value = 0;
            if (!args.TryGetValue(key, out var el)) return false;
            if (el.ValueKind != JsonValueKind.Number) return false;
            return el.TryGetInt32(out value);
        }

        /// <summary>
        /// Strict optional-positive-int reader. Distinguishes:
        /// <list type="bullet">
        ///   <item>absent (key not in the JSON object) → <c>(null, null)</c>;</item>
        ///   <item>integer ≥ 1 → <c>(value, null)</c>;</item>
        ///   <item>any other shape — explicit JSON <c>null</c>, string
        ///         <c>"50"</c>, <c>0</c>, <c>-1</c>, fractional, boolean —
        ///         <c>(null, InvalidRequest)</c> with <c>field = key</c>.</item>
        /// </list>
        /// PR-V3 Codex review: only <i>absent</i> falls through to the
        /// caller's default; <i>explicit null</i> is a present-but-empty
        /// value and must be rejected like any other wrong type. The v3
        /// contract is "positive integer or absent"; null is neither.
        /// </summary>
        private static (int? Value, VideoJobError? Error) TryGetOptionalPositiveInt(
            Dictionary<string, JsonElement> args, string key)
        {
            if (!args.TryGetValue(key, out var el)) return (null, null);
            if (el.ValueKind != JsonValueKind.Number)
                return (null, BadField(key,
                    $"'{key}' must be a positive integer when present " +
                    $"(got {el.ValueKind})."));
            if (!el.TryGetInt32(out var value))
                return (null, BadField(key,
                    $"'{key}' must fit in a 32-bit signed integer."));
            if (value < 1)
                return (null, BadField(key,
                    $"'{key}' must be ≥ 1 (got {value})."));
            return (value, null);
        }

        /// <summary>
        /// Read an optional JSON object field. Returns
        /// <c>(null, null)</c> when the key is absent or explicitly
        /// null (legitimate "no value" shapes), <c>(null, error)</c>
        /// when the key is present with a non-object value (caller
        /// sent malformed payload — must surface as <c>InvalidRequest</c>
        /// rather than be silently treated as absent). Codex review of
        /// step 4: silent wrong-type skipping changes request meaning
        /// invisibly.
        /// </summary>
        private static (JsonElement? Element, VideoJobError? Error) GetOptionalObject(
            Dictionary<string, JsonElement> args, string key)
        {
            if (!args.TryGetValue(key, out var el)) return (null, null);
            if (el.ValueKind == JsonValueKind.Null) return (null, null);
            if (el.ValueKind != JsonValueKind.Object)
                return (null, BadField(key,
                    $"'{key}' must be a JSON object when present " +
                    $"(got {el.ValueKind})."));
            return (el, null);
        }

        /// <summary>
        /// Read an optional JSON array field. Same absent-vs-wrong-type
        /// semantics as <see cref="GetOptionalObject"/>.
        /// </summary>
        private static (JsonElement? Element, VideoJobError? Error) GetOptionalArray(
            Dictionary<string, JsonElement> args, string key)
        {
            if (!args.TryGetValue(key, out var el)) return (null, null);
            if (el.ValueKind == JsonValueKind.Null) return (null, null);
            if (el.ValueKind != JsonValueKind.Array)
                return (null, BadField(key,
                    $"'{key}' must be a JSON array when present " +
                    $"(got {el.ValueKind})."));
            return (el, null);
        }
    }
}
