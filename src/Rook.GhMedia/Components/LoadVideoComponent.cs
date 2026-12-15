using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;
using Rook.GhMedia.Video;

namespace Rook.GhMedia.Components
{
    public sealed class LoadVideoComponent : MediaComponentBase
    {
        private sealed record PendingVideoLoadSpec(
            int SlotIndex,
            string OpaquePendingKey,
            bool IsGuidMode,
            Guid? ExternalArtifactId,
            string? ValidatedFilePath,
            Guid ScopeId)
        {
            public VideoMetadataCache.SharedProbeHandle? InFlightVerifyHandle { get; set; }
        }

        private sealed record FrozenVideoSlot(
            MediaToken? Token,
            string? ContentSha256,
            string? Extension,
            double DurationSec,
            double Fps,
            string Dimensions);

        private readonly object _verifyLock = new();
        private readonly List<PendingVideoLoadSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly List<FrozenVideoSlot?> _currentReplayableSlots = new();
        private readonly List<FrozenVideoSlot?> _lastReplayableSlots = new();
        private readonly List<FrozenVideoSlot?> _frozenVideoSlots = new();

        private long _solveGeneration;
        private Guid _currentCoalescingScopeId = Guid.NewGuid();
        private long? _expectedSelfVerifySourceGen;
        private Dictionary<int, (string NormalizedPath, VideoProbeAndHashResult Result)>? _promotedResultsForNextSolve;
        private readonly Dictionary<(int SlotIndex, string NormalizedPath, long Length, long MtimeTicks), string> _failedVerifications = new();
        private readonly Dictionary<(string Sha256, string Extension), (string ValidatedPath, long Length, long MtimeTicks)> _verifiedFrozenReplayPaths = new();
        private readonly Dictionary<(int SlotIndex, string Sha256, string Extension, long Length, long MtimeTicks), string> _failedFrozenVerifications = new();
        private readonly List<(int SlotIndex, FrozenVideoSlot Slot)> _pendingFreezeVerifySlots = new();
        private CancellationTokenSource? _backgroundVerifyCts;
        private CancellationTokenSource? _freezeCopyCts;
        private CancellationTokenSource? _freezeVerifyCts;
        private bool _hasHardInputValidationError;
        private volatile bool _freezeCopyInProgress;
        private string? _freezePinCopyError;

        private string? _browsedVideoPath;
        private int _frozenReplayIndex;
        private volatile bool _isVerifyingLocalClip;

        internal Task? TestLastBackgroundVerificationTask { get; private set; }
        internal Task? TestLastFreezeCopyTask { get; private set; }
        internal Task? TestLastFreezeVerifyTask { get; private set; }
        protected override (int MaxBytes, int MaxEdge)? StrictPreviewHeaderLimits => (FfmpegVideoService.MaxPreviewPngBytes, FfmpegVideoService.MaxPreviewEdgePx);
        public override bool IsVerifyingLocalClip => _isVerifyingLocalClip;
        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to load";

        public LoadVideoComponent()
            : base(
                "Rook Load Video",
                "RookLoadVideo",
                "Loads a local video (.mp4, .mov, .webm) or Vision Gallery video GUID as a VideoToken.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000018");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.LoadVideo();

        public override bool Write(GH_IWriter writer)
        {
            // Never persist raw local _browsedVideoPath into .gh archives; Freeze persists content-addressed store copies.
            var safeFrozen = _frozenVideoSlots
                .Select(s => s == null ? null : s with { Token = StripTokenPathsKeepRoleKeys(s.Token) })
                .ToList();
            writer.SetString("RookMedia_FrozenVideoSlotsJson", JsonSerializer.Serialize(safeFrozen));
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            _browsedVideoPath = null;

            if (reader.ItemExists("RookMedia_FrozenVideoSlotsJson"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<FrozenVideoSlot?>>(reader.GetString("RookMedia_FrozenVideoSlotsJson"));
                    _frozenVideoSlots.Clear();
                    if (parsed != null)
                    {
                        foreach (var slot in parsed)
                        {
                            if (slot == null)
                            {
                                _frozenVideoSlots.Add(null);
                                continue;
                            }

                            if (!string.IsNullOrWhiteSpace(slot.ContentSha256))
                            {
                                if (!VideoFreezeStore.IsValidSha256(slot.ContentSha256)
                                    || !VideoFreezeStore.TryValidateExtension(slot.Extension, out _))
                                {
                                    AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, "Rejected corrupted or unsafe frozen video entry in .gh archive.");
                                    _frozenVideoSlots.Add(null);
                                    continue;
                                }
                            }

                            _frozenVideoSlots.Add(slot with { Token = StripTokenPathsKeepRoleKeys(slot.Token) });
                        }
                    }
                }
                catch
                {
                    _frozenVideoSlots.Clear();
                }
            }

            return base.Read(reader);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);
            Menu_AppendItem(menu, "Browse Local Video...", (_, _) => BrowseForLocalVideo());
            if (!string.IsNullOrWhiteSpace(_browsedVideoPath))
            {
                Menu_AppendItem(menu, "Clear Browsed Video Path", (_, _) =>
                {
                    RecordUndoEvent("Clear Browsed Video Path");
                    _browsedVideoPath = null;
                    SafeExpireSolution();
                });
            }
        }

        private void BrowseForLocalVideo()
        {
            try
            {
                using var dlg = new Eto.Forms.OpenFileDialog
                {
                    Title = "Select Local Video (.mp4, .mov, .webm)",
                    MultiSelect = false,
                };
                dlg.Filters.Add(new Eto.Forms.FileFilter("Supported Videos", ".mp4", ".mov", ".webm"));
                if (dlg.ShowDialog(Rhino.UI.RhinoEtoApp.MainWindow) == Eto.Forms.DialogResult.Ok
                    && !string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    RecordUndoEvent("Select Local Video");
                    _browsedVideoPath = dlg.FileName;
                    SafeExpireSolution();
                }
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, ex.Message);
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter(
                "Source",
                "Source",
                "Local drive video path (.mp4, .mov, .webm) or Vision Gallery video GUID. Falls back to menu-browsed path when omitted.",
                GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to verify/load video metadata.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock verified clip in Rook freeze store and replay even if source disappears.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new VideoTokenParam(), "Video", "Vid", "Loaded Rook VideoToken.", GH_ParamAccess.item);
            pManager.AddNumberParameter("DurationSec", "Dur", "Container video duration in seconds.", GH_ParamAccess.item);
            pManager.AddNumberParameter("Fps", "Fps", "Reported stream FPS (0 when omitted/variable).", GH_ParamAccess.item);
            pManager.AddTextParameter("Dimensions", "Dim", "Video resolution WxH.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID for Gallery/cloud clips.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Load / verification status.", GH_ParamAccess.item);
        }

        protected override void OnDirectRunRequested()
        {
            lock (_verifyLock)
            {
                _failedVerifications.Clear();
                _failedFrozenVerifications.Clear();
            }
        }

        protected override bool TryHandleRetryableRun()
        {
            if (IsFrozen)
            {
                if (_freezePinCopyError != null)
                {
                    _freezePinCopyError = null;
                    ClearNodeError();
                    HasValidationError = false;
                    StartAsyncFreezeCopyIfNeeded(activateFreezeButton: false);
                    return true;
                }

                bool clearedFrozen;
                lock (_verifyLock)
                {
                    clearedFrozen = _failedFrozenVerifications.Count > 0;
                    _failedFrozenVerifications.Clear();
                    _verifiedFrozenReplayPaths.Clear();
                }

                if (clearedFrozen || HasValidationError)
                {
                    ClearNodeError();
                    HasValidationError = false;
                    SafeExpireSolution();
                    return true;
                }
                return false;
            }

            if (_hasHardInputValidationError)
                return false;

            bool cleared;
            lock (_verifyLock)
            {
                cleared = _failedVerifications.Count > 0;
                _failedVerifications.Clear();
            }

            if (!cleared)
                return false;

            ClearNodeError();
            HasValidationError = false;
            SafeExpireSolution();
            return true;
        }

        public override void RemovedFromDocument(GH_Document document)
        {
            _backgroundVerifyCts?.Cancel();
            _backgroundVerifyCts?.Dispose();
            _backgroundVerifyCts = null;
            _freezeCopyCts?.Cancel();
            _freezeCopyCts?.Dispose();
            _freezeCopyCts = null;
            _freezeVerifyCts?.Cancel();
            _freezeVerifyCts?.Dispose();
            _freezeVerifyCts = null;
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
            {
                _backgroundVerifyCts?.Cancel();
                _freezeCopyCts?.Cancel();
                _freezeVerifyCts?.Cancel();
            }
            base.DocumentContextChanged(document, context);
        }

        internal static string ComputeSourceRecipeHash(string sha256)
            => RecipeHasher.Compute("load_video_source", new Dictionary<string, object?> { ["sha256"] = sha256 });

        internal static string ComputeLocalSourceRecipeHash(string validatedPath)
            => RecipeHasher.Compute("load_video_local", new Dictionary<string, object?>
            {
                ["path_sha256"] = RecipeHasher.Compute("local_path", new Dictionary<string, object?>
                {
                    ["p"] = Path.GetFullPath(validatedPath).ToLowerInvariant(),
                }),
            });

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _currentReplayableSlots.Clear();
            _pendingFreezeVerifySlots.Clear();
            _frozenReplayIndex = 0;
            _isVerifyingLocalClip = false;
            _hasHardInputValidationError = false;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();

            lock (_verifyLock)
            {
                long prevGen = _solveGeneration;
                _solveGeneration++;

                if (_expectedSelfVerifySourceGen.HasValue
                    && _expectedSelfVerifySourceGen.Value == prevGen
                    && _promotedResultsForNextSolve != null)
                {
                    // Consume verified results exclusively for this matching generation.
                    _expectedSelfVerifySourceGen = null;
                }
                else
                {
                    // External solve: discard any stale promoted/pending verification state cleanly and allocate a fresh coalescing scope.
                    _currentCoalescingScopeId = Guid.NewGuid();
                    _expectedSelfVerifySourceGen = null;
                    _promotedResultsForNextSolve = null;
                    _backgroundVerifyCts?.Cancel();
                    _backgroundVerifyCts?.Dispose();
                    _backgroundVerifyCts = null;
                }
            }
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string? sourceInput = null;
            bool run = false;
            bool freezeInput = false;

            DA.GetData(0, ref sourceInput);
            DA.GetData(1, ref run);
            DA.GetData(2, ref freezeInput);

            bool wasFrozen = IsFrozen;
            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (!wasFrozen && IsFrozen && !_freezeCopyInProgress)
            {
                StartAsyncFreezeCopyIfNeeded(activateFreezeButton: false);
            }

            if (IsFrozen)
            {
                int idx = _frozenReplayIndex++;
                if (_freezeCopyInProgress)
                {
                    DA.SetData(5, "Freezing...");
                    return;
                }

                if (_freezePinCopyError != null)
                {
                    HasValidationError = true;
                    SetNodeError(null, ShortError(_freezePinCopyError));
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, _freezePinCopyError);
                    DA.SetData(5, RuntimeState.StatusText);
                    return;
                }

                if (idx >= _frozenVideoSlots.Count)
                {
                    DA.SetData(5, "Frozen (no cached video for slot)");
                    return;
                }

                var slot = _frozenVideoSlots[idx];
                if (slot?.Token == null)
                {
                    DA.SetData(5, "Frozen (no cached item for slot)");
                    return;
                }

                var replayTok = slot.Token;
                if (!replayTok.IsMaterialized)
                {
                    if (!VideoFreezeStore.TryGetUnverifiedCandidatePath(slot.ContentSha256, slot.Extension, out var candidatePath))
                    {
                        HasValidationError = true;
                        SetNodeError(null, "Frozen clip missing");
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "Frozen video clip is missing from local freeze store.");
                        DA.SetData(5, "Frozen (clip missing from store)");
                        return;
                    }

                    var normSha = slot.ContentSha256!.Trim().ToLowerInvariant();
                    VideoFreezeStore.TryValidateExtension(slot.Extension, out var normExt);
                    var fi = new FileInfo(candidatePath);
                    long len = fi.Exists ? fi.Length : 0;
                    long ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;

                    string? verifiedPath = null;
                    string? failedMsg = null;
                    lock (_verifyLock)
                    {
                        if (_verifiedFrozenReplayPaths.TryGetValue((normSha, normExt), out var cachedVerified)
                            && cachedVerified.Length == len
                            && cachedVerified.MtimeTicks == ticks)
                        {
                            verifiedPath = cachedVerified.ValidatedPath;
                        }
                        else if (_failedFrozenVerifications.TryGetValue((idx, normSha, normExt, len, ticks), out var err))
                        {
                            failedMsg = err;
                        }
                    }

                    if (failedMsg != null)
                    {
                        HasValidationError = true;
                        SetNodeError(null, "Frozen clip invalid");
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, failedMsg);
                        DA.SetData(5, "Frozen (clip verification failed)");
                        return;
                    }

                    if (verifiedPath == null)
                    {
                        _pendingFreezeVerifySlots.Add((idx, slot));
                        DA.SetData(5, "Verifying frozen clip...");
                        return;
                    }

                    LocalVideoPathValidator.RejectReparsePointsInPath(verifiedPath);
                    replayTok = replayTok with
                    {
                        FilePath = verifiedPath,
                        ContentSha256 = normSha,
                        ExpectedCacheKey = null,
                    };
                }

                _solvedTokens.Add(replayTok);
                DA.SetData(0, new VideoTokenGoo(replayTok));
                DA.SetData(1, slot.DurationSec);
                DA.SetData(2, slot.Fps);
                DA.SetData(3, slot.Dimensions);
                DA.SetData(4, replayTok.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(5, "Frozen");
                return;
            }

            int slotIndex = _positionalTokens.Count;
            var effectiveSource = !string.IsNullOrWhiteSpace(sourceInput)
                ? sourceInput!.Trim()
                : (!string.IsNullOrWhiteSpace(_browsedVideoPath) ? _browsedVideoPath!.Trim() : null);

            if (string.IsNullOrWhiteSpace(effectiveSource))
            {
                _positionalTokens.Add(null);
                _currentReplayableSlots.Add(null);
                RuntimeState.ModelBadge = "No source";
                DA.SetData(5, "No video path or GUID");
                return;
            }

            // 1) Vision Gallery GUID mode.
            if (Guid.TryParseExact(effectiveSource, "D", out var galleryId) && galleryId != Guid.Empty)
            {
                var guidHash = RecipeHasher.Compute("load_video_guid", new Dictionary<string, object?>
                {
                    ["artifact_id"] = galleryId.ToString("D"),
                });
                RuntimeState.ModelBadge = $"Gallery {galleryId.ToString("D")[..8]}";

                if (CacheStore.TryGet(guidHash, out var cachedGuid) && cachedGuid != null)
                {
                    ExtractScalarsFromMetadata(cachedGuid.Metadata, out double dSec, out double fpsVal, out string dims);
                    var resolvedGuidToken = string.IsNullOrWhiteSpace(cachedGuid.Token.Summary)
                        ? cachedGuid.Token with { Summary = $"Gallery {galleryId.ToString("D")[..8]}" }
                        : cachedGuid.Token;
                    _solvedTokens.Add(resolvedGuidToken);
                    _positionalTokens.Add(resolvedGuidToken);
                    _currentReplayableSlots.Add(new FrozenVideoSlot(resolvedGuidToken, null, null, dSec, fpsVal, dims));
                    DA.SetData(0, new VideoTokenGoo(resolvedGuidToken));
                    DA.SetData(1, dSec);
                    DA.SetData(2, fpsVal);
                    DA.SetData(3, dims);
                    DA.SetData(4, cachedGuid.Token.ArtifactId?.ToString("D") ?? string.Empty);
                    DA.SetData(5, "Gallery Video Verified");
                    return;
                }

                var opaquePending = RecipeHasher.Compute("load_video_guid_pending", new Dictionary<string, object?>
                {
                    ["guid"] = galleryId.ToString("D"),
                });
                _pendingSpecs.Add(new PendingVideoLoadSpec(slotIndex, opaquePending, IsGuidMode: true, galleryId, null, Guid.Empty));
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount = _pendingSpecs.Count;

                var plannedGuid = new MediaToken(
                    MediaKind.Video,
                    guidHash,
                    ArtifactId: null,
                    Role: "video",
                    ArtifactKind: "imported_video",
                    Summary: $"Gallery {galleryId.ToString("D")[..8]}",
                    ExpectedCacheKey: opaquePending);
                _solvedTokens.Add(plannedGuid);
                _positionalTokens.Add(plannedGuid);
                _currentReplayableSlots.Add(null);
                DA.SetData(0, new VideoTokenGoo(plannedGuid));
                DA.SetData(1, 0.0);
                DA.SetData(2, 0.0);
                DA.SetData(3, string.Empty);
                DA.SetData(4, string.Empty);
                DA.SetData(5, "Verify Gallery Video (click Run)");
                return;
            }

            // 2) Local video path mode.
            string validatedPath;
            try
            {
                validatedPath = LocalVideoPathValidator.ValidateLocalVideoPath(effectiveSource);
            }
            catch (Exception ex)
            {
                _positionalTokens.Add(null);
                _currentReplayableSlots.Add(null);
                _hasHardInputValidationError = true;
                HasValidationError = true;
                SetNodeError(null, ShortError(ex.Message));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                DA.SetData(5, RuntimeState.StatusText);
                return;
            }

            RuntimeState.ModelBadge = Path.GetFileName(validatedPath);

            var fileInfo = new FileInfo(validatedPath);
            var failKey = (slotIndex, validatedPath.ToLowerInvariant(), fileInfo.Length, fileInfo.LastWriteTimeUtc.Ticks);

            VideoProbeAndHashResult? verified = null;
            string? rememberedError = null;
            lock (_verifyLock)
            {
                if (_promotedResultsForNextSolve != null
                    && _promotedResultsForNextSolve.TryGetValue(slotIndex, out var entry)
                    && string.Equals(entry.NormalizedPath, validatedPath, StringComparison.OrdinalIgnoreCase))
                {
                    verified = entry.Result;
                    _failedVerifications.Remove(failKey);
                }
                else if (_failedVerifications.TryGetValue(failKey, out var err))
                {
                    rememberedError = err;
                }
            }

            if (rememberedError != null)
            {
                _positionalTokens.Add(null);
                _currentReplayableSlots.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(rememberedError));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, rememberedError);
                DA.SetData(5, RuntimeState.StatusText);
                return;
            }

            if (verified != null)
            {
                var stableTokenRecipeHash = ComputeLocalSourceRecipeHash(verified.FullPath);
                var cacheKeyBySha = ComputeSourceRecipeHash(verified.Sha256);
                var verifiedTok = new MediaToken(
                    MediaKind.Video,
                    stableTokenRecipeHash,
                    ArtifactId: null,
                    Role: "video",
                    ArtifactKind: "imported_video",
                    FilePath: verified.FullPath,
                    PreviewImagePath: verified.PosterPath,
                    Summary: Path.GetFileName(verified.FullPath),
                    ExpectedCacheKey: cacheKeyBySha)
                {
                    ContentSha256 = verified.Sha256,
                };

                var scalars = BuildScalarMetadata(verified.Probe);
                CacheStore.Put(cacheKeyBySha, verifiedTok, metadata: scalars);

                _solvedTokens.Add(verifiedTok);
                _positionalTokens.Add(verifiedTok);
                _currentReplayableSlots.Add(new FrozenVideoSlot(
                    verifiedTok,
                    verified.Sha256,
                    Path.GetExtension(verified.FullPath).ToLowerInvariant(),
                    verified.Probe.DurationSec,
                    verified.Probe.Fps,
                    verified.Probe.DimensionsText));

                DA.SetData(0, new VideoTokenGoo(verifiedTok));
                DA.SetData(1, verified.Probe.DurationSec);
                DA.SetData(2, verified.Probe.Fps);
                DA.SetData(3, verified.Probe.DimensionsText);
                DA.SetData(4, string.Empty);
                DA.SetData(5, "Verified");
                return;
            }

            // Opaque pending cold key: contains ZERO raw file paths/filenames!
            var opaqueColdKey = RecipeHasher.Compute("load_video_pending", new Dictionary<string, object?>
            {
                ["nonce"] = Guid.NewGuid().ToString("D"),
            });

            Guid scopeId;
            lock (_verifyLock)
            {
                _backgroundVerifyCts ??= new CancellationTokenSource();
                scopeId = _currentCoalescingScopeId;
            }

            _pendingSpecs.Add(new PendingVideoLoadSpec(slotIndex, opaqueColdKey, IsGuidMode: false, null, validatedPath, scopeId));
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var plannedLocal = new MediaToken(
                MediaKind.Video,
                ComputeLocalSourceRecipeHash(validatedPath),
                ArtifactId: null,
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: validatedPath,
                PreviewImagePath: null,
                Summary: Path.GetFileName(validatedPath),
                ExpectedCacheKey: opaqueColdKey);

            _solvedTokens.Add(plannedLocal);
            _positionalTokens.Add(plannedLocal);
            _currentReplayableSlots.Add(null);

            DA.SetData(0, new VideoTokenGoo(plannedLocal));
            DA.SetData(1, 0.0);
            DA.SetData(2, 0.0);
            DA.SetData(3, string.Empty);
            DA.SetData(4, string.Empty);
            DA.SetData(5, "Verifying SHA-256...");
        }

        protected override void AfterSolveInstance()
        {
            // Clear single-use promoted verification dict after all slots of this solve have read it.
            lock (_verifyLock)
            {
                _promotedResultsForNextSolve = null;
            }

            UpdatePreviewFromTokens(_solvedTokens);
            if (!IsFrozen && !_freezeCopyInProgress)
            {
                _freezePinCopyError = null;
                _lastReplayableSlots.Clear();
                _lastReplayableSlots.AddRange(_currentReplayableSlots);
                _freezeVerifyCts?.Cancel();
            }

            if (IsFrozen)
            {
                _isVerifyingLocalClip = false;
                if (_freezeCopyInProgress)
                {
                    RuntimeState.Phase = MediaNodePhase.Running;
                    RuntimeState.StatusText = "Freezing...";
                }
                else if (_pendingFreezeVerifySlots.Count > 0)
                {
                    RuntimeState.Phase = MediaNodePhase.Running;
                    RuntimeState.StatusText = "Verifying frozen...";
                    StartAsyncFrozenVerifyIfNeeded();
                }
                else if (!HasValidationError)
                {
                    RuntimeState.Phase = MediaNodePhase.Frozen;
                    RuntimeState.StatusText = _solvedTokens.Count > 0 ? "Frozen" : "Frozen (empty)";
                }
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            if (_hasHardInputValidationError)
            {
                _isVerifyingLocalClip = false;
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            if (LastErrorMessage != null && string.Equals(LastFailedSignature, GetCurrentFailureSignature(), StringComparison.Ordinal))
            {
                _isVerifyingLocalClip = false;
                RuntimeState.Phase = MediaNodePhase.Error;
                RuntimeState.StatusText = LastErrorMessage;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, LastErrorMessage);
                NotifyStatusStripStateChanged();
                FinalizeRunPinAfterSolve();
                return;
            }

            if (_pendingSpecs.Count > 0)
            {
                _isVerifyingLocalClip = _pendingSpecs.Any(s => !s.IsGuidMode && !string.IsNullOrWhiteSpace(s.ValidatedFilePath));
                ApplySelectedSlotPresentation();
                StartBackgroundVerificationIfNeeded();
            }
            else if (HasValidationError)
            {
                _isVerifyingLocalClip = false;
                RuntimeState.Phase = MediaNodePhase.Error;
            }
            else if (_solvedTokens.Count > 0)
            {
                _isVerifyingLocalClip = false;
                ApplySelectedSlotPresentation();
            }
            else
            {
                _isVerifyingLocalClip = false;
                RuntimeState.Phase = MediaNodePhase.Idle;
                RuntimeState.StatusText = "Idle";
            }

            NotifyStatusStripStateChanged();
            FinalizeRunPinAfterSolve();
        }

        private void ApplySelectedSlotPresentation()
        {
            var selected = RuntimeState.SelectedToken;
            if (!string.IsNullOrWhiteSpace(selected?.Summary))
            {
                RuntimeState.ModelBadge = selected.Summary;
            }

            if (IsFrozen
                || HasValidationError
                || HasActiveExecution
                || _freezeCopyInProgress
                || _pendingFreezeVerifySlots.Count > 0
                || RuntimeState.Phase is MediaNodePhase.Running or MediaNodePhase.Queued)
            {
                return;
            }

            if (selected != null)
            {
                var readiness = RookTokenReadinessClassifier.Classify(selected);
                switch (readiness)
                {
                    case RookTokenReadiness.VerifyingLocal:
                        RuntimeState.Phase = MediaNodePhase.Stale;
                        RuntimeState.StatusText = "Verifying...";
                        break;
                    case RookTokenReadiness.VerifiedLocal:
                        RuntimeState.Phase = MediaNodePhase.Cached;
                        RuntimeState.StatusText = "Verified";
                        break;
                    case RookTokenReadiness.Materialized:
                        RuntimeState.Phase = MediaNodePhase.Cached;
                        RuntimeState.StatusText = "Ready";
                        break;
                    default:
                        RuntimeState.Phase = MediaNodePhase.Stale;
                        RuntimeState.StatusText = _pendingSpecs.Count > 1
                            ? $"Pending ({_pendingSpecs.Count} items)"
                            : "Pending";
                        break;
                }
            }
            else if (_pendingSpecs.Count > 0)
            {
                RuntimeState.Phase = MediaNodePhase.Stale;
                RuntimeState.StatusText = _isVerifyingLocalClip ? "Verifying..." : $"{_pendingSpecs.Count} pending";
            }
        }

        private void StartBackgroundVerificationIfNeeded()
        {
            var localSpecs = _pendingSpecs.Where(s => !s.IsGuidMode && !string.IsNullOrWhiteSpace(s.ValidatedFilePath)).ToList();
            if (localSpecs.Count == 0)
                return;

            long captureGen;
            CancellationToken ct;
            lock (_verifyLock)
            {
                captureGen = _solveGeneration;
                if (_backgroundVerifyCts == null || _backgroundVerifyCts.IsCancellationRequested)
                    return;
                ct = _backgroundVerifyCts.Token;
            }

            TestLastBackgroundVerificationTask = Task.Run(async () =>
            {
                var results = new Dictionary<int, (string NormalizedPath, VideoProbeAndHashResult Result)>();
                var failures = new Dictionary<(int SlotIndex, string NormalizedPath, long Length, long MtimeTicks), string>();

                foreach (var spec in localSpecs)
                {
                    if (ct.IsCancellationRequested)
                        return;

                    try
                    {
                        spec.InFlightVerifyHandle ??= VideoMetadataCache.Shared.StartVerifyProbeAndPoster(
                            spec.ValidatedFilePath!,
                            generatePoster: true,
                            spec.ScopeId);
                        var res = await spec.InFlightVerifyHandle.WaitAsync(ct).ConfigureAwait(false);
                        results[spec.SlotIndex] = (spec.ValidatedFilePath!, res);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            var fi = new FileInfo(spec.ValidatedFilePath!);
                            long len = fi.Exists ? fi.Length : 0;
                            long ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                            failures[(spec.SlotIndex, spec.ValidatedFilePath!.ToLowerInvariant(), len, ticks)] = ex.Message;
                        }
                        catch
                        {
                            failures[(spec.SlotIndex, spec.ValidatedFilePath!.ToLowerInvariant(), 0, 0)] = ex.Message;
                        }
                    }
                }

                bool shouldExpire = false;
                lock (_verifyLock)
                {
                    if (!IsDisposed && _solveGeneration == captureGen && !ct.IsCancellationRequested)
                    {
                        _promotedResultsForNextSolve = results;
                        foreach (var f in failures)
                            _failedVerifications[f.Key] = f.Value;
                        _expectedSelfVerifySourceGen = captureGen;
                        shouldExpire = true;
                    }
                }

                if (shouldExpire)
                    SafeExpireSolution();
            }, CancellationToken.None);
        }

        public override void OnPageChanged(int clampedPage)
        {
            ApplySelectedSlotPresentation();
            base.OnPageChanged(clampedPage);
        }

        public override void OnFreezeToggled()
        {
            if (!SupportsRunAndFreeze) return;
            if (_freezeCopyInProgress)
            {
                _freezeCopyCts?.Cancel();
                _freezeCopyInProgress = false;
                PublishRuntimeStatus(MediaNodePhase.Cached, "Freeze cancelled");
                return;
            }

            bool turningOn = !IsFrozenByButton;
            if (turningOn)
            {
                StartAsyncFreezeCopyIfNeeded(activateFreezeButton: true);
                return;
            }

            _freezeCopyCts?.Cancel();
            _freezeVerifyCts?.Cancel();
            lock (_verifyLock)
            {
                _failedFrozenVerifications.Clear();
            }
            base.OnFreezeToggled();
        }

        private List<FrozenVideoSlot?> BuildStrippedFrozenSnapshot(List<FrozenVideoSlot?> sourceSlots)
        {
            var snapshot = new List<FrozenVideoSlot?>(sourceSlots.Count);
            foreach (var s in sourceSlots)
            {
                snapshot.Add(s == null ? null : s with { Token = StripTokenPathsKeepRoleKeys(s.Token) });
            }
            return snapshot;
        }

        private void StartAsyncFreezeCopyIfNeeded(bool activateFreezeButton)
        {
            var sourceSlots = (_currentReplayableSlots.Count > 0 ? _currentReplayableSlots : _lastReplayableSlots).ToList();
            if (sourceSlots.Count == 0 && !activateFreezeButton && _frozenVideoSlots.Count > 0)
            {
                // Reopening a saved .gh file with the Freeze pin held high restores _frozenVideoSlots in Read()
                // before any live solve has populated replayable slots; preserve the restored snapshot.
                return;
            }

            var frozenSnapshot = BuildStrippedFrozenSnapshot(sourceSlots);

            bool needsLocalCopy = sourceSlots.Any(s =>
                s?.Token != null
                && !s.Token.IsMaterialized
                && !string.IsNullOrWhiteSpace(s.ContentSha256)
                && !string.IsNullOrWhiteSpace(s.Token.FilePath));
            if (!needsLocalCopy)
            {
                _frozenVideoSlots.Clear();
                _frozenVideoSlots.AddRange(frozenSnapshot);
                if (activateFreezeButton && !IsFrozenByButton)
                    base.OnFreezeToggled();
                return;
            }

            _freezeCopyCts?.Cancel();
            _freezeCopyCts?.Dispose();
            _freezeCopyCts = new CancellationTokenSource();
            var ct = _freezeCopyCts.Token;

            _freezeCopyInProgress = true;
            _freezePinCopyError = null;
            PublishRuntimeStatus(MediaNodePhase.Running, "Freezing...");

            TestLastFreezeCopyTask = Task.Run(async () =>
            {
                var copiedPaths = new Dictionary<(string Sha256, string Extension), (string ValidatedPath, long Length, long MtimeTicks)>();
                try
                {
                    foreach (var slot in sourceSlots)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (slot?.Token == null || slot.Token.IsMaterialized)
                            continue;
                        if (string.IsNullOrWhiteSpace(slot.ContentSha256)
                            || string.IsNullOrWhiteSpace(slot.Token.FilePath)
                            || !File.Exists(slot.Token.FilePath))
                        {
                            throw new FileNotFoundException(
                                "Cannot freeze video: source video file is missing on disk.",
                                slot.Token.FilePath ?? string.Empty);
                        }

                        var storedPath = await VideoFreezeStore.StoreVerifiedCopyAsync(
                            slot.Token.FilePath!,
                            slot.ContentSha256!,
                            ct).ConfigureAwait(false);
                        var normSha = slot.ContentSha256!.Trim().ToLowerInvariant();
                        if (!VideoFreezeStore.TryValidateExtension(slot.Extension, out var normExt))
                            throw new InvalidOperationException($"Unsupported frozen video extension '{slot.Extension}'.");

                        var fi = new FileInfo(storedPath);
                        copiedPaths[(normSha, normExt)] = (storedPath, fi.Length, fi.LastWriteTimeUtc.Ticks);
                    }

                    DispatchOnUiThreadOrInline(() =>
                    {
                        if (IsDisposed || ct.IsCancellationRequested)
                            return;

                        lock (_verifyLock)
                        {
                            _failedFrozenVerifications.Clear();
                            foreach (var kv in copiedPaths)
                                _verifiedFrozenReplayPaths[kv.Key] = kv.Value;
                        }

                        _frozenVideoSlots.Clear();
                        _frozenVideoSlots.AddRange(frozenSnapshot);
                        _freezePinCopyError = null;
                        _freezeCopyInProgress = false;

                        if (activateFreezeButton && !IsFrozenByButton)
                            base.OnFreezeToggled();
                        else
                            SafeExpireSolution();
                    });
                }
                catch (OperationCanceledException)
                {
                    _freezeCopyInProgress = false;
                    PublishRuntimeStatus(null, "Freeze cancelled");
                }
                catch (Exception ex)
                {
                    if (!activateFreezeButton)
                        _freezePinCopyError = ex.Message;
                    _freezeCopyInProgress = false;
                    if (!IsDisposed)
                    {
                        SetNodeError(null, ShortError(ex.Message));
                        SafeExpireSolution();
                    }
                }
            }, CancellationToken.None);
        }

        private void StartAsyncFrozenVerifyIfNeeded()
        {
            var toVerify = _pendingFreezeVerifySlots.ToList();
            if (toVerify.Count == 0)
                return;

            _freezeVerifyCts?.Cancel();
            _freezeVerifyCts?.Dispose();
            _freezeVerifyCts = new CancellationTokenSource();
            var ct = _freezeVerifyCts.Token;

            TestLastFreezeVerifyTask = Task.Run(async () =>
            {
                var verifiedMap = new Dictionary<(string Sha256, string Extension), (string ValidatedPath, long Length, long MtimeTicks)>();
                var failedMap = new Dictionary<(int SlotIndex, string Sha256, string Extension, long Length, long MtimeTicks), string>();

                foreach (var (slotIndex, slot) in toVerify)
                {
                    if (ct.IsCancellationRequested)
                        return;

                    var normSha = slot.ContentSha256?.Trim().ToLowerInvariant() ?? string.Empty;
                    VideoFreezeStore.TryValidateExtension(slot.Extension, out var normExt);
                    long len = 0;
                    long ticks = 0;
                    if (VideoFreezeStore.TryGetUnverifiedCandidatePath(normSha, normExt, out var candPath))
                    {
                        try
                        {
                            var fi = new FileInfo(candPath);
                            len = fi.Exists ? fi.Length : 0;
                            ticks = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;
                        }
                        catch { }
                    }

                    try
                    {
                        var (ok, validatedPath) = await VideoFreezeStore.TryResolveFrozenPathAsync(normSha, normExt, ct).ConfigureAwait(false);
                        if (ok)
                        {
                            var fi = new FileInfo(validatedPath);
                            verifiedMap[(normSha, normExt)] = (validatedPath, fi.Length, fi.LastWriteTimeUtc.Ticks);
                        }
                        else
                        {
                            failedMap[(slotIndex, normSha, normExt, len, ticks)] = "Frozen video clip is missing or failed integrity verification.";
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        failedMap[(slotIndex, normSha, normExt, len, ticks)] = ex.Message;
                    }
                }

                bool changed = false;
                lock (_verifyLock)
                {
                    if (!IsDisposed && !ct.IsCancellationRequested)
                    {
                        foreach (var kv in verifiedMap)
                            _verifiedFrozenReplayPaths[kv.Key] = kv.Value;
                        foreach (var kv in failedMap)
                            _failedFrozenVerifications[kv.Key] = kv.Value;
                        changed = true;
                    }
                }

                if (changed && !IsDisposed && IsFrozen)
                    SafeExpireSolution();
            }, CancellationToken.None);
        }

        protected override string? GetCurrentFailureSignature()
            => string.Join("|", _pendingSpecs.Select(s => s.OpaquePendingKey));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes
            => _pendingSpecs.Select(s => s.OpaquePendingKey).ToArray();

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var selected = requiredOutputKeys == null
                ? _pendingSpecs.ToList()
                : _pendingSpecs.Where(s => requiredOutputKeys.Contains(s.OpaquePendingKey)).ToList();
            long captureGen;
            lock (_verifyLock) captureGen = _solveGeneration;

            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, captureGen, ct),
                selected.Count,
                0m,
                0,
                selected.Count > 0 ? string.Join("|", selected.Select(s => s.OpaquePendingKey)) : null);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private async Task ExecuteSnapshotAsync(List<PendingVideoLoadSpec> specs, long captureGen, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            PublishRuntimeStatus(MediaNodePhase.Running, "Verifying...");

            var executedResults = new Dictionary<int, (string NormalizedPath, VideoProbeAndHashResult Result)>();

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                if (spec.IsGuidMode && spec.ExternalArtifactId is { } guid)
                {
                    var guidHash = RecipeHasher.Compute("load_video_guid", new Dictionary<string, object?>
                    {
                        ["artifact_id"] = guid.ToString("D"),
                    });

                    await CacheStore.RunCoalescedAsync(guidHash, async () =>
                    {
                        if (CacheStore.TryGet(guidHash, out _))
                            return;

                        var env = await MediaClient.GetArtifactAsync(guid, ct).ConfigureAwait(false);
                        if (!RookMediaHttpClient.IsVideoArtifactKind(env.Kind)
                            && !env.RolePaths.ContainsKey("video"))
                        {
                            throw new InvalidOperationException(
                                $"Artifact {guid:D} does not expose a video artifact or 'video' role (kind: {env.Kind}).");
                        }

                        string? videoPath = env.RolePaths.TryGetValue("video", out var rp) && !string.IsNullOrWhiteSpace(rp)
                            ? rp
                            : env.FilePath;
                        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) || new FileInfo(videoPath).Length <= 0)
                        {
                            throw new InvalidOperationException($"Artifact {guid:D} 'video' blob is missing or empty on disk.");
                        }

                        var probe = await FfmpegVideoService.ProbeAsync(videoPath!, ct).ConfigureAwait(false);
                        var meta = BuildScalarMetadata(probe);
                        var token = MediaToken.FromArtifactEnvelope(
                            env,
                            MediaKind.Video,
                            guidHash,
                            primaryRole: "video",
                            summary: $"Gallery {guid.ToString("D")[..8]}");
                        CacheStore.Put(guidHash, token, metadata: meta);
                    }).ConfigureAwait(false);

                    // Always read canonical entry outside RunCoalescedAsync so concurrent joining callers publish transient aliases cleanly!
                    if (CacheStore.TryGet(guidHash, out var canonical) && canonical != null)
                        CacheStore.PutTransientAlias(spec.OpaquePendingKey, canonical.Token, metadata: canonical.Metadata);
                }
                else if (!string.IsNullOrWhiteSpace(spec.ValidatedFilePath))
                {
                    var verified = spec.InFlightVerifyHandle != null
                        ? await spec.InFlightVerifyHandle.WaitAsync(ct).ConfigureAwait(false)
                        : await VideoMetadataCache.Shared.VerifyProbeAndPosterAsync(spec.ValidatedFilePath!, generatePoster: true, ct, spec.ScopeId).ConfigureAwait(false);

                    var stableTokenHash = ComputeLocalSourceRecipeHash(verified.FullPath);
                    var shaCacheKey = ComputeSourceRecipeHash(verified.Sha256);
                    var warmToken = new MediaToken(
                        MediaKind.Video,
                        stableTokenHash,
                        ArtifactId: null,
                        Role: "video",
                        ArtifactKind: "imported_video",
                        FilePath: verified.FullPath,
                        PreviewImagePath: verified.PosterPath,
                        Summary: Path.GetFileName(verified.FullPath),
                        ExpectedCacheKey: shaCacheKey)
                    {
                        ContentSha256 = verified.Sha256,
                    };

                    var meta = BuildScalarMetadata(verified.Probe);
                    CacheStore.Put(shaCacheKey, warmToken, metadata: meta);
                    // Publish into THIS waiter's AsyncLocal scope so downstream FrameExtract sees verified ContentSha256 immediately.
                    CacheStore.PutTransientAlias(spec.OpaquePendingKey, warmToken, metadata: meta);
                    executedResults[spec.SlotIndex] = (spec.ValidatedFilePath!, verified);
                }
            }

            if (executedResults.Count > 0)
            {
                lock (_verifyLock)
                {
                    if (_solveGeneration == captureGen)
                    {
                        _promotedResultsForNextSolve = executedResults;
                        _expectedSelfVerifySourceGen = captureGen;
                    }
                }
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Ready");
        }

        private static IReadOnlyDictionary<string, string?> BuildScalarMetadata(VideoProbeResult probe)
            => new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["duration_sec"] = probe.DurationSec.ToString("R", CultureInfo.InvariantCulture),
                ["fps"] = probe.Fps.ToString("R", CultureInfo.InvariantCulture),
                ["dimensions"] = probe.DimensionsText,
            };

        private static void ExtractScalarsFromMetadata(
            IReadOnlyDictionary<string, string?>? meta,
            out double durationSec,
            out double fps,
            out string dimensions)
        {
            durationSec = 0.0;
            fps = 0.0;
            dimensions = string.Empty;
            if (meta == null) return;

            if (meta.TryGetValue("duration_sec", out var ds))
                double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out durationSec);
            if (meta.TryGetValue("fps", out var fs))
                double.TryParse(fs, NumberStyles.Float, CultureInfo.InvariantCulture, out fps);
            if (meta.TryGetValue("dimensions", out var dim) && dim != null)
                dimensions = dim;
        }
    }
}
