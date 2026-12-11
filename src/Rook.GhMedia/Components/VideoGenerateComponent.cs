using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rhino;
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
            string? LegacyV1RecipeHash = null);

        private readonly List<PendingVideoSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly ConcurrentDictionary<string, decimal?> _estimateCache = new(StringComparer.Ordinal);
        private int _frozenReplayIndex;

        public VideoGenerateComponent()
            : base(
                "Rook Video Generate",
                "RookVideo",
                "Generates video clips (T2V, I2V, or Start+End interpolation) and outputs display Poster + exact EndFrame for NLE chaining.",
                "Generate")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000004");
        protected override Bitmap Icon => RookMediaIcons.VideoGenerate();
        public override bool IsPaidGenerationNode => true;

        public override decimal? EstimatedPendingCostUsd
        {
            get
            {
                decimal sum = 0m;
                bool any = false;
                foreach (var spec in _pendingSpecs)
                {
                    if (_estimateCache.TryGetValue(spec.MaterializedCacheKey, out var est) && est.HasValue)
                    {
                        sum += est.Value;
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
                    if (!_estimateCache.TryGetValue(spec.MaterializedCacheKey, out var est) || !est.HasValue)
                        unknown++;
                }
                return unknown;
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("Prompt", "P", "Video motion & scene prompt.", GH_ParamAccess.item, string.Empty);
            pManager.AddTextParameter("Model", "M", "Rook video model id (defaults to fal-ai/veo3.1/fast supporting T2V, I2V, and Interp).", GH_ParamAccess.item, "fal-ai/veo3.1/fast");
            pManager.AddParameter(new MediaTokenParam(), "StartFrame", "Start", "Optional start frame ImageToken (or EndFrame from previous shot).", GH_ParamAccess.item);
            pManager[2].Optional = true;
            pManager.AddParameter(new MediaTokenParam(), "EndFrame", "End", "Optional end frame ImageToken for interpolation.", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddParameter(new MediaTokenParam(), "Reference", "Ref", "Optional reference frame ImageTokens.", GH_ParamAccess.list);
            pManager[4].Optional = true;
            pManager.AddIntegerParameter("Duration", "Dur", "Duration in seconds (4, 6, or 8 for Veo 3.1; 8 required with 1080p/4k or Reference).", GH_ParamAccess.item, 4);
            pManager.AddTextParameter("AspectRatio", "AR", "Aspect ratio (e.g. 16:9, 9:16).", GH_ParamAccess.item, "16:9");
            pManager.AddTextParameter("Resolution", "Res", "Resolution (e.g. 720p, 1080p).", GH_ParamAccess.item, "720p");
            pManager.AddBooleanParameter("Run", "R", "Rising-edge trigger to execute video job.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "F", "Lock cached video output.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new VideoTokenParam(), "Video", "Vid", "Generated VideoToken.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Poster", "Post", "Display-only poster thumbnail (do not use for frame chaining).", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "EndFrame", "End", "Exact extracted 'end_frame' sidecar ImageToken for shot chaining.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "S", "Video job status.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _frozenReplayIndex = 0;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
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

            var mode = (startTok != null && endTok != null) ? "interp"
                : (startTok != null ? "i2v" : "t2v");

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

            var recipeParams = new Dictionary<string, object?>
            {
                ["prompt"] = prompt?.Trim() ?? string.Empty,
                ["model"] = model,
                ["mode"] = mode,
                ["duration"] = duration,
                ["resolution"] = resolution,
                ["aspect_ratio"] = aspectRatio,
            };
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

            var spec = new PendingVideoSpec(recipeHash, materializedCacheKey, parentSig, prompt?.Trim() ?? string.Empty, model, mode, duration, resolution, aspectRatio, startTok, endTok, refs, legacyV1Hash);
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
            DA.SetData(4, IsFrozen ? "Frozen" : "Stale (click Run)");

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
            DA.SetData(4, status);
        }

        protected override void AfterSolveInstance()
        {
            UpdatePreviewFromTokens(_solvedTokens);
            RecordPositionalTokensForFreeze(_positionalTokens);

            if (IsFrozen)
            {
                RuntimeState.Phase = MediaNodePhase.Frozen;
                RuntimeState.StatusText = _solvedTokens.Any(t => t.IsMaterialized) ? "Frozen" : "Frozen (empty)";
                FinalizeRunPinAfterSolve();
                return;
            }

            if (HasValidationError)
            {
                FinalizeRunPinAfterSolve();
                return;
            }

            if (LastErrorMessage != null && string.Equals(LastFailedSignature, GetCurrentFailureSignature(), StringComparison.Ordinal))
            {
                RuntimeState.Phase = MediaNodePhase.Error;
                RuntimeState.StatusText = LastErrorMessage;
                FinalizeRunPinAfterSolve();
                return;
            }

            RuntimeState.EstimatedCostUsd = EstimatedPendingCostUsd;

            if (_pendingSpecs.Count > 0)
            {
                if (RuntimeState.Phase is not (MediaNodePhase.Running or MediaNodePhase.Queued))
                {
                    RuntimeState.Phase = MediaNodePhase.Stale;
                    RuntimeState.StatusText = $"{_pendingSpecs.Count} stale";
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
            foreach (var s in selected)
            {
                if (_estimateCache.TryGetValue(s.MaterializedCacheKey, out var est) && est.HasValue)
                    cost += est.Value;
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
                        ReferenceFrames: refDtos)).ConfigureAwait(false);

                    if (est.Supported && (est.MaximumEstimatedCostUsd ?? est.DollarsUsd) is { } cost)
                    {
                        _estimateCache[spec.MaterializedCacheKey] = cost;
                        RhinoApp.InvokeOnUiThread(() =>
                        {
                            if (OnPingDocument() != null)
                            {
                                RuntimeState.EstimatedCostUsd = EstimatedPendingCostUsd ?? cost;
                                OnDisplayExpired(false);
                            }
                        });
                    }
                }
                catch
                {
                }
            });
        }

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
        {
            var snapshot = _pendingSpecs.ToList();
            return ct => ExecuteSnapshotAsync(snapshot, ct);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        protected override Task CancelServerJobAsync(Guid jobId, CancellationToken ct)
            => MediaClient.CancelVideoJobAsync(jobId, ct);

        private async Task ExecuteSnapshotAsync(List<PendingVideoSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0)
                return;

            RuntimeState.Phase = MediaNodePhase.Running;

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                RuntimeState.StatusText = "Estimating video...";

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

                    RuntimeState.StatusText = "Estimating video...";

                    var estimate = await MediaClient.EstimateVideoAsync(new VideoEstimateRequestDto(
                        Model: spec.Model,
                        Mode: spec.Mode,
                        DurationSeconds: spec.DurationSeconds,
                        Resolution: spec.Resolution,
                        AspectRatio: spec.AspectRatio,
                        Prompt: spec.Prompt,
                        StartFrame: startRef,
                        EndFrame: endRef,
                        ReferenceFrames: refDtos), ct).ConfigureAwait(false);

                    decimal? quotedCost = estimate.MaximumEstimatedCostUsd ?? estimate.DollarsUsd;
                    if (quotedCost.HasValue)
                    {
                        _estimateCache[actualCacheKey] = quotedCost;
                        _estimateCache[spec.MaterializedCacheKey] = quotedCost;
                        RuntimeState.EstimatedCostUsd = quotedCost;
                    }

                    RuntimeState.StatusText = "Generating video...";
                    ct.ThrowIfCancellationRequested();
                    if (IsDisposed)
                        throw new OperationCanceledException($"Node '{DisplayName}' was removed from the document.");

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
                            MaxEstimatedCostUsd: quotedCost), submitCts.Token).ConfigureAwait(false);
                    }

                    SetActiveJobId(submit.JobId);
                    try
                    {
                        var artifactId = await PollUntilCompleteAsync(submit.JobId, ct).ConfigureAwait(false);
                        var envelope = await MediaClient.GetArtifactAsync(artifactId, ct).ConfigureAwait(false);

                        var token = MediaToken.FromArtifactEnvelope(
                            envelope,
                            MediaKind.Video,
                            spec.RecipeHash,
                            primaryRole: "video",
                            modelId: spec.Model,
                            estimatedCostUsd: quotedCost,
                            summary: $"{spec.DurationSeconds}s {spec.Mode}");

                        CacheStore.Put(actualCacheKey, token, actualParentSig);
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, token, actualParentSig);
                        CacheStore.Put(spec.RecipeHash, token, actualParentSig);
                    }
                    finally
                    {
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

            RuntimeState.Phase = MediaNodePhase.Cached;
            RuntimeState.StatusText = "Complete";
        }

        private async Task<Guid> PollUntilCompleteAsync(Guid jobId, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var status = await MediaClient.GetVideoJobStatusAsync(jobId, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(status.Message))
                    RuntimeState.StatusText = ShortError(status.Message!);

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

            bool isVeo31Lite = model.Contains("lite", StringComparison.OrdinalIgnoreCase);
            if (model.StartsWith("veo-3.1", StringComparison.OrdinalIgnoreCase)
                || isFalVeo31
                || model.StartsWith("vertex_ai/veo-3.1", StringComparison.OrdinalIgnoreCase))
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
                if (isVeo31Lite)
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
