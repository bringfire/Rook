using System.Collections.Generic;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image.Gemini
{
    public static class GeminiImageCapabilities
    {
        public const string ProviderName = "gemini";
        public const string NanoBanana2 = "gemini-3.1-flash-image";
        public const string NanoBananaPro = "gemini-3-pro-image";
        public const string NanoBanana3 = "gemini-nano-banana-3";
        public const string NanoBanana3Layers = NanoBanana3 + "/layer-decomposition";
        public const string DefaultModel = NanoBanana2;
        public const string DefaultShortName = "nano-banana-2";

        public static readonly IReadOnlyDictionary<string, string> ShortNameToId =
            new Dictionary<string, string>(System.StringComparer.Ordinal)
            {
                ["nano-banana-2"] = NanoBanana2,
                ["nano-banana-pro"] = NanoBananaPro,
                ["nano-banana-3"] = NanoBanana3,
                ["nano-banana-3-layer-decomposition"] = NanoBanana3Layers,
            };

        private static readonly string[] CommonAspectRatios =
        {
            "1:1", "1:4", "4:1", "1:8", "8:1",
            "2:3", "3:2", "3:4", "4:3", "4:5", "5:4",
            "9:16", "16:9", "21:9",
        };

        public static readonly IReadOnlyDictionary<string, ImageCapability> Models =
            new Dictionary<string, ImageCapability>(System.StringComparer.Ordinal)
            {
                [NanoBanana2] = new ImageCapability(
                    Id: NanoBanana2,
                    Name: "Nano Banana 2",
                    Status: "stable",
                    Resolutions: new[] { "512", "1K", "2K", "4K" },
                    AspectRatios: CommonAspectRatios,
                    MaxReferenceImages: 8,
                    SupportsImageToImage: true,
                    SupportsTextToImage: true),
                [NanoBananaPro] = new ImageCapability(
                    Id: NanoBananaPro,
                    Name: "Nano Banana Pro",
                    Status: "stable",
                    Resolutions: new[] { "1K", "2K", "4K" },
                    AspectRatios: CommonAspectRatios,
                    MaxReferenceImages: 8,
                    SupportsImageToImage: true,
                    SupportsTextToImage: true),
                [NanoBanana3] = new ImageCapability(
                    NanoBanana3, "Nano Banana 3", "stable",
                    new[] { "1K", "2K", "4K", "8K" }, CommonAspectRatios,
                    MaxReferenceImages: 8, SupportsImageToImage: true, SupportsTextToImage: true),
                [NanoBanana3Layers] = new ImageCapability(
                    NanoBanana3Layers, "Nano Banana 3 Layer Decomposition", "stable",
                    new[] { "1K", "2K", "4K" }, CommonAspectRatios,
                    MaxReferenceImages: 0, SupportsImageToImage: true, SupportsTextToImage: false),
            };

        public static readonly IReadOnlyList<IReadOnlyDictionary<string, object?>> AvailableModels =
            new List<IReadOnlyDictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["short_name"] = "nano-banana-2",
                    ["label"] = "Nano Banana 2",
                    ["description"] = "Fast, high quality",
                    ["supported_resolutions"] = new[] { "512", "1K", "2K", "4K" },
                },
                new Dictionary<string, object?>
                {
                    ["short_name"] = "nano-banana-pro",
                    ["label"] = "Nano Banana Pro",
                    ["description"] = "Highest quality",
                    ["supported_resolutions"] = new[] { "1K", "2K", "4K" },
                },
                new Dictionary<string, object?>
                {
                    ["short_name"] = "nano-banana-3",
                    ["label"] = Models[NanoBanana3].Name,
                    ["description"] = "Generate and edit images with optional transparency",
                    ["supported_resolutions"] = Models[NanoBanana3].Resolutions,
                },
                new Dictionary<string, object?>
                {
                    ["short_name"] = "nano-banana-3-layer-decomposition",
                    ["label"] = Models[NanoBanana3Layers].Name,
                    ["description"] = "Separate an image into 3 to 6 PNG layers",
                    ["supported_resolutions"] = Models[NanoBanana3Layers].Resolutions,
                },
            };

        public static bool IsNanoBanana3(string id) => id is NanoBanana3 or NanoBanana3Layers;

        public static string ResolveRetiredId(string modelId) => modelId switch
        {
            "gemini-3.1-flash-image-preview" => NanoBanana2,
            "gemini-3-pro-image-preview" => NanoBananaPro,
            _ => modelId
        };

        public static string ResolveShortName(string? nameOrId)
        {
            if (string.IsNullOrEmpty(nameOrId)) return DefaultModel;
            return ShortNameToId.TryGetValue(nameOrId!, out var fullId)
                ? fullId
                : ResolveRetiredId(nameOrId!);
        }

        public static string ShortNameForMessage(string model)
        {
            model = ResolveRetiredId(model);
            foreach (var pair in ShortNameToId)
                if (pair.Value == model) return pair.Key;
            return model;
        }

    }
}
