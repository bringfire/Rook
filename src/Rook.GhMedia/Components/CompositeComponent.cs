using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class CompositeComponent : MediaComponentBase
    {
        private sealed record PendingCompositeSpec(
            string RecipeHash,
            string MaterializedCacheKey,
            string ParentSignature,
            MediaToken Base,
            MediaToken Overlay,
            MediaToken? Mask,
            CompositeBlendMode BlendMode,
            double Opacity,
            CompositeFitMode FitMode);

        private readonly List<PendingCompositeSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly List<string> _consumedUpstreamHashes = new();
        private readonly PreviewSlotCoordinator _previewCoordinator = new(maxConcurrency: 2);
        private readonly ConcurrentDictionary<int, string> _activePreviewSlotKeys = new();
        private readonly ConcurrentDictionary<string, string> _failedPreviewKeys = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, Task> _previewTasksBySlot = new();
        private int _slotCounter;
        private int _frozenReplayIndex;

        public CompositeComponent()
            : base(
                "Rook Composite",
                "RookComposite",
                "Composites Base + Overlay with optional Rec. 709 Mask locally (Normal, Multiply, Screen, Overlay, SplitAB).",
                "Compose")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000016");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.Composite();
        protected override IReadOnlyCollection<string>? ConsumedUpstreamRecipeHashes => _consumedUpstreamHashes;

        public override IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null)
        {
            if (requiredOutputKeys == null)
                return _consumedUpstreamHashes;

            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in _pendingSpecs)
            {
                if (!requiredOutputKeys.Contains(s.MaterializedCacheKey))
                    continue;
                if (!s.Base.IsMaterialized) set.Add(s.Base.GetPlannedCacheLookupKey());
                if (!s.Overlay.IsMaterialized) set.Add(s.Overlay.GetPlannedCacheLookupKey());
                if (s.Mask != null && !s.Mask.IsMaterialized) set.Add(s.Mask.GetPlannedCacheLookupKey());
            }
            return set;
        }

        internal Task FlushPreviewsForTestAsync()
            => Task.WhenAll(_previewTasksBySlot.Values.ToArray());

        public override void RemovedFromDocument(GH_Document document)
        {
            _previewCoordinator.Dispose();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
                _previewCoordinator.Dispose();
            base.DocumentContextChanged(document, context);
        }

        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to composite";

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            RookComponentPickerMenu.AppendSimpleStringChoiceMenus(
                menu,
                this,
                (Params.Input[3], "BlendMode", new[] { "Normal", "Multiply", "Screen", "Overlay", "SplitAB" }),
                (Params.Input[5], "FitMode", new[] { "Cover", "Stretch", "Contain" }));
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Base", "Base", "Base ImageToken defining output dimensions.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Overlay", "Overlay", "Overlay ImageToken fitted onto Base.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Mask", "Mask", "Optional grayscale/alpha Mask token (luminance * alpha; ignored for SplitAB).", GH_ParamAccess.item);
            pManager[2].Optional = true;
            pManager.AddTextParameter("BlendMode", "Mode", "Normal, Multiply, Screen, Overlay, or SplitAB.", GH_ParamAccess.item, "Normal");
            pManager.AddNumberParameter("Opacity", "Opacity", "Overlay opacity or SplitAB wipe fraction in [0..1].", GH_ParamAccess.item, 1.0);
            pManager.AddTextParameter("FitMode", "Fit", "Cover (default), Stretch, or Contain.", GH_ParamAccess.item, "Cover");
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to cascade & import composite.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Freeze cached composite.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Composited ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once imported.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Composite status.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _consumedUpstreamHashes.Clear();
            _slotCounter = 0;
            _frozenReplayIndex = 0;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            IGH_Goo? baseGoo = null;
            IGH_Goo? ovGoo = null;
            IGH_Goo? maskGoo = null;
            string blendRaw = "Normal";
            double opacity = 1.0;
            string fitRaw = "Cover";
            bool run = false;
            bool freezeInput = false;

            if (!DA.GetData(0, ref baseGoo) || !TryExtractMediaToken(baseGoo, out var baseTok) || baseTok == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Base image token is required.");
                DA.SetData(2, "Missing Base");
                return;
            }
            if (!DA.GetData(1, ref ovGoo) || !TryExtractMediaToken(ovGoo, out var ovTok) || ovTok == null)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Overlay image token is required.");
                DA.SetData(2, "Missing Overlay");
                return;
            }
            DA.GetData(2, ref maskGoo);
            TryExtractMediaToken(maskGoo, out var maskTok);

            DA.GetData(3, ref blendRaw);
            DA.GetData(4, ref opacity);
            DA.GetData(5, ref fitRaw);
            DA.GetData(6, ref run);
            DA.GetData(7, ref freezeInput);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);
            int slotIndex = _slotCounter++;

            if (IsFrozen && FrozenTokens.Count > 0)
            {
                InvalidatePreviewSlot(slotIndex);
                var idx = _frozenReplayIndex++;
                var replay = idx < FrozenTokens.Count ? FrozenTokens[idx] : null;
                if (replay == null)
                {
                    DA.SetData(2, "Frozen (no cached item for slot)");
                    return;
                }
                _solvedTokens.Add(replay);
                DA.SetData(0, new ImageTokenGoo(replay));
                DA.SetData(1, replay.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, "Frozen");
                return;
            }

            CompositeBlendMode blendMode;
            CompositeFitMode fitMode;
            try
            {
                blendMode = ImageCompositor.ParseBlendMode(blendRaw);
                if (blendMode == CompositeBlendMode.SplitAB)
                    maskTok = null;
                fitMode = ImageCompositor.ParseFitMode(fitRaw);
                if (!double.IsFinite(opacity))
                    throw new ArgumentException("Opacity must be finite.");
                opacity = Math.Clamp(opacity, 0.0, 1.0);
            }
            catch (Exception ex)
            {
                InvalidatePreviewSlot(slotIndex);
                _positionalTokens.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(ex.Message));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                DA.SetData(2, RuntimeState.StatusText);
                return;
            }

            if (!baseTok.IsMaterialized) _consumedUpstreamHashes.Add(baseTok.GetPlannedCacheLookupKey());
            if (!ovTok.IsMaterialized) _consumedUpstreamHashes.Add(ovTok.GetPlannedCacheLookupKey());
            if (maskTok != null && !maskTok.IsMaterialized) _consumedUpstreamHashes.Add(maskTok.GetPlannedCacheLookupKey());

            var recipeHash = RecipeHasher.Compute("composite", new Dictionary<string, object?>
            {
                ["blend_mode"] = blendMode.ToString(),
                ["opacity"] = opacity,
                ["fit_mode"] = fitMode.ToString(),
            }, new MediaToken?[] { baseTok, ovTok, maskTok });

            var (parentSig, allMaterialized) = ResolveInputParentSignature(new MediaToken?[] { baseTok, ovTok, maskTok });
            var materializedCacheKey = RecipeHasher.ComputeMaterializedCacheKey(recipeHash, parentSig);

            RuntimeState.ModelBadge = $"{blendMode} {opacity:0.##}";

            if (allMaterialized
                && TryGetValidatedCachedEntry(recipeHash, materializedCacheKey, parentSig, allowLegacyUnparentedHit: false, out var cached)
                && cached != null)
            {
                InvalidatePreviewSlot(slotIndex);
                var hitToken = cached.Token with { RecipeHash = recipeHash, ExpectedCacheKey = null };
                _solvedTokens.Add(hitToken);
                _positionalTokens.Add(hitToken);
                DA.SetData(0, new ImageTokenGoo(hitToken));
                DA.SetData(1, hitToken.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, "Cached");
                return;
            }

            var spec = new PendingCompositeSpec(recipeHash, materializedCacheKey, parentSig, baseTok, ovTok, maskTok, blendMode, opacity, fitMode);
            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var previewPath = GetTempPreviewPath(materializedCacheKey);
            var existingPreview = File.Exists(previewPath) ? previewPath : null;

            var planned = new MediaToken(
                MediaKind.Image,
                recipeHash,
                Role: "image",
                ArtifactKind: "composite",
                FilePath: existingPreview,
                PreviewImagePath: existingPreview,
                Summary: $"{blendMode} ({opacity:0.##})",
                ExpectedCacheKey: materializedCacheKey);
            _solvedTokens.Add(planned);
            _positionalTokens.Add(planned);

            _activePreviewSlotKeys[slotIndex] = materializedCacheKey;

            bool inputsHaveArtifactOrFile = HasResolvableSource(baseTok)
                && HasResolvableSource(ovTok)
                && (maskTok == null || HasResolvableSource(maskTok));
            string statusOut = "Preview (click Run to import)";
            if (_failedPreviewKeys.TryGetValue(materializedCacheKey, out var priorPreviewError))
            {
                _previewCoordinator.CancelSlot(slotIndex);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, priorPreviewError);
                statusOut = ShortError(priorPreviewError);
            }
            else if (existingPreview == null && inputsHaveArtifactOrFile)
            {
                ScheduleOffThreadPreview(slotIndex, spec, previewPath);
            }
            else
            {
                _previewCoordinator.CancelSlot(slotIndex);
            }

            DA.SetData(0, new ImageTokenGoo(planned));
            DA.SetData(1, string.Empty);
            DA.SetData(2, statusOut);
        }

        protected override void AfterSolveInstance()
        {
            _previewCoordinator.PruneTrailingSlots(_slotCounter);
            foreach (var k in _activePreviewSlotKeys.Keys.ToArray())
            {
                if (k >= _slotCounter)
                {
                    _activePreviewSlotKeys.TryRemove(k, out _);
                    _previewTasksBySlot.TryRemove(k, out _);
                }
            }
            var activeKeys = new HashSet<string>(_pendingSpecs.Select(s => s.MaterializedCacheKey), StringComparer.Ordinal);
            foreach (var failedKey in _failedPreviewKeys.Keys.ToArray())
            {
                if (!activeKeys.Contains(failedKey))
                    _failedPreviewKeys.TryRemove(failedKey, out _);
            }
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
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, LastErrorMessage);
                FinalizeRunPinAfterSolve();
                return;
            }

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

        protected override void OnDirectRunRequested()
            => _failedPreviewKeys.Clear();

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes
            => _pendingSpecs.Select(s => s.MaterializedCacheKey).ToArray();

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
        {
            var snapshot = _pendingSpecs.ToList();
            return ct => ExecuteSnapshotAsync(snapshot, ct);
        }

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var selected = requiredOutputKeys == null
                ? _pendingSpecs.ToList()
                : _pendingSpecs.Where(s => requiredOutputKeys.Contains(s.MaterializedCacheKey)).ToList();
            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, ct),
                selected.Count,
                0m,
                0,
                selected.Count > 0 ? string.Join("|", selected.Select(s => s.MaterializedCacheKey)) : null);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private void InvalidatePreviewSlot(int slotIndex)
        {
            _activePreviewSlotKeys.TryRemove(slotIndex, out _);
            _previewTasksBySlot.TryRemove(slotIndex, out _);
            _previewCoordinator.CancelSlot(slotIndex);
        }

        private void ScheduleOffThreadPreview(int slotIndex, PendingCompositeSpec spec, string previewPath)
        {
            _previewTasksBySlot[slotIndex] = _previewCoordinator.ScheduleAsync(
                slotIndex,
                async (ct, isCurrent) =>
                {
                    var pngBytes = await RenderCompositePngAsync(spec, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!isCurrent() || IsDisposed) return;

                    var dir = Path.GetDirectoryName(previewPath);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    var tmp = previewPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmp, pngBytes);
                    File.Move(tmp, previewPath, overwrite: true);

                    _failedPreviewKeys.TryRemove(spec.MaterializedCacheKey, out _);
                    if (isCurrent() && !IsDisposed)
                        SafeExpireSolution();
                },
                ex => PublishPreviewError(slotIndex, spec.MaterializedCacheKey, ex.Message));
        }

        private void PublishPreviewError(int slotIndex, string slotKey, string errorMessage)
        {
            DispatchOnUiThreadOrInline(() =>
            {
                if (IsDisposed)
                    return;
                if (!_activePreviewSlotKeys.TryGetValue(slotIndex, out var currentKey)
                    || !string.Equals(currentKey, slotKey, StringComparison.Ordinal))
                {
                    return;
                }

                _failedPreviewKeys[slotKey] = errorMessage;
                SetNodeError(GetCurrentFailureSignature(), ShortError(errorMessage));
                if (OnPingDocument() != null)
                    ExpireSolution(true);
            });
        }

        private async Task ExecuteSnapshotAsync(List<PendingCompositeSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            _failedPreviewKeys.Clear();
            PublishRuntimeStatus(MediaNodePhase.Running, "Compositing...");

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();
                var (resolvedBase, resolvedOv, resolvedMask, actualParentSig) = await ResolveCompositeInputsAsync(spec, ct).ConfigureAwait(false);
                var actualCacheKey = RecipeHasher.ComputeMaterializedCacheKey(spec.RecipeHash, actualParentSig);

                await CacheStore.RunCoalescedAsync(actualCacheKey, async () =>
                {
                    if (CacheStore.TryGet(actualCacheKey, out var existing) && existing != null)
                    {
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, existing.Token, actualParentSig);
                        return;
                    }

                    var (pngBytes, distinctParents) = RenderCompositeFromResolved(spec, resolvedBase, resolvedOv, resolvedMask, ct);
                    ct.ThrowIfCancellationRequested();

                    var envelope = await MediaClient.ImportImageArtifactAsync(
                        pngBytes,
                        kind: "imported_image",
                        role: "image",
                        parentIds: distinctParents,
                        metadata: new Dictionary<string, object?>
                        {
                            ["source"] = "gh_composite",
                            ["blend_mode"] = spec.BlendMode.ToString(),
                            ["opacity"] = spec.Opacity,
                            ["fit_mode"] = spec.FitMode.ToString(),
                        },
                        ct: ct).ConfigureAwait(false);

                    var token = MediaToken.FromArtifactEnvelope(
                        envelope,
                        MediaKind.Image,
                        spec.RecipeHash,
                        primaryRole: "image",
                        summary: $"{spec.BlendMode} ({spec.Opacity:0.##})");
                    CacheStore.Put(actualCacheKey, token, actualParentSig);
                    if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                        CacheStore.PutTransientAlias(spec.MaterializedCacheKey, token, actualParentSig);
                    CacheStore.Put(spec.RecipeHash, token, actualParentSig);
                }).ConfigureAwait(false);

                if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal)
                    && CacheStore.TryGet(actualCacheKey, out var scopedEntry)
                    && scopedEntry != null)
                {
                    CacheStore.PutTransientAlias(spec.MaterializedCacheKey, scopedEntry.Token, actualParentSig);
                }
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Composite Ready");
        }

        private async Task<byte[]> RenderCompositePngAsync(PendingCompositeSpec spec, CancellationToken ct)
        {
            var (resolvedBase, resolvedOv, resolvedMask, _) = await ResolveCompositeInputsAsync(spec, ct).ConfigureAwait(false);
            var (png, _) = RenderCompositeFromResolved(spec, resolvedBase, resolvedOv, resolvedMask, ct);
            return png;
        }

        private async Task<(ResolvedMediaInput Base, ResolvedMediaInput Overlay, ResolvedMediaInput? Mask, string ParentSignature)> ResolveCompositeInputsAsync(
            PendingCompositeSpec spec,
            CancellationToken ct)
        {
            var resolvedBase = await MediaBlobResolver.ResolveMediaInputAsync(spec.Base, MediaClient, CacheStore, ct).ConfigureAwait(false);
            var resolvedOv = await MediaBlobResolver.ResolveMediaInputAsync(spec.Overlay, MediaClient, CacheStore, ct).ConfigureAwait(false);
            ResolvedMediaInput? resolvedMask = spec.Mask != null
                ? await MediaBlobResolver.ResolveMediaInputAsync(spec.Mask, MediaClient, CacheStore, ct).ConfigureAwait(false)
                : null;

            var sig = RecipeHasher.ComputeParentSignature(new (Guid? ArtifactId, string? Role)[]
            {
                (resolvedBase.ArtifactId, resolvedBase.Role),
                (resolvedOv.ArtifactId, resolvedOv.Role),
                resolvedMask != null ? (resolvedMask.ArtifactId, resolvedMask.Role) : (null, "null"),
            });
            return (resolvedBase, resolvedOv, resolvedMask, sig);
        }

        private static (byte[] PngBytes, List<Guid> DistinctParents) RenderCompositeFromResolved(
            PendingCompositeSpec spec,
            ResolvedMediaInput resolvedBase,
            ResolvedMediaInput resolvedOv,
            ResolvedMediaInput? resolvedMask,
            CancellationToken ct)
        {
            var distinctParents = ImageCodecHelper.ValidateAndDeduplicateParentIds(
                new[] { resolvedBase.ArtifactId, resolvedOv.ArtifactId, resolvedMask?.ArtifactId });

            ct.ThrowIfCancellationRequested();

            // Probe Base dimensions first so oversized canvases fail before decoding Overlay or Mask.
            var (baseW, baseH) = ImageCodecHelper.ReadImageDimensions(resolvedBase.BlobPath);
            if (baseW <= 0 || baseH <= 0
                || baseW > ImageCodecHelper.MaxCanvasEdgePx
                || baseH > ImageCodecHelper.MaxCanvasEdgePx)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(resolvedBase),
                    $"Base dimensions {baseW}x{baseH} exceed {ImageCodecHelper.MaxCanvasEdgePx} px limit.");
            }

            using var baseBmp = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(resolvedBase.BlobPath);
            using var ovBmp = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(resolvedOv.BlobPath);
            using var maskBmp = resolvedMask != null ? ImageCodecHelper.DecodeFileTo32bppArgbBitmap(resolvedMask.BlobPath) : null;
            using var output = ImageCompositor.Composite(baseBmp, ovBmp, maskBmp, spec.BlendMode, spec.Opacity, spec.FitMode, ct);
            return (ImageCodecHelper.EncodePngWithSizeLimit(output), distinctParents);
        }

        private bool HasResolvableSource(MediaToken tok)
        {
            if (tok.ArtifactId is { } id && id != Guid.Empty)
                return true;
            if (!string.IsNullOrWhiteSpace(tok.FilePath) && File.Exists(tok.FilePath))
                return true;
            return CacheStore.TryGet(tok.GetPlannedCacheLookupKey(), out _);
        }

        private static string GetTempPreviewPath(string hash)
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook", "gh-composite-previews");
            return Path.Combine(dir, hash[..Math.Min(24, hash.Length)] + ".png");
        }
    }
}
