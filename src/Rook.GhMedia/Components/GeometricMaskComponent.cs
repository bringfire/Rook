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
    public sealed class GeometricMaskComponent : MediaComponentBase
    {
        private sealed record PendingMaskSpec(
            string RecipeHash,
            ProjectedMaskGeometry Projected,
            int Width,
            int Height,
            int Dilate,
            int Feather,
            bool Invert);

        private readonly List<PendingMaskSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private readonly ConcurrentDictionary<string, byte[]> _rasterCacheByHash = new(StringComparer.Ordinal);
        private int _previewVersion;
        private int _frozenReplayIndex;

        public GeometricMaskComponent()
            : base(
                "Rook Geometric Mask",
                "RookMask",
                "Projects unbaked Grasshopper geometry or Rhino layers/objects through the camera into an exact mask.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000002");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.GeometricMask();

        internal (bool IsFrozenButton, IReadOnlyList<MediaToken?> FrozenTokens, float? CardW, float? CardH) GetUpgradeSnapshot()
            => (IsFrozenByButton, FrozenTokens.Select(StripTokenPathsKeepRoleKeys).ToList(),
                (m_attributes as UI.MediaComponentAttributes)?.CardWidth,
                (m_attributes as UI.MediaComponentAttributes)?.CardHeight);

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddGeometryParameter("Geometry", "G", "Unbaked GH Mesh, Brep, Surface, or closed Curve geometry.", GH_ParamAccess.list);
            pManager[0].Optional = true;
            pManager.AddTextParameter("Layers", "L", "Optional Rhino layer names to include in mask.", GH_ParamAccess.list);
            pManager[1].Optional = true;
            pManager.AddTextParameter("ObjectIds", "Ids", "Optional Rhino object GUIDs to include in mask.", GH_ParamAccess.list);
            pManager[2].Optional = true;
            pManager.AddTextParameter("View", "V", "Optional Rhino view name (defaults to active viewport).", GH_ParamAccess.item);
            pManager[3].Optional = true;
            pManager.AddIntegerParameter("Width", "W", "Mask width in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Height", "H", "Mask height in pixels (100..4000).", GH_ParamAccess.item, 1024);
            pManager.AddIntegerParameter("Dilate", "Dil", "Morphological dilation radius in pixels.", GH_ParamAccess.item, 0);
            pManager.AddIntegerParameter("Feather", "Fth", "Edge feather blur radius in pixels.", GH_ParamAccess.item, 0);
            pManager.AddBooleanParameter("Invert", "Inv", "Invert mask foreground/background.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Run", "R", "Rising-edge trigger to register mask artifact.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "F", "Freeze cached mask.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Mask", "M", "Mask token.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once registered.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "S", "Mask status.", GH_ParamAccess.item);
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

            SetFrozenFromPin(freezeInput);
            RecordRunPinInSolve(run);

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

            ProjectedMaskGeometry projected;
            try
            {
                projected = RhinoCameraProjector.Project(geos, layers, objectIds, viewName, width, height);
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

            RuntimeState.ModelBadge = $"{width}x{height}";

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

            var spec = new PendingMaskSpec(recipeHash, projected, width, height, dilate, feather, invert);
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
                ScheduleOffThreadPreviewRasterization(spec, previewPath);
            }

            DA.SetData(0, new MaskTokenGoo(unmaterialized));
            DA.SetData(1, string.Empty);
            DA.SetData(2, IsFrozen ? "Frozen" : "Preview (click Run)");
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

        private void ScheduleOffThreadPreviewRasterization(PendingMaskSpec spec, string previewPath)
        {
            var version = Interlocked.Increment(ref _previewVersion);
            _ = Task.Run(() =>
            {
                try
                {
                    if (version != Volatile.Read(ref _previewVersion))
                        return;

                    var pngBytes = _rasterCacheByHash.GetOrAdd(spec.RecipeHash, _ =>
                        GeometricMaskRasterizer.RasterizeToPng(
                            spec.Width,
                            spec.Height,
                            spec.Projected.Triangles,
                            spec.Projected.Polygons,
                            spec.Dilate,
                            spec.Feather,
                            spec.Invert));

                    if (version != Volatile.Read(ref _previewVersion))
                        return;

                    var dir = Path.GetDirectoryName(previewPath);
                    if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                    var tmp = previewPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.WriteAllBytes(tmp, pngBytes);
                    File.Move(tmp, previewPath, overwrite: true);

                    SafeExpireSolution();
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

            RuntimeState.Phase = MediaNodePhase.Running;
            RuntimeState.StatusText = "Importing mask...";

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();
                await CacheStore.RunCoalescedAsync(spec.RecipeHash, async () =>
                {
                    if (CacheStore.TryGet(spec.RecipeHash, out _))
                        return;

                    var png = _rasterCacheByHash.GetOrAdd(spec.RecipeHash, _ =>
                        GeometricMaskRasterizer.RasterizeToPng(
                            spec.Width,
                            spec.Height,
                            spec.Projected.Triangles,
                            spec.Projected.Polygons,
                            spec.Dilate,
                            spec.Feather,
                            spec.Invert));

                    var envelope = await MediaClient.ImportImageArtifactAsync(
                        png,
                        kind: "mask",
                        role: "image",
                        parentIds: null,
                        metadata: new Dictionary<string, object?>
                        {
                            ["source"] = "gh_geometric_mask",
                            ["width"] = spec.Width,
                            ["height"] = spec.Height,
                            ["view"] = spec.Projected.ViewName,
                        },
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

            RuntimeState.Phase = MediaNodePhase.Cached;
            RuntimeState.StatusText = "Mask Ready";
        }

        private static string GetTempPreviewPath(string hash)
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook", "gh-mask-previews");
            return Path.Combine(dir, hash[..Math.Min(24, hash.Length)] + ".png");
        }
    }
}
