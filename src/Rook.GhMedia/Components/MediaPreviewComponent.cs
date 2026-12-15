using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Components
{
    public sealed class MediaPreviewComponent : MediaComponentBase
    {
        private readonly List<MediaToken> _accumulatedTokens = new();

        public MediaPreviewComponent()
            : base(
                "Rook Media Preview",
                "RookPreview",
                "Resizable visual preview card for Images, Masks, and Video posters with Data Tree paging and Studio hand-off.",
                "Compose")
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-200000000005");
        public override bool SupportsRunAndFreeze => false;
        protected override Bitmap Icon => RookMediaIcons.MediaPreview();
        protected override float DefaultExpandedCardWidth => 280f;
        protected override float DefaultExpandedCardHeight => 240f;

        protected override void RegisterInputParams(GH_InputParamManager pManager)
        {
            pManager.AddParameter(new MediaTokenParam(), "Media", "Media", "MediaToken(s) to preview on canvas.", GH_ParamAccess.list);
            pManager[0].Optional = true;
        }

        protected override void RegisterOutputParams(GH_OutputParamManager pManager)
        {
            pManager.AddParameter(new MediaTokenParam(), "Media", "Media", "Pass-through MediaToken.", GH_ParamAccess.list);
            pManager.AddTextParameter("Path", "Path", "Resolved local file paths.", GH_ParamAccess.list);
            pManager.AddTextParameter("Info", "Info", "Metadata summary per item.", GH_ParamAccess.list);
        }

        protected override void BeforeSolveInstance()
        {
            _accumulatedTokens.Clear();
        }

        protected override void SolveInstance(IGH_DataAccess DA)
        {
            var inputs = new List<IGH_Goo>();
            DA.GetDataList(0, inputs);

            var outGoos = new List<MediaTokenGoo>();
            var paths = new List<string>();
            var infos = new List<string>();

            foreach (var goo in inputs)
            {
                if (!TryExtractMediaToken(goo, out var tok) || tok == null)
                    continue;

                // Refresh planned tokens from CacheStore only if the requested role exists on the cached artifact,
                // preserving incoming scheduling RecipeHash and clearing any stale ExpectedCacheKey.
                if (!tok.IsMaterialized
                    && CacheStore.TryGet(tok.GetPlannedCacheLookupKey(), out var cached)
                    && cached?.Token.IsMaterialized == true
                    && (string.Equals(tok.Role, cached.Token.Role, StringComparison.Ordinal) || cached.Token.HasRole(tok.Role)))
                {
                    tok = (cached.Token with { RecipeHash = tok.RecipeHash, ExpectedCacheKey = null })
                        .WithRole(tok.Role, tok.Kind);
                }

                _accumulatedTokens.Add(tok);
                outGoos.Add(MediaTokenGoo.Wrap(tok));
                paths.Add(tok.FilePath ?? tok.ArtifactId?.ToString("D") ?? string.Empty);

                var readiness = RookTokenReadinessClassifier.Classify(tok);
                var idText = readiness switch
                {
                    RookTokenReadiness.Materialized => tok.ArtifactId!.Value.ToString("D")[..8],
                    RookTokenReadiness.VerifiedLocal => "verified local",
                    RookTokenReadiness.VerifyingLocal => "verifying local",
                    _ => "pending",
                };
                var costText = tok.EstimatedCostUsd is > 0m ? $" ~${tok.EstimatedCostUsd:0.000}" : string.Empty;
                infos.Add($"{tok.Kind} ({tok.Role}) [{idText}]{costText}");
            }

            DA.SetDataList(0, outGoos);
            DA.SetDataList(1, paths);
            DA.SetDataList(2, infos);
        }

        protected override void AfterSolveInstance()
        {
            if (_accumulatedTokens.Count > 0)
            {
                var idx = Math.Clamp(RuntimeState.CurrentPageIndex, 0, _accumulatedTokens.Count - 1);
                RuntimeState.SetOutputTokens(_accumulatedTokens, idx);
                ApplySelectionStatus(idx, _accumulatedTokens.Count);
            }
            else
            {
                RuntimeState.Phase = MediaNodePhase.Idle;
                RuntimeState.StatusText = "No media";
                RuntimeState.ModelBadge = null;
                RuntimeState.EstimatedCostUsd = null;
            }

            UpdatePreviewFromTokens(_accumulatedTokens);
        }

        public override void OnPageChanged(int clampedPage)
        {
            if (_accumulatedTokens.Count > 0)
            {
                int idx = Math.Clamp(clampedPage, 0, _accumulatedTokens.Count - 1);
                ApplySelectionStatus(idx, _accumulatedTokens.Count);
            }

            base.OnPageChanged(clampedPage);
        }

        private void ApplySelectionStatus(int idx, int totalCount)
        {
            var selected = _accumulatedTokens[idx];
            var readiness = RookTokenReadinessClassifier.Classify(selected);

            RuntimeState.Phase = readiness switch
            {
                RookTokenReadiness.Materialized or RookTokenReadiness.VerifiedLocal => MediaNodePhase.Cached,
                _ => MediaNodePhase.Stale,
            };

            string singleStatus = readiness switch
            {
                RookTokenReadiness.Materialized => selected.Kind.ToString(),
                RookTokenReadiness.VerifiedLocal => "Verified",
                RookTokenReadiness.VerifyingLocal => "Verifying...",
                _ => "Pending upstream",
            };

            RuntimeState.StatusText = totalCount > 1
                ? $"{totalCount} items · {singleStatus}"
                : singleStatus;

            RuntimeState.ModelBadge = readiness is RookTokenReadiness.Pending or RookTokenReadiness.VerifyingLocal
                ? selected.ModelId
                : (selected.ModelId ?? selected.ArtifactKind);
            RuntimeState.EstimatedCostUsd = selected.EstimatedCostUsd;
        }

        public override Task ExecuteNodeAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
