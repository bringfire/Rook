using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class ContactSheetComponent : MediaComponentBase
    {
        private sealed record PendingSheetSpec(
            string RecipeHash,
            string MaterializedCacheKey,
            string ParentSignature,
            IReadOnlyList<MediaToken> Images,
            int Columns,
            IReadOnlyList<string?> Labels,
            int Padding,
            int CellWidth);

        private readonly List<PendingSheetSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly List<string> _consumedUpstreamHashes = new();
        private readonly PreviewSlotCoordinator _previewCoordinator = new(maxConcurrency: 2);
        private readonly ConcurrentDictionary<int, string> _activePreviewSlotKeys = new();
        private readonly ConcurrentDictionary<string, string> _failedPreviewKeys = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<int, Task> _previewTasksBySlot = new();
        private int _slotCounter;
        private int _frozenReplayIndex;

        public ContactSheetComponent()
            : base(
                "Rook Contact Sheet",
                "RookContactSheet",
                "Builds a high-resolution labeled grid contact sheet locally from ImageTokens.",
                "Compose")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000017");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.ContactSheet();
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
                foreach (var img in s.Images)
                {
                    if (!img.IsMaterialized)
                        set.Add(img.GetPlannedCacheLookupKey());
                }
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

        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to build sheet";

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Images", "Imgs", "List of input ImageTokens to arrange on the sheet.", GH_ParamAccess.list);
            pManager.AddIntegerParameter("Columns", "Cols", "Number of grid columns (>= 1).", GH_ParamAccess.item, 3);
            pManager.AddTextParameter("Labels", "Labels", "Optional per-cell labels (matched by index).", GH_ParamAccess.list);
            pManager[2].Optional = true;
            pManager.AddIntegerParameter("Padding", "Pad", "Spacing in pixels around and between cells (>= 0).", GH_ParamAccess.item, 12);
            pManager.AddIntegerParameter("CellWidth", "CellW", "Target width of each grid cell in pixels (32..4096; total sheet <= 4096 px).", GH_ParamAccess.item, 512);
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to cascade & import contact sheet.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Freeze cached contact sheet.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Contact sheet ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once imported.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Contact sheet status.", GH_ParamAccess.item);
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
            var imgGoos = new List<IGH_Goo>();
            int columns = 3;
            var labelInputs = new List<string>();
            int padding = 12;
            int cellWidth = 512;
            bool run = false;
            bool freezeInput = false;

            if (!DA.GetDataList(0, imgGoos) || imgGoos.Count == 0)
            {
                DA.SetData(2, "No images");
                return;
            }

            DA.GetData(1, ref columns);
            DA.GetDataList(2, labelInputs);
            DA.GetData(3, ref padding);
            DA.GetData(4, ref cellWidth);
            DA.GetData(5, ref run);
            DA.GetData(6, ref freezeInput);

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

            var tokens = new List<MediaToken>(imgGoos.Count);
            var alignedLabels = new List<string?>(imgGoos.Count);
            for (int i = 0; i < imgGoos.Count; i++)
            {
                if (TryExtractMediaToken(imgGoos[i], out var tok) && tok != null)
                {
                    tokens.Add(tok);
                    alignedLabels.Add(i < labelInputs.Count && !string.IsNullOrWhiteSpace(labelInputs[i])
                        ? labelInputs[i].Trim()
                        : null);
                    if (!tok.IsMaterialized)
                        _consumedUpstreamHashes.Add(tok.GetPlannedCacheLookupKey());
                }
            }

            if (tokens.Count == 0)
            {
                InvalidatePreviewSlot(slotIndex);
                DA.SetData(2, "No valid ImageTokens");
                return;
            }

            try
            {
                if (columns < 1)
                    throw new ArgumentOutOfRangeException(nameof(columns), "Columns must be >= 1.");
                if (padding < 0)
                    throw new ArgumentOutOfRangeException(nameof(padding), "Padding must be >= 0.");
                if (cellWidth < 32)
                    throw new ArgumentOutOfRangeException(nameof(cellWidth), "CellWidth must be >= 32 px.");

                int effectiveCols = Math.Min(columns, tokens.Count);
                long estW = (long)padding + (long)effectiveCols * cellWidth + (long)effectiveCols * padding;
                if (estW > ImageCodecHelper.MaxCanvasEdgePx)
                    throw new ArgumentOutOfRangeException(nameof(cellWidth), $"Sheet width ({estW} px) exceeds {ImageCodecHelper.MaxCanvasEdgePx} px ceiling.");

                // Validate distinct parent lineage limit early if all inputs are materialized.
                ImageCodecHelper.ValidateAndDeduplicateParentIds(tokens.Select(t => t.ArtifactId));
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

            // Preserve repeated cells and exact cell order in RecipeHash.
            var recipeHash = RecipeHasher.Compute("contact_sheet", new Dictionary<string, object?>
            {
                ["columns"] = columns,
                ["padding"] = padding,
                ["cell_width"] = cellWidth,
                ["labels"] = alignedLabels,
            }, tokens);

            var (parentSig, allMaterialized) = ResolveInputParentSignature(tokens);
            var materializedCacheKey = RecipeHasher.ComputeMaterializedCacheKey(recipeHash, parentSig);

            RuntimeState.ModelBadge = $"{tokens.Count} imgs ({columns} cols)";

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

            var spec = new PendingSheetSpec(recipeHash, materializedCacheKey, parentSig, tokens, columns, alignedLabels, padding, cellWidth);
            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var previewPath = GetTempPreviewPath(materializedCacheKey);
            var existingPreview = File.Exists(previewPath) ? previewPath : null;

            var planned = new MediaToken(
                MediaKind.Image,
                recipeHash,
                Role: "image",
                ArtifactKind: "contact_sheet",
                FilePath: existingPreview,
                PreviewImagePath: existingPreview,
                Summary: $"Contact Sheet ({tokens.Count} cells)",
                ExpectedCacheKey: materializedCacheKey);
            _solvedTokens.Add(planned);
            _positionalTokens.Add(planned);

            _activePreviewSlotKeys[slotIndex] = materializedCacheKey;

            string statusOut = "Preview (click Run to import)";
            if (_failedPreviewKeys.TryGetValue(materializedCacheKey, out var priorPreviewError))
            {
                _previewCoordinator.CancelSlot(slotIndex);
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, priorPreviewError);
                statusOut = ShortError(priorPreviewError);
            }
            else if (existingPreview == null && tokens.All(HasResolvableSource))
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

        private void ScheduleOffThreadPreview(int slotIndex, PendingSheetSpec spec, string previewPath)
        {
            _previewTasksBySlot[slotIndex] = _previewCoordinator.ScheduleAsync(
                slotIndex,
                async (ct, isCurrent) =>
                {
                    var pngBytes = await RenderSheetPngAsync(spec, ct).ConfigureAwait(false);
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

        private async Task ExecuteSnapshotAsync(List<PendingSheetSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            _failedPreviewKeys.Clear();
            PublishRuntimeStatus(MediaNodePhase.Running, "Building sheet...");

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();
                var (resolvedPaths, resolvedParentIds, actualParentSig) = await ResolveSheetInputsAsync(spec, ct).ConfigureAwait(false);
                var actualCacheKey = RecipeHasher.ComputeMaterializedCacheKey(spec.RecipeHash, actualParentSig);

                await CacheStore.RunCoalescedAsync(actualCacheKey, async () =>
                {
                    if (CacheStore.TryGet(actualCacheKey, out var existing) && existing != null)
                    {
                        if (!string.Equals(spec.MaterializedCacheKey, actualCacheKey, StringComparison.Ordinal))
                            CacheStore.PutTransientAlias(spec.MaterializedCacheKey, existing.Token, actualParentSig);
                        return;
                    }

                    var (pngBytes, distinctParents) = RenderSheetFromResolved(spec, resolvedPaths, resolvedParentIds, ct);
                    ct.ThrowIfCancellationRequested();

                    var envelope = await MediaClient.ImportImageArtifactAsync(
                        pngBytes,
                        kind: "imported_image",
                        role: "image",
                        parentIds: distinctParents,
                        metadata: new Dictionary<string, object?>
                        {
                            ["source"] = "gh_contact_sheet",
                            ["columns"] = spec.Columns,
                            ["cell_count"] = spec.Images.Count,
                            ["cell_width"] = spec.CellWidth,
                        },
                        ct: ct).ConfigureAwait(false);

                    var token = MediaToken.FromArtifactEnvelope(
                        envelope,
                        MediaKind.Image,
                        spec.RecipeHash,
                        primaryRole: "image",
                        summary: $"Contact Sheet ({spec.Images.Count} cells)");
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

            PublishRuntimeStatus(MediaNodePhase.Cached, "Sheet Ready");
        }

        private async Task<byte[]> RenderSheetPngAsync(PendingSheetSpec spec, CancellationToken ct)
        {
            var (resolvedPaths, resolvedParentIds, _) = await ResolveSheetInputsAsync(spec, ct).ConfigureAwait(false);
            var (png, _) = RenderSheetFromResolved(spec, resolvedPaths, resolvedParentIds, ct);
            return png;
        }

        private async Task<(List<string> Paths, List<Guid?> ParentIds, string ParentSignature)> ResolveSheetInputsAsync(
            PendingSheetSpec spec,
            CancellationToken ct)
        {
            var resolvedPaths = new List<string>(spec.Images.Count);
            var resolvedParentIds = new List<Guid?>(spec.Images.Count);
            var sigParts = new List<(Guid? ArtifactId, string? Role)>(spec.Images.Count);

            foreach (var imgTok in spec.Images)
            {
                ct.ThrowIfCancellationRequested();
                var resolved = await MediaBlobResolver.ResolveMediaInputAsync(imgTok, MediaClient, CacheStore, ct).ConfigureAwait(false);
                resolvedPaths.Add(resolved.BlobPath);
                resolvedParentIds.Add(resolved.ArtifactId);
                sigParts.Add((resolved.ArtifactId, resolved.Role));
            }

            return (resolvedPaths, resolvedParentIds, RecipeHasher.ComputeParentSignature(sigParts));
        }

        private static (byte[] PngBytes, List<Guid> DistinctParents) RenderSheetFromResolved(
            PendingSheetSpec spec,
            List<string> resolvedPaths,
            List<Guid?> resolvedParentIds,
            CancellationToken ct)
        {
            var distinctParents = ImageCodecHelper.ValidateAndDeduplicateParentIds(resolvedParentIds);
            ct.ThrowIfCancellationRequested();

            using var sheet = ContactSheetBuilder.BuildFromPaths(resolvedPaths, spec.Labels, spec.Columns, spec.Padding, spec.CellWidth, ct);
            return (ImageCodecHelper.EncodePngWithSizeLimit(sheet), distinctParents);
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
            var dir = Path.Combine(Path.GetTempPath(), "rook", "gh-sheet-previews");
            return Path.Combine(dir, hash[..Math.Min(24, hash.Length)] + ".png");
        }
    }
}
