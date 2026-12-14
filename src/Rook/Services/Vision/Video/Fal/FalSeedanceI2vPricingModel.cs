using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Rook.Services.Vision.Generation;

namespace Rook.Services.Vision.Video.Fal
{
    public sealed class FalSeedanceI2vPricingModel
        : IPricingModel<VideoGenerationRequest, VideoCapability>
    {
        public const string Source = "fal-bytedance-seedance-2.0-i2v-output-tokens-2026-12-13";
        private const decimal UsdPerThousandTokens = 0.014m;

        public string PricingSource => Source;

        public PricingMetadataLocation MetadataLocation => PricingMetadataLocation.NotApplicable;

        public PricingResult Estimate(
            VideoGenerationRequest request,
            VideoCapability capability)
        {
            if (request is null)
                return PricingResult.Fail(new GenerationError(
                    GenerationErrorCode.InvalidRequest,
                    "Request is null.",
                    Retryable: false,
                    Field: nameof(request)));

            if (capability is null)
                return PricingResult.Fail(new GenerationError(
                    GenerationErrorCode.InvalidRequest,
                    "Capability is null.",
                    Retryable: false,
                    Field: nameof(capability)));

            decimal quantity;
            try { quantity = checked(request.DurationSeconds * request.NumberOfVideos); }
            catch (OverflowException)
            {
                return PricingResult.Fail(new GenerationError(
                    GenerationErrorCode.InvalidRequest,
                    $"Quantity overflow: duration={request.DurationSeconds} x count={request.NumberOfVideos}.",
                    Retryable: false,
                    Field: nameof(request.NumberOfVideos)));
            }

            int pixels = OutputPixels(request.Resolution, request.AspectRatio);
            if (pixels == 0)
                return PricingResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest,
                    "No Seedance estimate for this resolution and aspect ratio.", false, "resolution"));

            // fal bills output tokens. Keep the ledger rate per output second.
            // https://fal.ai/models/bytedance/seedance-2.0/image-to-video/llms.txt
            var unitPrice = pixels * 24m / 1024m * UsdPerThousandTokens / 1000m;
            var total = unitPrice * quantity;
            var pricing = new Rook.Services.Vision.Generation.JobPricing(
                Currency: "USD",
                UnitPrice: unitPrice,
                Unit: "output_second",
                Quantity: quantity,
                TotalUsd: total,
                PricingSource: Source);
            var estimate = new CostEstimate(
                Min: total,
                Max: total,
                IsExact: false,
                Provenance: Source);

            return PricingResult.Ok(pricing, estimate);
        }

        // Seedance 2.0 output sizes. Rotating a frame preserves the token count.
        // https://docs.byteplus.com/en/docs/modelark/create-video-generation-task-api
        private static int OutputPixels(string resolution, string aspect) =>
            (resolution?.ToLowerInvariant(), aspect) switch
            {
                ("480p", "16:9" or "9:16") => 864 * 496,
                ("480p", "4:3" or "3:4") => 752 * 560,
                ("480p", "1:1") => 640 * 640,
                ("480p", "21:9") => 992 * 432,
                ("720p", "16:9" or "9:16") => 1280 * 720,
                ("720p", "4:3" or "3:4") => 1112 * 834,
                ("720p", "1:1") => 960 * 960,
                ("720p", "21:9") => 1470 * 630,
                ("1080p", "16:9" or "9:16") => 1920 * 1080,
                ("1080p", "4:3" or "3:4") => 1664 * 1248,
                ("1080p", "1:1") => 1440 * 1440,
                ("1080p", "21:9") => 2206 * 946,
                _ => 0
            };

        public Rook.Services.Vision.Generation.JobPricing? ExtractActualSpend(
            IReadOnlyDictionary<string, IReadOnlyList<string>> responseHeaders,
            JsonNode? responseBody) => null;
    }
}
