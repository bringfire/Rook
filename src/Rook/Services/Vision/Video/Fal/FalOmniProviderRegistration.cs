using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video.Fal
{
    internal sealed class FalOmniProviderRegistration : IVideoProviderRegistration
    {
        // fal queue URLs use owner/application only, even for versioned endpoints.
        internal const string LifecycleRoot = "google/gemini-omni-flash";
        internal const string ModelId = LifecycleRoot + "/v1.2";
        private const string Revision = "2026-12-12";
        private const string PricingSource = "fal-omni-1.2-output-seconds-only-" + Revision;
        private static readonly VideoCapability Capability = OmniCapabilities.Create(ModelId, 10);
        private static readonly IReadOnlyDictionary<string, decimal> Rates =
            new ReadOnlyDictionary<string, decimal>(new Dictionary<string, decimal>
            {
                ["360p"] = .0273m, ["720p"] = .0819m, ["1080p"] = .1229m, ["4k"] = .2457m,
            });

        public FalOmniProviderRegistration(FalVideoProvider provider) => Provider = provider;
        public string ProviderName => "fal";
        public IVideoProvider Provider { get; }
        public IProviderOptionsCodec<VideoGenerationRequest, VideoCapability> OptionsCodec { get; } = new OmniOptionsCodec();
        public IReadOnlyDictionary<string, (VideoCapability Capability, IPricingModel<VideoGenerationRequest, VideoCapability> PricingModel)> Models { get; }
            = new Dictionary<string, (VideoCapability, IPricingModel<VideoGenerationRequest, VideoCapability>)>
            {
                [ModelId] = (Capability, new PerSecondVideoPricingModel(Rates, PricingSource)),
            };
        public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; } = Array.AsReadOnly(new[]
        {
            new ProviderSecretRequirement(GenerationSecretKeys.FalApiKey, "fal.ai API key", true),
        });

        internal static (FalVeoBinding? Binding, GenerationError? Error) Resolve(VideoGenerationRequest request)
        {
            var operation = request.Mode switch
            {
                VideoMode.T2V when request.ReferenceFrames is { Count: > 0 } => "reference-to-video",
                VideoMode.T2V => "text-to-video",
                VideoMode.I2V or VideoMode.Interp => "image-to-video",
                VideoMode.Edit => "edit",
                VideoMode.Extend => "extend",
                _ => null,
            };
            if (operation == null) return (null, FalVeoBindingCatalog.Error("Unsupported Gemini Omni mode.", "mode"));
            var endpoint = ModelId + "/" + operation;
            return (new FalVeoBinding(ModelId, endpoint, LifecycleRoot, Capability,
                "fal-omni-1.2", "omni-source-v1", PricingSource, Revision, Rates,
                new Uri("https://fal.ai/models/" + endpoint + "/api"), new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero),
                SubmissionVerified: true, NewSubmissionCutoffUtc: null, SupportsSeed: false, ReferenceFramingVerified: true), null);
        }

        internal static GenerationError? Validate(VideoRequestIntent intent, VideoPreparedMediaSnapshot media)
        {
            var request = intent.Request.With(model: ModelId);
            var shape = CapabilityValidator.Validate(Capability, request);
            if (!shape.Success) return FalVeoBindingCatalog.Error(shape.Message!, shape.Field ?? "request");
            var codec = new OmniOptionsCodec();
            if (codec.Deserialize(intent.SuppliedOptions).Error is { } error) return error;
            var options = codec.Validate(request, request.Options, Capability);
            if (!options.Success) return FalVeoBindingCatalog.Error(options.Message!, options.Field ?? "options");
            if (OmniCapabilities.ValidateMedia(request, media) is { } mediaError) return mediaError;
            foreach (var slot in media.Slots)
            {
                if (slot.Role == "source_video") continue;
                // Omni uploads the original via CDN. The snapshot already enforces
                // the original image and bundle limits. Veo's framing budget does not apply.
                var image = VideoStillImageInspector.Inspect(slot.Buffer, slot.Role);
                if (image.Error != null) return image.Error;
                if (image.Info?.MimeType != slot.MimeType)
                    return FalVeoBindingCatalog.Error("The image format does not match its content.", slot.Role);
                if (image.Info.ExceedsRasterLimits)
                    return FalVeoBindingCatalog.Error("Choose a frame with at most 32 million pixels and no side above 16,384 pixels.", slot.Role);
            }
            return null;
        }

        internal static JsonObject Payload(VideoGenerationRequest request, FalVeoSourceUrls urls)
        {
            var body = new JsonObject { ["prompt"] = request.Prompt, ["resolution"] = request.Resolution };
            if (request.Mode != VideoMode.Edit) body["duration"] = request.DurationSeconds;
            if (request.Mode is VideoMode.Edit or VideoMode.Extend)
            {
                body["video_url"] = urls.Start;
                return body;
            }
            body["aspect_ratio"] = request.AspectRatio;
            if (request.Mode is VideoMode.I2V or VideoMode.Interp) body["image_url"] = urls.Start;
            if (request.Mode == VideoMode.Interp) body["end_image_url"] = urls.End;
            if (urls.References.Count > 0)
                body["image_urls"] = new JsonArray(urls.References.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            return body;
        }
    }
}
