using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Rhino;
using Rook.GhMedia.Client;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class ViewportCaptureComponent : MediaComponentBase
    {
        private sealed record PendingCaptureSpec(
            string ImageHash,
            string? DepthHash,
            string? ViewName,
            string? DisplayMode,
            int Width,
            int Height,
            bool IncludeDepth,
            bool NeedsImageCapture,
            bool NeedsDepthCapture);

        private sealed record FrozenCapturePair(MediaToken? Image, MediaToken? Depth);

        private readonly List<PendingCaptureSpec> _allSpecs = new();
        private readonly List<FrozenCapturePair?> _currentPairs = new();
        private readonly List<FrozenCapturePair?> _frozenPairs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private long _captureRevision = 1;
        private uint? _capturedDocSerial;
        private bool _forceDirectRecapture;
        private int _frozenReplayIndex;

        public ViewportCaptureComponent()
            : base(
                "Rook Viewport Capture",
                "RookView",
                "Captures a Rhino viewport (and optional Arctic depth map) into Rook's ArtifactStore.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000001");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.ViewportCapture();

        internal (bool IsFrozenButton, long CaptureRevision, IReadOnlyList<(MediaToken? Image, MediaToken? Depth)?> FrozenPairs, float? CardW, float? CardH) GetUpgradeSnapshot()
        {
            var baseState = CaptureBaseUpgradeState();
            IReadOnlyList<(MediaToken? Image, MediaToken? Depth)?> pairs;
            if (_frozenPairs.Count > 0)
            {
                pairs = _frozenPairs
                    .Select(p => (p == null || (p.Image == null && p.Depth == null))
                        ? ((MediaToken? Image, MediaToken? Depth)?)null
                        : (StripTokenPathsKeepRoleKeys(p.Image), StripTokenPathsKeepRoleKeys(p.Depth)))
                    .ToList();
            }
            else
            {
                pairs = baseState.FrozenTokensSnapshot
                    .Select(t => t == null
                        ? ((MediaToken? Image, MediaToken? Depth)?)null
                        : (t, (MediaToken?)null))
                    .ToList();
            }
            return (baseState.IsFrozenButton, _captureRevision, pairs, baseState.CardW, baseState.CardH);
        }

        public override bool Write(GH_IWriter writer)
        {
            writer.SetInt64("RookMedia_CaptureRevision", _captureRevision);
            var safePairs = _frozenPairs.Select(p => (p == null || (p.Image == null && p.Depth == null))
                ? null
                : new FrozenCapturePair(
                    StripTokenPathsKeepRoleKeys(p.Image),
                    StripTokenPathsKeepRoleKeys(p.Depth))).ToList();
            writer.SetString("RookMedia_FrozenPairsJson", JsonSerializer.Serialize(safePairs));
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            if (reader.ItemExists("RookMedia_CaptureRevision"))
                _captureRevision = Math.Max(1L, reader.GetInt64("RookMedia_CaptureRevision"));

            if (reader.ItemExists("RookMedia_FrozenPairsJson"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<FrozenCapturePair?>>(reader.GetString("RookMedia_FrozenPairsJson"));
                    _frozenPairs.Clear();
                    if (parsed != null)
                    {
                        foreach (var p in parsed)
                        {
                            _frozenPairs.Add((p == null || (p.Image == null && p.Depth == null))
                                ? null
                                : new FrozenCapturePair(
                                    StripTokenPathsKeepRoleKeys(p.Image),
                                    StripTokenPathsKeepRoleKeys(p.Depth)));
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
            pManager.AddTextParameter("View", "V", "Optional Rhino view name (defaults to active viewport).", GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddTextParameter("DisplayMode", "DM", "Optional display mode name (e.g. Shaded, Rendered, Arctic).", GH_ParamAccess.item);
            pManager[1].Optional = true;
            pManager.AddIntegerParameter("Width", "W", "Capture width in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Height", "H", "Capture height in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddBooleanParameter("IncludeDepth", "D", "Also capture an Arctic depth pass artifact.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Run", "R", "Rising-edge trigger to capture.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "F", "Lock cached capture and block re-capture.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Captured viewport ImageToken.", GH_ParamAccess.item);
            pManager.AddParameter(new ImageTokenParam(), "Depth", "D", "Optional depth map ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "S", "Capture status.", GH_ParamAccess.item);
        }

        protected override void OnDirectRunRequested()
        {
            if (!IsFrozen)
            {
                _captureRevision = Math.Max(_captureRevision + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _forceDirectRecapture = true;
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount = Math.Max(1, _allSpecs.Sum(s =>
                    1 + (s.IncludeDepth && s.DepthHash != null ? 1 : 0)));
            }
        }

        protected override void BeforeSolveInstance()
        {
            _allSpecs.Clear();
            _currentPairs.Clear();
            _solvedTokens.Clear();
            _frozenReplayIndex = 0;
            _capturedDocSerial = GetActiveDocSerial();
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

            DA.GetData(0, ref viewName);
            DA.GetData(1, ref displayMode);
            DA.GetData(2, ref width);
            DA.GetData(3, ref height);
            DA.GetData(4, ref includeDepth);
            DA.GetData(5, ref run);
            DA.GetData(6, ref freezeInput);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            if (IsFrozen && _frozenPairs.Count > 0)
            {
                var idx = _frozenReplayIndex++;
                var pair = idx < _frozenPairs.Count ? _frozenPairs[idx] : null;
                if (pair == null || (pair.Image == null && pair.Depth == null))
                {
                    DA.SetData(0, null);
                    DA.SetData(1, null);
                    DA.SetData(2, string.Empty);
                    DA.SetData(3, "Frozen (no cached item for slot)");
                    return;
                }

                if (pair.Image != null)
                {
                    _solvedTokens.Add(pair.Image);
                    DA.SetData(0, new ImageTokenGoo(pair.Image));
                    DA.SetData(2, pair.Image.ArtifactId?.ToString("D") ?? string.Empty);
                }
                else
                {
                    DA.SetData(0, null);
                    DA.SetData(2, string.Empty);
                }

                if (pair.Depth != null)
                {
                    _solvedTokens.Add(pair.Depth);
                    DA.SetData(1, new ImageTokenGoo(pair.Depth));
                }
                else
                {
                    DA.SetData(1, null);
                }

                DA.SetData(3, "Frozen");
                return;
            }

            viewName = string.IsNullOrWhiteSpace(viewName) ? null : viewName!.Trim();
            displayMode = string.IsNullOrWhiteSpace(displayMode) ? null : displayMode!.Trim();
            width = Math.Clamp(width, 100, 4000);
            height = Math.Clamp(height, 100, 4000);

            var docKey = GetDocumentScopeKey();
            var imgHash = RecipeHasher.Compute("capture_viewport", new Dictionary<string, object?>
            {
                ["doc"] = docKey,
                ["node_id"] = InstanceGuid.ToString("D"),
                ["view"] = viewName,
                ["display_mode"] = displayMode,
                ["width"] = width,
                ["height"] = height,
                ["revision"] = _captureRevision,
            });

            string? depthHash = includeDepth
                ? RecipeHasher.Compute("capture_depth", new Dictionary<string, object?>
                {
                    ["doc"] = docKey,
                    ["node_id"] = InstanceGuid.ToString("D"),
                    ["view"] = viewName,
                    ["width"] = width,
                    ["height"] = height,
                    ["max_edge"] = Math.Max(width, height),
                    ["revision"] = _captureRevision,
                })
                : null;

            CacheStore.TryGet(imgHash, out var cachedImg);
            CachedMediaEntry? cachedDepth = null;
            if (depthHash != null) CacheStore.TryGet(depthHash, out cachedDepth);

            bool missingImg = cachedImg == null;
            bool missingDepth = includeDepth && cachedDepth == null;

            _allSpecs.Add(new PendingCaptureSpec(imgHash, depthHash, viewName, displayMode, width, height, includeDepth, missingImg, missingDepth));

            var imgToken = cachedImg?.Token ?? new MediaToken(MediaKind.Image, imgHash, Role: "image", Summary: $"Viewport {width}x{height}");
            _solvedTokens.Add(imgToken);

            MediaToken? depthToken = null;
            if (includeDepth && depthHash != null)
            {
                depthToken = cachedDepth?.Token ?? new MediaToken(MediaKind.Image, depthHash, Role: "image", Summary: $"Depth {width}x{height}");
                _solvedTokens.Add(depthToken);
            }

            var frozenImg = imgToken.IsMaterialized ? imgToken : null;
            var frozenDepth = depthToken?.IsMaterialized == true ? depthToken : null;
            _currentPairs.Add((frozenImg != null || frozenDepth != null)
                ? new FrozenCapturePair(frozenImg, frozenDepth)
                : null);

            if (missingImg || missingDepth)
            {
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount += (missingImg ? 1 : 0) + (missingDepth ? 1 : 0);
            }

            RuntimeState.ModelBadge = displayMode ?? viewName ?? "Active View";

            DA.SetData(0, new ImageTokenGoo(imgToken));
            if (depthToken != null) DA.SetData(1, new ImageTokenGoo(depthToken));
            DA.SetData(2, imgToken.ArtifactId?.ToString("D") ?? string.Empty);
            DA.SetData(3, IsFrozen ? "Frozen" : ((missingImg || missingDepth) ? "Ready to capture" : "Captured"));
        }

        protected override void AfterSolveInstance()
        {
            UpdatePreviewFromTokens(_solvedTokens);
            if (!IsFrozen)
            {
                _frozenPairs.Clear();
                _frozenPairs.AddRange(_currentPairs);
            }

            if (IsFrozen)
            {
                RuntimeState.Phase = MediaNodePhase.Frozen;
                RuntimeState.StatusText = _solvedTokens.Any(t => t.IsMaterialized) ? "Frozen" : "Frozen (empty)";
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
            => string.Join("|", _allSpecs.Select(s => s.ImageHash + ":" + (s.DepthHash ?? "")));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes =>
            _allSpecs
                .SelectMany(s =>
                {
                    var list = new List<string>(2);
                    if (s.NeedsImageCapture) list.Add(s.ImageHash);
                    if (s.NeedsDepthCapture && s.DepthHash is { } dh) list.Add(dh);
                    return list;
                })
                .ToArray();

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
            => CaptureScopedExecutionPlan(null).ExecuteSnapshotAsync;

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var forceRecapture = _forceDirectRecapture;
            _forceDirectRecapture = false;
            var docKey = GetDocumentScopeKey();
            var docSerial = _capturedDocSerial;
            var rev = _captureRevision;
            var selected = new List<PendingCaptureSpec>(_allSpecs.Count);
            int count = 0;

            foreach (var s in _allSpecs)
            {
                bool wantImg = (requiredOutputKeys == null || requiredOutputKeys.Contains(s.ImageHash))
                    && (forceRecapture || s.NeedsImageCapture);
                bool wantDepth = s.IncludeDepth && s.DepthHash != null
                    && (requiredOutputKeys == null || requiredOutputKeys.Contains(s.DepthHash))
                    && (forceRecapture || s.NeedsDepthCapture);
                if (!wantImg && !wantDepth)
                    continue;

                count += (wantImg ? 1 : 0) + (wantDepth ? 1 : 0);
                selected.Add(s with
                {
                    IncludeDepth = wantDepth,
                    NeedsImageCapture = wantImg,
                    NeedsDepthCapture = wantDepth,
                });
            }

            if (count == 0)
                return new NodeExecutionPlan(_ => Task.CompletedTask, 0, 0m, 0, null);

            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, docKey, docSerial, rev, forceRecapture, ct),
                count,
                0m,
                0,
                string.Join("|", selected.Select(s => s.ImageHash + ":" + (s.DepthHash ?? ""))));
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private async Task ExecuteSnapshotAsync(
            List<PendingCaptureSpec> specs,
            string docKey,
            uint? docSerial,
            long revision,
            bool forceRecapture,
            CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            RuntimeState.Phase = MediaNodePhase.Running;
            RuntimeState.StatusText = "Capturing...";

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();

                var imgHash = forceRecapture
                    ? RecipeHasher.Compute("capture_viewport", new Dictionary<string, object?>
                    {
                        ["doc"] = docKey,
                        ["node_id"] = InstanceGuid.ToString("D"),
                        ["view"] = spec.ViewName,
                        ["display_mode"] = spec.DisplayMode,
                        ["width"] = spec.Width,
                        ["height"] = spec.Height,
                        ["revision"] = revision,
                    })
                    : spec.ImageHash;

                var depthHash = spec.IncludeDepth
                    ? (forceRecapture
                        ? RecipeHasher.Compute("capture_depth", new Dictionary<string, object?>
                        {
                            ["doc"] = docKey,
                            ["node_id"] = InstanceGuid.ToString("D"),
                            ["view"] = spec.ViewName,
                            ["width"] = spec.Width,
                            ["height"] = spec.Height,
                            ["max_edge"] = Math.Max(spec.Width, spec.Height),
                            ["revision"] = revision,
                        })
                        : spec.DepthHash)
                    : null;

                if (spec.NeedsImageCapture || forceRecapture)
                {
                    await CacheStore.RunCoalescedAsync(imgHash, async () =>
                    {
                        if (!forceRecapture && CacheStore.TryGet(imgHash, out _))
                            return;

                        var viewportEnv = await MediaClient.CaptureViewportAsync(
                            new ViewportCaptureRequestDto(spec.ViewName, spec.DisplayMode, spec.Width, spec.Height, DocumentSerialNumber: docSerial),
                            ct).ConfigureAwait(false);

                        var imgToken = MediaToken.FromArtifactEnvelope(
                            viewportEnv,
                            MediaKind.Image,
                            imgHash,
                            primaryRole: "image",
                            summary: $"Viewport {spec.Width}x{spec.Height}");
                        CacheStore.Put(imgHash, imgToken);
                    }).ConfigureAwait(false);
                }

                if (spec.IncludeDepth && depthHash != null && (spec.NeedsDepthCapture || forceRecapture))
                {
                    await CacheStore.RunCoalescedAsync(depthHash, async () =>
                    {
                        if (!forceRecapture && CacheStore.TryGet(depthHash, out _))
                            return;

                        var depthEnv = await MediaClient.CaptureDepthAsync(
                            new DepthCaptureRequestDto(spec.ViewName, Math.Max(spec.Width, spec.Height), spec.Width, spec.Height, docSerial),
                            ct).ConfigureAwait(false);

                        var depthToken = MediaToken.FromArtifactEnvelope(
                            depthEnv,
                            MediaKind.Image,
                            depthHash,
                            primaryRole: "image",
                            summary: $"Depth {spec.Width}x{spec.Height}");
                        CacheStore.Put(depthHash, depthToken);
                    }).ConfigureAwait(false);
                }
            }

            RuntimeState.Phase = MediaNodePhase.Cached;
            RuntimeState.StatusText = "Captured";
        }

        private static uint? GetActiveDocSerial()
        {
            try { return RhinoDoc.ActiveDoc?.RuntimeSerialNumber; }
            catch { return null; }
        }

        private static string GetDocumentScopeKey()
        {
            try
            {
                var doc = RhinoDoc.ActiveDoc;
                if (doc != null)
                    return $"{doc.RuntimeSerialNumber}:{doc.Path ?? doc.Name ?? "untitled"}";
            }
            catch
            {
            }
            return "no-doc";
        }
    }
}
