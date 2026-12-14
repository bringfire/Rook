using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;
using OptionsValidation = Rook.Services.Vision.Generation.ValidationResult;

namespace Rook.Services.Vision.Video
{
    // https://aistudio.google.com/docs/omni
    public static class OmniCapabilities
    {
        public const string ModelId = "gemini-omni-1.2-flash";
        public const string ProviderName = "gemini";
        internal static readonly VideoCapability Google = Create(ModelId, 6);

        internal static VideoCapability Create(string modelId, int maxReferenceImages) => new(
            modelId, "Gemini Omni 1.2 Flash", "stable",
            new[] { "720p", "360p", "1080p", "4k" }, Enumerable.Range(3, 13).ToArray(),
            new[] { "16:9", "9:16" },
            new[] { VideoMode.T2V, VideoMode.I2V, VideoMode.Interp, VideoMode.Edit, VideoMode.Extend },
            true, maxReferenceImages, Array.Empty<string>());

        internal static GenerationError? ValidateMedia(VideoGenerationRequest request, VideoPreparedMediaSnapshot media)
        {
            if (!VideoPreparedMediaSnapshot.References(request).SequenceEqual(media.Slots.Select(s => (s.Role, s.Ref))))
                return Invalid("Prepared media does not match the requested inputs.", "media");
            foreach (var slot in media.Slots)
            {
                if (slot.Role == "source_video")
                {
                    if (slot.MimeType != "video/mp4" || slot.Buffer.Read(Mp4VideoValidation.SourceDurationSeconds) is not double seconds)
                        return Invalid("Choose a valid MP4 video with a known duration.", slot.Role);
                    if (request.Mode == VideoMode.Edit && seconds > 15 && slot.EditPatch(request.Mode) == null)
                        return Invalid("Editing requires a source clip of 15 seconds or less.", slot.Role);
                    if (request.Model == ModelId && request.Mode == VideoMode.Extend && seconds + request.DurationSeconds > 30)
                        return Invalid("The source clip plus the requested extension must fit within 30 seconds.", slot.Role);
                }
                else if (slot.ByteLength == 0 || slot.MimeType is not ("image/jpeg" or "image/png" or "image/webp"))
                    return Invalid("Choose a JPEG, PNG or WebP image for Gemini Omni.", slot.Role);
            }
            return null;

            static GenerationError Invalid(string message, string field) =>
                new(GenerationErrorCode.UnsupportedMedia, message, false, field);
        }
    }

    public sealed class OmniOptions : ProviderOptions { }

    public sealed class OmniOptionsCodec : IProviderOptionsCodec<VideoGenerationRequest, VideoCapability>
    {
        public OptionsValidation Validate(VideoGenerationRequest request, ProviderOptions options, VideoCapability cap)
        {
            if (options is not OmniOptions)
                return OptionsValidation.Fail("Gemini Omni requires empty provider options.", "options");
            if (string.IsNullOrWhiteSpace(request.Prompt))
                return OptionsValidation.Fail("Describe the requested video or change.", nameof(request.Prompt));
            if (request.Seed != null)
                return OptionsValidation.Fail("Gemini Omni does not accept a seed.", nameof(request.Seed));
            if (request.SourceFraming != null)
                return OptionsValidation.Fail("Gemini Omni does not support source framing.", "source_framing");
            if (request.Mode is VideoMode.Interp or VideoMode.Extend && request.DurationSeconds > 10)
                return OptionsValidation.Fail("Interpolation and extension support 3 to 10 seconds.", nameof(request.DurationSeconds));
            if (request.Mode != VideoMode.T2V && request.ReferenceFrames is { Count: > 0 })
                return OptionsValidation.Fail("Use text-to-video for reference images.", nameof(request.ReferenceFrames));
            if (request.Mode == VideoMode.T2V && request.StartFrame != null)
                return OptionsValidation.Fail("Use image-to-video with a starting image.", nameof(request.StartFrame));
            if (request.Mode != VideoMode.Interp && request.EndFrame != null)
                return OptionsValidation.Fail("Only interpolation uses an end frame.", nameof(request.EndFrame));
            if (request.Mode is VideoMode.Edit or VideoMode.Extend)
            {
                if (request.StartFrame?.Role != VideoMediaRoles.Video)
                    return OptionsValidation.Fail("Choose an MP4 video artifact to edit or extend.", "source_video");
                // These modes inherit aspect from the clip. Edit duration is the
                // upper bound used to quote the job, never a requested length.
                if (request.AspectRatio != "16:9")
                    return OptionsValidation.Fail("Edited and extended videos inherit the source aspect ratio.", nameof(request.AspectRatio));
                if (request.Mode == VideoMode.Edit && request.DurationSeconds != 15)
                    return OptionsValidation.Fail("Edits inherit the source duration. Estimate for up to 15 seconds.", nameof(request.DurationSeconds));
            }
            return OptionsValidation.Ok();
        }

        public JsonObject Serialize(ProviderOptions options) => options is OmniOptions
            ? new JsonObject() : throw new InvalidOperationException("Expected Gemini Omni options.");

        public ProviderOptionsDecodeResult Deserialize(JsonObject json) => json is { Count: 0 }
            ? ProviderOptionsDecodeResult.Ok(new OmniOptions())
            : ProviderOptionsDecodeResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest,
                "Gemini Omni does not accept additional provider options.", false, "options"));
    }

    internal sealed class OmniProviderRegistration : IVideoProviderRegistration
    {
        public OmniProviderRegistration(IVideoProvider provider) => Provider = provider;
        public string ProviderName => OmniCapabilities.ProviderName;
        public IVideoProvider Provider { get; }
        public IProviderOptionsCodec<VideoGenerationRequest, VideoCapability> OptionsCodec { get; } = new OmniOptionsCodec();
        public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; } = Array.AsReadOnly(new[]
        {
            new ProviderSecretRequirement(GenerationSecretKeys.GeminiApiKey, "Gemini API key", true),
        });
        public IReadOnlyDictionary<string, (VideoCapability Capability, IPricingModel<VideoGenerationRequest, VideoCapability> PricingModel)> Models { get; }
            = new Dictionary<string, (VideoCapability, IPricingModel<VideoGenerationRequest, VideoCapability>)>
            {
                // https://aistudio.google.com/docs/pricing#gemini-omni-1.2-flash
                // Video output tokens per second at USD 12 per million. Input and text usage varies.
                [OmniCapabilities.ModelId] = (OmniCapabilities.Google,
                    new PerSecondVideoPricingModel(new Dictionary<string, decimal>
                    {
                        ["360p"] = 1931 * .000012m, ["720p"] = 5792 * .000012m,
                        ["1080p"] = 8688 * .000012m, ["4k"] = 17376 * .000012m,
                    }, "gemini-omni-1.2-output-seconds-only-2026-12-12")),
            };
    }
}
