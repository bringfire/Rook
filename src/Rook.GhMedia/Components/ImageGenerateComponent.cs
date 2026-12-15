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
using Rhino;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class ImageGenerateComponent : MediaComponentBase
    {
        private sealed record PendingImageSpec(
            string RecipeHash,
            string MaterializedCacheKey,
            string ParentSignature,
            string Prompt,
            string Model,
            string? Resolution,
            string? AspectRatio,
            int? Seed,
            MediaToken? InputToken,
            IReadOnlyList<MediaToken> ReferenceTokens,
            bool Transparent,
            int? NumLayers,
            string? LegacyV1RecipeHash = null,
            decimal? PlannedMaximumUsd = null);

        private readonly List<PendingImageSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly ConcurrentDictionary<string, decimal?> _estimateCache = new(StringComparer.Ordinal);
        private readonly HashSet<ImageSolveContext> _solvedContexts = new();
        private int _frozenReplayIndex;

        internal RookPickerCatalogService? TestPickerCatalogServiceOverride { get; set; }

        internal static string ResolveEffectiveModel(string? rawModel, bool hasReference)
        {
            var normalized = string.IsNullOrWhiteSpace(rawModel) ? "auto" : rawModel!.Trim();
            return string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase)
                ? (hasReference ? "fal-ai/nano-banana-2" : "fal-ai/flux-2")
                : normalized;
        }

        internal IReadOnlyList<ImageSolveContext> GetSolvedContextsForMenu() => _solvedContexts.ToList();

        public ImageGenerateComponent()
            : base(
                "Rook Image Generate",
                "RookImage",
                "Generates or edits images asynchronously via Rook's image pipeline with recipe-hash caching.",
                "Generate")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000003");
        protected override Bitmap Icon => RookMediaIcons.ImageGenerate();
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
            pManager.AddTextParameter("Prompt", "Prompt", "Describe the render or edit. Layer decomposition accepts optional guidance. Upsampling ignores the prompt.", GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddTextParameter("Model", "Model", "Use nano-banana-3 or nano-banana-3-layer-decomposition for the preferred provider. Full IDs select a provider. Legacy auto uses fal Flux 2 for generation or Nano Banana 2 for edits.", GH_ParamAccess.item, "auto");
            pManager.AddParameter(new MediaTokenParam(), "Reference", "Ref", "Optional source/reference images (Viewport, Depth, or prior Images).", GH_ParamAccess.list);
            pManager[2].Optional = true;
            pManager.AddParameter(new MediaTokenParam(), "Mask", "Mask", "Optional mask token (reserved; currently rejected if wired until Rook backend adds mask role).", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddTextParameter("AspectRatio", "Aspect", "Optional aspect ratio (e.g. 16:9, 1:1).", GH_ParamAccess.item);
            pManager[4].Optional = true;
            pManager.AddTextParameter("Resolution", "Res", "Optional resolution tier (e.g. 1K, 2K).", GH_ParamAccess.item);
            pManager[5].Optional = true;
            pManager.AddIntegerParameter("Seed", "Seed", "Optional deterministic seed (used by configured Fal models).", GH_ParamAccess.item);
            pManager[6].Optional = true;
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to execute uncached items.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock cached outputs and block execution.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Transparent", "Alpha", "Request a transparent PNG from Nano Banana 3.", GH_ParamAccess.item, false);
            pManager.AddIntegerParameter("NumLayers", "Layers", "Nano Banana 3 layer decomposition count, 3 to 6 including the background. Defaults to 4.", GH_ParamAccess.item);
            pManager[10].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Generated ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID.", GH_ParamAccess.item);
            pManager.AddTextParameter("Cost", "Cost", "Estimated/quoted cost in USD when available.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Execution status.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Layers", "Layers", "Decomposed PNG layers in order, starting with the background.", GH_ParamAccess.list);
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
            RookComponentPickerMenu.AppendImageMenus(menu, this, _solvedContexts.ToList(), TestPickerCatalogServiceOverride);
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string prompt = string.Empty;
            string model = "auto";
            var refGoos = new List<IGH_Goo>();
            IGH_Goo? maskGoo = null;
            string? aspectRatio = null;
            string? resolution = null;
            int seedVal = 0;
            bool hasSeed = false;
            bool run = false;
            bool freezeInput = false;
            bool transparent = false;
            int layerCount = 0;

            DA.GetData(0, ref prompt);
            DA.GetData(1, ref model);
            DA.GetDataList(2, refGoos);
            DA.GetData(3, ref maskGoo);
            DA.GetData(4, ref aspectRatio);
            DA.GetData(5, ref resolution);
            hasSeed = DA.GetData(6, ref seedVal);
            DA.GetData(7, ref run);
            DA.GetData(8, ref freezeInput);
            DA.GetData(9, ref transparent);
            int? numLayers = DA.GetData(10, ref layerCount) ? layerCount : null;

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (IsFrozen && FrozenTokens.Count > 0)
            {
                var idx = _frozenReplayIndex++;
                var replay = idx < FrozenTokens.Count ? FrozenTokens[idx] : null;
                if (replay == null)
                {
                    DA.SetData(3, "Frozen (no cached item for slot)");
                    return;
                }
                _solvedTokens.Add(replay);
                DA.SetData(0, new ImageTokenGoo(replay));
                DA.SetData(1, replay.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, replay.EstimatedCostUsd is { } fc ? $"${fc:0.000}" : string.Empty);
                DA.SetData(3, replay.StatusWithProvider("Frozen"));
                EmitLayers(DA, replay);
                return;
            }

            if (maskGoo != null && TryExtractMediaToken(maskGoo, out var maskTok) && maskTok != null)
            {
                const string maskErr = "Explicit Mask input is not yet supported by Rook image endpoints; omit Mask or wire as Reference.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, maskErr);
                SetNodeError(null, "Mask unsupported");
                DA.SetData(3, maskErr);
                return;
            }

            var refs = new List<MediaToken>();
            foreach (var goo in refGoos)
            {
                if (TryExtractMediaToken(goo, out var tok) && tok != null)
                    refs.Add(tok);
            }

            // Connected-but-empty Reference must not silently convert an I2I edit into T2I.
            if (Params.Input[2].SourceCount > 0 && refs.Count == 0)
            {
                const string refErr = "Reference wire is connected but produced no image. Refusing to fall back to text-to-image.";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, refErr);
                SetNodeError(null, "Missing Reference");
                DA.SetData(3, refErr);
                return;
            }

            // Standard image endpoints require role == "image"; fail preflight before paying for upstream video.
            if (refs.Any(r => !string.Equals(r.Role, "image", StringComparison.Ordinal)))
            {
                const string roleErr = "Image Generate requires 'image'-role inputs (video 'end_frame' tokens are for Video StartFrame/EndFrame chaining).";
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, roleErr);
                SetNodeError(null, "Unsupported ref role");
                DA.SetData(3, roleErr);
                return;
            }

            var rawModel = string.IsNullOrWhiteSpace(model) ? "auto" : model.Trim();
            string resolvedModel = ResolveEffectiveModel(model, refs.Count > 0);
            _solvedContexts.Add(new ImageSolveContext(
                resolvedModel,
                refs.Count > 0,
                rawModel,
                string.IsNullOrWhiteSpace(aspectRatio) ? null : aspectRatio!.Trim(),
                string.IsNullOrWhiteSpace(resolution) ? null : resolution!.Trim()));
            bool isPromptless = RookMediaHttpClient.IsPromptlessImageModel(resolvedModel);
            bool isLayers = RookMediaHttpClient.IsLayerDecomposition(resolvedModel);
            string? optionError = transparent && !RookMediaHttpClient.IsNanoBanana3(resolvedModel)
                ? "Transparent requires the nano-banana-3 generation or edit model."
                : numLayers.HasValue && (!isLayers || numLayers is < 3 or > 6)
                    ? "NumLayers requires nano-banana-3-layer-decomposition and a count from 3 to 6."
                    : isLayers && refs.Count != 1 ? "Layer decomposition requires exactly one Reference image." : null;
            if (optionError != null)
            {
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, optionError);
                SetNodeError(null, "Invalid image options");
                DA.SetData(3, optionError);
                return;
            }

            aspectRatio = string.IsNullOrWhiteSpace(aspectRatio) ? null : aspectRatio!.Trim();
            resolution = string.IsNullOrWhiteSpace(resolution) ? null : resolution!.Trim();

            string effectivePrompt = prompt?.Trim() ?? string.Empty;
            if (isPromptless)
            {
                if (refs.Count == 0)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Model '{resolvedModel}' requires a Reference source image.");
                    return;
                }
                if (!string.IsNullOrEmpty(effectivePrompt))
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Prompt is ignored by '{resolvedModel}' and excluded from request payload and cache key.");
                    effectivePrompt = string.Empty;
                }
                if (aspectRatio != null)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"AspectRatio is ignored by '{resolvedModel}' and excluded from request payload and cache key.");
                    aspectRatio = null;
                }
            }
            else if (!isLayers && string.IsNullOrWhiteSpace(effectivePrompt))
            {
                return;
            }

            if (string.Equals(resolvedModel, "fal-ai/flux-2", StringComparison.Ordinal))
            {
                try
                {
                    RookMediaHttpClient.MapFlux2ImageSize(aspectRatio);
                }
                catch (RookMediaClientException ex)
                {
                    HasValidationError = true;
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                    SetNodeError(null, "Unsupported AspectRatio");
                    DA.SetData(3, ex.Message);
                    return;
                }
                if (resolution != null)
                {
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, "Resolution is ignored by fal-ai/flux-2 (uses AspectRatio -> image_size).");
                    resolution = null;
                }
            }

            bool supportsSeed = resolvedModel is "fal-ai/flux-2" or "nano-banana-3" or "nano-banana-3-layer-decomposition"
                or "google/nano-banana-3" or "google/nano-banana-3/layer-decomposition";
            int? effectiveSeed = (hasSeed && supportsSeed) ? seedVal : null;
            if (hasSeed && !supportsSeed)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Remark, $"Seed is ignored by standard model '{resolvedModel}' and excluded from its cache key.");
            }

            MediaToken? inputToken = refs.Count > 0 ? refs[0] : null;
            var extraRefs = refs.Count > 1 ? refs.Skip(1).ToList() : new List<MediaToken>();

            var upstreamList = new List<MediaToken?>();
            if (inputToken != null) upstreamList.Add(inputToken);
            upstreamList.AddRange(extraRefs);

            var recipeParams = new Dictionary<string, object?>
            {
                ["prompt"] = effectivePrompt,
                ["model"] = resolvedModel,
                ["aspect_ratio"] = aspectRatio,
                ["resolution"] = resolution,
                ["seed"] = effectiveSeed,
            };
            // Leave existing recipe hashes untouched when the new controls are unused.
            if (transparent) recipeParams["transparent"] = true;
            if (numLayers.HasValue) recipeParams["num_layers"] = numLayers.Value;
            var recipeHash = RecipeHasher.Compute("image_generate", recipeParams, upstreamList);
            var legacyV1Hash = upstreamList.Count == 0
                ? RecipeHasher.ComputeLegacyV1("image_generate", recipeParams, upstreamList)
                : null;

            var (parentSig, allMaterialized) = ResolveInputParentSignature(upstreamList);
            var materializedCacheKey = RecipeHasher.ComputeMaterializedCacheKey(recipeHash, parentSig);

            RuntimeState.ModelBadge = resolvedModel;

            if (allMaterialized
                && TryGetValidatedCachedEntry(recipeHash, materializedCacheKey, parentSig, allowLegacyUnparentedHit: upstreamList.Count == 0, out var cached, legacyV1Hash)
                && cached != null)
            {
                var hitToken = cached.Token with { RecipeHash = recipeHash, ExpectedCacheKey = null };
                _solvedTokens.Add(hitToken);
                _positionalTokens.Add(hitToken);
                DA.SetData(0, new ImageTokenGoo(hitToken));
                DA.SetData(1, hitToken.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, hitToken.EstimatedCostUsd is { } c ? $"${c:0.000}" : string.Empty);
                DA.SetData(3, hitToken.StatusWithProvider(IsFrozen ? "Frozen" : "Cached"));
                EmitLayers(DA, hitToken);
                return;
            }

            var spec = new PendingImageSpec(recipeHash, materializedCacheKey, parentSig, effectivePrompt, resolvedModel, resolution, aspectRatio, effectiveSeed, inputToken, extraRefs, transparent, numLayers, legacyV1Hash);
            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            _estimateCache.TryGetValue(materializedCacheKey, out var cachedEstimate);

            var planned = new MediaToken(
                MediaKind.Image,
                recipeHash,
                ModelId: resolvedModel,
                EstimatedCostUsd: cachedEstimate,
                Summary: "Unmaterialized",
                ExpectedCacheKey: materializedCacheKey);
            _solvedTokens.Add(planned);
            _positionalTokens.Add(null);

            DA.SetData(0, new ImageTokenGoo(planned));
            DA.SetData(1, string.Empty);
            DA.SetData(2, cachedEstimate is { } ec ? $"~${ec:0.000}" : string.Empty);
            DA.SetData(3, IsFrozen ? "Frozen" : "Stale (click Run)");
            if (isLayers) EmitLayers(DA, planned, numLayers ?? 4);

            ScheduleEstimateIfNeeded(spec);
        }

        private static void EmitLayers(IGH_DataAccess da, MediaToken token, int? plannedCount = null)
        {
            if (plannedCount == null && !token.HasRole("layer_1")) return;
            var layers = new List<ImageTokenGoo> { new(token) };
            for (int i = 1; i < (plannedCount ?? 6); i++)
            {
                string role = $"layer_{i}";
                if (plannedCount == null && !token.HasRole(role)) break;
                layers.Add(new ImageTokenGoo(token.WithRole(role)));
            }
            da.SetDataList(4, layers);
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
                .SelectMany(s => new[] { s.InputToken }.Concat(s.ReferenceTokens))
                .Where(t => t != null && !t.IsMaterialized)
                .Select(t => t!.GetPlannedCacheLookupKey())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        private List<PendingImageSpec> SelectSpecs(IReadOnlySet<string>? requiredOutputKeys)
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
                if (_estimateCache.TryGetValue(selected[i].MaterializedCacheKey, out var est) && est.HasValue)
                {
                    selected[i] = selected[i] with { PlannedMaximumUsd = est.Value };
                    cost += est.Value;
                }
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

        private void ScheduleEstimateIfNeeded(PendingImageSpec spec)
        {
            if (_estimateCache.ContainsKey(spec.MaterializedCacheKey))
                return;
            if (spec.InputToken is { IsMaterialized: false } || spec.ReferenceTokens.Any(r => !r.IsMaterialized))
                return;

            if (!_estimateCache.TryAdd(spec.MaterializedCacheKey, null))
                return;

            _ = Task.Run(async () =>
            {
                try
                {
                    var est = await MediaClient.EstimateImageAsync(new ImageEstimateRequestDto(
                        Model: spec.Model,
                        Prompt: spec.Prompt,
                        Resolution: spec.Resolution,
                        AspectRatio: spec.AspectRatio,
                        Seed: spec.Seed,
                        Transparent: spec.Transparent,
                        NumLayers: spec.NumLayers,
                        InputImage: ToRefDto(spec.InputToken),
                        ReferenceImages: spec.ReferenceTokens.Select(ToRefDto).Where(r => r != null).Cast<ArtifactRefDto>().ToList())).ConfigureAwait(false);

                    if (est.Supported
                        && (est.MaximumEstimatedCostUsd ?? est.DollarsUsd) is { } cost
                        && _estimateCache.TryUpdate(spec.MaterializedCacheKey, cost, null))
                    {
                        UiDispatcher(() =>
                        {
                            if (!IsDisposed
                                && RuntimeState.Phase is MediaNodePhase.Stale or MediaNodePhase.Running
                                && _pendingSpecs.Any(s => string.Equals(s.MaterializedCacheKey, spec.MaterializedCacheKey, StringComparison.Ordinal)))
                            {
                                RuntimeState.EstimatedCostUsd = EstimatedPendingCostUsd;
                                NotifyStatusStripStateChanged();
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
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        protected override Task CancelServerJobAsync(Guid jobId, CancellationToken ct)
            => MediaClient.CancelImageJobAsync(jobId, ct);

        private async Task ExecuteSnapshotAsync(List<PendingImageSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0)
                return;

            PublishRuntimeStatus(MediaNodePhase.Running, RuntimeState.StatusText);

            for (int i = 0; i < specs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var spec = specs[i];
                var inputRef = ResolveLatestArtifactRef(spec.InputToken);
                var refDtos = spec.ReferenceTokens.Select(ResolveLatestArtifactRef).Where(r => r != null).Cast<ArtifactRefDto>().ToList();

                var parentParts = new List<(Guid? ArtifactId, string? Role)>();
                if (spec.InputToken != null)
                    parentParts.Add((inputRef?.ArtifactId, inputRef?.Role));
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

                    PublishRuntimeStatus(MediaNodePhase.Running, specs.Count > 1 ? $"Running {i + 1}/{specs.Count}..." : "Generating...");

                    var estimate = await MediaClient.EstimateImageAsync(new ImageEstimateRequestDto(
                        Model: spec.Model,
                        Prompt: spec.Prompt,
                        Resolution: spec.Resolution,
                        AspectRatio: spec.AspectRatio,
                        Seed: spec.Seed,
                        Transparent: spec.Transparent,
                        NumLayers: spec.NumLayers,
                        InputImage: inputRef,
                        ReferenceImages: refDtos), ct).ConfigureAwait(false);

                    decimal? quotedCost = estimate.MaximumEstimatedCostUsd ?? estimate.DollarsUsd;
                    if (quotedCost.HasValue)
                    {
                        _estimateCache[actualCacheKey] = quotedCost;
                        _estimateCache[spec.MaterializedCacheKey] = quotedCost;
                        DispatchOnUiThreadOrInline(() =>
                        {
                            if (!IsDisposed && _pendingSpecs.Any(s => string.Equals(s.MaterializedCacheKey, spec.MaterializedCacheKey, StringComparison.Ordinal)))
                            {
                                RuntimeState.EstimatedCostUsd = EstimatedPendingCostUsd;
                                NotifyStatusStripStateChanged();
                            }
                        });
                    }
                    estimate.EnsureWithinPlan(spec.PlannedMaximumUsd);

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
                        submit = await MediaClient.StartImageJobAsync(new ImageJobStartRequestDto(
                            Model: spec.Model,
                            Prompt: spec.Prompt,
                            Resolution: spec.Resolution,
                            AspectRatio: spec.AspectRatio,
                            Seed: spec.Seed,
                            Transparent: spec.Transparent,
                            NumLayers: spec.NumLayers,
                            InputImage: inputRef,
                            ReferenceImages: refDtos,
                            QuoteFingerprint: estimate.QuoteFingerprint,
                            MaxEstimatedCostUsd: quotedCost), submitCts.Token).ConfigureAwait(false);
                    }

                    SetActiveJobId(submit.JobId);
                    try
                    {
                        var resultArtifactId = await PollUntilCompleteAsync(submit.JobId, ct).ConfigureAwait(false);
                        var envelope = await MediaClient.GetArtifactAsync(resultArtifactId, ct).ConfigureAwait(false);

                        var token = MediaToken.FromArtifactEnvelope(
                            envelope,
                            MediaKind.Image,
                            spec.RecipeHash,
                            primaryRole: "image",
                            modelId: spec.Model,
                            estimatedCostUsd: quotedCost,
                            summary: !string.IsNullOrEmpty(spec.Prompt)
                                ? (spec.Prompt.Length > 40 ? spec.Prompt[..37] + "..." : spec.Prompt)
                                : spec.Model);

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

            PublishRuntimeStatus(MediaNodePhase.Cached, "Complete");
        }

        private async Task<Guid> PollUntilCompleteAsync(Guid jobId, CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var status = await MediaClient.GetImageJobStatusAsync(jobId, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(status.Message))
                    PublishRuntimeStatus(null, ShortError(status.Message!));

                if (status.IsTerminal)
                {
                    if (!status.IsSuccess)
                        throw new RookMediaClientException(status.ErrorMessage ?? $"Image job ended in state '{status.State}'.");

                    if (status.ResultArtifactId is { } id && id != Guid.Empty)
                        return id;

                    var result = await MediaClient.GetImageJobResultAsync(jobId, ct).ConfigureAwait(false);
                    return result.ResultArtifactId;
                }

                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
        }

        private ArtifactRefDto? ResolveLatestArtifactRef(MediaToken? token)
        {
            if (token == null) return null;
            if (token.IsMaterialized) return ToRefDto(token);
            if (CacheStore.TryGetForExecution(token.GetPlannedCacheLookupKey(), out var cached) && cached?.Token.IsMaterialized == true)
            {
                var resolved = cached.Token.WithRole(token.Role);
                return ToRefDto(resolved);
            }
            throw new InvalidOperationException($"Upstream token '{token.Summary ?? token.RecipeHash[..8]}' is not materialized yet.");
        }

        private static ArtifactRefDto? ToRefDto(MediaToken? token)
        {
            if (token == null || !token.IsMaterialized) return null;
            var role = string.IsNullOrWhiteSpace(token.Role) ? "image" : token.Role;
            return new ArtifactRefDto(token.ArtifactId!.Value, role);
        }
    }
}
