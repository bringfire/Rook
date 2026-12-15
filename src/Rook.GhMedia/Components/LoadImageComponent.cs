using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.Kernel;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class LoadImageComponent : MediaComponentBase
    {
        private sealed record PendingLoadSpec(
            string RecipeHash,
            bool IsGuidMode,
            Guid? ExternalArtifactId,
            string? ValidatedFilePath,
            string? ContentSha256);

        private readonly List<PendingLoadSpec> _pendingSpecs = new();
        private readonly List<MediaToken> _solvedTokens = new();
        private readonly List<MediaToken?> _positionalTokens = new();
        private string? _browsedSourcePath;
        private int _frozenReplayIndex;

        public LoadImageComponent()
            : base(
                "Rook Load Image",
                "RookLoadImage",
                "Loads an external local image (.png, .jpg, .jpeg, .webp — .gif excluded) or Vision Gallery GUID as an ImageToken.",
                "Capture")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000015");
        public override GH_Exposure Exposure => GH_Exposure.primary;
        protected override Bitmap Icon => RookMediaIcons.LoadImage();

        public override bool Write(GH_IWriter writer)
        {
            if (!string.IsNullOrWhiteSpace(_browsedSourcePath))
                writer.SetString("RookMedia_BrowsedSourcePath", _browsedSourcePath);
            return base.Write(writer);
        }

        public override bool Read(GH_IReader reader)
        {
            _browsedSourcePath = reader.ItemExists("RookMedia_BrowsedSourcePath")
                ? reader.GetString("RookMedia_BrowsedSourcePath")
                : null;
            return base.Read(reader);
        }

        protected override void AppendAdditionalComponentMenuItems(ToolStripDropDown menu)
        {
            base.AppendAdditionalComponentMenuItems(menu);
            Menu_AppendSeparator(menu);
            Menu_AppendItem(menu, "Browse Local Image...", (_, _) => BrowseForLocalImage());
            if (!string.IsNullOrWhiteSpace(_browsedSourcePath))
            {
                Menu_AppendItem(menu, "Clear Browsed Path", (_, _) =>
                {
                    RecordUndoEvent("Clear Browsed Image Path");
                    _browsedSourcePath = null;
                    SafeExpireSolution();
                });
            }
        }

        private void BrowseForLocalImage()
        {
            try
            {
                using var dlg = new Eto.Forms.OpenFileDialog
                {
                    Title = "Select Local Image (.png, .jpg, .jpeg, .webp)",
                    MultiSelect = false,
                };
                dlg.Filters.Add(new Eto.Forms.FileFilter("Supported Images", ".png", ".jpg", ".jpeg", ".webp"));
                if (dlg.ShowDialog(Rhino.UI.RhinoEtoApp.MainWindow) == Eto.Forms.DialogResult.Ok
                    && !string.IsNullOrWhiteSpace(dlg.FileName))
                {
                    RecordUndoEvent("Select Local Image");
                    _browsedSourcePath = dlg.FileName;
                    SafeExpireSolution();
                }
            }
            catch (Exception ex)
            {
                AddRuntimeMessage(GH_RuntimeMessageLevel.Warning, ex.Message);
            }
        }

        public override string UnmaterializedPlaceholderText => "Ready\nClick Run to load";

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddTextParameter(
                "Source",
                "Source",
                "Local drive image path (.png, .jpg, .jpeg, .webp; .gif excluded) or Vision Gallery GUID. Falls back to menu-browsed path when omitted.",
                GH_ParamAccess.item);
            pManager[0].Optional = true;
            pManager.AddBooleanParameter("Run", "Run", "Rising-edge trigger to import image into Rook ArtifactStore.", GH_ParamAccess.item, false);
            pManager.AddBooleanParameter("Freeze", "Freeze", "Lock cached artifact and replay even if source disappears.", GH_ParamAccess.item, false);
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new ImageTokenParam(), "Image", "Img", "Loaded or imported Rook ImageToken.", GH_ParamAccess.item);
            pManager.AddTextParameter("ArtifactId", "Id", "Rook ArtifactStore GUID once imported.", GH_ParamAccess.item);
            pManager.AddTextParameter("Status", "Status", "Load / import status.", GH_ParamAccess.item);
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
            string? sourceInput = null;
            bool run = false;
            bool freezeInput = false;

            DA.GetData(0, ref sourceInput);
            DA.GetData(1, ref run);
            DA.GetData(2, ref freezeInput);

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
                DA.SetData(0, new ImageTokenGoo(replay));
                DA.SetData(1, replay.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, "Frozen");
                return;
            }

            var effectiveSource = !string.IsNullOrWhiteSpace(sourceInput)
                ? sourceInput!.Trim()
                : (!string.IsNullOrWhiteSpace(_browsedSourcePath) ? _browsedSourcePath!.Trim() : null);

            if (string.IsNullOrWhiteSpace(effectiveSource))
            {
                _positionalTokens.Add(null);
                RuntimeState.ModelBadge = "No source";
                DA.SetData(2, "No source path or GUID");
                return;
            }

            // 1) Vision Gallery GUID mode.
            if (Guid.TryParseExact(effectiveSource, "D", out var galleryId) && galleryId != Guid.Empty)
            {
                var guidHash = RecipeHasher.Compute("load_image_guid", new Dictionary<string, object?>
                {
                    ["artifact_id"] = galleryId.ToString("D"),
                });

                RuntimeState.ModelBadge = $"Gallery {galleryId.ToString("D")[..8]}";

                if (CacheStore.TryGet(guidHash, out var cachedGuid) && cachedGuid != null)
                {
                    _solvedTokens.Add(cachedGuid.Token);
                    _positionalTokens.Add(cachedGuid.Token);
                    DA.SetData(0, new ImageTokenGoo(cachedGuid.Token));
                    DA.SetData(1, cachedGuid.Token.ArtifactId?.ToString("D") ?? string.Empty);
                    DA.SetData(2, "Gallery Verified");
                    return;
                }

                _pendingSpecs.Add(new PendingLoadSpec(guidHash, IsGuidMode: true, galleryId, null, null));
                HasStaleOrUncachedWork = true;
                PendingUncachedItemCount = _pendingSpecs.Count;

                var plannedGuid = new MediaToken(
                    MediaKind.Image,
                    guidHash,
                    ArtifactId: null,
                    Role: "image",
                    ArtifactKind: "imported",
                    Summary: $"Gallery {galleryId.ToString("D")[..8]}");
                _solvedTokens.Add(plannedGuid);
                _positionalTokens.Add(plannedGuid);
                DA.SetData(0, new ImageTokenGoo(plannedGuid));
                DA.SetData(1, string.Empty);
                DA.SetData(2, "Verify GUID (click Run)");
                return;
            }

            // 2) Local file path mode: strict validation BEFORE FileInfo / thumbnail / import.
            string validatedPath;
            string contentSha256;
            try
            {
                validatedPath = LocalImagePathValidator.ValidateLocalImagePath(effectiveSource);
                contentSha256 = LocalImagePathValidator.ComputeFileSha256Hex(validatedPath);
            }
            catch (Exception ex)
            {
                _positionalTokens.Add(null);
                HasValidationError = true;
                SetNodeError(null, ShortError(ex.Message));
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, ex.Message);
                DA.SetData(2, RuntimeState.StatusText);
                return;
            }

            var pathHash = RecipeHasher.Compute("load_image_path", new Dictionary<string, object?>
            {
                ["sha256"] = contentSha256,
            });
            RuntimeState.ModelBadge = Path.GetFileName(validatedPath);

            if (CacheStore.TryGet(pathHash, out var cachedPath) && cachedPath != null)
            {
                _solvedTokens.Add(cachedPath.Token);
                _positionalTokens.Add(cachedPath.Token);
                DA.SetData(0, new ImageTokenGoo(cachedPath.Token));
                DA.SetData(1, cachedPath.Token.ArtifactId?.ToString("D") ?? string.Empty);
                DA.SetData(2, "Imported (Cached)");
                return;
            }

            _pendingSpecs.Add(new PendingLoadSpec(pathHash, IsGuidMode: false, null, validatedPath, contentSha256));
            HasStaleOrUncachedWork = true;
            PendingUncachedItemCount = _pendingSpecs.Count;

            var previewToken = new MediaToken(
                MediaKind.Image,
                pathHash,
                Role: "image",
                ArtifactKind: "imported",
                FilePath: validatedPath,
                PreviewImagePath: validatedPath,
                Summary: Path.GetFileName(validatedPath));
            _solvedTokens.Add(previewToken);
            _positionalTokens.Add(previewToken);

            DA.SetData(0, new ImageTokenGoo(previewToken));
            DA.SetData(1, string.Empty);
            DA.SetData(2, "Local Preview (click Run to import)");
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
                AddRuntimeMessage(GH_RuntimeMessageLevel.Error, LastErrorMessage);
                FinalizeRunPinAfterSolve();
                return;
            }

            if (_pendingSpecs.Count > 0)
            {
                if (RuntimeState.Phase is not (MediaNodePhase.Running or MediaNodePhase.Queued))
                {
                    RuntimeState.Phase = MediaNodePhase.Stale;
                    RuntimeState.StatusText = "Ready to import";
                }
            }
            else if (_solvedTokens.Count > 0)
            {
                RuntimeState.Phase = MediaNodePhase.Cached;
                RuntimeState.StatusText = "Ready";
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

        private async Task ExecuteSnapshotAsync(List<PendingLoadSpec> specs, CancellationToken ct)
        {
            if (IsFrozen || specs.Count == 0) return;

            PublishRuntimeStatus(MediaNodePhase.Running, "Importing...");

            foreach (var spec in specs)
            {
                ct.ThrowIfCancellationRequested();
                await CacheStore.RunCoalescedAsync(spec.RecipeHash, async () =>
                {
                    if (CacheStore.TryGet(spec.RecipeHash, out _))
                        return;

                    if (spec.IsGuidMode && spec.ExternalArtifactId is { } guid)
                    {
                        var env = await MediaClient.GetArtifactAsync(guid, ct).ConfigureAwait(false);
                        // Strict 'image' role validation — never fall back to 'poster' or 'video'.
                        if (!env.RolePaths.TryGetValue("image", out var rolePath) || string.IsNullOrWhiteSpace(rolePath))
                        {
                            throw new InvalidOperationException(
                                $"Artifact {guid:D} does not expose a readable 'image' role (kind: {env.Kind}).");
                        }

                        var info = new FileInfo(rolePath);
                        if (!info.Exists || info.Length <= 0)
                        {
                            throw new InvalidOperationException(
                                $"Artifact {guid:D} 'image' blob is missing or empty on disk.");
                        }

                        var token = MediaToken.FromArtifactEnvelope(
                            env,
                            MediaKind.Image,
                            spec.RecipeHash,
                            primaryRole: "image",
                            summary: $"Gallery {guid.ToString("D")[..8]}");
                        CacheStore.Put(spec.RecipeHash, token);
                    }
                    else if (!string.IsNullOrWhiteSpace(spec.ValidatedFilePath))
                    {
                        var revalidated = LocalImagePathValidator.ValidateLocalImagePath(spec.ValidatedFilePath);
                        var currentSha256 = LocalImagePathValidator.ComputeFileSha256Hex(revalidated);
                        if (!string.IsNullOrWhiteSpace(spec.ContentSha256)
                            && !string.Equals(currentSha256, spec.ContentSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException(
                                $"Source image '{Path.GetFileName(revalidated)}' changed on disk since solve; re-solve before importing.");
                        }

                        using var verifyBmp = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(revalidated);
                        ct.ThrowIfCancellationRequested();

                        var imported = await MediaClient.ImportImageFromPathAsync(
                            revalidated,
                            kind: "imported_image",
                            metadata: new Dictionary<string, object?>
                            {
                                ["source"] = "gh_load_image",
                                ["content_sha256"] = spec.ContentSha256 ?? currentSha256,
                                ["width"] = verifyBmp.Width,
                                ["height"] = verifyBmp.Height,
                            },
                            expectedSha256: spec.ContentSha256 ?? currentSha256,
                            ct: ct).ConfigureAwait(false);

                        var token = MediaToken.FromArtifactEnvelope(
                            imported,
                            MediaKind.Image,
                            spec.RecipeHash,
                            primaryRole: "image",
                            summary: Path.GetFileName(revalidated));
                        CacheStore.Put(spec.RecipeHash, token);
                    }
                }).ConfigureAwait(false);
            }

            PublishRuntimeStatus(MediaNodePhase.Cached, "Ready");
        }
    }
}
