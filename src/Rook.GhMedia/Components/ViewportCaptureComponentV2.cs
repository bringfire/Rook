using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rhino;
using Rhino.Display;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Masking;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    internal static class ViewportCaptureV2Helpers
    {
        public static GH_Path ResolvePassPath(GH_Path sourcePath, int cameraIndex)
        {
            if (sourcePath == null) throw new ArgumentNullException(nameof(sourcePath));
            if (cameraIndex < 0) throw new ArgumentOutOfRangeException(nameof(cameraIndex));
            return sourcePath.AppendElement(cameraIndex);
        }

        public static void ValidateAndVerifyCaptureResponse(
            string? expectedAppliedCameraHash,
            string? expectedResolvedDisplayMode,
            ArtifactEnvelopeDto envelope,
            bool requireCameraVerification,
            bool requireDisplayModeVerification,
            bool requireZBufferMetricSource = false)
        {
            if (envelope == null) throw new ArgumentNullException(nameof(envelope));

            if (requireCameraVerification)
            {
                if (string.IsNullOrWhiteSpace(expectedAppliedCameraHash))
                    throw new InvalidOperationException("Expected applied_camera_hash was missing on client side.");

                if (!envelope.Metadata.TryGetValue("applied_camera_hash", out var actualHash)
                    || string.IsNullOrWhiteSpace(actualHash))
                {
                    throw new InvalidOperationException(
                        "Capture handler omitted 'applied_camera_hash' for a Camera override. Redeploy latest RookNative and Rook companion.");
                }

                if (!string.Equals(actualHash.Trim(), expectedAppliedCameraHash.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Camera override verification failed: expected applied_camera_hash '{expectedAppliedCameraHash}', got '{actualHash}'.");
                }
            }

            if (requireDisplayModeVerification && !string.IsNullOrWhiteSpace(expectedResolvedDisplayMode))
            {
                envelope.Metadata.TryGetValue("resolved_display_mode", out var actualMode);
                if (string.IsNullOrWhiteSpace(actualMode))
                    envelope.Metadata.TryGetValue("display_mode", out actualMode);

                if (string.IsNullOrWhiteSpace(actualMode))
                {
                    throw new InvalidOperationException(
                        $"Capture handler omitted 'resolved_display_mode' (expected '{expectedResolvedDisplayMode}'). Redeploy latest Rook companion.");
                }

                if (!string.Equals(actualMode.Trim(), expectedResolvedDisplayMode.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Display mode verification failed: requested '{expectedResolvedDisplayMode}', rendered '{actualMode}'.");
                }
            }

            if (requireZBufferMetricSource)
            {
                if (!envelope.Metadata.TryGetValue("depth_source", out var depthSource)
                    || !string.Equals(depthSource?.Trim(), "zbuffer_metric", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Aligned camera depth capture requires 'depth_source=zbuffer_metric' (got '{depthSource ?? "<missing>"}').");
                }
            }
        }
    }

    public sealed class ViewportCaptureComponentV2 : MediaComponentBase
    {
        internal sealed record ExtraPassSpec(
            string RecipeHash,
            string RequestedMode,
            string ResolvedEnglishMode,
            bool NeedsCapture);

        private sealed record PendingCaptureSpec(
            GH_Path SourcePath,
            int CameraIndex,
            string ImageHash,
            string? DepthHash,
            string? ViewName,
            string? RequestedDisplayMode,
            string? ResolvedDisplayMode,
            int Width,
            int Height,
            bool IncludeDepth,
            CameraToken? Camera,
            string? ExpectedAppliedCameraHash,
            bool NeedsImageCapture,
            bool NeedsDepthCapture,
            IReadOnlyList<ExtraPassSpec> ExtraPasses);

        internal sealed record FrozenCaptureSlotV2(
            int[] SourcePathIndices,
            int CameraIndex,
            MediaToken? Image,
            MediaToken? Depth,
            List<MediaToken?> Passes);

        private readonly List<PendingCaptureSpec> _allSpecs = new();
        private readonly List<FrozenCaptureSlotV2?> _currentSlots = new();
        private readonly List<FrozenCaptureSlotV2?> _frozenSlots = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly Dictionary<GH_Path, int> _branchCameraCounters = new();

        private long _captureRevision = 1;
        private string _capturedDocKey = "no-doc";
        private uint? _capturedDocSerial;
        private string? _capturedViewId;
        private string? _capturedHostDisplayMode;
        private bool _forceDirectRecapture;
        private int _frozenReplayIndex;

        internal Func<(string DocKey, uint? DocSerial, string? ViewId, string? HostDisplayMode)>? TestActiveDocAndViewSnapshotOverride { get; set; }
        internal Func<string, (bool Found, string? EnglishName)>? TestDisplayModeResolverOverride { get; set; }
        internal Func<CameraToken, int, int, string?>? TestAppliedCameraHashResolverOverride { get; set; }
        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to capture";

        internal void TriggerDirectRunRefreshForTest() => OnDirectRunRequested();

        public ViewportCaptureComponentV2()
            : base(
                "Rook Viewport Capture",
                "RookView",
                "Captures a Rhino viewport (with optional detached Camera, native Z-buffer depth, and multi-mode Passes) into Rook's ArtifactStore.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000011");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.ViewportCapture();

        internal void ApplyUpgradedState(
            long captureRevision,
            bool isFrozenButton,
            IReadOnlyList<(MediaToken? Image, MediaToken? Depth)?> legacyFrozenPairs,
            float? cardW,
            float? cardH,
            bool isPreviewCollapsed = false)
        {
            _captureRevision = Math.Max(1L, captureRevision);
            _frozenSlots.Clear();
            var baseFrozenTokens = new List<MediaToken?>(legacyFrozenPairs.Count);

            for (int i = 0; i < legacyFrozenPairs.Count; i++)
            {
                var pair = legacyFrozenPairs[i];
                if (pair == null || (pair.Value.Image == null && pair.Value.Depth == null))
                {
                    _frozenSlots.Add(null);
                    baseFrozenTokens.Add(null);
                }
                else
                {
                    var img = StripTokenPathsKeepRoleKeys(pair.Value.Image);
                    var depth = StripTokenPathsKeepRoleKeys(pair.Value.Depth);
                    _frozenSlots.Add(new FrozenCaptureSlotV2(
                        new[] { 0 },
                        i,
                        img,
                        depth,
                        new List<MediaToken?>()));
                    baseFrozenTokens.Add(img);
                }
            }

            RestoreUpgradeBaseState(isFrozenButton, baseFrozenTokens, cardW, cardH, isPreviewCollapsed);
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetInt64("RookMedia_CaptureRevision", _captureRevision);
            var safeSlots = _frozenSlots.Select(s => s == null
                ? null
                : new FrozenCaptureSlotV2(
                    s.SourcePathIndices,
                    s.CameraIndex,
                    StripTokenPathsKeepRoleKeys(s.Image),
                    StripTokenPathsKeepRoleKeys(s.Depth),
                    s.Passes.Select(StripTokenPathsKeepRoleKeys).ToList())).ToList();
            writer.SetString("RookMedia_FrozenSlotsV2Json", JsonSerializer.Serialize(safeSlots));
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("RookMedia_CaptureRevision"))
                _captureRevision = Math.Max(1L, reader.GetInt64("RookMedia_CaptureRevision"));

            if (reader.ItemExists("RookMedia_FrozenSlotsV2Json"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<FrozenCaptureSlotV2?>>(reader.GetString("RookMedia_FrozenSlotsV2Json"));
                    _frozenSlots.Clear();
                    if (parsed != null)
                    {
                        foreach (var slot in parsed)
                        {
                            _frozenSlots.Add(slot == null
                                ? null
                                : new FrozenCaptureSlotV2(
                                    slot.SourcePathIndices ?? new[] { 0 },
                                    slot.CameraIndex,
                                    StripTokenPathsKeepRoleKeys(slot.Image),
                                    StripTokenPathsKeepRoleKeys(slot.Depth),
                                    (slot.Passes ?? new List<MediaToken?>()).Select(StripTokenPathsKeepRoleKeys).ToList()));
                        }
                    }
                }
                catch
                {
                }
            }
            return base.Read(reader);
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter("View", "View", "Optional Rhino view name (ignored when Camera override is connected).", GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddTextParameter("DisplayMode", "Mode", "Optional primary display mode name (e.g. Shaded, Rendered, Arctic).", GH_ParamAccess.item);
            pManager[1].Optional = true;
            pManager.AddIntegerParameter("Width", "Width", "Capture width in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Height", "Height", "Capture height in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddBooleanParameter("IncludeDepth", "Depth", "Also capture a metric Z-buffer depth pass.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to capture.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock cached capture and block re-capture.", GH_ParamAccess.item, false);
            pManager.AddParameter(new CameraTokenParam(), "Camera", "Cam", "Optional Rook CameraToken overriding viewport optics deterministically.", GH_ParamAccess.item);
            pManager[7].Optional = true;
            pManager.AddTextParameter("ExtraModes", "Extra", "Optional additional display mode names captured with identical camera & clips into Passes.", GH_ParamAccess.list);
            pManager[8].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Primary captured viewport ImageToken.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Depth", "Depth", "Optional depth map ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Capture status.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Passes", "Pass", "Ordered ExtraModes pass ImageTokens branched at {sourcePath; cameraIndex}.", GH_ParamAccess.tree);
        }

        protected override void OnDirectRunRequested()
        {
            if (!IsFrozen)
            {
                (_capturedDocKey, _capturedDocSerial, _capturedViewId, _capturedHostDisplayMode) = GetActiveDocAndViewSnapshot();
                _captureRevision = Math.Max(_captureRevision + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _forceDirectRecapture = true;
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount = Math.Max(1, _allSpecs.Sum(s =>
                    1 + (s.IncludeDepth && s.DepthHash != null ? 1 : 0) + s.ExtraPasses.Count));
            }
        }

        protected override void BeforeSolveInstance()
        {
            _allSpecs.Clear();
            _currentSlots.Clear();
            _solvedTokens.Clear();
            _branchCameraCounters.Clear();
            _frozenReplayIndex = 0;
            (_capturedDocKey, _capturedDocSerial, _capturedViewId, _capturedHostDisplayMode) = GetActiveDocAndViewSnapshot();
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            string? viewName = null;
            string? displayMode = null;
            int width = 1024;
            int height = 1024;
            bool includeDepth = false;
            bool run = false;
            bool freezeInput = false;
            CameraTokenGoo? camGoo = null;
            var extraModeInputs = new List<string>();

            DA.GetData(0, ref viewName);
            DA.GetData(1, ref displayMode);
            DA.GetData(2, ref width);
            DA.GetData(3, ref height);
            DA.GetData(4, ref includeDepth);
            DA.GetData(5, ref run);
            DA.GetData(6, ref freezeInput);
            bool hasCamData = DA.GetData(7, ref camGoo);
            DA.GetDataList(8, extraModeInputs);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (IsFrozen && _frozenSlots.Count > 0)
            {
                var idx = _frozenReplayIndex++;
                var slot = idx < _frozenSlots.Count ? _frozenSlots[idx] : null;
                var frozenPasses = new GH_Structure<ImageTokenGoo>();
                if (slot == null)
                {
                    DA.SetData(0, null);
                    DA.SetData(1, null);
                    DA.SetData(2, string.Empty);
                    DA.SetData(3, "Frozen (no cached item for slot)");
                    DA.SetDataTree(4, frozenPasses);
                    return;
                }

                if (slot.Image != null)
                    _solvedTokens.Add(slot.Image);
                if (slot.Depth != null)
                    _solvedTokens.Add(slot.Depth);

                var frozenPassPath = ViewportCaptureV2Helpers.ResolvePassPath(new GH_Path(slot.SourcePathIndices), slot.CameraIndex);
                if (slot.Passes.Count > 0)
                    frozenPasses.EnsurePath(frozenPassPath);

                foreach (var pTok in slot.Passes)
                {
                    if (pTok != null)
                    {
                        _solvedTokens.Add(pTok);
                        frozenPasses.Append(new ImageTokenGoo(pTok), frozenPassPath);
                    }
                    else
                    {
                        // Preserve null slot positions so List Item indices never shift.
                        frozenPasses.Append(null!, frozenPassPath);
                    }
                }

                if (slot.Image != null)
                {
                    DA.SetData(0, new ImageTokenGoo(slot.Image));
                    DA.SetData(2, slot.Image.ArtifactId?.ToString("D") ?? string.Empty);
                }
                else
                {
                    DA.SetData(0, null);
                    DA.SetData(2, string.Empty);
                }

                if (slot.Depth != null)
                    DA.SetData(1, new ImageTokenGoo(slot.Depth));
                else
                    DA.SetData(1, null);

                DA.SetData(3, "Frozen");
                DA.SetDataTree(4, frozenPasses);
                return;
            }

            // Reserve positional slot up front so a validation early-return leaves a null hole
            // instead of shifting subsequent valid iterations left on Freeze replay.
            int slotIndex = _currentSlots.Count;
            _currentSlots.Add(null);

            var sourcePath = DA.ParameterTargetPath(0) ?? new GH_Path(0);
            int camIdx = _branchCameraCounters.TryGetValue(sourcePath, out int prevCount) ? prevCount : 0;
            _branchCameraCounters[sourcePath] = camIdx + 1;
            var passPath = ViewportCaptureV2Helpers.ResolvePassPath(sourcePath, camIdx);
            var iterPasses = new GH_Structure<ImageTokenGoo>();

            viewName = string.IsNullOrWhiteSpace(viewName) ? null : viewName!.Trim();
            displayMode = string.IsNullOrWhiteSpace(displayMode) ? null : displayMode!.Trim();
            width = Math.Clamp(width, 100, 4000);
            height = Math.Clamp(height, 100, 4000);

            var camera = hasCamData ? camGoo?.Value : null;
            if (Params.Input[7].SourceCount > 0 && camera == null)
            {
                HasValidationError = true;
                SetNodeError(null, "Missing Camera");
                AddRuntimeMessage(
                    GH_RuntimeMessageLevel.Error,
                    "Camera wire is connected but produced no valid CameraToken. Refusing to fall back to active viewport optics.");
                DA.SetData(0, null);
                DA.SetData(1, null);
                DA.SetData(2, string.Empty);
                DA.SetData(3, "Missing Camera");
                DA.SetDataTree(4, iterPasses);
                return;
            }

            string? expectedAppliedCameraHash = null;
            if (camera != null)
            {
                if (TestAppliedCameraHashResolverOverride != null)
                {
                    expectedAppliedCameraHash = TestAppliedCameraHashResolverOverride(camera, width, height);
                }
                else
                {
                    var doc = RhinoDoc.ActiveDoc;
                    if (doc == null)
                    {
                        HasValidationError = true;
                        AddRuntimeMessage(GH_RuntimeMessageLevel.Error, "No active Rhino document for Camera override.");
                        DA.SetData(0, null);
                        DA.SetData(1, null);
                        DA.SetData(2, string.Empty);
                        DA.SetData(3, "No active doc");
                        DA.SetDataTree(4, iterPasses);
                        return;
                    }
                    expectedAppliedCameraHash = RhinoCameraProjector.ComputeExpectedAppliedCameraHash(doc, camera, width, height);
                }
            }

            if (!TryResolveDisplayMode(displayMode, _capturedHostDisplayMode, out var resolvedPrimaryMode, out var modeErr))
            {
                HasValidationError = true;
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, modeErr!);
                DA.SetData(0, null);
                DA.SetData(1, null);
                DA.SetData(2, string.Empty);
                DA.SetData(3, ShortError(modeErr!));
                DA.SetDataTree(4, iterPasses);
                return;
            }

            var extraModesResolved = new List<(string Requested, string ResolvedEnglish)>();
            foreach (var rawExtra in extraModeInputs)
            {
                if (string.IsNullOrWhiteSpace(rawExtra))
                    continue;
                if (!TryResolveDisplayMode(rawExtra.Trim(), fallbackHostMode: null, out var resolvedExtra, out var extraErr))
                {
                    HasValidationError = true;
                    AddRuntimeMessage(GH_RuntimeMessageLevel.Error, extraErr!);
                    DA.SetData(0, null);
                    DA.SetData(1, null);
                    DA.SetData(2, string.Empty);
                    DA.SetData(3, ShortError(extraErr!));
                    DA.SetDataTree(4, iterPasses);
                    return;
                }
                extraModesResolved.Add((rawExtra.Trim(), resolvedExtra!));
            }

            var docKey = _capturedDocKey;
            // Include post-aspect + post-B_doc-clip hash for Camera overrides, or pinned viewport UUID otherwise.
            var viewKey = BuildViewScopeKey(camera, expectedAppliedCameraHash, viewName, _capturedViewId);
            var imgHash = ComputeCaptureRecipeHash("capture_viewport", docKey, viewKey, resolvedPrimaryMode, width, height, _captureRevision);

            string? depthHash = includeDepth
                ? ComputeCaptureRecipeHash("capture_depth", docKey, viewKey, "zbuffer_metric", width, height, _captureRevision)
                : null;

            CacheStore.TryGet(imgHash, out var cachedImg);
            CachedMediaEntry? cachedDepth = null;
            if (depthHash != null) CacheStore.TryGet(depthHash, out cachedDepth);

            bool missingImg = cachedImg == null;
            bool missingDepth = includeDepth && cachedDepth == null;

            var extraSpecs = new List<ExtraPassSpec>(extraModesResolved.Count);
            var passTokens = new List<MediaToken?>(extraModesResolved.Count);
            int missingExtras = 0;

            if (extraModesResolved.Count > 0)
                iterPasses.EnsurePath(passPath);

            foreach (var (reqMode, resMode) in extraModesResolved)
            {
                var passHash = ComputeCaptureRecipeHash("capture_viewport", docKey, viewKey, resMode, width, height, _captureRevision);
                bool hasCached = CacheStore.TryGet(passHash, out var cachedPass) && cachedPass != null;
                if (!hasCached) missingExtras++;

                extraSpecs.Add(new ExtraPassSpec(passHash, reqMode, resMode, !hasCached));
                var pToken = cachedPass?.Token ?? new MediaToken(MediaKind.Image, passHash, Role: "image", Summary: $"{resMode} {width}x{height}");
                passTokens.Add(pToken);
                _solvedTokens.Add(pToken);
                iterPasses.Append(new ImageTokenGoo(pToken), passPath);
            }

            _allSpecs.Add(new PendingCaptureSpec(
                sourcePath,
                camIdx,
                imgHash,
                depthHash,
                viewName,
                displayMode,
                resolvedPrimaryMode,
                width,
                height,
                includeDepth,
                camera,
                expectedAppliedCameraHash,
                missingImg,
                missingDepth,
                extraSpecs));

            var imgToken = cachedImg?.Token ?? new MediaToken(MediaKind.Image, imgHash, Role: "image", Summary: $"Viewport {width}x{height}");
            _solvedTokens.Insert(0, imgToken);

            MediaToken? depthToken = null;
            if (includeDepth && depthHash != null)
            {
                depthToken = cachedDepth?.Token ?? new MediaToken(MediaKind.Image, depthHash, Role: "image", Summary: $"Depth {width}x{height}");
                _solvedTokens.Add(depthToken);
            }

            var materializedPasses = passTokens.Select(t => t is { IsMaterialized: true } ? t : null).ToList();
            bool anySlotMaterialized = imgToken.IsMaterialized || depthToken?.IsMaterialized == true || materializedPasses.Any(p => p != null);
            _currentSlots[slotIndex] = anySlotMaterialized
                ? new FrozenCaptureSlotV2(
                    sourcePath.Indices,
                    camIdx,
                    imgToken.IsMaterialized ? imgToken : null,
                    depthToken?.IsMaterialized == true ? depthToken : null,
                    materializedPasses)
                : null;

            if (missingImg || missingDepth || missingExtras > 0)
            {
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount += (missingImg ? 1 : 0) + (missingDepth ? 1 : 0) + missingExtras;
            }

            RuntimeState.ModelBadge = camera != null
                ? (string.IsNullOrWhiteSpace(camera.Name) ? $"Cam ({resolvedPrimaryMode ?? "Active"})" : camera.Name)
                : (resolvedPrimaryMode ?? viewName ?? "Active View");

            var hasActiveError = !string.IsNullOrWhiteSpace(LastErrorMessage)
                && (string.IsNullOrEmpty(LastFailedSignature)
                    || LastFailedSignature!.Contains(imgHash, StringComparison.Ordinal));
            var statusText = IsFrozen
                ? "Frozen"
                : (HasStaleOrUncachedWork
                    ? (hasActiveError ? $"Error: {LastErrorMessage}" : "Ready to capture")
                    : "Captured");

            DA.SetData(0, new ImageTokenGoo(imgToken));
            if (depthToken != null) DA.SetData(1, new ImageTokenGoo(depthToken));
            DA.SetData(2, imgToken.ArtifactId?.ToString("D") ?? string.Empty);
            DA.SetData(3, statusText);
            DA.SetDataTree(4, iterPasses);
        }

        protected override void AfterSolveInstance()
        {
            UpdatePreviewFromTokens(_solvedTokens);
            if (!IsFrozen)
            {
                _frozenSlots.Clear();
                _frozenSlots.AddRange(_currentSlots);
                var freezeList = _currentSlots.Select(s => s?.Image).ToList();
                RecordPositionalTokensForFreeze(freezeList);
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
                RuntimeState.Phase = MediaNodePhase.Error;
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

            if (HasStaleOrUncachedWork)
            {
                if (RuntimeState.Phase is not (MediaNodePhase.Running or MediaNodePhase.Queued))
                {
                    RuntimeState.Phase = MediaNodePhase.Stale;
                    RuntimeState.StatusText = "Ready to capture";
                }
            }
            else if (_solvedTokens.Count > 0)
            {
                RuntimeState.Phase = MediaNodePhase.Cached;
                RuntimeState.StatusText = "Captured";
            }
            else
            {
                RuntimeState.Phase = MediaNodePhase.Idle;
                RuntimeState.StatusText = "Idle";
            }

            FinalizeRunPinAfterSolve();
        }

        protected override string? GetCurrentFailureSignature()
            => string.Join("|", _allSpecs.Select(s =>
                s.ImageHash + ":" + (s.DepthHash ?? string.Empty) + ":" + string.Join(",", s.ExtraPasses.Select(p => p.RecipeHash))));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes =>
            _allSpecs
                .SelectMany(s =>
                {
                    var list = new List<string>(2 + s.ExtraPasses.Count);
                    if (s.NeedsImageCapture) list.Add(s.ImageHash);
                    if (s.NeedsDepthCapture && s.DepthHash is { } dh) list.Add(dh);
                    foreach (var p in s.ExtraPasses)
                    {
                        if (p.NeedsCapture) list.Add(p.RecipeHash);
                    }
                    return list;
                })
                .ToArray();

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var forceRecapture = _forceDirectRecapture;
            _forceDirectRecapture = false;
            var docKey = _capturedDocKey;
            var docSerial = _capturedDocSerial;
            var viewId = _capturedViewId;
            var hostDisplayMode = _capturedHostDisplayMode;
            var rev = _captureRevision;

            var selected = new List<PendingCaptureSpec>(_allSpecs.Count);
            int totalItems = 0;

            foreach (var spec in _allSpecs)
            {
                bool wantImg = (requiredOutputKeys == null || requiredOutputKeys.Contains(spec.ImageHash))
                    && (forceRecapture || spec.NeedsImageCapture);
                bool wantDepth = spec.IncludeDepth && spec.DepthHash != null
                    && (requiredOutputKeys == null || requiredOutputKeys.Contains(spec.DepthHash))
                    && (forceRecapture || spec.NeedsDepthCapture);
                var selectedExtras = spec.ExtraPasses
                    .Where(p => (requiredOutputKeys == null || requiredOutputKeys.Contains(p.RecipeHash))
                        && (forceRecapture || p.NeedsCapture))
                    .Select(p => p with { NeedsCapture = true })
                    .ToList();

                int specCount = (wantImg ? 1 : 0) + (wantDepth ? 1 : 0) + selectedExtras.Count;
                if (specCount == 0)
                    continue;

                var effectiveResolvedMode = spec.ResolvedDisplayMode;
                var effectiveExpectedCamHash = spec.ExpectedAppliedCameraHash;
                var effectiveImgHash = spec.ImageHash;
                var effectiveDepthHash = wantDepth ? spec.DepthHash : null;

                if (forceRecapture)
                {
                    if (string.IsNullOrWhiteSpace(spec.RequestedDisplayMode)
                        || string.Equals(spec.RequestedDisplayMode.Trim(), "current", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!TryResolveDisplayMode(spec.RequestedDisplayMode, hostDisplayMode, out effectiveResolvedMode, out var modeErr))
                            throw new InvalidOperationException(modeErr ?? "Cannot resolve display mode for active host viewport.");
                    }

                    if (spec.Camera != null)
                    {
                        var activeDoc = RhinoDoc.ActiveDoc;
                        if (activeDoc != null)
                            effectiveExpectedCamHash = RhinoCameraProjector.ComputeExpectedAppliedCameraHash(activeDoc, spec.Camera, spec.Width, spec.Height);
                    }

                    var refreshedViewKey = BuildViewScopeKey(spec.Camera, effectiveExpectedCamHash, spec.ViewName, viewId);
                    effectiveImgHash = ComputeCaptureRecipeHash("capture_viewport", docKey, refreshedViewKey, effectiveResolvedMode, spec.Width, spec.Height, rev);
                    effectiveDepthHash = wantDepth
                        ? ComputeCaptureRecipeHash("capture_depth", docKey, refreshedViewKey, "zbuffer_metric", spec.Width, spec.Height, rev)
                        : null;
                    selectedExtras = selectedExtras
                        .Select(p => p with
                        {
                            RecipeHash = ComputeCaptureRecipeHash("capture_viewport", docKey, refreshedViewKey, p.ResolvedEnglishMode, spec.Width, spec.Height, rev),
                        })
                        .ToList();
                }

                totalItems += specCount;
                selected.Add(spec with
                {
                    ImageHash = effectiveImgHash,
                    DepthHash = effectiveDepthHash,
                    ResolvedDisplayMode = effectiveResolvedMode,
                    ExpectedAppliedCameraHash = effectiveExpectedCamHash,
                    IncludeDepth = wantDepth,
                    NeedsImageCapture = wantImg,
                    NeedsDepthCapture = wantDepth,
                    ExtraPasses = selectedExtras,
                });
            }

            if (totalItems == 0)
                return new NodeExecutionPlan(_ => Task.CompletedTask, 0, 0m, 0, null);

            var failureSig = string.Join("|", selected.Select(s =>
                s.ImageHash + ":" + (s.DepthHash ?? string.Empty) + ":" + string.Join(",", s.ExtraPasses.Select(p => p.RecipeHash))));

            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, docKey, docSerial, viewId, rev, forceRecapture, ct),
                totalItems,
                0m,
                0,
                failureSig);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private async Task ExecuteSnapshotAsync(
            List<PendingCaptureSpec> specs,
            string docKey,
            uint? docSerial,
            string? viewId,
            long revision,
            bool forceRecapture,
            CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            PublishRuntimeStatus(MediaNodePhase.Running, "Capturing...");

            using (CameraPreviewSuppressor.Enter())
            {
                foreach (var spec in specs)
                {
                    ct.ThrowIfCancellationRequested();

                    var viewKey = BuildViewScopeKey(spec.Camera, spec.ExpectedAppliedCameraHash, spec.ViewName, viewId);
                    var camDto = spec.Camera?.ToCameraSpecDto();
                    bool verifyCam = spec.Camera != null;

                    var imgHash = forceRecapture
                        ? ComputeCaptureRecipeHash("capture_viewport", docKey, viewKey, spec.ResolvedDisplayMode, spec.Width, spec.Height, revision)
                        : spec.ImageHash;

                    if (spec.NeedsImageCapture || forceRecapture)
                    {
                        await CacheStore.RunCoalescedAsync(imgHash, async () =>
                        {
                            if (!forceRecapture && CacheStore.TryGet(imgHash, out _))
                                return;

                            var viewportEnv = await MediaClient.CaptureViewportAsync(
                                new ViewportCaptureRequestDto(
                                    spec.ViewName,
                                    spec.ResolvedDisplayMode,
                                    spec.Width,
                                    spec.Height,
                                    DocumentSerialNumber: docSerial,
                                    ViewId: viewId,
                                    Camera: camDto),
                                ct).ConfigureAwait(false);

                            ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                                spec.ExpectedAppliedCameraHash,
                                spec.ResolvedDisplayMode,
                                viewportEnv,
                                requireCameraVerification: verifyCam,
                                requireDisplayModeVerification: !string.IsNullOrWhiteSpace(spec.ResolvedDisplayMode));

                            var imgToken = MediaToken.FromArtifactEnvelope(
                                viewportEnv,
                                MediaKind.Image,
                                imgHash,
                                primaryRole: "image",
                                summary: $"Viewport {spec.Width}x{spec.Height}");
                            CacheStore.Put(imgHash, imgToken);
                        }).ConfigureAwait(false);
                    }

                    if (spec.IncludeDepth && spec.DepthHash != null)
                    {
                        var depthHash = forceRecapture
                            ? ComputeCaptureRecipeHash("capture_depth", docKey, viewKey, "zbuffer_metric", spec.Width, spec.Height, revision)
                            : spec.DepthHash;

                        await CacheStore.RunCoalescedAsync(depthHash, async () =>
                        {
                            if (!forceRecapture && CacheStore.TryGet(depthHash, out _))
                                return;

                            var depthEnv = await MediaClient.CaptureDepthAsync(
                                new DepthCaptureRequestDto(
                                    spec.ViewName,
                                    Math.Max(spec.Width, spec.Height),
                                    spec.Width,
                                    spec.Height,
                                    DocumentSerialNumber: docSerial,
                                    ViewId: viewId,
                                    Camera: camDto,
                                    RequireZBuffer: true),
                                ct).ConfigureAwait(false);

                            ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                                spec.ExpectedAppliedCameraHash,
                                expectedResolvedDisplayMode: null,
                                depthEnv,
                                requireCameraVerification: verifyCam,
                                requireDisplayModeVerification: false,
                                requireZBufferMetricSource: true);

                            var depthToken = MediaToken.FromArtifactEnvelope(
                                depthEnv,
                                MediaKind.Image,
                                depthHash,
                                primaryRole: "image",
                                summary: $"Depth {spec.Width}x{spec.Height}");
                            CacheStore.Put(depthHash, depthToken);
                        }).ConfigureAwait(false);
                    }

                    foreach (var extra in spec.ExtraPasses)
                    {
                        ct.ThrowIfCancellationRequested();

                        var passHash = forceRecapture
                            ? ComputeCaptureRecipeHash("capture_viewport", docKey, viewKey, extra.ResolvedEnglishMode, spec.Width, spec.Height, revision)
                            : extra.RecipeHash;

                        await CacheStore.RunCoalescedAsync(passHash, async () =>
                        {
                            if (!forceRecapture && CacheStore.TryGet(passHash, out _))
                                return;

                            var passEnv = await MediaClient.CaptureViewportAsync(
                                new ViewportCaptureRequestDto(
                                    spec.ViewName,
                                    extra.ResolvedEnglishMode,
                                    spec.Width,
                                    spec.Height,
                                    DocumentSerialNumber: docSerial,
                                    ViewId: viewId,
                                    Camera: camDto),
                                ct).ConfigureAwait(false);

                            ViewportCaptureV2Helpers.ValidateAndVerifyCaptureResponse(
                                spec.ExpectedAppliedCameraHash,
                                extra.ResolvedEnglishMode,
                                passEnv,
                                requireCameraVerification: verifyCam,
                                requireDisplayModeVerification: true);

                            var passToken = MediaToken.FromArtifactEnvelope(
                                passEnv,
                                MediaKind.Image,
                                passHash,
                                primaryRole: "image",
                                summary: $"{extra.ResolvedEnglishMode} {spec.Width}x{spec.Height}");
                            CacheStore.Put(passHash, passToken);
                        }).ConfigureAwait(false);
                    }
                }
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Captured");
        }

        internal string ComputeCaptureRecipeHash(
            string op,
            string docKey,
            string viewKey,
            string? resolvedMode,
            int width,
            int height,
            long revision)
        {
            var dict = new Dictionary<string, object?>
            {
                ["doc"] = docKey,
                ["node_id"] = InstanceGuid.ToString("D"),
                ["view"] = viewKey,
                ["display_mode"] = resolvedMode,
                ["width"] = width,
                ["height"] = height,
                ["revision"] = revision,
            };
            if (op == "capture_depth")
                dict["max_edge"] = Math.Max(width, height);

            return RecipeHasher.Compute(op, dict);
        }

        private bool TryResolveDisplayMode(
            string? modeName,
            string? fallbackHostMode,
            out string? resolvedEnglish,
            out string? error)
        {
            resolvedEnglish = null;
            error = null;

            if (string.IsNullOrWhiteSpace(modeName)
                || string.Equals(modeName.Trim(), "current", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(fallbackHostMode))
                {
                    resolvedEnglish = fallbackHostMode;
                    return true;
                }
                if (string.IsNullOrWhiteSpace(modeName))
                    return true;

                error = "Cannot resolve 'current' display mode without an active host viewport.";
                return false;
            }

            var trimmed = modeName!.Trim();
            if (TestDisplayModeResolverOverride != null)
            {
                var (found, englishName) = TestDisplayModeResolverOverride(trimmed);
                if (!found || string.IsNullOrWhiteSpace(englishName))
                {
                    error = $"Unknown Rhino display mode '{trimmed}'.";
                    return false;
                }

                resolvedEnglish = englishName;
                return true;
            }

            var mode = DisplayModeDescription.FindByName(trimmed);
            if (mode == null)
            {
                var allModes = DisplayModeDescription.GetDisplayModes();
                mode = allModes.FirstOrDefault(m => m.EnglishName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                    ?? allModes.FirstOrDefault(m => m.LocalName.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                    ?? allModes.FirstOrDefault(m =>
                        m.EnglishName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)
                        || m.LocalName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase));

                if (mode == null && Guid.TryParse(trimmed, out var guid))
                    mode = allModes.FirstOrDefault(m => m.Id == guid);
            }

            if (mode == null)
            {
                error = $"Unknown Rhino display mode '{trimmed}'.";
                return false;
            }

            resolvedEnglish = string.IsNullOrWhiteSpace(mode.EnglishName) ? mode.LocalName : mode.EnglishName;
            return true;
        }

        internal static string BuildViewScopeKey(
            CameraToken? camera,
            string? expectedAppliedCameraHash,
            string? viewName,
            string? viewId)
        {
            var vpSuffix = string.IsNullOrWhiteSpace(viewId) ? "<active>" : viewId!.Trim();
            if (camera != null)
                return $"cam:{expectedAppliedCameraHash}|vp:{vpSuffix}";

            if (!string.IsNullOrWhiteSpace(viewName))
                return $"view:{viewName!.Trim()}|vp:{vpSuffix}";

            return $"active:{vpSuffix}";
        }

        internal static string? FormatActiveViewId(Guid viewportId, uint viewRuntimeSerialNumber)
        {
            if (viewportId != Guid.Empty)
                return viewportId.ToString("D");
            if (viewRuntimeSerialNumber > 0)
                return viewRuntimeSerialNumber.ToString(CultureInfo.InvariantCulture);
            return null;
        }

        internal RookPickerCatalogService? TestPickerCatalogServiceOverride { get; set; }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            RookComponentPickerMenu.AppendViewportMenus(menu, this, TestPickerCatalogServiceOverride);
        }

        private (string DocKey, uint? DocSerial, string? ViewId, string? HostDisplayMode) GetActiveDocAndViewSnapshot()
            => TestActiveDocAndViewSnapshotOverride != null
                ? TestActiveDocAndViewSnapshotOverride()
                : SnapshotActiveDocAndView();

        private static (string DocKey, uint? DocSerial, string? ViewId, string? HostDisplayMode) SnapshotActiveDocAndView()
        {
            try
            {
                var doc = RhinoDoc.ActiveDoc;
                if (doc == null) return ("no-doc", null, null, null);
                var docKey = $"{doc.RuntimeSerialNumber}:{doc.Path ?? doc.Name ?? "untitled"}";
                var activeView = doc.Views.ActiveView;
                var vp = activeView?.ActiveViewport;
                if (activeView == null || vp == null) return (docKey, doc.RuntimeSerialNumber, null, null);
                var dm = vp.DisplayMode;
                var dmName = dm == null ? null : (string.IsNullOrWhiteSpace(dm.EnglishName) ? dm.LocalName : dm.EnglishName);
                return (docKey, doc.RuntimeSerialNumber, FormatActiveViewId(vp.Id, activeView.RuntimeSerialNumber), dmName);
            }
            catch
            {
                return ("no-doc", null, null, null);
            }
        }
    }
}
