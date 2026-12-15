using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Undo;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;
using Rook.GhMedia.Video;

namespace Rook.GhMedia.Components
{
    public sealed class FrameExtractComponent : MediaComponentBase
    {
        private sealed record FrameExtractSpec(
            int SlotIndex,
            MediaToken VideoToken,
            VideoExtractMode Mode,
            double Position,
            string ModeName,
            string PlannedRecipeHash,
            string MaterializedCacheKey,
            string ParentSignature);

        private sealed record SlotDescriptor(
            int SlotIndex,
            MediaToken VideoToken,
            VideoExtractMode Mode,
            double Position,
            bool IsWarmCacheHit = false,
            double? CachedDurationSec = null);

        private sealed record FrozenFrameExtractSlot(
            MediaToken? Image,
            double TimeSec,
            int FrameIndex,
            double DurationSec);

        private sealed class ScrubUndoAction : GH_UndoAction
        {
            private readonly FrameExtractComponent _owner;
            private double _storedT;

            public ScrubUndoAction(FrameExtractComponent owner, double previousT)
            {
                _owner = owner;
                _storedT = previousT;
            }

            public override bool ExpiresSolution => true;

            protected override void Internal_Redo(GH_Document doc) => Swap();
            protected override void Internal_Undo(GH_Document doc) => Swap();

            private void Swap()
            {
                double next = _storedT;
                _storedT = _owner._interactivePlayheadT;
                _owner._interactivePlayheadT = next;
            }
        }

        private readonly List<FrameExtractSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly List<FrozenFrameExtractSlot?> _currentFrozenSlots = new();
        private readonly List<FrozenFrameExtractSlot?> _frozenExtractSlots = new();
        private readonly List<SlotDescriptor> _slotDescriptors = new();
        private readonly List<int> _displayedPageToSlotIndex = new();
        private readonly PreviewSlotCoordinator _previewCoordinator = new(2);

        private readonly Bitmap?[] _filmstripBitmaps = new Bitmap?[8];
        private string? _loadedFilmstripVideoKey;
        private int _filmstripVersion;
        private CancellationTokenSource? _scrubDebounceCts;

        private double _interactivePlayheadT;
        private double _displayDurationSec;
        private double? _displayFps;
        private int _slotIndex;
        private int _frozenReplayIndex;
        private volatile bool _suppressNextSolvePreviewDecode;

        internal Task? TestLastPreviewOrFilmstripTask { get; private set; }
        internal Task? TestLastDebouncePreviewTask { get; private set; }
        internal int TestPreviewDebounceDelayMs { get; set; } = 150;
        internal Action<double, double>? TestOnScrubUndoRecorded { get; set; }

        public FrameExtractComponent()
            : base(
                "Rook Frame Extract",
                "RookFrameExtract",
                "Extracts exact single frames from a VideoToken with an interactive canvas filmstrip scrubber and normalized, second, or frame-index addressing.",
                "Edit")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000019");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.FrameExtract();
        protected override (int MaxBytes, int MaxEdge)? StrictPreviewHeaderLimits => (FfmpegVideoService.MaxPreviewPngBytes, FfmpegVideoService.MaxPreviewEdgePx);

        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to extract";

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            RookComponentPickerMenu.AppendSimpleStringChoiceMenus(
                menu,
                this,
                (Params.Input[2], "Mode", new[] { "Normalized", "Seconds", "Frame" }));
        }

        public override void CreateAttributes()
        {
            if (m_attributes is MediaComponentAttributes prevMediaAttrs)
                prevMediaAttrs.CancelActiveInteraction(null);
            m_attributes = new FrameExtractAttributes(this);
            OnAttributesChanged();
            OnPingDocument()?.DestroyAttributeCache();
        }

        public bool IsParametricControlled => Params.Input.Count > 1 && Params.Input[1].SourceCount > 0;
        public double InteractivePlayheadT => _interactivePlayheadT;

        internal double EffectiveDisplayPlayheadNormalized
        {
            get
            {
                if (!IsParametricControlled)
                    return Math.Clamp(_interactivePlayheadT, 0.0, 1.0);

                var slot = GetSelectedSlotDescriptor();
                if (slot == null)
                    return _interactivePlayheadT;
                if (slot.Mode == VideoExtractMode.Normalized)
                    return Math.Clamp(slot.Position, 0.0, 1.0);
                if (slot.Mode == VideoExtractMode.Seconds && _displayDurationSec > 0)
                    return Math.Clamp(slot.Position / _displayDurationSec, 0.0, 1.0);
                if (slot.Mode == VideoExtractMode.Frame && _displayDurationSec > 0 && _displayFps is > 0)
                    return Math.Clamp((slot.Position / _displayFps.Value) / _displayDurationSec, 0.0, 1.0);
                return _interactivePlayheadT;
            }
        }

        internal IReadOnlyList<Bitmap?> GetFilmstripThumbsForUiThread() => _filmstripBitmaps;

        internal string BuildScrubReadoutText()
        {
            if (_displayDurationSec > 0)
            {
                double tSec = EffectiveDisplayPlayheadNormalized * _displayDurationSec;
                return $"{tSec.ToString("0.00", CultureInfo.InvariantCulture)}s / {_displayDurationSec.ToString("0.00", CultureInfo.InvariantCulture)}s";
            }
            return $"{(EffectiveDisplayPlayheadNormalized * 100.0).ToString("0", CultureInfo.InvariantCulture)}%";
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetDouble("RookMedia_InteractivePlayheadT", _interactivePlayheadT);
            var safeFrozen = _frozenExtractSlots
                .Select(s => s == null ? null : s with { Image = StripTokenPathsKeepRoleKeys(s.Image) })
                .ToList();
            writer.SetString("RookMedia_FrozenFrameSlotsJson", JsonSerializer.Serialize(safeFrozen));
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("RookMedia_InteractivePlayheadT"))
            {
                var val = reader.GetDouble("RookMedia_InteractivePlayheadT");
                _interactivePlayheadT = double.IsFinite(val) ? Math.Clamp(val, 0.0, 1.0) : 0.0;
            }

            if (reader.ItemExists("RookMedia_FrozenFrameSlotsJson"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<FrozenFrameExtractSlot?>>(reader.GetString("RookMedia_FrozenFrameSlotsJson"));
                    _frozenExtractSlots.Clear();
                    if (parsed != null)
                    {
                        foreach (var s in parsed)
                        {
                            _frozenExtractSlots.Add(s == null ? null : s with { Image = StripTokenPathsKeepRoleKeys(s.Image) });
                        }
                    }
                }
                catch
                {
                    _frozenExtractSlots.Clear();
                }
            }

            return base.Read(reader);
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            DisposeScrubberResources();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
                DisposeScrubberResources();
            base.DocumentContextChanged(document, context);
        }

        private void DisposeScrubberResources()
        {
            _scrubDebounceCts?.Cancel();
            _scrubDebounceCts?.Dispose();
            _scrubDebounceCts = null;
            _previewCoordinator.Dispose();
            Interlocked.Increment(ref _filmstripVersion);
            for (int i = 0; i < _filmstripBitmaps.Length; i++)
            {
                _filmstripBitmaps[i]?.Dispose();
                _filmstripBitmaps[i] = null;
            }
            _loadedFilmstripVideoKey = null;
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new VideoTokenParam(), "Video", "Vid", "Input VideoToken from RookLoadVideo or RookVideo.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Position", "Pos", "Optional parametric frame address. Overrides interactive canvas scrubber when wired.", GH_ParamAccess.item);
            pManager[1].Optional = true;
            pManager.AddTextParameter("Mode", "Mode", "Addressing mode: Normalized [0..1], Seconds, or Frame.", GH_ParamAccess.item, "Normalized");
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to import extracted PNG into ArtifactStore and run downstream.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock extracted ImageToken & scalar outputs cleanly across reloads.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Extracted full-resolution PNG ImageToken.", GH_ParamAccess.item);
            pManager.AddNumberParameter("TimeSec", "Time", "Exact extracted frame timestamp delta from clip start (seconds), or -1 before execution.", GH_ParamAccess.item);
            pManager.AddIntegerParameter("FrameIndex", "Frame", "Exact frame index in Frame mode / frame 0, or -1 otherwise.", GH_ParamAccess.item);
            pManager.AddNumberParameter("DurationSec", "Dur", "Source video duration in seconds (0 when pending upstream).", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once imported.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Extraction / scrubber status.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _currentFrozenSlots.Clear();
            _slotDescriptors.Clear();
            _displayedPageToSlotIndex.Clear();
            _slotIndex = 0;
            _frozenReplayIndex = 0;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            int slotIndex = _slotIndex++;

            MediaToken? videoTok = null;
            double posInput = 0.0;
            bool hasPosData = false;
            string modeRaw = "Normalized";
            bool run = false;
            bool freezeInput = false;

            if (!DA.GetData(0, ref videoTok)) videoTok = null;
            hasPosData = DA.GetData(1, ref posInput);
            DA.GetData(2, ref modeRaw);
            DA.GetData(3, ref run);
            DA.GetData(4, ref freezeInput);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (IsFrozen)
            {
                int fIdx = _frozenReplayIndex++;
                var fSlot = fIdx < _frozenExtractSlots.Count ? _frozenExtractSlots[fIdx] : null;
                if (fSlot?.Image != null)
                {
                    _solvedTokens.Add(fSlot.Image);
                    _displayedPageToSlotIndex.Add(slotIndex);
                    _slotDescriptors.Add(new SlotDescriptor(slotIndex, fSlot.Image, VideoExtractMode.Normalized, _interactivePlayheadT));
                    DA.SetData(0, new ImageTokenGoo(fSlot.Image));
                    DA.SetData(1, fSlot.TimeSec);
                    DA.SetData(2, fSlot.FrameIndex);
                    DA.SetData(3, fSlot.DurationSec);
                    DA.SetData(4, fSlot.Image.ArtifactId?.ToString("D") ?? string.Empty);
                    DA.SetData(5, "Frozen");
                }
                else if (fIdx < FrozenTokens.Count && FrozenTokens[fIdx] is { IsMaterialized: true } fallbackTok)
                {
                    _solvedTokens.Add(fallbackTok);
                    _displayedPageToSlotIndex.Add(slotIndex);
                    _slotDescriptors.Add(new SlotDescriptor(slotIndex, fallbackTok, VideoExtractMode.Normalized, _interactivePlayheadT));
                    DA.SetData(0, new ImageTokenGoo(fallbackTok));
                    DA.SetData(1, -1.0);
                    DA.SetData(2, -1);
                    DA.SetData(3, 0.0);
                    DA.SetData(4, fallbackTok.ArtifactId?.ToString("D") ?? string.Empty);
                    DA.SetData(5, "Frozen");
                }
                else
                {
                    DA.SetData(5, "Frozen (no cached item for slot)");
                }
                return;
            }

            bool invalidVideoRole = videoTok != null
                && videoTok.Kind == MediaKind.Video
                && !string.IsNullOrWhiteSpace(videoTok.Role)
                && !string.Equals(videoTok.Role, "video", StringComparison.OrdinalIgnoreCase);

            if (videoTok == null || videoTok.Kind != MediaKind.Video || invalidVideoRole)
            {
                _positionalTokens.Add(null);
                _currentFrozenSlots.Add(null);
                if (videoTok != null)
                {
                    HasValidationError = true;
                    var msg = invalidVideoRole
                        ? $"FrameExtract requires a VideoToken with role 'video', got role '{videoTok.Role}'."
                        : $"FrameExtract requires a VideoToken, got {videoTok.Kind}.";
                    SetNodeError(null, invalidVideoRole ? "Expected 'video' role" : "Expected VideoToken");
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, msg);
                }
                DA.SetData(5, videoTok == null ? "Waiting for Video" : (invalidVideoRole ? "Expected 'video' role" : "Expected VideoToken"));
                return;
            }

            if (string.IsNullOrWhiteSpace(videoTok.Role))
                videoTok = videoTok with { Role = "video" };

            if (!FfmpegVideoService.TryParseMode(modeRaw, out var mode, out var modeError))
            {
                _positionalTokens.Add(null);
                _currentFrozenSlots.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(modeError!));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, modeError!);
                DA.SetData(5, RuntimeState.StatusText);
                return;
            }

            double effectivePosition = hasPosData ? posInput : _interactivePlayheadT;
            VideoExtractMode effectiveMode = hasPosData ? mode : VideoExtractMode.Normalized;

            try
            {
                FfmpegVideoService.ValidatePositionArgument(effectiveMode, effectivePosition);
            }
            catch (Exception ex)
            {
                _positionalTokens.Add(null);
                _currentFrozenSlots.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(ex.Message));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                DA.SetData(5, RuntimeState.StatusText);
                return;
            }

            _slotDescriptors.Add(new SlotDescriptor(slotIndex, videoTok, effectiveMode, effectivePosition));

            var modeLabel = effectiveMode.ToString();
            var plannedHash = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?>
            {
                ["mode"] = modeLabel,
                ["pos"] = effectivePosition.ToString("R", CultureInfo.InvariantCulture),
            }, new[] { videoTok });

            var (parentSig, allMaterialized) = ResolveInputParentSignature(new MediaToken?[] { videoTok });
            var matCacheKey = RecipeHasher.ComputeMaterializedCacheKey(plannedHash, parentSig);

            RuntimeState.ModelBadge = effectiveMode == VideoExtractMode.Frame
                ? $"Frame {Math.Round(effectivePosition).ToString(CultureInfo.InvariantCulture)}"
                : effectiveMode == VideoExtractMode.Seconds
                    ? $"{effectivePosition.ToString("0.00", CultureInfo.InvariantCulture)}s"
                    : $"{(Math.Clamp(effectivePosition, 0.0, 1.0) * 100.0).ToString("0", CultureInfo.InvariantCulture)}%";

            if (allMaterialized
                && TryGetValidatedCachedEntry(plannedHash, matCacheKey, parentSig, allowLegacyUnparentedHit: false, out var cached)
                && cached != null)
            {
                ReadScalarsFromCacheEntry(cached.Metadata, out double cachedTimeSec, out int cachedFrameIdx, out double cachedDurSec);
                _slotDescriptors[_slotDescriptors.Count - 1] = new SlotDescriptor(
                    slotIndex,
                    videoTok,
                    effectiveMode,
                    effectivePosition,
                    IsWarmCacheHit: true,
                    CachedDurationSec: cachedDurSec > 0 ? cachedDurSec : null);

                var cachedTok = cached.Token;
                _solvedTokens.Add(cachedTok);
                _displayedPageToSlotIndex.Add(_slotDescriptors.Count - 1);
                _positionalTokens.Add(cachedTok);
                _currentFrozenSlots.Add(new FrozenFrameExtractSlot(cachedTok, cachedTimeSec, cachedFrameIdx, cachedDurSec));

                DA.SetData(0, new ImageTokenGoo(cachedTok));
                DA.SetData(1, cachedTimeSec);
                DA.SetData(2, cachedFrameIdx);
                DA.SetData(3, cachedDurSec);
                DA.SetData(4, cachedTok.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(5, "Cached");
                return;
            }

            // Uncached or waiting on upstream planned VideoToken / pending local verification:
            // NEVER early-return when FilePath / DurationSec are missing on planned upstream video!
            var spec = new FrameExtractSpec(
                slotIndex,
                videoTok,
                effectiveMode,
                effectivePosition,
                modeLabel,
                plannedHash,
                matCacheKey,
                parentSig);

            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var previewPath = TryFindLocalPreviewFramePath(videoTok, effectiveMode, effectivePosition);
            var plannedImg = new MediaToken(
                MediaKind.Image,
                plannedHash,
                ArtifactId: null,
                Role: "image",
                ArtifactKind: "imported_image",
                PreviewImagePath: previewPath,
                Summary: $"Frame ({RuntimeState.ModelBadge})",
                ExpectedCacheKey: matCacheKey);

            _solvedTokens.Add(plannedImg);
            _displayedPageToSlotIndex.Add(_slotDescriptors.Count - 1);
            _positionalTokens.Add(plannedImg);
            _currentFrozenSlots.Add(null);

            DA.SetData(0, new ImageTokenGoo(plannedImg));
            DA.SetData(1, -1.0);
            DA.SetData(2, -1);
            DA.SetData(3, 0.0);
            DA.SetData(4, string.Empty);
            DA.SetData(5, allMaterialized ? "Ready to extract (click Run)" : "Waiting on Video (click Run)");
        }

        protected override void AfterSolveInstance()
        {
            int clamped = RuntimeState.SetOutputTokens(_solvedTokens);
            OnSelectedPageChanged(clamped);

            if (!IsFrozen)
            {
                RecordPositionalTokensForFreeze(_positionalTokens);
                SyncFrozenExtractSlots();
            }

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

        public override void OnPageChanged(int clampedPage)
            => OnSelectedPageChanged(clampedPage);

        protected override bool ShouldAutoFetchArtifactThumbnail(MediaToken selected)
        {
            var desc = GetSelectedSlotDescriptor();
            if (IsFrozen || desc == null || desc.VideoToken.Kind != MediaKind.Video)
                return true;

            if (desc.IsWarmCacheHit)
            {
                // Let FrameExtractComponent exclusively own warm local fallback & full-res regeneration
                // so MediaComponentBase.GetArtifactAsync never races behind it under the same selection generation.
                var localFallback = TryFindLocalPreviewFramePath(desc.VideoToken, desc.Mode, desc.Position);
                if (!string.IsNullOrWhiteSpace(localFallback))
                    return false;
                if (!string.IsNullOrWhiteSpace(selected.FilePath) && File.Exists(selected.FilePath))
                    return false;
                return true;
            }

            bool ownedByFilmstrip = (desc.VideoToken.ArtifactId is { } aid && aid != Guid.Empty)
                || !string.IsNullOrWhiteSpace(desc.VideoToken.ContentSha256);
            return !ownedByFilmstrip;
        }

        private SlotDescriptor? GetSelectedSlotDescriptor()
        {
            if (_displayedPageToSlotIndex.Count == 0 || _slotDescriptors.Count == 0)
                return null;
            int page = Math.Clamp(RuntimeState.CurrentPageIndex, 0, _displayedPageToSlotIndex.Count - 1);
            int descIdx = _displayedPageToSlotIndex[page];
            return descIdx >= 0 && descIdx < _slotDescriptors.Count ? _slotDescriptors[descIdx] : null;
        }

        private static string ComputeVideoIdentityKey(MediaToken videoTok)
            => !string.IsNullOrWhiteSpace(videoTok.ContentSha256)
                ? videoTok.ContentSha256!
                : (videoTok.ArtifactId?.ToString("N") ?? videoTok.RecipeHash);

        private void ClearFilmstripUiStateLocked()
        {
            _displayDurationSec = 0.0;
            _displayFps = null;
            _loadedFilmstripVideoKey = null;
            for (int i = 0; i < _filmstripBitmaps.Length; i++)
            {
                _filmstripBitmaps[i]?.Dispose();
                _filmstripBitmaps[i] = null;
            }
        }

        private void OnSelectedPageChanged(int clampedPage)
        {
            // Unconditionally cancel older debounce + bump version on every selection change so stale completions cannot bleed across pages!
            Interlocked.Increment(ref _filmstripVersion);
            _scrubDebounceCts?.Cancel();
            _scrubDebounceCts?.Dispose();
            _scrubDebounceCts = null;

            _previewCoordinator.PruneTrailingSlots(Math.Max(1, _slotDescriptors.Count));
            var selectedToken = RuntimeState.SelectedToken;
            UpdatePreviewFromTokens(_solvedTokens);
            long selectionGen = RuntimeState.CurrentSelectionGeneration;

            var descriptor = GetSelectedSlotDescriptor();
            if (IsDisposed || selectedToken == null || descriptor == null)
            {
                ClearFilmstripUiStateLocked();
                return;
            }

            var targetVideoKey = ComputeVideoIdentityKey(descriptor.VideoToken);
            if (!string.Equals(_loadedFilmstripVideoKey, targetVideoKey, StringComparison.Ordinal))
            {
                ClearFilmstripUiStateLocked();
            }

            if (descriptor.CachedDurationSec is > 0)
            {
                _displayDurationSec = descriptor.CachedDurationSec.Value;
            }

            bool skipPreviewDecode = _suppressNextSolvePreviewDecode;
            _suppressNextSolvePreviewDecode = false;

            if (descriptor.IsWarmCacheHit)
            {
                // Warm cache hits reuse persisted timing and bounded scaled preview / filmstrip files without spawning FFmpeg.
                var localPreviewFallback = TryFindLocalPreviewFramePath(descriptor.VideoToken, descriptor.Mode, descriptor.Position);
                bool previewMissingOrOversize = string.IsNullOrWhiteSpace(selectedToken.PreviewImagePath)
                    || !File.Exists(selectedToken.PreviewImagePath)
                    || HeaderExceedsPreviewLimits(selectedToken.PreviewImagePath);

                bool needFallbackPreview = !string.IsNullOrWhiteSpace(localPreviewFallback) && previewMissingOrOversize;
                bool needRegenFromFullRes = previewMissingOrOversize
                    && string.IsNullOrWhiteSpace(localPreviewFallback)
                    && !string.IsNullOrWhiteSpace(selectedToken.FilePath)
                    && File.Exists(selectedToken.FilePath);

                if (needFallbackPreview && selectionGen == RuntimeState.CurrentSelectionGeneration)
                {
                    RuntimeState.EnsureThumbnailLoadedAsync(
                        localPreviewFallback,
                        UiDispatcher,
                        () => { if (!IsDisposed && selectionGen == RuntimeState.CurrentSelectionGeneration) OnDisplayExpired(false); },
                        contentIdentity: $"{MediaNodeRuntimeState.BuildPreviewContentIdentity(selectedToken)}|scaled",
                        strictMaxBytes: FfmpegVideoService.MaxPreviewPngBytes,
                        strictMaxHeaderEdge: FfmpegVideoService.MaxPreviewEdgePx,
                        expectedSelectionGeneration: selectionGen);
                }

                bool needThumbs = !string.Equals(_loadedFilmstripVideoKey, targetVideoKey, StringComparison.Ordinal)
                    && FfmpegVideoService.TryGetExistingFilmstripPaths(targetVideoKey, out var existingThumbs)
                    && existingThumbs.Length == 8;
                string[]? thumbsToLoad = needThumbs
                    && FfmpegVideoService.TryGetExistingFilmstripPaths(targetVideoKey, out var resolvedThumbs)
                    ? resolvedThumbs
                    : null;

                if (needRegenFromFullRes || thumbsToLoad != null)
                {
                    ScheduleWarmPreviewRegenAndThumbs(
                        descriptor,
                        selectedToken,
                        targetVideoKey,
                        needRegenFromFullRes,
                        thumbsToLoad,
                        selectionGen);
                }
                return;
            }

            bool canPreview = !IsFrozen && CanResolvePreviewVideoSource(descriptor.VideoToken);
            if (canPreview)
            {
                ScheduleFilmstripAndPreviewForDescriptor(descriptor, skipPreviewDecode, selectionGen);
            }
        }

        private static bool CanResolvePreviewVideoSource(MediaToken? videoToken)
            => videoToken != null
               && videoToken.Kind == MediaKind.Video
               && ((videoToken.ArtifactId is { } aid && aid != Guid.Empty)
                   || !string.IsNullOrWhiteSpace(videoToken.ContentSha256));

        private static bool HeaderExceedsPreviewLimits(string imagePath)
        {
            try
            {
                using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length <= 0 || fs.Length > FfmpegVideoService.MaxPreviewPngBytes)
                    return true;
                var ext = Path.GetExtension(imagePath).TrimStart('.').ToLowerInvariant();
                var (w, h) = ImageHeaderDimensionReader.ReadValidatedDimensions(
                    fs,
                    ext is "jpg" or "jpeg" ? "jpeg" : "png",
                    FfmpegVideoService.MaxPreviewEdgePx,
                    FfmpegVideoService.MaxPreviewEdgePx,
                    (long)FfmpegVideoService.MaxPreviewEdgePx * FfmpegVideoService.MaxPreviewEdgePx);
                return w > FfmpegVideoService.MaxPreviewEdgePx || h > FfmpegVideoService.MaxPreviewEdgePx;
            }
            catch
            {
                return true;
            }
        }

        private void ScheduleWarmPreviewRegenAndThumbs(
            SlotDescriptor descriptor,
            MediaToken selectedToken,
            string videoKey,
            bool regeneratePreview,
            string[]? thumbPaths,
            long selectionGen)
        {
            int version = Volatile.Read(ref _filmstripVersion);
            TestLastPreviewOrFilmstripTask = _previewCoordinator.ScheduleAsync(descriptor.SlotIndex, (ct, isStillCurrent) =>
            {
                if (!isStillCurrent() || IsDisposed)
                    return Task.CompletedTask;

                string? regeneratedPreview = null;
                if (regeneratePreview && !string.IsNullOrWhiteSpace(selectedToken.FilePath) && File.Exists(selectedToken.FilePath))
                {
                    try
                    {
                        var rawBytes = File.ReadAllBytes(selectedToken.FilePath);
                        var previewKey = BuildPreviewKey(videoKey, descriptor.Mode, descriptor.Position);
                        regeneratedPreview = FfmpegVideoService.SaveScaledPreviewPngFromFullResBytes(previewKey, rawBytes);
                    }
                    catch
                    {
                        regeneratedPreview = null;
                    }
                }

                Bitmap?[]? decodedThumbs = null;
                if (thumbPaths != null)
                {
                    decodedThumbs = new Bitmap?[8];
                    for (int i = 0; i < 8; i++)
                    {
                        if (File.Exists(thumbPaths[i]))
                        {
                            try { decodedThumbs[i] = FfmpegVideoService.LoadValidatedFilmstripThumbBitmap(thumbPaths[i]); }
                            catch { decodedThumbs[i] = null; }
                        }
                    }
                }

                DispatchOnUiThreadOrInline(() =>
                {
                    var activeDesc = GetSelectedSlotDescriptor();
                    bool stillMatchesSelection = !IsDisposed
                        && version == Volatile.Read(ref _filmstripVersion)
                        && activeDesc != null
                        && string.Equals(ComputeVideoIdentityKey(activeDesc.VideoToken), videoKey, StringComparison.Ordinal);

                    if (!stillMatchesSelection)
                    {
                        if (decodedThumbs != null)
                        {
                            foreach (var b in decodedThumbs) b?.Dispose();
                        }
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(regeneratedPreview)
                        && File.Exists(regeneratedPreview)
                        && selectionGen == RuntimeState.CurrentSelectionGeneration)
                    {
                        RuntimeState.EnsureThumbnailLoadedAsync(
                            regeneratedPreview,
                            UiDispatcher,
                            () => { if (!IsDisposed && selectionGen == RuntimeState.CurrentSelectionGeneration) OnDisplayExpired(false); },
                            contentIdentity: $"{MediaNodeRuntimeState.BuildPreviewContentIdentity(selectedToken)}|regen",
                            strictMaxBytes: FfmpegVideoService.MaxPreviewPngBytes,
                            strictMaxHeaderEdge: FfmpegVideoService.MaxPreviewEdgePx,
                            expectedSelectionGeneration: selectionGen);
                    }

                    if (decodedThumbs != null)
                    {
                        _loadedFilmstripVideoKey = videoKey;
                        for (int i = 0; i < 8; i++)
                        {
                            _filmstripBitmaps[i]?.Dispose();
                            _filmstripBitmaps[i] = decodedThumbs[i];
                        }
                    }

                    OnDisplayExpired(false);
                });

                return Task.CompletedTask;
            });
        }

        private async Task<(string ValidatedPath, FileStream HeldStream)?> OpenVerifiedPreviewVideoStreamAsync(
            MediaToken videoToken,
            CancellationToken ct)
        {
            string validatedPath;
            if (videoToken.ArtifactId is { } artId && artId != Guid.Empty)
            {
                var resolved = await MediaBlobResolver.ResolveMediaInputAsync(
                    videoToken,
                    MediaClient,
                    CacheStore,
                    ct).ConfigureAwait(false);
                validatedPath = LocalVideoPathValidator.ValidateLocalVideoPath(resolved.BlobPath);
                var heldGallery = new FileStream(validatedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                return (validatedPath, heldGallery);
            }

            if (string.IsNullOrWhiteSpace(videoToken.FilePath))
            {
                if (!string.IsNullOrWhiteSpace(videoToken.ContentSha256))
                {
                    var (hasFrozen, frozenPath) = await VideoFreezeStore.TryResolveFrozenPathByShaAsync(videoToken.ContentSha256, ct)
                        .ConfigureAwait(false);
                    if (hasFrozen)
                    {
                        var heldFrozen = new FileStream(frozenPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        return (frozenPath, heldFrozen);
                    }
                }
                return null;
            }

            validatedPath = LocalVideoPathValidator.ValidateLocalVideoPath(videoToken.FilePath);
            var heldLocal = new FileStream(validatedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var actualSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(heldLocal, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(videoToken.ContentSha256)
                    && !string.Equals(actualSha, videoToken.ContentSha256, StringComparison.OrdinalIgnoreCase))
                {
                    heldLocal.Dispose();
                    return null;
                }

                return (validatedPath, heldLocal);
            }
            catch
            {
                heldLocal.Dispose();
                throw;
            }
        }

        private void ScheduleFilmstripAndPreviewForDescriptor(SlotDescriptor desc, bool skipPreviewDecode, long selectionGen)
        {
            var shaKey = ComputeVideoIdentityKey(desc.VideoToken);
            int version = Volatile.Read(ref _filmstripVersion);

            TestLastPreviewOrFilmstripTask = _previewCoordinator.ScheduleAsync(desc.SlotIndex, async (ct, isStillCurrent) =>
            {
                FileStream? heldLocal = null;
                try
                {
                    var opened = await OpenVerifiedPreviewVideoStreamAsync(desc.VideoToken, ct).ConfigureAwait(false);
                    if (opened == null)
                        return;

                    string validatedPath = opened.Value.ValidatedPath;
                    heldLocal = opened.Value.HeldStream;

                    var probe = await FfmpegVideoService.ProbeAsync(validatedPath, ct).ConfigureAwait(false);
                    if (!isStillCurrent() || IsDisposed) return;

                    string? previewPng = TryFindLocalPreviewFramePath(desc.VideoToken, desc.Mode, desc.Position);
                    if (previewPng == null && !skipPreviewDecode)
                    {
                        var key = BuildPreviewKey(shaKey, desc.Mode, desc.Position);
                        var previewRes = await FfmpegVideoService.ExtractPreviewPngAsync(
                            validatedPath,
                            probe,
                            desc.Mode,
                            desc.Position,
                            key,
                            ct).ConfigureAwait(false);
                        previewPng = previewRes.CachedPreviewPngPath;
                    }

                    var thumbPaths = await FfmpegVideoService.EnsureFilmstripAsync(validatedPath, shaKey, probe, ct).ConfigureAwait(false);
                    if (!isStillCurrent() || IsDisposed) return;

                    Bitmap?[]? decodedThumbs = null;
                    if (!string.Equals(_loadedFilmstripVideoKey, shaKey, StringComparison.Ordinal))
                    {
                        decodedThumbs = new Bitmap?[8];
                        for (int i = 0; i < 8; i++)
                        {
                            if (File.Exists(thumbPaths[i]))
                            {
                                try { decodedThumbs[i] = FfmpegVideoService.LoadValidatedFilmstripThumbBitmap(thumbPaths[i]); }
                                catch { decodedThumbs[i] = null; }
                            }
                        }
                    }

                    DispatchOnUiThreadOrInline(() =>
                    {
                        var activeDesc = GetSelectedSlotDescriptor();
                        bool stillMatchesSelection = !IsDisposed
                            && version == Volatile.Read(ref _filmstripVersion)
                            && activeDesc != null
                            && string.Equals(ComputeVideoIdentityKey(activeDesc.VideoToken), shaKey, StringComparison.Ordinal);

                        if (!stillMatchesSelection)
                        {
                            if (decodedThumbs != null)
                            {
                                foreach (var b in decodedThumbs) b?.Dispose();
                            }
                            return;
                        }

                        _displayDurationSec = probe.DurationSec;
                        _displayFps = probe.ReportedFps;

                        if (decodedThumbs != null)
                        {
                            _loadedFilmstripVideoKey = shaKey;
                            for (int i = 0; i < 8; i++)
                            {
                                _filmstripBitmaps[i]?.Dispose();
                                _filmstripBitmaps[i] = decodedThumbs[i];
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(previewPng)
                            && File.Exists(previewPng)
                            && selectionGen == RuntimeState.CurrentSelectionGeneration)
                        {
                            RuntimeState.EnsureThumbnailLoadedAsync(
                                previewPng,
                                UiDispatcher,
                                () => { if (!IsDisposed && selectionGen == RuntimeState.CurrentSelectionGeneration) OnDisplayExpired(false); },
                                contentIdentity: $"{shaKey}|{desc.Mode}|{desc.Position:R}",
                                strictMaxBytes: FfmpegVideoService.MaxPreviewPngBytes,
                                strictMaxHeaderEdge: FfmpegVideoService.MaxPreviewEdgePx,
                                expectedSelectionGeneration: selectionGen);
                        }

                        OnDisplayExpired(false);
                    });
                }
                finally
                {
                    heldLocal?.Dispose();
                }
            });
        }

        // --- Interactive Canvas Scrubber State Machine ---

        internal (Bitmap? Clone, string? Identity) CaptureCurrentThumbnailSnapshotForScrub()
        {
            var currentBmp = RuntimeState.GetThumbnailForUiThread();
            return (currentBmp != null ? new Bitmap(currentBmp) : null, RuntimeState.DisplayedBitmapIdentity);
        }

        internal void CancelScrubRestore(
            double restorePlayheadT,
            Bitmap? preDragBitmap = null,
            string? preDragIdentity = null)
        {
            if (IsDisposed)
            {
                preDragBitmap?.Dispose();
                return;
            }

            _scrubDebounceCts?.Cancel();
            _scrubDebounceCts?.Dispose();
            _scrubDebounceCts = null;

            double clamped = Math.Clamp(restorePlayheadT, 0.0, 1.0);
            _interactivePlayheadT = clamped;

            long restoreGen = RuntimeState.BeginSelectionGeneration();
            if (preDragBitmap != null)
            {
                RuntimeState.SetImmediatePreviewBitmapForUiThread(
                    preDragBitmap,
                    preDragIdentity,
                    expectedSelectionGeneration: restoreGen);
                OnDisplayExpired(false);
                return;
            }

            // Fallback when pre-drag bitmap was null (e.g. direct test helper): prefer exact cached preview frame first.
            var desc = GetSelectedSlotDescriptor();
            if (desc != null)
            {
                var exactCachedPath = TryFindLocalPreviewFramePath(desc.VideoToken, desc.Mode, clamped);
                if (!string.IsNullOrWhiteSpace(exactCachedPath) && File.Exists(exactCachedPath))
                {
                    var selected = RuntimeState.SelectedToken;
                    var id = selected != null
                        ? MediaNodeRuntimeState.BuildPreviewContentIdentity(selected)
                        : $"restore_{clamped:R}";
                    RuntimeState.EnsureThumbnailLoadedAsync(
                        exactCachedPath,
                        UiDispatcher,
                        () => { if (!IsDisposed && restoreGen == RuntimeState.CurrentSelectionGeneration) OnDisplayExpired(false); },
                        contentIdentity: id,
                        strictMaxBytes: FfmpegVideoService.MaxPreviewPngBytes,
                        strictMaxHeaderEdge: FfmpegVideoService.MaxPreviewEdgePx,
                        expectedSelectionGeneration: restoreGen);
                    OnDisplayExpired(false);
                    return;
                }
            }

            RefreshSelectedThumbnailForUi();
            if (!IsFrozen
                && !IsParametricControlled
                && desc != null
                && CanResolvePreviewVideoSource(desc.VideoToken))
            {
                ScheduleDebouncedPreviewDecode(clamped, immediateForRestore: true);
            }
            OnDisplayExpired(false);
        }

        internal void OnScrubPreviewMove(double normT)
        {
            if (IsParametricControlled || IsDisposed)
                return;

            double clamped = Math.Clamp(normT, 0.0, 1.0);
            _interactivePlayheadT = clamped;

            long scrubGen = RuntimeState.BeginSelectionGeneration();
            int thumbIdx = Math.Clamp((int)Math.Round(clamped * 7.0), 0, 7);
            var thumb = _filmstripBitmaps[thumbIdx];
            if (thumb != null)
            {
                var copy = new Bitmap(thumb);
                RuntimeState.SetImmediatePreviewBitmapForUiThread(
                    copy,
                    $"scrub_thumb_{_loadedFilmstripVideoKey}_{thumbIdx}",
                    expectedSelectionGeneration: scrubGen);
            }
            // Zero FFmpeg invocations, zero ExpireSolution, zero uploads, zero paid downstream triggers during drag!
        }

        internal void OnScrubCommit(double finalNormT, double previousNormT)
        {
            if (IsParametricControlled || IsDisposed)
                return;

            double clamped = Math.Clamp(finalNormT, 0.0, 1.0);
            _interactivePlayheadT = previousNormT;
            TestOnScrubUndoRecorded?.Invoke(previousNormT, clamped);
            try
            {
                if (OnPingDocument() != null)
                    RecordUndoEvent("Scrub Frame Playhead", new ScrubUndoAction(this, previousNormT));
            }
            catch
            {
            }

            _interactivePlayheadT = clamped;
            _suppressNextSolvePreviewDecode = true;
            SafeExpireSolution();
            ScheduleDebouncedPreviewDecode(clamped);
        }

        internal void OnScrubStep(int direction)
        {
            if (IsParametricControlled || IsDisposed)
                return;

            double delta;
            if (_displayDurationSec > 0 && _displayFps is > 0)
                delta = 1.0 / (_displayFps.Value * _displayDurationSec);
            else if (_displayDurationSec > 0)
                delta = 0.05 / _displayDurationSec;
            else
                delta = 1.0 / 30.0;

            double next = Math.Clamp(_interactivePlayheadT + direction * delta, 0.0, 1.0);
            OnScrubCommit(next, _interactivePlayheadT);
        }

        private void ScheduleDebouncedPreviewDecode(double normT, bool immediateForRestore = false)
        {
            _scrubDebounceCts?.Cancel();
            _scrubDebounceCts?.Dispose();
            _scrubDebounceCts = new CancellationTokenSource();
            var ct = _scrubDebounceCts.Token;

            var desc = GetSelectedSlotDescriptor();
            if (desc == null
                || IsFrozen
                || !CanResolvePreviewVideoSource(desc.VideoToken))
            {
                return;
            }

            var shaKey = ComputeVideoIdentityKey(desc.VideoToken);
            int expectedVersion = Volatile.Read(ref _filmstripVersion);
            long debounceGen = RuntimeState.BeginSelectionGeneration();
            int delayMs = immediateForRestore ? 0 : Math.Max(0, TestPreviewDebounceDelayMs);

            TestLastDebouncePreviewTask = Task.Run(async () =>
            {
                FileStream? heldLocal = null;
                try
                {
                    if (delayMs > 0)
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    var opened = await OpenVerifiedPreviewVideoStreamAsync(desc.VideoToken, ct).ConfigureAwait(false);
                    if (opened == null)
                        return;

                    string validatedPath = opened.Value.ValidatedPath;
                    heldLocal = opened.Value.HeldStream;

                    var probe = await FfmpegVideoService.ProbeAsync(validatedPath, ct).ConfigureAwait(false);
                    var key = BuildPreviewKey(shaKey, VideoExtractMode.Normalized, normT);
                    // Preview-only scaled FFmpeg extract: NEVER calls ImportImageArtifactAsync or triggers downstream Run!
                    var previewRes = await FfmpegVideoService.ExtractPreviewPngAsync(
                        validatedPath,
                        probe,
                        VideoExtractMode.Normalized,
                        normT,
                        key,
                        ct).ConfigureAwait(false);

                    ct.ThrowIfCancellationRequested();
                    DispatchOnUiThreadOrInline(() =>
                    {
                        var active = GetSelectedSlotDescriptor();
                        if (IsDisposed
                            || debounceGen != RuntimeState.CurrentSelectionGeneration
                            || expectedVersion != Volatile.Read(ref _filmstripVersion)
                            || active == null
                            || !string.Equals(ComputeVideoIdentityKey(active.VideoToken), shaKey, StringComparison.Ordinal))
                        {
                            return;
                        }

                        RuntimeState.EnsureThumbnailLoadedAsync(
                            previewRes.CachedPreviewPngPath,
                            UiDispatcher,
                            () => { if (!IsDisposed && debounceGen == RuntimeState.CurrentSelectionGeneration) OnDisplayExpired(false); },
                            contentIdentity: $"preview_{shaKey}_{normT:R}",
                            strictMaxBytes: FfmpegVideoService.MaxPreviewPngBytes,
                            strictMaxHeaderEdge: FfmpegVideoService.MaxPreviewEdgePx,
                            expectedSelectionGeneration: debounceGen);
                    });
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                }
                finally
                {
                    heldLocal?.Dispose();
                }
            }, CancellationToken.None);
        }

        // --- Cascade Plan, Consumption & Explicit Run Execution ---

        protected override string? GetCurrentFailureSignature()
            => string.Join("|", _pendingSpecs.Select(s => s.MaterializedCacheKey));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes
            => _pendingSpecs.Select(s => s.MaterializedCacheKey).ToArray();

        protected override IReadOnlyCollection<string>? ConsumedUpstreamRecipeHashes
            => GetConsumedUpstreamRecipeHashes(null);

        public override IReadOnlyCollection<string>? GetConsumedUpstreamRecipeHashes(IReadOnlySet<string>? requiredOutputKeys = null)
            => SelectSpecs(requiredOutputKeys)
                .Where(s => s.VideoToken != null && !s.VideoToken.IsMaterialized)
                .Select(s => s.VideoToken.GetPlannedCacheLookupKey())
                .Distinct(StringComparer.Ordinal)
                .ToArray();

        private List<FrameExtractSpec> SelectSpecs(IReadOnlySet<string>? requiredOutputKeys)
            => requiredOutputKeys == null
                ? _pendingSpecs.ToList()
                : _pendingSpecs.Where(s => requiredOutputKeys.Contains(s.MaterializedCacheKey)).ToList();

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var selected = SelectSpecs(requiredOutputKeys);
            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, ct),
                selected.Count,
                0m,
                0,
                selected.Count > 0 ? string.Join("|", selected.Select(s => s.MaterializedCacheKey)) : null);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private async Task ExecuteSnapshotAsync(List<FrameExtractSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            PublishRuntimeStatus(MediaNodePhase.Running, "Extracting frame...");

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                var lookupVideoTok = string.Equals(spec.VideoToken.Role, "video", StringComparison.OrdinalIgnoreCase)
                    ? spec.VideoToken
                    : spec.VideoToken with { Role = "video" };
                var resolved = await MediaBlobResolver.ResolveMediaInputAsync(
                    lookupVideoTok,
                    MediaClient,
                    CacheStore,
                    ct).ConfigureAwait(false);

                // Resolve canonical parent signature using materialized artifact / SHA
                var resolvedUpstreamToken = spec.VideoToken with
                {
                    ArtifactId = resolved.ArtifactId ?? spec.VideoToken.ArtifactId,
                    ContentSha256 = resolved.ContentSha256 ?? spec.VideoToken.ContentSha256,
                };
                var (canonicalParentSig, _) = ResolveInputParentSignature(new MediaToken?[] { resolvedUpstreamToken });
                var canonicalCacheKey = RecipeHasher.ComputeMaterializedCacheKey(spec.PlannedRecipeHash, canonicalParentSig);

                await CacheStore.RunCoalescedAsync(canonicalCacheKey, async () =>
                {
                    if (CacheStore.TryGet(canonicalCacheKey, out _))
                        return;

                    var validatedBlobPath = LocalVideoPathValidator.ValidateLocalVideoPath(resolved.BlobPath);
                    FileStream? heldLocalVideoStream = null;
                    try
                    {
                        string? verifiedLocalSha = resolved.ContentSha256;
                        // Hold open FileShare.Read handle through SHA check + ProbeAsync + FFmpeg extraction
                        heldLocalVideoStream = new FileStream(validatedBlobPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (resolved.ArtifactId == null)
                        {
                            var actualSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(heldLocalVideoStream, ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(verifiedLocalSha)
                                && !string.Equals(actualSha, verifiedLocalSha, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new InvalidOperationException(
                                    $"Source video '{Path.GetFileName(validatedBlobPath)}' changed on disk during execution; re-solve before extracting.");
                            }
                            verifiedLocalSha = actualSha;
                        }

                        var probe = await FfmpegVideoService.ProbeAsync(validatedBlobPath, ct).ConfigureAwait(false);
                        var extracted = await FfmpegVideoService.ExtractFullResPngBytesAsync(
                            validatedBlobPath,
                            probe,
                            spec.Mode,
                            spec.Position,
                            ct).ConfigureAwait(false);

                        string? boundedPreviewPath = null;
                        try
                        {
                            var previewKey = BuildPreviewKey(ComputeVideoIdentityKey(resolvedUpstreamToken), spec.Mode, spec.Position);
                            boundedPreviewPath = FfmpegVideoService.SaveScaledPreviewPngFromFullResBytes(previewKey, extracted.PngBytes);
                        }
                        catch
                        {
                        }

                        var parentIds = resolved.ArtifactId is { } pid && pid != Guid.Empty
                            ? new[] { pid }
                            : null;

                        var importMeta = new Dictionary<string, object?>(StringComparer.Ordinal)
                        {
                            ["source"] = "gh_frame_extract",
                            ["artifact_subtype"] = "extracted_frame",
                            ["mode"] = spec.ModeName,
                            ["position"] = spec.Position,
                            ["time_sec"] = extracted.ActualTimeSec,
                            ["frame_index"] = extracted.FrameIndex,
                            ["duration_sec"] = probe.DurationSec,
                        };
                        if (!string.IsNullOrWhiteSpace(verifiedLocalSha))
                            importMeta["source_video_sha256"] = verifiedLocalSha;

                        var env = await MediaClient.ImportImageArtifactAsync(
                            extracted.PngBytes,
                            kind: "imported_image",
                            role: "image",
                            parentIds: parentIds,
                            metadata: importMeta,
                            ct: ct).ConfigureAwait(false);

                        var imgTok = MediaToken.FromArtifactEnvelope(
                            env,
                            MediaKind.Image,
                            spec.PlannedRecipeHash,
                            primaryRole: "image",
                            summary: $"Frame @ {extracted.ActualTimeSec.ToString("0.00", CultureInfo.InvariantCulture)}s");
                        if (!string.IsNullOrWhiteSpace(boundedPreviewPath))
                            imgTok = imgTok with { PreviewImagePath = boundedPreviewPath };

                        var meta = new Dictionary<string, string?>(StringComparer.Ordinal)
                        {
                            ["time_sec"] = extracted.ActualTimeSec.ToString("R", CultureInfo.InvariantCulture),
                            ["frame_index"] = extracted.FrameIndex.ToString(CultureInfo.InvariantCulture),
                            ["duration_sec"] = probe.DurationSec.ToString("R", CultureInfo.InvariantCulture),
                            ["pts"] = extracted.PtsTicks.ToString(CultureInfo.InvariantCulture),
                        };

                        CacheStore.Put(canonicalCacheKey, imgTok, canonicalParentSig, meta);
                    }
                    finally
                    {
                        heldLocalVideoStream?.Dispose();
                    }
                }).ConfigureAwait(false);

                // Always resolve canonical entry outside RunCoalescedAsync so concurrent cascades bind aliases in every AsyncLocal scope!
                if (CacheStore.TryGet(canonicalCacheKey, out var canonical) && canonical != null)
                {
                    CacheStore.PutTransientAlias(spec.MaterializedCacheKey, canonical.Token, canonical.ParentSignature, canonical.Metadata);
                    if (!string.Equals(canonicalCacheKey, spec.MaterializedCacheKey, StringComparison.Ordinal))
                        CacheStore.PutTransientAlias(spec.PlannedRecipeHash, canonical.Token, canonical.ParentSignature, canonical.Metadata);
                }
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Frame Ready");
        }

        private void SyncFrozenExtractSlots()
        {
            _frozenExtractSlots.Clear();
            foreach (var s in _currentFrozenSlots)
            {
                _frozenExtractSlots.Add(s == null ? null : s with { Image = StripTokenPathsKeepRoleKeys(s.Image) });
            }
        }

        private static string? TryFindLocalPreviewFramePath(MediaToken videoTok, VideoExtractMode mode, double pos)
        {
            try
            {
                var shaKey = ComputeVideoIdentityKey(videoTok);
                var key = BuildPreviewKey(shaKey, mode, pos);
                var framesDir = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "frames");
                var path = FfmpegVideoService.ResolveSafeChildPath(framesDir, $"{FfmpegVideoService.HashKeyForPath(key)}.png");
                return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null;
            }
            catch
            {
                return null;
            }
        }

        private static string BuildPreviewKey(string videoIdentity, VideoExtractMode mode, double position)
        {
            var raw = $"{videoIdentity}|{mode}|{position.ToString("R", CultureInfo.InvariantCulture)}";
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(hash).ToLowerInvariant()[..24];
        }

        private static void ReadScalarsFromCacheEntry(
            IReadOnlyDictionary<string, string?>? meta,
            out double timeSec,
            out int frameIndex,
            out double durationSec)
        {
            timeSec = 0.0;
            frameIndex = -1;
            durationSec = 0.0;
            if (meta == null) return;

            if (meta.TryGetValue("time_sec", out var ts))
                double.TryParse(ts, NumberStyles.Float, CultureInfo.InvariantCulture, out timeSec);
            if (meta.TryGetValue("frame_index", out var fi))
                int.TryParse(fi, NumberStyles.Integer, CultureInfo.InvariantCulture, out frameIndex);
            if (meta.TryGetValue("duration_sec", out var ds))
                double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out durationSec);
        }
    }
}
