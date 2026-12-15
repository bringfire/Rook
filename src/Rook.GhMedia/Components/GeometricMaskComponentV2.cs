using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Rhino.Geometry;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Masking;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class GeometricMaskComponentV2 : MediaComponentBase
    {
        private sealed record PendingMaskSpec(
            string RecipeHash,
            ProjectedMaskGeometry Projected,
            int Width,
            int Height,
            int Dilate,
            int Feather,
            bool Invert,
            string? AppliedCameraHash);

        private sealed class PreviewSlotHandle
        {
            private readonly object _lock = new();
            private long _generation;
            private CancellationTokenSource? _cts;

            public (long Generation, CancellationToken Token) BeginNextGeneration()
            {
                lock (_lock)
                {
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _cts = new CancellationTokenSource();
                    _generation++;
                    return (_generation, _cts.Token);
                }
            }

            public bool IsCurrent(long generation)
            {
                lock (_lock)
                {
                    return _generation == generation;
                }
            }

            public void CancelAndDispose()
            {
                lock (_lock)
                {
                    _generation++;
                    _cts?.Cancel();
                    _cts?.Dispose();
                    _cts = null;
                }
            }
        }

        private const int MaxInMemoryRasterCacheEntries = 16;
        private static readonly SemaphoreSlim PreviewWorkers = new(2, 2);

        private readonly List<PendingMaskSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly object _rasterCacheLock = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _rasterCacheMap = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Key, byte[] Bytes)> _rasterCacheOrder = new();
        private readonly ConcurrentDictionary<int, PreviewSlotHandle> _slotHandles = new();
        private int _slotCounter;
        private int _frozenReplayIndex;

        internal int InMemoryRasterCacheCount
        {
            get
            {
                lock (_rasterCacheLock)
                    return _rasterCacheMap.Count;
            }
        }

        public GeometricMaskComponentV2()
            : base(
                "Rook Geometric Mask",
                "RookMask",
                "Projects unbaked Grasshopper geometry or Rhino layers/objects through an aligned CameraToken or viewport into an exact mask.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000012");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.GeometricMask();
        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to rasterize";

        internal void ApplyUpgradedState(
            bool isFrozenButton,
            IReadOnlyList<MediaToken?> frozenTokens,
            float? cardW,
            float? cardH,
            bool isPreviewCollapsed = false)
            => RestoreUpgradeBaseState(isFrozenButton, frozenTokens, cardW, cardH, isPreviewCollapsed);

        public override void RemovedFromDocument(GH_Document document)
        {
            CancelAllPreviewSlots();
            base.RemovedFromDocument(document);
        }

        public override void DocumentContextChanged(GH_Document document, GH_DocumentContext context)
        {
            if (context == GH_DocumentContext.Close)
                CancelAllPreviewSlots();
            base.DocumentContextChanged(document, context);
        }

        private void CancelAllPreviewSlots()
        {
            foreach (var kv in _slotHandles)
                kv.Value.CancelAndDispose();
            _slotHandles.Clear();
            ClearRasterCache();
        }

        private byte[] GetOrRasterizeCachedPng(PendingMaskSpec spec)
        {
            lock (_rasterCacheLock)
            {
                if (_rasterCacheMap.TryGetValue(spec.RecipeHash, out var existing))
                {
                    _rasterCacheOrder.Remove(existing);
                    _rasterCacheOrder.AddFirst(existing);
                    return existing.Value.Bytes;
                }
            }

            var previewPath = GetTempPreviewPath(spec.RecipeHash);
            if (File.Exists(previewPath))
            {
                try
                {
                    var diskBytes = File.ReadAllBytes(previewPath);
                    if (diskBytes.Length > 0)
                    {
                        PutBoundedRaster(spec.RecipeHash, diskBytes);
                        return diskBytes;
                    }
                }
                catch
                {
                }
            }

            var pngBytes = GeometricMaskRasterizer.RasterizeToPng(
                spec.Width,
                spec.Height,
                spec.Projected.Triangles,
                spec.Projected.Polygons,
                spec.Dilate,
                spec.Feather,
                spec.Invert);
            PutBoundedRaster(spec.RecipeHash, pngBytes);
            return pngBytes;
        }

        internal void PutBoundedRaster(string key, byte[] pngBytes)
        {
            lock (_rasterCacheLock)
            {
                if (_rasterCacheMap.TryGetValue(key, out var node))
                {
                    node.Value = (key, pngBytes);
                    _rasterCacheOrder.Remove(node);
                    _rasterCacheOrder.AddFirst(node);
                    return;
                }

                while (_rasterCacheMap.Count >= MaxInMemoryRasterCacheEntries && _rasterCacheOrder.Last != null)
                {
                    var tail = _rasterCacheOrder.Last;
                    _rasterCacheOrder.RemoveLast();
                    _rasterCacheMap.Remove(tail.Value.Key);
                }

                var fresh = _rasterCacheOrder.AddFirst((key, pngBytes));
                _rasterCacheMap[key] = fresh;
            }
        }

        internal void PruneRasterCacheToPending(ISet<string> activeHashes)
        {
            lock (_rasterCacheLock)
            {
                var node = _rasterCacheOrder.First;
                while (node != null)
                {
                    var next = node.Next;
                    if (!activeHashes.Contains(node.Value.Key))
                    {
                        _rasterCacheOrder.Remove(node);
                        _rasterCacheMap.Remove(node.Value.Key);
                    }
                    node = next;
                }
            }
        }

        internal void ClearRasterCache()
        {
            lock (_rasterCacheLock)
            {
                _rasterCacheOrder.Clear();
                _rasterCacheMap.Clear();
            }
        }

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddGeometryParameter("Geometry", "Geo", "Unbaked GH Mesh, Brep, Surface, or closed Curve geometry.", GH_ParamAccess.list);
            pManager[0].Optional = true;
            pManager.AddTextParameter("Layers", "Layers", "Optional Rhino layer names to include in mask.", GH_ParamAccess.list);
            pManager[1].Optional = true;
            pManager.AddTextParameter("ObjectIds", "ObjIds", "Optional Rhino object GUIDs to include in mask.", GH_ParamAccess.list);
            pManager[2].Optional = true;
            pManager.AddTextParameter("View", "View", "Optional Rhino view name (ignored when Camera override is connected).", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddIntegerParameter("Width", "Width", "Mask width in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Height", "Height", "Mask height in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Dilate", "Dilate", "Morphological dilation radius in pixels.", GH_ParamAccess.item, 0);
            pManager.AddIntegerParameter("Feather", "Feather", "Edge feather blur radius in pixels.", GH_ParamAccess.item, 0);
            pManager.AddBooleanParameter("Invert", "Invert", "Invert mask foreground/background.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to register mask artifact.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Freeze cached mask.", GH_ParamAccess.item, false);
            pManager.AddParameter(new CameraTokenParam(), "Camera", "Cam", "Optional Rook CameraToken sharing the exact B_doc frustum clipping planes with RookView.", GH_ParamAccess.item);
            pManager[11].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Mask", "Mask", "Mask token.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once registered.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Mask status.", GH_ParamAccess.item);
        }

        protected override void BeforeSolveInstance()
        {
            _pendingSpecs.Clear();
            _solvedTokens.Clear();
            _positionalTokens.Clear();
            _slotCounter = 0;
            _frozenReplayIndex = 0;
            HasValidationError = false;
            HasStaleOrUncachedWork = false;
            PendingUncachedItemCount = 0;
            ResetRunPinCollection();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var geos = new List<GeometryBase>();
            var layers = new List<string>();
            var objectIds = new List<string>();
            string? viewName = null;
            int width = 1024;
            int height = 1024;
            int dilate = 0;
            int feather = 0;
            bool invert = false;
            bool run = false;
            bool freezeInput = false;
            CameraTokenGoo? camGoo = null;

            DA.GetDataList(0, geos);
            DA.GetDataList(1, layers);
            DA.GetDataList(2, objectIds);
            DA.GetData(3, ref viewName);
            DA.GetData(4, ref width);
            DA.GetData(5, ref height);
            DA.GetData(6, ref dilate);
            DA.GetData(7, ref feather);
            DA.GetData(8, ref invert);
            DA.GetData(9, ref run);
            DA.GetData(10, ref freezeInput);
            bool hasCamData = DA.GetData(11, ref camGoo);

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

            int slotIndex = _slotCounter++;

            if (IsFrozen && FrozenTokens.Count > 0)
            {
                var idx = _frozenReplayIndex++;
                var replay = idx < FrozenTokens.Count ? FrozenTokens[idx] : null;
                if (replay == null)
                {
                    DA.SetData(2, "Frozen (no cached item for slot)");
                    return;
                }
                _solvedTokens.Add(replay);
                DA.SetData(0, new MaskTokenGoo(replay));
                DA.SetData(1, replay.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, "Frozen");
                return;
            }

            width = Math.Clamp(width, 100, 4000);
            height = Math.Clamp(height, 100, 4000);
            viewName = string.IsNullOrWhiteSpace(viewName) ? null : viewName!.Trim();
            var camera = hasCamData ? camGoo?.Value : null;
            if (Params.Input[11].SourceCount > 0 && camera == null)
            {
                if (_slotHandles.TryRemove(slotIndex, out var oldHandle))
                    oldHandle.CancelAndDispose();
                _positionalTokens.Add(null);
                HasValidationError = true;
                SetNodeError(null, "Missing Camera");
                AddRuntimeMessage(
                    GH_RuntimeMessageLevel.Error,
                    "Camera wire is connected but produced no valid CameraToken. Refusing to fall back to active viewport optics.");
                DA.SetData(0, null);
                DA.SetData(1, string.Empty);
                DA.SetData(2, "Missing Camera");
                return;
            }

            ProjectedMaskGeometry projected;
            try
            {
                projected = RhinoCameraProjector.Project(geos, layers, objectIds, viewName, width, height, camera);
            }
            catch (Exception ex)
            {
                _positionalTokens.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(ex.Message));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, ex.Message);
                DA.SetData(2, RuntimeState.StatusText);
                return;
            }

            var recipeHash = RecipeHasher.Compute("geometric_mask", new Dictionary<string, object?>
            {
                ["projection_fp"] = projected.GeometryFingerprint,
                ["width"] = width,
                ["height"] = height,
                ["dilate"] = dilate,
                ["feather"] = feather,
                ["invert"] = invert,
            });

            RuntimeState.ModelBadge = camera != null ? $"Mask ({width}x{height} Cam)" : $"{width}x{height}";

            if ((geos.Count > 0 || layers.Count > 0 || objectIds.Count > 0)
                && projected.Triangles.Count == 0
                && projected.Polygons.Count == 0)
            {
                AddRuntimeMessage(
                    GH_RuntimeMessageLevel.Warning,
                    "No matching mesh/brep/extrusion/surface/closed-curve geometry projected into the camera view. Check layer names, object IDs, or viewport framing.");
            }

            if (CacheStore.TryGet(recipeHash, out var cached) && cached != null)
            {
                _solvedTokens.Add(cached.Token);
                _positionalTokens.Add(cached.Token);
                DA.SetData(0, new MaskTokenGoo(cached.Token));
                DA.SetData(1, cached.Token.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, IsFrozen ? "Frozen" : "Mask Cached");
                return;
            }

            var spec = new PendingMaskSpec(recipeHash, projected, width, height, dilate, feather, invert, projected.AppliedCameraHash);
            _pendingSpecs.Add(spec);
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var previewPath = GetTempPreviewPath(recipeHash);
            var existingPreview = File.Exists(previewPath) ? previewPath : null;

            var unmaterialized = new MediaToken(
                MediaKind.Mask,
                recipeHash,
                Role: "image",
                ArtifactKind: "mask",
                FilePath: existingPreview,
                PreviewImagePath: existingPreview,
                Summary: $"Geometric Mask {width}x{height}");
            _solvedTokens.Add(unmaterialized);
            _positionalTokens.Add(unmaterialized);

            if (existingPreview == null)
            {
                ScheduleOffThreadPreviewRasterization(slotIndex, spec, previewPath);
            }

            DA.SetData(0, new MaskTokenGoo(unmaterialized));
            DA.SetData(1, string.Empty);
            DA.SetData(2, IsFrozen ? "Frozen" : "Preview (click Run)");
        }

        protected override void AfterSolveInstance()
        {
            // Cancel orphaned slots beyond current slot count (when upstream list shrinks).
            foreach (var key in _slotHandles.Keys.ToArray())
            {
                if (key >= _slotCounter && _slotHandles.TryRemove(key, out var orphan))
                    orphan.CancelAndDispose();
            }
            PruneRasterCacheToPending(new HashSet<string>(_pendingSpecs.Select(s => s.RecipeHash), StringComparer.Ordinal));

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
                RuntimeState.StatusText = "Mask Cached";
            }
            else
            {
                RuntimeState.Phase = MediaNodePhase.Idle;
                RuntimeState.StatusText = "Idle";
            }

            FinalizeRunPinAfterSolve();
        }

        protected override string? GetCurrentFailureSignature()
            => string.Join("|", _pendingSpecs.Select(s => s.RecipeHash));

        public override IReadOnlyCollection<string> PendingOutputRecipeHashes
            => _pendingSpecs.Select(s => s.RecipeHash).ToArray();

        private void ScheduleOffThreadPreviewRasterization(int slotIndex, PendingMaskSpec spec, string previewPath)
        {
            var handle = _slotHandles.GetOrAdd(slotIndex, _ => new PreviewSlotHandle());
            var (generation, slotCt) = handle.BeginNextGeneration();

            _ = Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    await PreviewWorkers.WaitAsync(slotCt).ConfigureAwait(false);
                    entered = true;
                    slotCt.ThrowIfCancellationRequested();
                    if (!handle.IsCurrent(generation) || IsDisposed)
                        return;

                    var pngBytes = GetOrRasterizeCachedPng(spec);

                    slotCt.ThrowIfCancellationRequested();
                    if (!handle.IsCurrent(generation) || IsDisposed)
                        return;

                    var dir = Path.GetDirectoryName(previewPath);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    var tmp = previewPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmp, pngBytes);
                    File.Move(tmp, previewPath, overwrite: true);

                    if (handle.IsCurrent(generation) && !IsDisposed)
                        SafeExpireSolution();
                }
                catch (OperationCanceledException)
                {
                }
                catch
                {
                }
                finally
                {
                    if (entered)
                        PreviewWorkers.Release();
                }
            }, CancellationToken.None);
        }

        public override Func<CancellationToken, Task> CaptureExecutionSnapshot()
        {
            var snapshot = _pendingSpecs.ToList();
            return ct => ExecuteSnapshotAsync(snapshot, ct);
        }

        public override NodeExecutionPlan CaptureScopedExecutionPlan(IReadOnlySet<string>? requiredOutputKeys)
        {
            var selected = requiredOutputKeys == null
                ? _pendingSpecs.ToList()
                : _pendingSpecs.Where(s => requiredOutputKeys.Contains(s.RecipeHash)).ToList();
            return new NodeExecutionPlan(
                ct => ExecuteSnapshotAsync(selected, ct),
                selected.Count,
                0m,
                0,
                selected.Count > 0 ? string.Join("|", selected.Select(s => s.RecipeHash)) : null);
        }

        public override Task ExecuteNodeAsync(CancellationToken ct)
            => CaptureExecutionSnapshot()(ct);

        private async Task ExecuteSnapshotAsync(List<PendingMaskSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            PublishRuntimeStatus(MediaNodePhase.Running, "Importing mask...");

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();
                await CacheStore.RunCoalescedAsync(spec.RecipeHash, async () =>
                {
                    if (CacheStore.TryGet(spec.RecipeHash, out _))
                        return;

                    var png = GetOrRasterizeCachedPng(spec);

                    ct.ThrowIfCancellationRequested();

                    var meta = new Dictionary<string, object?>
                    {
                        ["source"] = "gh_geometric_mask",
                        ["width"] = spec.Width,
                        ["height"] = spec.Height,
                        ["view"] = spec.Projected.ViewName,
                    };
                    if (!string.IsNullOrWhiteSpace(spec.AppliedCameraHash))
                        meta["applied_camera_hash"] = spec.AppliedCameraHash;

                    var envelope = await MediaClient.ImportImageArtifactAsync(
                        png,
                        kind: "mask",
                        role: "image",
                        parentIds: null,
                        metadata: meta,
                        ct: ct).ConfigureAwait(false);

                    var token = MediaToken.FromArtifactEnvelope(
                        envelope,
                        MediaKind.Mask,
                        spec.RecipeHash,
                        primaryRole: "image",
                        summary: $"Mask {spec.Width}x{spec.Height}");
                    CacheStore.Put(spec.RecipeHash, token);
                }).ConfigureAwait(false);
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Mask Ready");
        }

        private static string GetTempPreviewPath(string hash)
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook", "gh-mask-previews");
            return Path.Combine(dir, hash[..Math.Min(24, hash.Length)] + ".png");
        }
    }
}
