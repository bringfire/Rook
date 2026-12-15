using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Parameters;
using Grasshopper.Kernel.Special;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;

namespace Rook.GhMedia.UI
{
    internal readonly record struct ImageSolveContext(
        string ResolvedModel,
        bool HasReference,
        string? RawModel,
        string? AspectRatio,
        string? Resolution);

    internal readonly record struct VideoSolveContext(
        string Model,
        string FrameMode,
        bool HasSourceVideo,
        int ReferenceCount,
        string EffectiveMode,
        int Duration,
        string Resolution,
        string AspectRatio);

    internal readonly record struct MenuChoiceItem(
        string Label,
        string RawValue,
        bool IsChecked = false,
        bool IsEnabled = true,
        bool ClearPersistent = false,
        string? GroupHeader = null);

    internal sealed record ChoicePinSpec(
        IGH_Param Param,
        string DisplayName,
        bool IsInteger,
        bool IsCheckList,
        bool AllowEmptyUnsetSpawn,
        string? WholePinDisabledReason,
        IReadOnlyList<MenuChoiceItem> Choices);

    /// <summary>
    /// Builds execution-consistent "Set Pin Value" and "Create Value List" right-click submenus
    /// for enumerated choice pins on Rook components without changing parameter types or ordinals.
    /// </summary>
    internal static class RookComponentPickerMenu
    {
        private static readonly string[] DefaultImageAspects =
        {
            "1:1", "1:4", "4:1", "1:8", "8:1",
            "2:3", "3:2", "3:4", "4:3", "4:5", "5:4",
            "9:16", "16:9", "21:9",
        };

        private static readonly string[] Flux2Aspects = { "1:1", "4:3", "3:4", "16:9", "9:16" };
        private static readonly string[] DefaultImageResolutions = { "512", "0.5K", "1K", "2K", "4K", "8K", "auto" };

        private static bool IsOmniModel(string model)
            => model is "omni" or "gemini-omni-1.2-flash" or "gemini-omni-1.1-flash" or "google/gemini-omni-flash/v1.2";

        private static bool IsVeoModel(string model)
            => model.StartsWith("veo-3.1", StringComparison.OrdinalIgnoreCase)
               || model.StartsWith("fal-ai/veo3.1", StringComparison.OrdinalIgnoreCase)
               || RookMediaHttpClient.IsVertexVeo(model);

        private static bool IsKlingModel(string model)
            => string.Equals(model, "fal-ai/kling-video/v3/standard/image-to-video", StringComparison.OrdinalIgnoreCase);

        private static bool IsSeedanceModel(string model)
            => string.Equals(model, "bytedance/seedance-2.0/image-to-video", StringComparison.OrdinalIgnoreCase);

        private static bool IsPixVerseOrWanModel(string model)
            => string.Equals(model, "fal-ai/pixverse/v6", StringComparison.OrdinalIgnoreCase)
               || string.Equals(model, "fal-ai/wan/v2.7/text-to-video", StringComparison.OrdinalIgnoreCase);

        private static bool IsVertexProviderOrVeo(string model, VideoModelInfoDto? dto)
            => RookMediaHttpClient.IsVertexVeo(model)
               || (dto != null && string.Equals(dto.ProviderName, "vertex_ai", StringComparison.OrdinalIgnoreCase));

        internal static void AppendImageMenus(
            ToolStripDropDown menu,
            ImageGenerateComponent owner,
            IReadOnlyList<ImageSolveContext> contexts,
            RookPickerCatalogService? catalogService = null)
        {
            var svc = catalogService ?? RookPickerCatalogService.Shared;
            var specs = BuildImageChoicePinSpecs(owner, contexts, svc);
            AppendSpecsToMenu(menu, owner, specs, "Refresh Model Catalog", () => _ = svc.ForceRefreshImageAsync());
        }

        internal static void AppendVideoMenus(
            ToolStripDropDown menu,
            VideoGenerateComponent owner,
            IReadOnlyList<VideoSolveContext> contexts,
            RookPickerCatalogService? catalogService = null)
        {
            var svc = catalogService ?? RookPickerCatalogService.Shared;
            var specs = BuildVideoChoicePinSpecs(owner, contexts, svc);
            AppendSpecsToMenu(menu, owner, specs, "Refresh Model Catalog", () => _ = svc.ForceRefreshVideoAsync());
        }

        internal static void AppendViewportMenus(
            ToolStripDropDown menu,
            ViewportCaptureComponentV2 owner,
            RookPickerCatalogService? catalogService = null)
        {
            var svc = catalogService ?? RookPickerCatalogService.Shared;
            var modes = svc.GetDisplayModes();

            var dmParam = owner.Params.Input[1];
            var curDm = ReadSinglePersistentString(dmParam, out _);
            var dmChoices = new List<MenuChoiceItem>
            {
                new("(Active View)", string.Empty, IsChecked: string.IsNullOrEmpty(curDm), ClearPersistent: true),
            };
            dmChoices.AddRange(modes.Select(m => new MenuChoiceItem(m, m, IsChecked: string.Equals(curDm, m, StringComparison.Ordinal))));

            var emParam = owner.Params.Input[8];
            var curExtra = ReadPersistentStringList(emParam);
            var emChoices = modes
                .Select(m => new MenuChoiceItem(m, m, IsChecked: curExtra.Contains(m, StringComparer.Ordinal)))
                .ToList();

            var specs = new List<ChoicePinSpec>
            {
                new(dmParam, "DisplayMode", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: null, dmChoices),
                new(emParam, "ExtraModes", IsInteger: false, IsCheckList: true, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: null, emChoices),
            };

            AppendSpecsToMenu(menu, owner, specs, "Refresh Display Modes", () => owner.OnDisplayExpired(true));
        }

        internal static void AppendSimpleStringChoiceMenus(
            ToolStripDropDown menu,
            IGH_Component owner,
            params (IGH_Param Param, string DisplayName, IReadOnlyList<string> Options)[] definitions)
        {
            var specs = new List<ChoicePinSpec>(definitions.Length);
            foreach (var (param, displayName, options) in definitions)
            {
                var cur = ReadSinglePersistentString(param, out _);
                var choices = options
                    .Select(o => new MenuChoiceItem(o, o, IsChecked: string.Equals(cur, o, StringComparison.Ordinal)))
                    .ToList();
                specs.Add(new ChoicePinSpec(param, displayName, IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: null, choices));
            }
            AppendSpecsToMenu(menu, owner, specs, refreshLabel: null, refreshAction: null);
        }

        internal static IReadOnlyList<ChoicePinSpec> BuildImageChoicePinSpecs(
            ImageGenerateComponent owner,
            IReadOnlyList<ImageSolveContext> contexts,
            RookPickerCatalogService svc)
        {
            var models = svc.GetImageCatalogSnapshot(out _);
            var effectiveContexts = contexts.Count > 0
                ? contexts
                : new[] { CreateFallbackImageContext(owner) };

            // 1. Model (Index 1)
            var modelParam = owner.Params.Input[1];
            var curModel = ReadSinglePersistentString(modelParam, out _);
            var modelChoices = BuildGroupedImageModelChoices(models, curModel);

            // 2. AspectRatio (Index 4)
            var aspectParam = owner.Params.Input[4];
            var curAspect = ReadSinglePersistentString(aspectParam, out _);
            string? aspectDisabled = null;
            if (effectiveContexts.Any(c => RookMediaHttpClient.IsPromptlessImageModel(c.ResolvedModel)))
            {
                aspectDisabled = "AspectRatio (ignored by upsample)";
            }

            IReadOnlyList<string>? intersectedAspects = null;
            if (aspectDisabled == null)
            {
                foreach (var ctx in effectiveContexts)
                {
                    var allowed = GetAllowedImageAspectsForContext(ctx, models);
                    intersectedAspects = intersectedAspects == null
                        ? allowed
                        : IntersectPreservingOrder(intersectedAspects, allowed);
                }

                if (intersectedAspects != null && intersectedAspects.Count == 0)
                    aspectDisabled = "AspectRatio (unsupported by active model)";
            }

            var aspectChoices = new List<MenuChoiceItem>();
            if (aspectDisabled == null)
            {
                aspectChoices.Add(new("(Model Default)", string.Empty, IsChecked: string.IsNullOrEmpty(curAspect), ClearPersistent: true));
                if (intersectedAspects != null)
                {
                    foreach (var a in intersectedAspects)
                        aspectChoices.Add(new MenuChoiceItem(a, a, IsChecked: string.Equals(curAspect, a, StringComparison.Ordinal)));
                }
            }
            else if (!string.IsNullOrEmpty(curAspect))
            {
                aspectChoices.Add(new("(Clear / Unset)", string.Empty, IsChecked: false, IsEnabled: true, ClearPersistent: true));
            }

            // 3. Resolution (Index 5)
            var resParam = owner.Params.Input[5];
            var curRes = ReadSinglePersistentString(resParam, out _);
            string? resDisabled = null;
            if (effectiveContexts.Any(c => string.Equals(c.ResolvedModel, "fal-ai/flux-2", StringComparison.OrdinalIgnoreCase)))
            {
                resDisabled = "Resolution (ignored by Flux 2)";
            }

            IReadOnlyList<string>? intersectedRes = null;
            if (resDisabled == null)
            {
                foreach (var ctx in effectiveContexts)
                {
                    var allowed = GetAllowedImageResolutionsForContext(ctx, models);
                    intersectedRes = intersectedRes == null
                        ? allowed
                        : IntersectPreservingOrder(intersectedRes, allowed);
                }

                if (intersectedRes != null && intersectedRes.Count == 0)
                    resDisabled = "Resolution (unsupported by active model)";
            }

            var resChoices = new List<MenuChoiceItem>();
            if (resDisabled == null)
            {
                resChoices.Add(new("(Model Default)", string.Empty, IsChecked: string.IsNullOrEmpty(curRes), ClearPersistent: true));
                if (intersectedRes != null)
                {
                    foreach (var r in intersectedRes)
                        resChoices.Add(new MenuChoiceItem(r, r, IsChecked: string.Equals(curRes, r, StringComparison.Ordinal)));
                }
            }
            else if (!string.IsNullOrEmpty(curRes))
            {
                resChoices.Add(new("(Clear / Unset)", string.Empty, IsChecked: false, IsEnabled: true, ClearPersistent: true));
            }

            // 4. NumLayers (Index 10)
            var layersParam = owner.Params.Input[10];
            bool hasPersistedLayers = ReadSinglePersistentInt(layersParam, out int curLayers);
            bool allLayerDecomp = effectiveContexts.All(c => RookMediaHttpClient.IsLayerDecomposition(c.ResolvedModel));
            string? layersWholeDisabled = allLayerDecomp ? null : "NumLayers (requires nano-banana-3-layer-decomposition)";
            var layerChoices = new List<MenuChoiceItem>();
            foreach (int n in new[] { 3, 4, 5, 6 })
            {
                layerChoices.Add(new MenuChoiceItem(
                    $"{n} layers",
                    n.ToString(CultureInfo.InvariantCulture),
                    IsChecked: hasPersistedLayers && curLayers == n,
                    IsEnabled: allLayerDecomp));
            }
            // Keep "(Clear / Unset)" available after model switching whenever persistent data exists!
            layerChoices.Add(new MenuChoiceItem(
                "(Clear / Unset)",
                string.Empty,
                IsChecked: !hasPersistedLayers,
                IsEnabled: allLayerDecomp || hasPersistedLayers,
                ClearPersistent: true));

            return new List<ChoicePinSpec>
            {
                new(modelParam, "Model", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: null, modelChoices),
                new(aspectParam, "AspectRatio", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: aspectDisabled, aspectChoices),
                new(resParam, "Resolution", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: resDisabled, resChoices),
                new(layersParam, "NumLayers", IsInteger: true, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: layersWholeDisabled, layerChoices),
            };
        }

        internal static IReadOnlyList<ChoicePinSpec> BuildVideoChoicePinSpecs(
            VideoGenerateComponent owner,
            IReadOnlyList<VideoSolveContext> contexts,
            RookPickerCatalogService svc)
        {
            var models = svc.GetVideoCatalogSnapshot(out _);
            var effectiveContexts = contexts.Count > 0
                ? contexts
                : new[] { CreateFallbackVideoContext(owner) };

            // 1. Model (Index 1)
            var modelParam = owner.Params.Input[1];
            var curModel = ReadSinglePersistentString(modelParam, out _);
            var modelChoices = BuildGroupedVideoModelChoices(models, curModel);

            // 2. Mode (Index 10)
            var modeParam = owner.Params.Input[10];
            var curMode = ReadSinglePersistentString(modeParam, out _);
            IReadOnlyList<string>? intersectedModes = null;
            foreach (var ctx in effectiveContexts)
            {
                var allowed = GetAllowedVideoModesForContext(ctx, models);
                intersectedModes = intersectedModes == null
                    ? allowed
                    : IntersectPreservingOrder(intersectedModes, allowed);
            }
            var modeChoices = (intersectedModes ?? Array.Empty<string>())
                .Select(m => new MenuChoiceItem(m, m, IsChecked: string.Equals(curMode, m, StringComparison.Ordinal)))
                .ToList();

            // 3. Duration (Index 5)
            var durParam = owner.Params.Input[5];
            bool hasPersistedDur = ReadSinglePersistentInt(durParam, out int curDur);
            string? durDisabled = null;
            if (effectiveContexts.Any(c => IsOmniModel(c.Model) && string.Equals(c.EffectiveMode, "edit", StringComparison.OrdinalIgnoreCase)))
            {
                durDisabled = "Duration (inherited from source video)";
            }

            IReadOnlyList<int>? intersectedDurs = null;
            if (durDisabled == null)
            {
                foreach (var ctx in effectiveContexts)
                {
                    var allowed = GetAllowedVideoDurationsForContext(ctx, models);
                    intersectedDurs = intersectedDurs == null
                        ? allowed
                        : IntersectPreservingOrder(intersectedDurs, allowed);
                }
            }
            var durChoices = (intersectedDurs ?? Array.Empty<int>())
                .Select(d => new MenuChoiceItem(
                    $"{d}s",
                    d.ToString(CultureInfo.InvariantCulture),
                    IsChecked: hasPersistedDur && curDur == d))
                .ToList();

            // 4. AspectRatio (Index 6 — required input: never clear persistent data to empty)
            var aspectParam = owner.Params.Input[6];
            var curAspect = ReadSinglePersistentString(aspectParam, out _);
            string? aspectDisabled = null;
            if (effectiveContexts.Any(c => IsOmniModel(c.Model) && c.EffectiveMode is "edit" or "extend"))
            {
                aspectDisabled = "AspectRatio (inherited from source video)";
            }

            IReadOnlyList<string>? intersectedAspects = null;
            if (aspectDisabled == null)
            {
                foreach (var ctx in effectiveContexts)
                {
                    var allowed = GetAllowedVideoAspectsForContext(ctx, models);
                    intersectedAspects = intersectedAspects == null
                        ? allowed
                        : IntersectPreservingOrder(intersectedAspects, allowed);
                }
            }
            bool anyKling = effectiveContexts.Any(c => IsKlingModel(c.Model));
            var aspectChoices = new List<MenuChoiceItem>();
            if (intersectedAspects != null)
            {
                foreach (var a in intersectedAspects)
                {
                    var label = (!anyKling && string.Equals(a, "16:9", StringComparison.Ordinal))
                        ? "16:9 (Default)"
                        : a;
                    aspectChoices.Add(new MenuChoiceItem(label, a, IsChecked: string.Equals(curAspect, a, StringComparison.Ordinal)));
                }
            }

            // 5. Resolution (Index 7 — required input: never clear persistent data to empty)
            var resParam = owner.Params.Input[7];
            var curRes = ReadSinglePersistentString(resParam, out _);
            IReadOnlyList<string>? intersectedRes = null;
            foreach (var ctx in effectiveContexts)
            {
                var allowed = GetAllowedVideoResolutionsForContext(ctx, models);
                intersectedRes = intersectedRes == null
                    ? allowed
                    : IntersectPreservingOrder(intersectedRes, allowed);
            }
            var resChoices = new List<MenuChoiceItem>();
            if (intersectedRes != null)
            {
                foreach (var r in intersectedRes)
                {
                    var label = (!anyKling && string.Equals(r, "720p", StringComparison.Ordinal))
                        ? "720p (Default)"
                        : r;
                    resChoices.Add(new MenuChoiceItem(label, r, IsChecked: string.Equals(curRes, r, StringComparison.Ordinal)));
                }
            }

            // 6. VertexPeople (Index 12)
            var peopleParam = owner.Params.Input[12];
            var curPeople = ReadSinglePersistentString(peopleParam, out _);
            bool allVertex = effectiveContexts.All(c => IsVertexProviderOrVeo(c.Model, FindVideoModel(models, c.Model)));
            string? peopleDisabled = allVertex ? null : "VertexPeople (Vertex Veo only)";
            var peopleChoices = new List<MenuChoiceItem>
            {
                new("allow_adult", "allow_adult", IsChecked: string.Equals(curPeople, "allow_adult", StringComparison.Ordinal), IsEnabled: allVertex),
                new("disallow", "disallow", IsChecked: string.Equals(curPeople, "disallow", StringComparison.Ordinal), IsEnabled: allVertex),
            };

            return new List<ChoicePinSpec>
            {
                new(modelParam, "Model", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: null, modelChoices),
                new(modeParam, "Mode", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: null, modeChoices),
                new(durParam, "Duration", IsInteger: true, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: durDisabled, durChoices),
                new(aspectParam, "AspectRatio", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: aspectDisabled, aspectChoices),
                new(resParam, "Resolution", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: false, WholePinDisabledReason: null, resChoices),
                new(peopleParam, "VertexPeople", IsInteger: false, IsCheckList: false, AllowEmptyUnsetSpawn: true, WholePinDisabledReason: peopleDisabled, peopleChoices),
            };
        }

        private static ImageSolveContext CreateFallbackImageContext(ImageGenerateComponent owner)
        {
            var rawModel = ReadSinglePersistentString(owner.Params.Input[1], out _);
            bool hasRef = owner.Params.Input[2].SourceCount > 0;
            var resolved = ImageGenerateComponent.ResolveEffectiveModel(rawModel, hasRef);
            var ar = ReadSinglePersistentString(owner.Params.Input[4], out _);
            var res = ReadSinglePersistentString(owner.Params.Input[5], out _);
            return new ImageSolveContext(resolved, hasRef, rawModel, ar, res);
        }

        private static VideoSolveContext CreateFallbackVideoContext(VideoGenerateComponent owner)
        {
            var rawModel = ReadSinglePersistentString(owner.Params.Input[1], out _);
            var model = string.IsNullOrWhiteSpace(rawModel) ? "fal-ai/veo3.1/fast" : rawModel.Trim();
            bool hasStart = owner.Params.Input[2].SourceCount > 0;
            bool hasEnd = owner.Params.Input[3].SourceCount > 0;
            int refCount = owner.Params.Input[4].SourceCount;
            var frameMode = (hasStart && hasEnd) ? "interp" : (hasStart ? "i2v" : "t2v");
            bool hasSourceVideo = owner.Params.Input[11].SourceCount > 0;
            var rawMode = ReadSinglePersistentString(owner.Params.Input[10], out _);
            var normalizedMode = string.IsNullOrWhiteSpace(rawMode) ? "auto" : rawMode.Trim().ToLowerInvariant();
            var effMode = normalizedMode == "auto" ? frameMode : normalizedMode;
            ReadSinglePersistentInt(owner.Params.Input[5], out int dur);
            if (dur <= 0) dur = 4;
            var ar = ReadSinglePersistentString(owner.Params.Input[6], out _);
            if (string.IsNullOrWhiteSpace(ar)) ar = "16:9";
            var res = ReadSinglePersistentString(owner.Params.Input[7], out _);
            if (string.IsNullOrWhiteSpace(res)) res = "720p";

            return new VideoSolveContext(model, frameMode, hasSourceVideo, refCount, effMode, dur, res.Trim(), ar.Trim());
        }

        private static ImageModelInfoDto? FindImageModel(IReadOnlyList<ImageModelInfoDto> models, string modelId)
            => models.FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase)
                                       || (!string.IsNullOrWhiteSpace(m.ModelAlias) && string.Equals(m.ModelAlias, modelId, StringComparison.OrdinalIgnoreCase)));

        private static VideoModelInfoDto? FindVideoModel(IReadOnlyList<VideoModelInfoDto> models, string modelId)
            => models.FirstOrDefault(m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase)
                                       || (!string.IsNullOrWhiteSpace(m.ModelAlias) && string.Equals(m.ModelAlias, modelId, StringComparison.OrdinalIgnoreCase)));

        private static bool HasExplicitCapabilityMetadata(ImageModelInfoDto dto)
            => !string.IsNullOrWhiteSpace(dto.ProviderName)
               || dto.SupportedOptions.Count > 0
               || dto.Resolutions.Count > 0
               || dto.AspectRatios.Count > 0;

        private static IReadOnlyList<string> GetAllowedImageAspectsForContext(ImageSolveContext ctx, IReadOnlyList<ImageModelInfoDto> models)
        {
            if (RookMediaHttpClient.IsPromptlessImageModel(ctx.ResolvedModel))
                return Array.Empty<string>();

            if (string.Equals(ctx.ResolvedModel, "fal-ai/flux-2", StringComparison.OrdinalIgnoreCase))
                return Flux2Aspects;

            var dto = FindImageModel(models, ctx.ResolvedModel);
            if (dto != null)
            {
                if (dto.AspectRatios.Count > 0)
                    return dto.AspectRatios;
                if (HasExplicitCapabilityMetadata(dto))
                    return Array.Empty<string>();
            }

            return DefaultImageAspects;
        }

        private static IReadOnlyList<string> GetAllowedImageResolutionsForContext(ImageSolveContext ctx, IReadOnlyList<ImageModelInfoDto> models)
        {
            if (string.Equals(ctx.ResolvedModel, "fal-ai/flux-2", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<string>();

            var dto = FindImageModel(models, ctx.ResolvedModel);
            if (dto != null)
            {
                if (dto.Resolutions.Count > 0)
                    return dto.Resolutions;
                if (HasExplicitCapabilityMetadata(dto))
                    return Array.Empty<string>();
            }

            return DefaultImageResolutions;
        }

        private static IReadOnlyList<string> GetAllowedVideoModesForContext(VideoSolveContext ctx, IReadOnlyList<VideoModelInfoDto> models)
        {
            var dto = FindVideoModel(models, ctx.Model);

            if (ctx.HasSourceVideo)
            {
                if (!IsOmniModel(ctx.Model))
                    return Array.Empty<string>();

                var srcModes = dto is { SourceVideoModes.Count: > 0 }
                    ? dto.SourceVideoModes
                    : new[] { "edit", "extend" };
                return srcModes.Where(m => !string.Equals(m, "auto", StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (IsOmniModel(ctx.Model) && ctx.ReferenceCount > 0 && !string.Equals(ctx.FrameMode, "t2v", StringComparison.OrdinalIgnoreCase))
                return Array.Empty<string>();

            bool isFalOrLiteVeoWithRefs = IsVeoModel(ctx.Model)
                && (ctx.Model.StartsWith("fal-ai/veo3.1", StringComparison.OrdinalIgnoreCase)
                    || ctx.Model.Contains("lite", StringComparison.OrdinalIgnoreCase))
                && ctx.ReferenceCount > 0;
            if (isFalOrLiteVeoWithRefs)
                return Array.Empty<string>();

            var candidates = new List<string> { "auto" };
            var catalogModes = dto is { Modes.Count: > 0 } ? dto.Modes : new[] { "t2v", "i2v", "interp" };

            foreach (var m in catalogModes)
            {
                if (IsOmniModel(ctx.Model) && m is "edit" or "extend")
                    continue;
                if (IsOmniModel(ctx.Model) && ctx.ReferenceCount > 0 && !string.Equals(m, "t2v", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsPixVerseOrWanModel(ctx.Model) && !string.Equals(m, "t2v", StringComparison.OrdinalIgnoreCase))
                    continue;
                if ((IsSeedanceModel(ctx.Model) || IsKlingModel(ctx.Model)) && string.Equals(m, "t2v", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(m, ctx.FrameMode, StringComparison.OrdinalIgnoreCase))
                    candidates.Add(m);
            }

            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IReadOnlyList<int> GetAllowedVideoDurationsForContext(VideoSolveContext ctx, IReadOnlyList<VideoModelInfoDto> models)
        {
            var dto = FindVideoModel(models, ctx.Model);
            if (IsOmniModel(ctx.Model))
            {
                if (string.Equals(ctx.EffectiveMode, "edit", StringComparison.OrdinalIgnoreCase))
                    return Array.Empty<int>();
                int maxSec = ctx.EffectiveMode is "interp" or "extend" ? 10 : 15;
                var baseList = dto is { Durations.Count: > 0 } ? dto.Durations : Enumerable.Range(3, 13).ToArray();
                return baseList.Where(d => d >= 3 && d <= maxSec).ToList();
            }

            if (IsVeoModel(ctx.Model))
            {
                var baseList = dto is { Durations.Count: > 0 } ? dto.Durations : new[] { 4, 6, 8 };
                bool mustBe8s = ctx.Resolution is "1080p" or "4k" || ctx.ReferenceCount > 0;
                if (!mustBe8s && dto is { Must8sWith.Count: > 0 })
                {
                    mustBe8s = dto.Must8sWith.Any(cond =>
                        string.Equals(cond, ctx.Resolution, StringComparison.OrdinalIgnoreCase)
                        || (string.Equals(cond, "reference_images", StringComparison.OrdinalIgnoreCase) && ctx.ReferenceCount > 0));
                }

                return mustBe8s
                    ? baseList.Where(d => d == 8).ToList()
                    : baseList.Where(d => d is 4 or 6 or 8).ToList();
            }

            if (dto is { Durations.Count: > 0 })
                return dto.Durations;

            return new[] { 4, 5, 6, 8 };
        }

        private static IReadOnlyList<string> GetAllowedVideoAspectsForContext(VideoSolveContext ctx, IReadOnlyList<VideoModelInfoDto> models)
        {
            if (IsOmniModel(ctx.Model) && ctx.EffectiveMode is "edit" or "extend")
                return Array.Empty<string>();

            var dto = FindVideoModel(models, ctx.Model);
            if (IsKlingModel(ctx.Model))
                return dto is { AspectRatios.Count: > 0 } ? dto.AspectRatios : new[] { "auto" };

            if (IsVeoModel(ctx.Model) || IsOmniModel(ctx.Model))
            {
                var raw = dto is { AspectRatios.Count: > 0 } ? dto.AspectRatios : new[] { "16:9", "9:16" };
                return raw.Where(a => a is "16:9" or "9:16").ToList();
            }

            return dto is { AspectRatios.Count: > 0 } ? dto.AspectRatios : new[] { "16:9", "9:16" };
        }

        private static IReadOnlyList<string> GetAllowedVideoResolutionsForContext(VideoSolveContext ctx, IReadOnlyList<VideoModelInfoDto> models)
        {
            var dto = FindVideoModel(models, ctx.Model);
            if (IsKlingModel(ctx.Model))
                return dto is { Resolutions.Count: > 0 } ? dto.Resolutions : new[] { "auto" };

            if (IsOmniModel(ctx.Model))
            {
                var raw = dto is { Resolutions.Count: > 0 } ? dto.Resolutions : new[] { "360p", "720p", "1080p", "4k" };
                return raw.Where(r => r is "360p" or "720p" or "1080p" or "4k").ToList();
            }

            if (IsVeoModel(ctx.Model))
            {
                bool restricted720Or1080 = IsVertexProviderOrVeo(ctx.Model, dto)
                    || ctx.Model.Contains("lite", StringComparison.OrdinalIgnoreCase);

                var raw = dto is { Resolutions.Count: > 0 }
                    ? dto.Resolutions
                    : (restricted720Or1080 ? new[] { "720p", "1080p" } : new[] { "720p", "1080p", "4k" });

                return raw.Where(r =>
                {
                    if (restricted720Or1080 && r is not ("720p" or "1080p"))
                        return false;
                    if (!restricted720Or1080 && r is not ("720p" or "1080p" or "4k"))
                        return false;
                    if (ctx.Duration != 8 && r is "1080p" or "4k")
                        return false;
                    return true;
                }).ToList();
            }

            return dto is { Resolutions.Count: > 0 } ? dto.Resolutions : new[] { "720p", "1080p" };
        }

        internal static List<MenuChoiceItem> BuildGroupedImageModelChoices(
            IReadOnlyList<ImageModelInfoDto> models,
            string? currentSelection)
        {
            return BuildGroupedModelChoices(
                models.Select(m => (m.ModelId, m.DisplayName, m.Availability, m.AvailabilityDetail, m.IsPreferredAlias)),
                currentSelection);
        }

        internal static List<MenuChoiceItem> BuildGroupedVideoModelChoices(
            IReadOnlyList<VideoModelInfoDto> models,
            string? currentSelection)
        {
            return BuildGroupedModelChoices(
                models.Select(m => (m.ModelId, m.DisplayName, m.Availability, m.AvailabilityDetail, m.IsPreferredAlias)),
                currentSelection);
        }

        private static List<MenuChoiceItem> BuildGroupedModelChoices(
            IEnumerable<(string ModelId, string? DisplayName, ModelAvailabilityState Availability, string? Detail, bool IsPreferredAlias)> rows,
            string? currentSelection)
        {
            var items = new List<MenuChoiceItem>();
            var grouped = rows
                .OrderBy(r => GroupOrder(r.Availability))
                .ThenByDescending(r => r.IsPreferredAlias)
                .ThenBy(r => r.ModelId, StringComparer.OrdinalIgnoreCase);

            foreach (var r in grouped)
            {
                var label = r.ModelId;
                var suffix = FormatAvailabilitySuffix(r.Availability, r.Detail);
                if (!string.IsNullOrEmpty(suffix))
                    label = $"{r.ModelId} {suffix}";

                items.Add(new MenuChoiceItem(
                    label,
                    r.ModelId,
                    IsChecked: !string.IsNullOrEmpty(currentSelection)
                               && string.Equals(currentSelection, r.ModelId, StringComparison.OrdinalIgnoreCase),
                    GroupHeader: GroupTitle(r.Availability)));
            }

            return items;
        }

        private static int GroupOrder(ModelAvailabilityState state) => state switch
        {
            ModelAvailabilityState.Ready => 0,
            ModelAvailabilityState.Unknown => 1,
            ModelAvailabilityState.MissingCredentials => 2,
            ModelAvailabilityState.CredentialStoreError => 3,
            ModelAvailabilityState.EndpointUnavailable => 4,
            _ => 5,
        };

        internal static string GroupTitle(ModelAvailabilityState state) => state switch
        {
            ModelAvailabilityState.Ready => "Ready",
            ModelAvailabilityState.Unknown => "Status unknown",
            ModelAvailabilityState.MissingCredentials => "Needs API key",
            ModelAvailabilityState.CredentialStoreError => "Credential store error",
            ModelAvailabilityState.EndpointUnavailable => "Unavailable",
            _ => "Other",
        };

        internal static string FormatAvailabilitySuffix(ModelAvailabilityState state, string? detail) => state switch
        {
            ModelAvailabilityState.Ready => string.Empty,
            ModelAvailabilityState.Unknown => string.IsNullOrWhiteSpace(detail) ? "(Status unknown)" : $"({detail})",
            ModelAvailabilityState.MissingCredentials => string.IsNullOrWhiteSpace(detail) ? "(No API key)" : $"({detail})",
            ModelAvailabilityState.CredentialStoreError => string.IsNullOrWhiteSpace(detail) ? "(Credential store error)" : $"({detail})",
            ModelAvailabilityState.EndpointUnavailable => string.IsNullOrWhiteSpace(detail) ? "(Unavailable)" : $"({detail})",
            _ => string.Empty,
        };

        private static void AppendSpecsToMenu(
            ToolStripDropDown menu,
            IGH_Component owner,
            IReadOnlyList<ChoicePinSpec> specs,
            string? refreshLabel,
            Action? refreshAction)
        {
            if (specs.Count == 0)
                return;

            GH_DocumentObject.Menu_AppendSeparator(menu);

            var setRoot = new ToolStripMenuItem("Set Pin Value");
            var vlRoot = new ToolStripMenuItem("Create Value List");

            foreach (var spec in specs)
            {
                BuildSetPinSubmenuItem(setRoot, owner, spec);
                BuildCreateValueListMenuItem(vlRoot, owner, spec);
            }

            menu.Items.Add(setRoot);
            menu.Items.Add(vlRoot);

            if (!string.IsNullOrWhiteSpace(refreshLabel) && refreshAction != null)
            {
                GH_DocumentObject.Menu_AppendItem(menu, refreshLabel, (_, _) => refreshAction());
            }
        }

        private static void BuildSetPinSubmenuItem(ToolStripMenuItem root, IGH_Component owner, ChoicePinSpec spec)
        {
            if (spec.Param.SourceCount > 0)
            {
                root.DropDownItems.Add(new ToolStripMenuItem($"{spec.DisplayName} (wired upstream)") { Enabled = false });
                return;
            }

            if (owner.Locked)
            {
                root.DropDownItems.Add(new ToolStripMenuItem($"{spec.DisplayName} (locked)") { Enabled = false });
                return;
            }

            bool allChoicesDisabled = spec.WholePinDisabledReason != null
                && !spec.Choices.Any(c => c.IsEnabled);

            if (allChoicesDisabled)
            {
                root.DropDownItems.Add(new ToolStripMenuItem(spec.WholePinDisabledReason!) { Enabled = false });
                return;
            }

            if (spec.IsCheckList)
            {
                var listItem = new ToolStripMenuItem($"{spec.DisplayName} (Clear Persistent List)")
                {
                    Enabled = spec.Param is Param_String sp && sp.PersistentData.DataCount > 0,
                };
                listItem.Click += (_, _) => TryClearPersistentData(owner, spec.Param);
                root.DropDownItems.Add(listItem);
                return;
            }

            var pinMenu = new ToolStripMenuItem(spec.DisplayName);
            var currentVal = spec.IsInteger
                ? (ReadSinglePersistentInt(spec.Param, out int curI) ? curI.ToString(CultureInfo.InvariantCulture) : null)
                : ReadSinglePersistentString(spec.Param, out _);

            if (!string.IsNullOrWhiteSpace(currentVal)
                && !spec.Choices.Any(c => !c.ClearPersistent && string.Equals(c.RawValue, currentVal, StringComparison.Ordinal)))
            {
                var savedItem = new ToolStripMenuItem($"{currentVal} (saved)")
                {
                    Checked = true,
                    CheckOnClick = false,
                };
                var capturedSaved = currentVal!;
                savedItem.Click += (_, _) => TryApplyPinChoice(owner, spec, capturedSaved, clear: false);
                pinMenu.DropDownItems.Add(savedItem);
                pinMenu.DropDownItems.Add(new ToolStripSeparator());
            }

            string? lastGroup = null;
            foreach (var choice in spec.Choices)
            {
                if (!string.IsNullOrEmpty(choice.GroupHeader)
                    && !string.Equals(choice.GroupHeader, lastGroup, StringComparison.Ordinal))
                {
                    if (lastGroup != null)
                        pinMenu.DropDownItems.Add(new ToolStripSeparator());
                    pinMenu.DropDownItems.Add(new ToolStripMenuItem($"— {choice.GroupHeader} —") { Enabled = false });
                    lastGroup = choice.GroupHeader;
                }

                var item = new ToolStripMenuItem(choice.Label)
                {
                    Checked = choice.IsChecked,
                    Enabled = choice.IsEnabled,
                };
                var captured = choice;
                item.Click += (_, _) => TryApplyPinChoice(owner, spec, captured.RawValue, captured.ClearPersistent);
                pinMenu.DropDownItems.Add(item);
            }

            root.DropDownItems.Add(pinMenu);
        }

        private static void BuildCreateValueListMenuItem(ToolStripMenuItem root, IGH_Component owner, ChoicePinSpec spec)
        {
            if (spec.WholePinDisabledReason != null)
            {
                root.DropDownItems.Add(new ToolStripMenuItem(spec.WholePinDisabledReason) { Enabled = false });
                return;
            }

            if (!RookValueListSpawner.CanSpawnValueList(owner, spec.Param, spec.AllowEmptyUnsetSpawn, out var reason))
            {
                root.DropDownItems.Add(new ToolStripMenuItem($"{spec.DisplayName} ({reason})") { Enabled = false });
                return;
            }

            var item = new ToolStripMenuItem(spec.IsCheckList ? $"{spec.DisplayName} (CheckList)" : spec.DisplayName);
            item.Click += (_, _) => TrySpawnForSpec(owner, spec, out _, out _);
            root.DropDownItems.Add(item);
        }

        internal static bool TryApplyPinChoice(
            IGH_Component owner,
            ChoicePinSpec spec,
            string rawValue,
            bool clear)
        {
            var doc = PickerDocumentHooks.Resolve(owner);
            if (doc == null || owner!.Locked || spec.Param.SourceCount > 0)
                return false;

            if (spec.WholePinDisabledReason != null
                && !spec.Choices.Any(c => c.IsEnabled
                    && c.ClearPersistent == clear
                    && string.Equals(c.RawValue, rawValue ?? string.Empty, StringComparison.Ordinal)))
            {
                return false;
            }

            if (spec.IsInteger)
            {
                if (spec.Param is not Param_Integer intParam)
                    return false;

                if (!clear && !int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                    return false;

                doc.RecordPersistentDataEvent($"Set {spec.Param.NickName}", intParam);
                intParam.PersistentData.Clear();
                if (!clear && int.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                    intParam.PersistentData.Append(new GH_Integer(parsed));
                intParam.OnObjectChanged(GH_ObjectEventType.PersistentData);
                doc.Modified();
                intParam.ExpireSolution(true);
                return true;
            }

            if (spec.Param is not Param_String strParam)
                return false;

            doc.RecordPersistentDataEvent($"Set {spec.Param.NickName}", strParam);
            strParam.PersistentData.Clear();
            if (!clear)
                strParam.PersistentData.Append(new GH_String(rawValue ?? string.Empty));
            strParam.OnObjectChanged(GH_ObjectEventType.PersistentData);
            doc.Modified();
            strParam.ExpireSolution(true);
            return true;
        }

        internal static bool TryClearPersistentData(IGH_Component owner, IGH_Param param)
        {
            var doc = PickerDocumentHooks.Resolve(owner);
            if (doc == null || owner!.Locked || param.SourceCount > 0)
                return false;

            if (param is Param_String strParam)
            {
                doc.RecordPersistentDataEvent($"Clear {param.NickName}", strParam);
                strParam.PersistentData.Clear();
                strParam.OnObjectChanged(GH_ObjectEventType.PersistentData);
                doc.Modified();
                strParam.ExpireSolution(true);
                return true;
            }

            if (param is Param_Integer intParam)
            {
                doc.RecordPersistentDataEvent($"Clear {param.NickName}", intParam);
                intParam.PersistentData.Clear();
                intParam.OnObjectChanged(GH_ObjectEventType.PersistentData);
                doc.Modified();
                intParam.ExpireSolution(true);
                return true;
            }

            return false;
        }

        internal static bool TrySpawnForSpec(
            IGH_Component owner,
            ChoicePinSpec spec,
            out GH_ValueList? spawnedList,
            out string? failureReason)
        {
            spawnedList = null;
            failureReason = null;

            if (owner == null || PickerDocumentHooks.Resolve(owner) == null || owner.Locked || spec.Param.SourceCount > 0)
            {
                failureReason = "Component detached, locked, or pin wired upstream";
                return false;
            }

            if (spec.WholePinDisabledReason != null)
            {
                failureReason = spec.WholePinDisabledReason;
                return false;
            }

            var catalogEntries = new List<ValueListChoiceEntry>(spec.Choices.Count);
            foreach (var choice in spec.Choices)
            {
                if (!choice.IsEnabled) continue;
                if (spec.IsInteger)
                {
                    if (!choice.ClearPersistent && int.TryParse(choice.RawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out int iv))
                        catalogEntries.Add(new ValueListChoiceEntry(choice.Label, choice.RawValue, IsInteger: true, IntegerValue: iv));
                }
                else
                {
                    catalogEntries.Add(new ValueListChoiceEntry(choice.Label, choice.ClearPersistent ? string.Empty : choice.RawValue));
                }
            }

            IReadOnlyList<string> savedValues;
            bool hasExplicit;
            if (spec.IsCheckList)
            {
                savedValues = ReadPersistentStringList(spec.Param);
                hasExplicit = savedValues.Count > 0;
            }
            else if (spec.IsInteger)
            {
                hasExplicit = ReadSinglePersistentInt(spec.Param, out int curInt);
                savedValues = hasExplicit ? new[] { curInt.ToString(CultureInfo.InvariantCulture) } : Array.Empty<string>();
            }
            else
            {
                var s = ReadSinglePersistentString(spec.Param, out hasExplicit);
                savedValues = hasExplicit ? new[] { s ?? string.Empty } : Array.Empty<string>();
            }

            return RookValueListSpawner.TrySpawnValueList(
                owner,
                spec.Param,
                catalogEntries,
                spec.IsCheckList,
                spec.AllowEmptyUnsetSpawn,
                savedValues,
                hasExplicit,
                out spawnedList,
                out failureReason);
        }

        internal static string? ReadSinglePersistentString(IGH_Param param, out bool hasExplicitValue)
        {
            hasExplicitValue = false;
            if (param is not Param_String strParam || strParam.PersistentData.DataCount == 0)
                return null;

            var first = strParam.PersistentData.AllData(true).FirstOrDefault() as GH_String;
            if (first == null)
                return null;

            hasExplicitValue = true;
            return first.Value ?? string.Empty;
        }

        internal static bool ReadSinglePersistentInt(IGH_Param param, out int value)
        {
            value = 0;
            if (param is not Param_Integer intParam || intParam.PersistentData.DataCount == 0)
                return false;

            var first = intParam.PersistentData.AllData(true).FirstOrDefault() as GH_Integer;
            if (first == null)
                return false;

            value = first.Value;
            return true;
        }

        internal static IReadOnlyList<string> ReadPersistentStringList(IGH_Param param)
        {
            if (param is not Param_String strParam || strParam.PersistentData.DataCount == 0)
                return Array.Empty<string>();

            var list = new List<string>();
            foreach (var goo in strParam.PersistentData.AllData(true))
            {
                if (goo is GH_String gs && gs.Value != null)
                    list.Add(gs.Value);
            }
            return list;
        }

        private static IReadOnlyList<T> IntersectPreservingOrder<T>(IReadOnlyList<T> first, IReadOnlyList<T> second)
        {
            if (first.Count == 0 || second.Count == 0)
                return Array.Empty<T>();

            var set = typeof(T) == typeof(string)
                ? (ISet<T>)new HashSet<string>(second.Cast<string>(), StringComparer.OrdinalIgnoreCase)
                : new HashSet<T>(second);

            return first.Where(item => set.Contains(item)).ToList();
        }
    }
}
