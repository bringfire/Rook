using System;
using System.Linq;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Image.Gemini
{
    public sealed class GeminiImageOptionsCodec
        : IProviderOptionsCodec<ImageGenerationRequest, ImageCapability>
    {
        public ValidationResult Validate(
            ImageGenerationRequest request,
            ProviderOptions options,
            ImageCapability capability)
        {
            if (request is null)
                return ValidationResult.Fail("Request is null.", "request");
            if (capability is null)
                return ValidationResult.Fail("Capability is null.", "capability");
            if (options is not GeminiImageOptions gemini)
                return ValidationResult.Fail(
                    $"Gemini image provider requires {nameof(GeminiImageOptions)}; got " +
                    $"{options?.GetType().Name ?? "null"}.",
                    "options");
            if (request.NumberOfImages != 1)
                return ValidationResult.Fail(
                    "number_of_images must be 1 for Gemini image generation.",
                    "number_of_images");

            bool layers = capability.Id == GeminiImageCapabilities.NanoBanana3Layers;
            if (!GeminiImageCapabilities.IsNanoBanana3(capability.Id) &&
                (gemini.Background != null || gemini.ThinkingLevel != null || gemini.OutputFormat != null || gemini.NumLayers.HasValue))
                return ValidationResult.Fail("These image options require Nano Banana 3.", "options");
            if (gemini.Background is not (null or "auto" or "transparent" or "opaque") ||
                (layers && gemini.Background is not (null or "auto")))
                return ValidationResult.Fail(layers ? "Layer decomposition requires an automatic background." :
                    "background must be auto, transparent or opaque.", "options.background");
            if (gemini.ThinkingLevel is not (null or "minimal" or "medium" or "high"))
                return ValidationResult.Fail("thinking_level must be minimal, medium or high.", "options.thinking_level");
            if (gemini.OutputFormat is not (null or "png" or "jpeg") ||
                ((layers || gemini.Background == "transparent") && gemini.OutputFormat == "jpeg"))
                return ValidationResult.Fail("Use PNG or JPEG. Transparency and layers require PNG.", "options.output_format");
            if (gemini.NumLayers.HasValue && (!layers || gemini.NumLayers is < 3 or > 6))
                return ValidationResult.Fail("num_layers requires layer decomposition and must be 3 to 6.", "options.num_layers");

            var resolution = string.IsNullOrWhiteSpace(request.Resolution)
                ? "1K"
                : request.Resolution.ToUpperInvariant();
            if (!capability.Resolutions.Contains(resolution, StringComparer.Ordinal))
            {
                return ValidationResult.Fail(
                    $"resolution must be one of: {string.Join(", ", capability.Resolutions)} " +
                    $"for model '{GeminiImageCapabilities.ShortNameForMessage(capability.Id)}'.",
                    "resolution");
            }

            if (!string.IsNullOrWhiteSpace(request.AspectRatio)
                && request.AspectRatio != "auto"
                && !capability.AspectRatios.Contains(request.AspectRatio, StringComparer.Ordinal))
            {
                return ValidationResult.Fail(
                    "aspect_ratio must be one of: " +
                    string.Join(", ", capability.AspectRatios) + ".",
                    "aspect_ratio");
            }

            var refCount = request.ReferenceImages?.Count ?? 0;
            if (refCount > capability.MaxReferenceImages)
            {
                return ValidationResult.Fail(
                    $"reference_image_paths exceeds the limit of {capability.MaxReferenceImages}.",
                    "reference_image_paths");
            }

            return ValidationResult.Ok();
        }

        public JsonObject Serialize(ProviderOptions options)
        {
            if (options is not GeminiImageOptions gemini)
                throw new ArgumentException(
                    $"Expected {nameof(GeminiImageOptions)}.", nameof(options));
            var json = new JsonObject();
            if (gemini.Background != null) json["background"] = gemini.Background;
            if (gemini.OutputFormat != null) json["output_format"] = gemini.OutputFormat;
            if (gemini.ThinkingLevel != null) json["thinking_level"] = gemini.ThinkingLevel;
            if (gemini.NumLayers.HasValue) json["num_layers"] = gemini.NumLayers.Value;
            return json;
        }

        public ProviderOptionsDecodeResult Deserialize(JsonObject json)
        {
            if (json is null)
                return ProviderOptionsDecodeResult.Fail(new GenerationError(
                    Code: GenerationErrorCode.InvalidRequest,
                    Message: "Gemini image options JSON is null.",
                    Retryable: false,
                    Field: "options"));

            foreach (var field in json)
            {
                if (field.Value is JsonValue value &&
                    (field.Key == "num_layers" && value.TryGetValue<int>(out _) ||
                     field.Key is "background" or "output_format" or "thinking_level" && value.TryGetValue<string>(out _)))
                    continue;
                return ProviderOptionsDecodeResult.Fail(new GenerationError(
                    GenerationErrorCode.InvalidRequest, $"Invalid or unsupported Gemini image option '{field.Key}'.",
                    false, Field: "options." + field.Key));
            }
            return ProviderOptionsDecodeResult.Ok(new GeminiImageOptions(
                background: json["background"]?.GetValue<string>(),
                outputFormat: json["output_format"]?.GetValue<string>(),
                thinkingLevel: json["thinking_level"]?.GetValue<string>(),
                numLayers: json["num_layers"]?.GetValue<int>()));
        }
    }
}
