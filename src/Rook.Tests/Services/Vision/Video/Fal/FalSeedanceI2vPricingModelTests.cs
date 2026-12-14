using System;
using System.Collections.Generic;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Fal;
using Xunit;

namespace Rook.Tests.Services.Vision.Video.Fal
{
    public class FalSeedanceI2vPricingModelTests
    {
        [Fact]
        public void Estimate_prices_i2v_720p_request_per_output_second()
        {
            var model = new FalSeedanceI2vPricingModel();
            var request = new VideoGenerationRequest(
                Model: FalVideoCapabilities.SeedanceI2v,
                Mode: VideoMode.I2V,
                DurationSeconds: 6,
                Resolution: "720p",
                AspectRatio: "16:9",
                Prompt: "clip",
                StartFrame: MediaRef.ForArtifact(
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    "image"),
                EndFrame: null,
                ReferenceFrames: null,
                Seed: null,
                Options: new FalVideoOptions(),
                NumberOfVideos: 1);

            var result = model.Estimate(
                request,
                FalVideoCapabilities.Models[FalVideoCapabilities.SeedanceI2v].Capability);

            Assert.True(result.Success);
            Assert.Equal("USD", result.Pricing!.Currency);
            Assert.Equal("output_second", result.Pricing.Unit);
            Assert.Equal(6m, result.Pricing.Quantity);
            Assert.Equal(0.3024m, result.Pricing.UnitPrice);
            Assert.Equal(1.8144m, result.Pricing.TotalUsd);
            Assert.Equal(FalSeedanceI2vPricingModel.Source, result.Pricing.PricingSource);
            Assert.False(result.Estimate!.IsExact);
            Assert.Equal(FalSeedanceI2vPricingModel.Source, result.Estimate.Provenance);
        }

        [Fact]
        public void Estimate_prices_i2v_1080p_request_with_token_derived_rate()
        {
            var model = new FalSeedanceI2vPricingModel();
            var request = new VideoGenerationRequest(
                Model: FalVideoCapabilities.SeedanceI2v,
                Mode: VideoMode.I2V,
                DurationSeconds: 6,
                Resolution: "1080p",
                AspectRatio: "16:9",
                Prompt: "clip",
                StartFrame: MediaRef.ForArtifact(
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    "image"),
                EndFrame: null,
                ReferenceFrames: null,
                Seed: null,
                Options: new FalVideoOptions(),
                NumberOfVideos: 1);

            var result = model.Estimate(
                request,
                FalVideoCapabilities.Models[FalVideoCapabilities.SeedanceI2v].Capability);

            Assert.True(result.Success);
            Assert.Equal("output_second", result.Pricing!.Unit);
            Assert.Equal(6m, result.Pricing.Quantity);
            Assert.Equal(0.6804m, result.Pricing.UnitPrice);
            Assert.Equal(4.0824m, result.Pricing.TotalUsd);
            Assert.Equal(FalSeedanceI2vPricingModel.Source, result.Pricing.PricingSource);
        }

        [Theory]
        [InlineData("480p", "16:9", "1.124928")]
        [InlineData("480p", "9:16", "1.124928")]
        [InlineData("480p", "1:1", "1.0752")]
        [InlineData("720p", "16:9", "2.4192")]
        [InlineData("720p", "4:3", "2.434446")]
        [InlineData("1080p", "16:9", "5.4432")]
        [InlineData("1080p", "21:9", "5.4780495")]
        public void Eight_second_estimate_reflects_output_pixels(string resolution, string aspect, string expected)
        {
            var source = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            var request = new VideoGenerationRequest(FalVideoCapabilities.SeedanceI2v, VideoMode.Interp, 8,
                resolution, aspect, "clip", source, source, null, null, new FalVideoOptions(), 1);
            var model = FalVideoCapabilities.Models[request.Model];
            var result = model.PricingModel.Estimate(request, model.Capability);
            Assert.True(result.Success);
            Assert.False(result.Estimate!.IsExact);
            Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), result.Pricing!.TotalUsd);
            Assert.Equal(result.Pricing.TotalUsd, result.Pricing.Quantity * result.Pricing.UnitPrice);
        }

        [Fact]
        public void ExtractActualSpend_returns_null()
        {
            var model = new FalSeedanceI2vPricingModel();

            Assert.Null(model.ExtractActualSpend(
                new Dictionary<string, IReadOnlyList<string>>(),
                responseBody: null));
        }
    }
}
