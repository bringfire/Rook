using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class VideoGenerateComponent : MediaComponentBase
    {
        private sealed record PendingVideoSpec(
            string RecipeHash,
            string MaterializedCacheKey,
            string ParentSignature,
            string Prompt,
            string Model,
            string Mode,
            int DurationSeconds,
            string Resolution,
            string AspectRatio,
            MediaToken? StartFrame,
            MediaToken? EndFrame,
            IReadOnlyList<MediaToken> ReferenceFrames,
            string? PersonGeneration,
            string? LegacyV1RecipeHash = null,
            MediaEstimateDto? PlannedEstimate = null);

        private readonly List<PendingVideoSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly ConcurrentDictionary<string, MediaEstimateDto?> _estimateCache = new(StringComparer.Ordinal);
        private readonly HashSet<VideoSolveContext> _solvedContexts = new();
        private int _frozenReplayIndex;
        private volatile string? _vertexJobKey;

        internal RookPickerCatalogService? TestPickerCatalogServiceOverride { get; set; }

        internal IReadOnlyList<VideoSolveContext> GetSolvedContextsForMenu() => _solvedContexts.ToList();

        protected override string CancellationStatus => _vertexJobKey == null
            ? base.CancellationStatus : "Stopped locally · Vertex may still bill";

        public VideoGenerateComponent()
            : base(
                "Rook Video Generate",
                "RookVideo",
                "Generates clips from text or frames. Gemini Omni also edits or extends a video.",
                "Generate")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000004");
        protected override Bitmap Icon => RookMediaIcons.VideoGenerate();
        public override bool IsPaidGenerationNode => true;
        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to generate";

        public override decimal? EstimatedPendingCostUsd
        {
            get
            {
                decimal sum = 0m;
                bool any = false;
                foreach (var spec in _pendingSpecs)
                {
                    if (_estimateCache.TryGetValue(spec.MaterializedCacheKey, out var est) && est?.EstimatedMaximum is decimal amount)
                    {
                        sum += amount;
                        any = true;
                    }
                }
                return any ? sum : null;
            }
        }

        public override int UnknownCostItemCount
        {
            get
            {
                int unknown = 0;
                foreach (var spec in _pendingSpecs)
                {
                    if (!_estimateCache.TryGetValue(spec.MaterializedCacheKey, out var est) || est?.EstimatedMaximum == null)
                        unknown++;
                }
                return unknown;
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Prompt", "Prompt", "Video motion & scene prompt.", GH_ParamAccess.item, string.Empty);
            pManager.AddTextParameter("Model", "Model", "Use omni for the preferred provider, gemini-omni-1.2-flash for Google or google/gemini-omni-flash/v1.2 for fal.", GH_ParamAccess.item, "fal-ai/veo3.1/fast");
            pManager.AddParameter(new MediaTokenParam(), "StartFrame", "Start", "Optional start frame ImageToken (or EndFrame from previous shot).", GH_ParamAccess.item);
            pManager[2].Optional = true;
            pManager.AddParameter(new MediaTokenParam(), "EndFrame", "End", "Optional end frame ImageToken for interpolation.", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddParameter(new MediaTokenParam(), "Reference", "Ref", "Optional reference frame ImageTokens.", GH_ParamAccess.list);
            pManager[4].Optional = true;
            pManager.AddIntegerParameter("Duration", "Dur", "Seconds. Veo 3.1 accepts 4, 6 or 8. Omni accepts 3 to 15, up to 10 for interpolation or extension. Edits inherit clip length.", GH_ParamAccess.item, 4);
            pManager.AddTextParameter("AspectRatio", "Aspect", "Aspect ratio (16:9 or 9:16). Edits and extensions inherit the source aspect ratio.", GH_ParamAccess.item, "16:9");
            pManager.AddTextParameter("Resolution", "Res", "Resolution (e.g. 720p, 1080p).", GH_ParamAccess.item, "720p");
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to execute video job.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock cached video output.", GH_ParamAccess.item, false);
            pManager.AddTextParameter("Mode", "Mode", "Auto selects t2v, i2v or interp from connected frames. Choose edit or extend for an Omni SourceVideo.", GH_ParamAccess.item, "auto");
            pManager.AddParameter(new VideoTokenParam(), "SourceVideo", "Clip", "MP4 VideoToken or video artifact ID for Omni edit or extend.", GH_ParamAccess.item);
            pManager[11].Optional = true;
            pManager.AddTextParameter("VertexPeople", "People", "Vertex Veo only. Use allow_adult (default) or disallow to exclude people.", GH_ParamAccess.item, RookMediaHttpClient.DefaultVertexPeople);
            pManager[12].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new VideoTokenParam(), "Video", "Vid", "Generated VideoToken.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Poster", "Poster", "Display-only poster thumbnail (do not use for frame chaining).", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "EndFrame", "End", "Exact extracted 'end_frame' sidecar ImageToken for shot chaining.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Video job status.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _solvedContexts.Clear();
            _frozenReplayIndex = 0;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            RookComponentPickerMenu.AppendVideoMenus(menu, this, _solvedContexts.ToList(), TestPickerCatalogServiceOverride);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string prompt = string.Empty;
            string model = "fal-ai/veo3.1/fast";
            IGH_Goo? startGoo = null;
            IGH_Goo? endGoo = null;
            var refGoos = new List<IGH_Goo>();
            int duration = 4;
            string aspectRatio = "16:9";
            string resolution = "720p";
            bool run = false;
            bool freezeInput = false;
            string mode = "auto";
            VideoTokenGoo? sourceVideo = null;

            DA.GetData(0, ref prompt);
            DA.GetData(1, ref model);
            bool hasStartData = DA.GetData(2, ref startGoo);
            bool hasEndData = DA.GetData(3, ref endGoo);
            DA.GetDataList(4, refGoos);
            DA.GetData(5, ref duration);
            DA.GetData(6, ref aspectRatio);
            DA.GetData(7, ref resolution);
            DA.GetData(8, ref run);
            DA.GetData(9, ref freezeInput);
            DA.GetData(10, ref mode);
            DA.GetData(11, ref sourceVideo);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (IsFrozen && FrozenTokens.Count > 0)
            {
                var idx = _frozenReplayIndex++;
                var replay = idx < FrozenTokens.Count ? FrozenTokens[idx] : null;
                if (replay == null)
                {
                    DA.SetData(4, "Frozen (no cached item for slot)");
                    return;
                }
                _solvedTokens.Add(replay);
                EmitVideoOutputs(DA, replay, "Frozen");
                return;
            }

            MediaToken? startTok = null;
            if (hasStartData && startGoo != null) TryExtractMediaToken(startGoo, out startTok);
            if (Params.Input[2].SourceCount > 0 && startTok == null)
            {
                const string err = "StartFrame wire is connected but produced no frame (missing upstream 'end_frame' or frame token). Refusing to fall back to T2V.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err);
                SetNodeError(null, "Missing StartFrame");
                DA.SetData(4, err);
                return;
            }

            MediaToken? endTok = null;
            if (hasEndData && endGoo != null) TryExtractMediaToken(endGoo, out endTok);
            if (Params.Input[3].SourceCount > 0 && endTok == null)
            {
                const string err = "EndFrame wire is connected but produced no frame. Refusing to fall back.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err);
                SetNodeError(null, "Missing EndFrame");
                DA.SetData(4, err);
                return;
            }

            if (endTok != null && startTok == null)
            {
                const string err = "EndFrame requires StartFrame (interpolation mode).";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err);
                SetNodeError(null, "EndFrame needs StartFrame");
                DA.SetData(4, err);
                return;
            }

            model = string.IsNullOrWhiteSpace(model) ? "fal-ai/veo3.1/fast" : model.Trim();
            aspectRatio = string.IsNullOrWhiteSpace(aspectRatio) ? "16:9" : aspectRatio.Trim();
            resolution = string.IsNullOrWhiteSpace(resolution) ? "720p" : resolution.Trim();
            duration = Math.Clamp(duration, 1, 30);

            var refs = new List<MediaToken>();
            foreach (var g in refGoos)
            {
                if (TryExtractMediaToken(g, out var rt) && rt != null)
                    refs.Add(rt);
            }

            if (Params.Input[4].SourceCount > 0 && refs.Count == 0)
            {
                const string err = "Reference wire is connected but produced no image.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err);
                SetNodeError(null, "Missing Reference");
                DA.SetData(4, err);
                return;
            }

            var frameMode = (startTok != null && endTok != null) ? "interp"
                : (startTok != null ? "i2v" : "t2v");
            mode = string.IsNullOrWhiteSpace(mode) ? "auto" : mode.Trim().ToLowerInvariant();
            if (mode == "auto") mode = frameMode;
            bool usesVideo = mode is "edit" or "extend";
            bool hasSourceVideoInput = sourceVideo != null || Params.Input[11].SourceCount > 0;

            // Record resolved input context before mode/capability validation so wired pickers
            // (e.g. RookVideoModel -> omni with SourceVideo & Mode=auto) still inform right-click menus
            // even when SolveInstance returns a validation error on the current branch.
            _solvedContexts.Add(new VideoSolveContext(
                model,
                frameMode,
                hasSourceVideoInput,
                refs.Count,
                mode,
                (usesVideo && mode == "edit") ? 15 : duration,
                resolution,
                usesVideo ? "16:9" : aspectRatio));

            if (usesVideo
                ? sourceVideo?.Value is not { Kind: MediaKind.Video, Role: "video" } || startTok != null || refs.Count > 0
                : mode != frameMode || sourceVideo != null || Params.Input[11].SourceCount > 0)
            {
                const string err = "Match Mode to the connected frames or use auto. For Omni edit or extend, connect only SourceVideo.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, err);
                SetNodeError(null, "Invalid video inputs");
                DA.SetData(4, err);
                return;
            }

            if (!VideoModelCapabilities.IsSupportedFrameRole(startTok?.Role)
                || !VideoModelCapabilities.IsSupportedFrameRole(endTok?.Role)
                || refs.Any(r => !VideoModelCapabilities.IsSupportedFrameRole(r.Role)))
            {
                const string roleErr = "Video frame inputs require 'image', 'start_frame', or 'end_frame' role (use EndFrame instead of Poster for chaining).";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, roleErr);
                SetNodeError(null, "Unsupported frame role");
                DA.SetData(4, roleErr);
                return;
            }

            if (usesVideo)
            {
                // The backend uses the start slot for a source clip. Keep inherited
                // settings out of the recipe identity and the outgoing request.
                startTok = sourceVideo!.Value;
                aspectRatio = "16:9";
                if (mode == "edit") duration = 15;
            }
            if (!ValidateModelCapabilities(model, mode, duration, resolution, aspectRatio, refs.Count, prompt, out var capErr))
            {
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, capErr!);
                SetNodeError(null, "Invalid video config");
                DA.SetData(4, capErr);
                return;
            }

            var upstream = new List<MediaToken?>();
            if (startTok != null) upstream.Add(startTok);
            if (endTok != null) upstream.Add(endTok);
            upstream.AddRange(refs);

            string? personGeneration = null;
            if (RookMediaHttpClient.IsVertexVeo(model))
            {
                var policy = RookMediaHttpClient.DefaultVertexPeople;
                if (!DA.GetData(12, ref policy) && Params.Input[12].SourceCount > 0)
                    policy = string.Empty;
                policy = policy.Trim().ToLowerInvariant();
                if (!RookMediaHttpClient.IsVertexPeoplePolicy(policy))
                {
                    const string error = "VertexPeople must be allow_adult or disallow.";
                    HasValidationError = true;
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, error);
                    SetNodeError(null, error);
                    DA.SetData(4, error);
                    return;
                }
                personGeneration = policy;
            }

            var recipeParams = new Dictionary<string, object?>
            {
                ["prompt"] = prompt?.Trim() ?? string.Empty,
                ["model"] = model,
                ["mode"] = mode,
                ["duration"] = duration,
                ["resolution"] = resolution,
                ["aspect_ratio"] = aspectRatio,
            };
            if (personGeneration != null) recipeParams["person_generation"] = personGeneration;
            var recipeHash = RecipeHasher.Compute("video_generate", recipeParams, upstream);
            var legacyV1Hash = upstream.Count == 0
                ? RecipeHasher.ComputeLegacyV1("video_generate", recipeParams, upstream)
                : null;

            var (parentSig, allMaterialized) = ResolveInputParentSignature(upstream);
            var materializedCacheKey = RecipeHasher.ComputeMaterializedCacheKey(recipeHash, parentSig);

            RuntimeState.ModelBadge = model;

            if (allMaterialized
                && TryGetValidatedCachedEntry(recipeHash, materializedCacheKey, parentSig, allowLegacyUnparentedHit: upstream.Count == 0, out var cached, legacyV1Hash)
                && cached != null)
            {
                var hitToken = cached.Token with { RecipeHash = recipeHash, ExpectedCacheKey = null };
                _solvedTokens.Add(hitToken);
                _positionalTokens.Add(hitToken);
                EmitVideoOutputs(DA, hitToken, IsFrozen ? "Frozen" : "Cached");
                return;
            }

            var spec = new PendingVideoSpec(recipeHash, materializedCacheKey, parentSig, prompt?.Trim() ?? string.Empty, model, mode, duration, resolution, aspectRatio, startTok, endTok, refs, personGeneration, legacyV1Hash);
            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var planned = new MediaToken(MediaKind.Video, recipeHash, Role: "video", ModelId: model, Summary: "Unmaterialized Video", ExpectedCacheKey: materializedCacheKey);
            _solvedTokens.Add(planned);
            _positionalTokens.Add(null);

            DA.SetData(0, new VideoTokenGoo(planned));
            DA.SetData(1, new ImageTokenGoo(planned.WithRole("poster", MediaKind.Image)));
            DA.SetData(2, new ImageTokenGoo(planned.WithRole("end_frame", MediaKind.Image)));
            DA.SetData(3, string.Empty);
            var pendingStatus = "Stale (click Run)";
            if (personGeneration != null)
            {
                RuntimeState.ModelBadge = "Vertex AI · price unknown";
                if (_vertexJobKey == materializedCacheKey && RuntimeState.Phase == MediaNodePhase.Stale)
                    pendingStatus = CancellationStatus;
                pendingStatus += " · Vertex AI bills your Google Cloud project. Price unavailable. Cancel stops local monitoring only. Accepted jobs may continue to run and incur charges.";
            }
            else if (_estimateCache.TryGetValue(materializedCacheKey, out var quote) && quote?.QuotedProvider is { } provider)
            {
                pendingStatus += $" · Quoted via {provider}";
                if (quote.RouteNote != null) pendingStatus += " · " + quote.RouteNote;
            }
            DA.SetData(4, IsFrozen ? "Frozen" : pendingStatus);

            ScheduleEstimateIfNeeded(spec);
        }

        internal static bool ValidateModelCapabilities(
            string model,
            string mode,
            int duration,
            string resolution,
            string aspectRatio,
            int referenceCount,
            string? prompt,
            out string? error)
            => VideoModelCapabilities.Validate(model, mode, duration, resolution, aspectRatio, referenceCount, prompt, out error);

        private void EmitVideoOutputs(IGH_DataAccess DA, MediaToken videoTok, string status)
        {
            DA.SetData(0, new VideoTokenGoo(videoTok));

            if (videoTok.HasRole("poster"))
                DA.SetData(1, new ImageTokenGoo(videoTok.WithRole("poster", MediaKind.Image)));

            if (videoTok.HasRole("end_frame"))
            {
                DA.SetData(2, new ImageTokenGoo(videoTok.WithRole("end_frame", MediaKind.Image)));
            }
            else
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Video artifact does not carry an extracted 'end_frame' sidecar.");
            }

            DA.SetData(3, videoTok.ArtifactId?.ToString("D") ?? string.Empty);
            DA.SetData(4, videoTok.StatusWithProvider(status));
        }

        protected override void AfterSolveInstance()
        {
            UpdatePreviewFromTokens(_solvedTokens);
            RecordPositionalTokensForFreeze(_positionalTokens);

            if (IsFrozen)
            {
                RuntimeState.Phase = MediaNodePhase.Frozen;
                RuntimeState.StatusText = _solvedTokens.Any(t => t.IsMaterialized) ? "Frozen" : "Frozen (empty)";
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            if (HasValidationError)
            {
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            if (LastErrorMessage != null && string.Equals(LastFailedSignature, GetCurrentFailureSignature(), StringComparison.Ordinal))
            {
                RuntimeState.Phase = MediaNodePhase.Error;
                RuntimeState.StatusText = LastErrorMessage;
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            UpdatePendingEstimate();

            if (_pendingSpecs.Count > 0)
            {
                if (RuntimeState.Phase is not (MediaNodePhase.Running or MediaNodePhase.Queued))
                {
                    RuntimeState.Phase = MediaNodePhase.Stale;
                    RuntimeState.StatusText = _vertexJobKey is { } key && _pendingSpecs.Any(s => s.MaterializedCacheKey == key)
                        ? CancellationStatus : $"{_pendingSpecs.Count} stale";
                }
            }
            else if (_solvedTokens.Count > 0)
            {
                RuntimeState.Phase = MediaNodePhase.Cached;
                RuntimeState.StatusText = "Cached";
            }
            else
            {
                RuntimeState.Phase = MediaNodePhase.Idle;
                RuntimeState.StatusText = "Idle";
            }

            NotifyStatusStripStateChanged();
            FinalizeRunPinAfterSolve();
        }

        protected override string? GetCurrentFailureSignature()
            => string.Join("|", _pendingSpecs.Select(s => s.MaterializedCacheKey));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes
            => _pendingSpecs.Select(s => s.MaterializedCacheKey).ToArray();

        protected override IReadOnlyCollection<string>? ConsumedUpstreamRecipeHashes
            => GetConsumedUpstreamRecipeHashes(null);

        public override IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null)
            => SelectSpecs(requiredOutputKeys)
                .SelectMany(s => new[] { s.StartFrame, s.EndFrame }.Concat(s.ReferenceFrames))
                .Where(t => t != null && !t.IsMaterialized)
                .Select(t => t!.GetPlannedCacheLookupKey())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        private List<PendingVideoSpec> SelectSpecs(IReadOnlySet<string>? requiredOutputKeys)
            => requiredOutputKeys == null
                ? _pendingSpecs.ToList()
                : _pendingSpecs.Where(s => requiredOutputKeys.Contains(s.MaterializedCacheKey)).ToList();

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var selected = SelectSpecs(requiredOutputKeys);
            if (selected.Count == 0)
                return new NodeExecutionPlan(_ => Task.CompletedTask, 0, 0m, 0, null);

            decimal cost = 0m;
            int unknown = 0;
            for (int i = 0; i < selected.Count; i++)
            {
                _estimateCache.TryGetValue(selected[i].MaterializedCacheKey, out var est);
                selected[i] = selected[i] with { PlannedEstimate = est };
                if (est?.EstimatedMaximum is decimal amount)
                    cost += amount;
                else
                    unknown++;
            }

            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, ct),
                selected.Count,
                cost,
                unknown,
                string.Join("|", selected.Select(s => s.MaterializedCacheKey)));
        }

        private void UpdatePendingEstimate()
        {
            RuntimeState.EstimatedCostUsd = EstimatedPendingCostUsd;
            if (_pendingSpecs.Count == 1)
            {
                if (_estimateCache.TryGetValue(_pendingSpecs[0].MaterializedCacheKey, out var quote) && quote?.QuotedProvider is { } name)
                    RuntimeState.ModelBadge = $"Quoted via {name}";
                NotifyStatusStripStateChanged();
                return;
            }

            // Direct quotes can omit primary_provider. Account for every item in
            // the total and keep mixed labels short enough for the card price.
            var labels = new HashSet<string>(StringComparer.Ordinal);
            foreach (var spec in _pendingSpecs)
            {
                _estimateCache.TryGetValue(spec.MaterializedCacheKey, out var quote);
                labels.Add(quote?.QuotedProvider switch
                {
                    "Google AI Studio" => "AI Studio",
                    { } provider => provider,
                    _ when RookMediaHttpClient.IsVertexVeo(spec.Model) => "Vertex n/a",
                    _ when spec.Model.StartsWith("fal-ai/", StringComparison.Ordinal) => "fal.ai",
                    _ => quote == null ? "pending" : "other"
                });
            }
            if (labels.Count > 0) RuntimeState.ModelBadge = string.Join(" + ", labels);
            NotifyStatusStripStateChanged();
        }

        private void ScheduleEstimateIfNeeded(PendingVideoSpec spec)
        {
            if (_estimateCache.ContainsKey(spec.MaterializedCacheKey))
                return;
            if (spec.StartFrame is { IsMaterialized: false }
                || spec.EndFrame is { IsMaterialized: false }
                || spec.ReferenceFrames.Any(r => !r.IsMaterialized))
                return;

            if (!_estimateCache.TryAdd(spec.MaterializedCacheKey, null))
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    var startRef = await ResolveLatestArtifactRefAsync(spec.StartFrame, CancellationToken.None).ConfigureAwait(false);
                    var endRef = await ResolveLatestArtifactRefAsync(spec.EndFrame, CancellationToken.None).ConfigureAwait(false);
                    var refDtos = new List<ArtifactRefDto>();
                    foreach (var rf in spec.ReferenceFrames)
                    {
                        var dto = await ResolveLatestArtifactRefAsync(rf, CancellationToken.None).ConfigureAwait(false);
                        if (dto != null) refDtos.Add(dto);
                    }

                    var est = await MediaClient.EstimateVideoAsync(new VideoEstimateRequestDto(
                        Model: spec.Model,
                        Mode: spec.Mode,
                        DurationSeconds: spec.DurationSeconds,
                        Resolution: spec.Resolution,
                        AspectRatio: spec.AspectRatio,
                        Prompt: spec.Prompt,
                        StartFrame: startRef,
                        EndFrame: endRef,
                        ReferenceFrames: refDtos) { PersonGeneration = spec.PersonGeneration }).ConfigureAwait(false);

                    // A late preview must not overwrite a fresh execution quote.
                    if (est.Supported && _estimateCache.TryUpdate(spec.MaterializedCacheKey, est, null))
                    {
                        UiDispatcher(() =>
                        {
                            if (IsDisposed
                                || RuntimeState.Phase is not (MediaNodePhase.Stale or MediaNodePhase.Running)
                                || !_pendingSpecs.Any(s => string.Equals(s.MaterializedCacheKey, spec.MaterializedCacheKey, StringComparison.Ordinal)))
                                return;
                            UpdatePendingEstimate();
                            NotifyStatusStripStateChanged();
                        });
                    }
                }
                catch
                {
                }
            });
        }

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        protected override Task CancelServerJobAsync(Guid jobId, CancellationToken ct)
            => MediaClient.CancelVideoJobAsync(jobId, ct);

        internal Func<string, bool>? TestConfirmVideoOverride { get; set; }

        private static string? ConfirmationNotice(PendingVideoSpec spec, MediaEstimateDto quote)
        {
            if (quote.QuotedProvider is not { } provider) return quote.ClipUploadNote;
            // The Omni alias follows the preferred account. An explicit model may instead
            // be quoted on a compatible provider when the requested route is unavailable.
            bool confirmRoute = spec.Model switch
            {
                "omni" => spec.PlannedEstimate?.PrimaryProvider == null || quote.RouteNote != null,
                "gemini-omni-1.1-flash" => quote.PrimaryProvider != "gemini",
                _ => quote.Model != spec.Model
            };
            if (!confirmRoute && quote.ClipUploadNote == null) return null;

            var notice = $"This video is quoted via {provider}.";
            if (quote.RouteNote != null) notice += "\n" + quote.RouteNote;
            if (quote.ClipUploadNote != null) notice += "\n" + quote.ClipUploadNote;
            return notice;
        }

        private async Task ConfirmVideoAsync(string note, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            UiDispatcher(() =>
            {
                try
                {
                    answer.TrySetResult(!ct.IsCancellationRequested && !IsDisposed &&
                        (TestConfirmVideoOverride?.Invoke(note) ?? Eto.Forms.MessageBox.Show(
                            note + "\n\nContinue for all videos with this notice in this run?",
                            "Rook Video Generate", Eto.Forms.MessageBoxButtons.YesNo,
                            Eto.Forms.MessageBoxType.Question) == Eto.Forms.DialogResult.Yes));
                }
                catch (Exception ex) { answer.TrySetException(ex); }
            });
            if (!await answer.Task.WaitAsync(ct).ConfigureAwait(false))
                throw new OperationCanceledException("Video generation cancelled.", ct);
        }

        private async Task ExecuteSnapshotAsync(List<PendingVideoSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0)
                return;

            _vertexJobKey = null;
            PublishRuntimeStatus(MediaNodePhase.Running, RuntimeState.StatusText);
            var confirmedNotices = new HashSet<string>(StringComparer.Ordinal);

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                PublishRuntimeStatus(MediaNodePhase.Running, "Estimating video...");

                var startRef = await ResolveLatestArtifactRefAsync(spec.StartFrame, ct).ConfigureAwait(false);
                var endRef = await ResolveLatestArtifactRefAsync(spec.EndFrame, ct).ConfigureAwait(false);
                var refDtos = new List<ArtifactRefDto>();
                foreach (var rf in spec.ReferenceFrames)
                {
                    var dto = await ResolveLatestArtifactRefAsync(rf, ct).ConfigureAwait(false);
                    if (dto != null) refDtos.Add(dto);
                }

                var parentParts = new List<(Guid? ArtifactId, string? Role)>();
                if (spec.StartFrame != null)
                    parentParts.Add((startRef?.ArtifactId, startRef?.Role));
                if (spec.EndFrame != null)
                    parentParts.Add((endRef?.ArtifactId, endRef?.Role));
                foreach (var r in refDtos)
                    parentParts.Add((r.ArtifactId, r.Role));

                var actualParentSig = RecipeHasher.ComputeParentSignature(parentParts);
                var actualCacheKey = RecipeHasher.ComputeMaterializedCacheKey(spec.RecipeHash, actualParentSig);

                await CacheStore.RunCoalescedAsync(actualCacheKey, async () =>
                {
                    if (CacheStore.TryGet(actualCacheKey, out var existing) && existing != null)
                    {
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, existing.Token, actualParentSig);
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(spec.LegacyV1RecipeHash)
                        && TryGetValidatedCachedEntry(
                            spec.RecipeHash,
                            actualCacheKey,
                            actualParentSig,
                            allowLegacyUnparentedHit: true,
                            out var legacyHit,
                            spec.LegacyV1RecipeHash)
                        && legacyHit != null)
                    {
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, legacyHit.Token, actualParentSig);
                        return;
                    }

                    PublishRuntimeStatus(null, "Estimating video...");

                    var estimate = await MediaClient.EstimateVideoAsync(new VideoEstimateRequestDto(
                        Model: spec.Model,
                        Mode: spec.Mode,
                        DurationSeconds: spec.DurationSeconds,
                        Resolution: spec.Resolution,
                        AspectRatio: spec.AspectRatio,
                        Prompt: spec.Prompt,
                        StartFrame: startRef,
                        EndFrame: endRef,
                        ReferenceFrames: refDtos) { PersonGeneration = spec.PersonGeneration }, ct).ConfigureAwait(false);

                    decimal? quotedCost = estimate.EstimatedMaximum;
                    _estimateCache[actualCacheKey] = estimate;
                    _estimateCache[spec.MaterializedCacheKey] = estimate;
                    DispatchOnUiThreadOrInline(() =>
                    {
                        if (!IsDisposed && _pendingSpecs.Any(s => string.Equals(s.MaterializedCacheKey, spec.MaterializedCacheKey, StringComparison.Ordinal)))
                        {
                            UpdatePendingEstimate();
                            NotifyStatusStripStateChanged();
                        }
                    });
                    if (spec.PlannedEstimate?.QuotedProvider is { } planned && spec.PlannedEstimate.PrimaryProvider != estimate.PrimaryProvider)
                        throw new RookMediaClientException($"{planned} → {estimate.QuotedProvider ?? "unknown"}. Review and rerun.");
                    estimate.EnsureWithinPlan(spec.PlannedEstimate?.EstimatedMaximum);
                    if (ConfirmationNotice(spec, estimate) is { Length: > 0 } note && !confirmedNotices.Contains(note))
                    {
                        await ConfirmVideoAsync(note, ct).ConfigureAwait(false);
                        confirmedNotices.Add(note);
                    }

                    PublishRuntimeStatus(null, "Generating video...");
                    ct.ThrowIfCancellationRequested();
                    if (IsDisposed)
                        throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");
                    if (IsLocked || IsActiveCascadeTargetLockedOrDisposed())
                        throw new OperationCanceledException($"Node '{DisplayName}' or its cascade target is locked.");

                    // Receive the submit acknowledgement with an independent bounded token so a mid-POST cancel
                    // still captures the job_id and immediately issues remote cancellation in SetActiveJobId.
                    JobSubmitDto submit;
                    using (var submitCts = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    {
                        submit = await MediaClient.StartVideoJobAsync(new VideoJobStartRequestDto(
                            Model: spec.Model,
                            Mode: spec.Mode,
                            DurationSeconds: spec.DurationSeconds,
                            Resolution: spec.Resolution,
                            AspectRatio: spec.AspectRatio,
                            Prompt: spec.Prompt,
                            StartFrame: startRef,
                            EndFrame: endRef,
                            ReferenceFrames: refDtos,
                            QuoteFingerprint: estimate.QuoteFingerprint,
                            EstimateFingerprint: estimate.EstimateFingerprint,
                            MaxEstimatedCostUsd: quotedCost) { PersonGeneration = spec.PersonGeneration }, submitCts.Token).ConfigureAwait(false);
                    }

                    // Keep the warning through the cancellation callbacks and the next solve.
                    if (RookMediaHttpClient.IsVertexVeo(spec.Model)) _vertexJobKey = spec.MaterializedCacheKey;
                    try
                    {
                        SetActiveJobId(submit.JobId);
                        var artifactId = await PollUntilCompleteAsync(submit.JobId, ct).ConfigureAwait(false);
                        _vertexJobKey = null;
                        var envelope = await MediaClient.GetArtifactAsync(artifactId, ct).ConfigureAwait(false);

                        var token = MediaToken.FromArtifactEnvelope(
                            envelope,
                            MediaKind.Video,
                            spec.RecipeHash,
                            primaryRole: "video",
                            modelId: spec.Model,
                            estimatedCostUsd: quotedCost,
                            summary: spec.Mode == "edit" ? "Edited video" : $"{spec.DurationSeconds}s {spec.Mode}");

                        CacheStore.Put(actualCacheKey, token, actualParentSig);
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, token, actualParentSig);
                        CacheStore.Put(spec.RecipeHash, token, actualParentSig);
                    }
                    finally
                    {
                        if (!ct.IsCancellationRequested) _vertexJobKey = null;
                        SetActiveJobId(null);
                    }
                }).ConfigureAwait(false);

                if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal)
                    && CacheStore.TryGet(actualCacheKey, out var scopedEntry)
                    && scopedEntry != null)
                {
                    CacheStore.PutTransientAlias(spec.MaterializedCacheKey, scopedEntry.Token, actualParentSig);
                }
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Complete");
        }

        private async Task<Guid> PollUntilCompleteAsync(Guid jobId, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var status = await MediaClient.GetVideoJobStatusAsync(jobId, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(status.Message))
                    PublishRuntimeStatus(null, ShortError(status.Message!));

                if (status.IsTerminal)
                {
                    if (!status.IsSuccess)
                        throw new RookMediaClientException(status.ErrorMessage ?? $"Video job ended in state '{status.State}'.");

                    if (status.ResultArtifactId is { } id && id != Guid.Empty)
                        return id;

                    var result = await MediaClient.GetVideoJobResultAsync(jobId, ct).ConfigureAwait(false);
                    return result.ResultArtifactId;
                }

                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }

        private async Task<ArtifactRefDto?> ResolveLatestArtifactRefAsync(MediaToken? token, CancellationToken ct)
        {
            if (token == null) return null;
            var requestedRole = string.IsNullOrWhiteSpace(token.Role) ? "image" : token.Role;

            MediaToken resolvedToken = token;
            if (!resolvedToken.IsMaterialized
                && CacheStore.TryGetForExecution(token.GetPlannedCacheLookupKey(), out var cached)
                && cached?.Token.IsMaterialized == true)
            {
                resolvedToken = cached.Token;
            }

            if (!resolvedToken.IsMaterialized)
                throw new InvalidOperationException($"Upstream frame '{token.Summary ?? token.RecipeHash[..8]}' is not materialized yet.");

            // If token came from a GUID string or reopened .gh file (paths stripped), verify against ArtifactStore.
            if (resolvedToken.GetPathForRole(requestedRole) == null)
            {
                var env = await MediaClient.GetArtifactAsync(resolvedToken.ArtifactId!.Value, ct).ConfigureAwait(false);
                if (!env.RolePaths.ContainsKey(requestedRole))
                    throw new InvalidOperationException($"Upstream artifact '{resolvedToken.ArtifactId:D}' does not contain required '{requestedRole}' sidecar.");
                resolvedToken = MediaToken.FromArtifactEnvelope(env, resolvedToken.Kind, resolvedToken.RecipeHash, requestedRole);
            }

            if (resolvedToken.GetPathForRole(requestedRole) == null)
                throw new InvalidOperationException($"Upstream artifact '{resolvedToken.ArtifactId:D}' does not contain required '{requestedRole}' sidecar.");

            return new ArtifactRefDto(resolvedToken.ArtifactId!.Value, requestedRole);
        }
    }

    internal static class VideoModelCapabilities
    {
        internal static bool IsSupportedFrameRole(string? role)
        {
            if (string.IsNullOrWhiteSpace(role))
                return true;

            var normalized = role!.Trim();
            return string.Equals(normalized, "image", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "start_frame", StringComparison.OrdinalIgnoreCase)
                || string.Equals(normalized, "end_frame", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Validate(
            string model,
            string mode,
            int duration,
            string resolution,
            string aspectRatio,
            int referenceCount,
            string? prompt,
            out string? error)
        {
            error = null;
            if (model is "omni" or "gemini-omni-1.2-flash" or "gemini-omni-1.1-flash" or "google/gemini-omni-flash/v1.2")
            {
                int maxSeconds = mode is "interp" or "extend" ? 10 : 15;
                if (string.IsNullOrWhiteSpace(prompt))
                    error = "Gemini Omni requires a non-empty Prompt.";
                else if (mode != "edit" && (duration < 3 || duration > maxSeconds))
                    error = $"Gemini Omni {mode} requires 3 to {maxSeconds} seconds.";
                else if (resolution is not ("360p" or "720p" or "1080p" or "4k"))
                    error = "Gemini Omni requires 360p, 720p, 1080p or 4k.";
                else if (mode is not ("edit" or "extend") && aspectRatio is not ("16:9" or "9:16"))
                    error = "Gemini Omni requires an aspect ratio of 16:9 or 9:16.";
                else if (referenceCount > 0 && mode != "t2v")
                    error = "Gemini Omni accepts Reference images only in t2v mode.";
                else if (referenceCount > 10)
                    error = "Gemini Omni supports at most 10 reference images.";
                return error == null;
            }
            if (mode is "edit" or "extend")
            {
                error = "Choose Gemini Omni (omni) to edit or extend a video.";
                return false;
            }
            bool isFalVeo31 = model.StartsWith("fal-ai/veo3.1", StringComparison.OrdinalIgnoreCase);
            if (mode == "t2v" && string.IsNullOrWhiteSpace(prompt))
            {
                error = "Text-to-video (t2v) requires a non-empty Prompt.";
                return false;
            }
            if (isFalVeo31 && string.IsNullOrWhiteSpace(prompt))
            {
                error = $"Model '{model}' requires a non-empty Prompt (supply a Prompt or switch to Google veo-3.1-generate-preview).";
                return false;
            }
            if ((string.Equals(model, "fal-ai/pixverse/v6", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(model, "fal-ai/wan/v2.7/text-to-video", StringComparison.OrdinalIgnoreCase))
                && mode != "t2v")
            {
                error = $"Video model '{model}' supports text-to-video (t2v) only, not '{mode}'.";
                return false;
            }
            if ((string.Equals(model, "bytedance/seedance-2.0/image-to-video", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(model, "fal-ai/kling-video/v3/standard/image-to-video", StringComparison.OrdinalIgnoreCase)))
            {
                if (mode == "t2v")
                {
                    error = $"Video model '{model}' requires StartFrame (i2v/interp).";
                    return false;
                }
                if (string.IsNullOrWhiteSpace(prompt))
                {
                    error = $"Video model '{model}' requires a non-empty Prompt.";
                    return false;
                }
            }

            bool isVertexVeo = RookMediaHttpClient.IsVertexVeo(model);
            bool isVeo31Lite = model.Contains("lite", StringComparison.OrdinalIgnoreCase);
            if (model.StartsWith("veo-3.1", StringComparison.OrdinalIgnoreCase)
                || isFalVeo31
                || isVertexVeo)
            {
                if (duration is not (4 or 6 or 8))
                {
                    error = $"Model '{model}' supports durations 4, 6, or 8 seconds (got {duration}).";
                    return false;
                }
                if (aspectRatio is not ("16:9" or "9:16"))
                {
                    error = $"Model '{model}' supports aspect ratios 16:9 or 9:16 (got '{aspectRatio}').";
                    return false;
                }
                if (isVeo31Lite || isVertexVeo)
                {
                    if (resolution is not ("720p" or "1080p"))
                    {
                        error = $"Model '{model}' supports resolutions 720p or 1080p (got '{resolution}').";
                        return false;
                    }
                }
                else if (resolution is not ("720p" or "1080p" or "4k"))
                {
                    error = $"Model '{model}' supports resolutions 720p, 1080p, or 4k (got '{resolution}').";
                    return false;
                }
                if ((isFalVeo31 || isVeo31Lite) && referenceCount > 0)
                {
                    error = $"Model '{model}' does not support Reference frames; use StartFrame/EndFrame or switch to veo-3.1-generate-preview.";
                    return false;
                }
                if (referenceCount > 3)
                {
                    error = $"Model '{model}' supports at most 3 reference frames (got {referenceCount}).";
                    return false;
                }
                if ((resolution is "1080p" or "4k" || referenceCount > 0) && duration != 8)
                {
                    error = $"Model '{model}' requires Duration = 8 when using 1080p/4k or Reference frames.";
                    return false;
                }
            }

            return true;
        }
    }
}
