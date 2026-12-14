using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video.Framing;

namespace Rook.Services.Vision.Video
{
    internal static class VideoProviderOutcomeAdapters
    {
        public static GenerationError ToGenerationError(VideoJobError error)
        {
            if (error is null) throw new ArgumentNullException(nameof(error));

            var providerDetail = string.IsNullOrEmpty(error.ProviderMessage)
                ? null
                : new Dictionary<string, JsonNode>
                {
                    [VideoErrorDetailKeys.ProviderMessage] =
                        JsonValue.Create(error.ProviderMessage)!,
                };
            if (error.PreparationFailure != null)
            { providerDetail ??= new Dictionary<string, JsonNode>(); foreach (var kv in error.PreparationFailure.Details()) providerDetail[kv.Key] = kv.Value; }

            return new GenerationError(
                ToGenerationErrorCode(error.Code),
                error.Message,
                error.Retryable,
                error.Field,
                ProviderErrorCode: error.DetailCode ?? (error.SubmissionOutcomeUnknown ? "vertex_submission_unknown" : null),
                ProviderDetail: providerDetail);
        }

        public static VideoJobError ToVideoJobError(GenerationError error)
        {
            if (error is null) throw new ArgumentNullException(nameof(error));

            var providerMessage = TryGetProviderMessage(error.ProviderDetail);
            return new VideoJobError(
                Code: ToVideoErrorCode(error.Code),
                Message: error.Message,
                Retryable: error.Retryable,
                ProviderMessage: providerMessage,
                Field: error.Field) { SubmissionOutcomeUnknown = error.ProviderErrorCode is "vertex_submission_unknown" or "fal_submission_unknown", DetailCode = IsSafeCode(error.ProviderErrorCode) ? error.ProviderErrorCode : null, PreparationFailure = VideoSourcePreparationErrors.Extract(error) };
        }

        private static bool IsSafeCode(string? code) => VideoSourcePreparationErrors.IsLocalCode(code) || code is "rook.veo.key_missing" or "rook.veo.key_rejected" or "rook.gemini.key_missing" or "rook.gemini.key_rejected" or "rook.fal.key_missing" or "rook.fal.key_rejected" or "secret_access_failed" or "submission_unknown" or "fal_submission_unknown" or "estimate_stale" or "cost_cap_exceeded" or "persistence_failed" or "provider_timeout"
            or "quote_confirmation_required" or "quote_confirmation_invalid" or "quote_stale" or "pricing_unavailable";

        private static GenerationErrorCode ToGenerationErrorCode(VideoErrorCode code) =>
            code switch
            {
                VideoErrorCode.InvalidRequest => GenerationErrorCode.InvalidRequest,
                VideoErrorCode.UnsupportedMedia => GenerationErrorCode.UnsupportedMedia,
                VideoErrorCode.DependencyUnavailable => GenerationErrorCode.DependencyUnavailable,
                VideoErrorCode.ExecutionFailed => GenerationErrorCode.ExecutionFailed,
                VideoErrorCode.Cancelled => GenerationErrorCode.Cancelled,
                VideoErrorCode.Interrupted => GenerationErrorCode.Interrupted,
                _ => GenerationErrorCode.ExecutionFailed,
            };

        private static VideoErrorCode ToVideoErrorCode(GenerationErrorCode code) =>
            code switch
            {
                GenerationErrorCode.InvalidRequest => VideoErrorCode.InvalidRequest,
                GenerationErrorCode.UnsupportedMedia => VideoErrorCode.UnsupportedMedia,
                GenerationErrorCode.DependencyUnavailable => VideoErrorCode.DependencyUnavailable,
                GenerationErrorCode.ExecutionFailed => VideoErrorCode.ExecutionFailed,
                GenerationErrorCode.Cancelled => VideoErrorCode.Cancelled,
                GenerationErrorCode.Interrupted => VideoErrorCode.Interrupted,
                GenerationErrorCode.QuotaExceeded => VideoErrorCode.DependencyUnavailable,
                GenerationErrorCode.ContentPolicy => VideoErrorCode.ExecutionFailed,
                _ => VideoErrorCode.ExecutionFailed,
            };

        private static string? TryGetProviderMessage(
            IReadOnlyDictionary<string, JsonNode>? detail)
        {
            if (detail is null) return null;
            return detail.TryGetValue(VideoErrorDetailKeys.ProviderMessage, out var node)
                ? node?.GetValue<string>()
                : null;
        }
    }

}
