using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    internal sealed record VideoRouteCandidate(ResolvedVideoModel Model, VideoGenerationRequest Request, FalVeoBinding? Binding, VideoCostEstimate? Estimate, GenerationError? EligibilityError);

    internal sealed class VideoSubmissionCoordinator
    {
        internal readonly IVideoProviderRegistry Registry;
        internal readonly FalVeoBindingCatalog Bindings;
        internal readonly IGenerationSecretStore Secrets;
        public VideoSubmissionCoordinator(IVideoProviderRegistry registry, FalVeoBindingCatalog catalog, IGenerationSecretStore secrets) { Registry = registry; Bindings = catalog; Secrets = secrets; }
        // Google shut down its Veo previews on 2026-10-22. Keep the old ids
        // readable for history and same-model fal routes, never silently select Omni.
        internal static bool RetiredVeo(string model, DateTimeOffset now) =>
            model.StartsWith("veo-", StringComparison.Ordinal) && now >= new DateTimeOffset(2026, 10, 22, 0, 0, 0, TimeSpan.Zero);

        internal static bool IsOmniModel(string model) => model is OmniCapabilities.ModelId or FalOmniProviderRegistration.ModelId;
        internal static string RequestedProvider(string model) =>
            model == OmniCapabilities.ModelId ? "gemini" : IsGoogleModel(model) ? "veo" : "fal";

        public static string? FalModelFor(string model) => model switch { OmniCapabilities.ModelId => FalOmniProviderRegistration.ModelId, "veo-3.1-generate-preview" => "fal-ai/veo3.1", "veo-3.1-fast-generate-preview" => "fal-ai/veo3.1/fast", "veo-3.1-lite-generate-preview" => "fal-ai/veo3.1/lite", _ => null };
        public static bool IsGoogleModel(string model) => FalModelFor(model) is not null;
        public static bool IsAffectedModel(string model) => IsGoogleModel(model) || model is FalOmniProviderRegistration.ModelId or "fal-ai/veo3.1" or "fal-ai/veo3.1/fast" or "fal-ai/veo3.1/lite";
        internal (bool Google, bool Fal, GenerationError? Error) Availability(VideoRequestIntent intent, DateTimeOffset now)
        {
            bool google = false, fal = false, googleReadFailed = false;
            try { google = (IsGoogleModel(intent.Request.Model) || IsOmniModel(intent.Request.Model)) && !RetiredVeo(intent.Request.Model, now) && !string.IsNullOrWhiteSpace(Secrets.GetSecret(GenerationSecretKeys.GeminiApiKey)); }
            catch
            {
                if (!IsOmniModel(intent.Request.Model)) return (false, false, VideoCredentialErrors.AccessFailed());
                googleReadFailed = true;
            }
            try { fal = Secrets.HasSecret(GenerationSecretKeys.FalApiKey); }
            catch { if (!google) return (false, false, VideoCredentialErrors.AccessFailed()); }
            if (googleReadFailed && !fal) return (false, false, VideoCredentialErrors.AccessFailed());
            if (IsOmniModel(intent.Request.Model))
                return (google, fal, google || fal ? null : Unavailable("Omni needs a Google AI Studio or fal key in Vision settings.", true));
            if (!fal && RetiredVeo(intent.Request.Model, now))
                return (false, false, Unavailable("Google retired this Veo endpoint. Choose Gemini Omni 1.2 Flash to start a new generation.", false));
            if (google) return (google, fal, null);
            var bindingError = Bindings.Resolve(intent.Request, now).Error;
            if (bindingError?.Field == "reference_frames") return (google, fal, bindingError);
            if (bindingError != null)
                return (google, fal, Unavailable(IsGoogleModel(intent.Request.Model)
                    ? "Video generation needs a Google API key. Fal Veo fallback is currently disabled."
                    : "Fal Veo generation is currently disabled until endpoint continuity is verified.", IsGoogleModel(intent.Request.Model)));
            if (!fal) return (google, fal, Unavailable(IsGoogleModel(intent.Request.Model)
                ? "Video generation needs a Google or fal.ai API key. Open Vision Settings."
                : "Video generation needs a fal.ai API key. Open Vision Settings.", true));
            return (google, fal, null);
        }
        internal static GenerationError Unavailable(string message, bool settings) => new(GenerationErrorCode.DependencyUnavailable,
            message, false, "model", "video_route_unavailable", settings ? new Dictionary<string, System.Text.Json.Nodes.JsonNode> { ["action"] = System.Text.Json.Nodes.JsonValue.Create("open_settings")! } : null);
        public VideoRouteCandidate SelectInitial(VideoRouteQuote quote) => quote.Candidates.First(c => c.Model.ModelId == quote.PrimaryEstimate.Model);
        internal static string? FallbackReason(GenerationError error) => error.ProviderErrorCode switch {
            "rook.veo.key_missing" or "rook.gemini.key_missing" => "gemini_key_missing",
            "rook.veo.key_rejected" or "rook.gemini.key_rejected" => "gemini_key_rejected",
            "rook.fal.key_missing" => "fal_key_missing", "rook.fal.key_rejected" => "fal_key_rejected",
            "rook.veo.not_accepted" or "rook.gemini.not_accepted" => "google_not_accepted", _ => null };
        internal VideoRouteCandidate? OmniFallback(VideoRouteQuote quote, VideoRouteCandidate failed, GenerationError error)
        {
            if (FallbackReason(error) == null || failed.Model.ModelId != quote.PrimaryEstimate.Model) return null;
            return quote.Candidates.FirstOrDefault(c => c.Model.ProviderName != failed.Model.ProviderName
                && c.EligibilityError == null && c.Estimate?.Pricing.TotalUsd != null);
        }
        public VideoRouteCandidate? SelectFallback(VideoRouteQuote quote, GenerationError error) => FallbackReason(error) != null ? quote.Candidates.FirstOrDefault(c => c.Model.ProviderName == "fal" && c.EligibilityError is null) : null;
        public Task<ProviderSubmitOutcome> SubmitAttemptAsync(VideoRouteCandidate candidate, VideoPreparedMediaSnapshot media, Action beforeDispatch, CancellationToken ct, VideoPreparationLease? phase = null) => candidate.Model.Provider is IPreparedMediaVideoProvider prepared
            ? prepared.SubmitPreparedAsync(candidate.Request, media, beforeDispatch, ct, phase)
            : Task.FromResult<ProviderSubmitOutcome>(new FailedSubmitOutcome(new GenerationError(GenerationErrorCode.DependencyUnavailable, "Video provider lacks durable prepared dispatch support.", false)));
        public IReadOnlyList<VideoRouteCandidate> ResolveCandidates(VideoRequestIntent intent, IReadOnlyDictionary<MediaRef, ResolvedMedia> media, DateTimeOffset now)
        { using var snapshot = VideoPreparedMediaSnapshot.Capture(intent.Request, media); return ResolveCandidates(intent, snapshot, now); }
        public IReadOnlyList<VideoRouteCandidate> ResolveCandidates(VideoRequestIntent intent, VideoPreparedMediaSnapshot media, DateTimeOffset now)
        {
            var list = new List<VideoRouteCandidate>();
            var estimator = new VideoCostEstimator();
            var omni = IsOmniModel(intent.Request.Model);
            var googleId = omni ? OmniCapabilities.ModelId : intent.Request.Model;
            if (IsGoogleModel(googleId) && !RetiredVeo(googleId, now) && Registry.TryResolve(googleId, out var google))
            {
                var direct = omni ? intent.Request.With(model: googleId, options: new OmniOptions()) : intent.Request;
                var estimate = estimator.Estimate(google, direct);
                var error = omni ? google.OptionsCodec.Deserialize(intent.SuppliedOptions).Error
                    ?? OmniCapabilities.ValidateMedia(direct, media) ?? estimate.Error : estimate.Error;
                list.Add(new VideoRouteCandidate(google, direct, null, estimate.Estimate, error));
            }
            var candidate = Bindings.GetCandidate(intent.Request);
            if (candidate.Binding is { } binding && Registry.TryResolve(binding.ModelId, out var fal))
            {
                var request = intent.Request.With(model: binding.ModelId, options: omni ? new OmniOptions() : new FalVeoOptions());
                var estimate = estimator.Estimate(fal, request);
                var eligibility = Bindings.Resolve(intent.Request, now).Error ?? FalVeoCompatibility.ValidateMetadata(intent, binding, media) ?? estimate.Error;
                if (estimate.Estimate?.Pricing.TotalUsd is null) eligibility ??= FalVeoBindingCatalog.Error("Binding pricing is unavailable.", "pricing");
                list.Add(new VideoRouteCandidate(fal, request, binding, estimate.Estimate, eligibility));
            }
            return list.AsReadOnly();
        }
    }
}
