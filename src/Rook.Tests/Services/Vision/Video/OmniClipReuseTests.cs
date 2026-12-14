using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Framing;
using Xunit;
using Http = Rook.Tests.Services.Vision.Video.Fal.FalVeoQueueAdapterTests.Http;

namespace Rook.Tests.Services.Vision.Video
{
    public class OmniClipReuseTests
    {
        // Only the container layout is relevant. No project media or codec dependency.
        private static byte[] Clip(int videoMs = 15000, int audioMs = 15040)
        {
            byte[] Number(int value) => BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(value));
            byte[] Text(string s) => Encoding.ASCII.GetBytes(s);
            byte[] Box(string type, params byte[][] parts) => Number(8 + parts.Sum(p => p.Length))
                .Concat(Text(type)).Concat(parts.SelectMany(p => p)).ToArray();
            byte[] Track(string type, int duration) => Box("trak",
                Box("tkhd", new byte[20], Number(duration)),
                Box("mdia", Box("hdlr", new byte[8], Text(type)),
                    Box("minf", Box("stbl", Box("stsd", Number(0), Number(1), Box("avc1", new byte[78]))))));
            return Box("ftyp", Text("isom0000")).Concat(Box("moov",
                Box("mvhd", new byte[12], Number(1000), Number(audioMs)),
                Track("vide", videoMs), Track("soun", audioMs)))
                .Concat(Box("free", new byte[64])).Concat(Box("mdat", new byte[10])).ToArray();
        }

        [Fact]
        public void Rejects_excess_video_or_long_audio_and_preserves_still_budgets()
        {
            Assert.Null(Mp4VideoValidation.EditAudioTail(Clip(15040)));
            Assert.Null(Mp4VideoValidation.EditAudioTail(Clip(audioMs: 15101)));
            Assert.False(VideoPreparationLimits.Fits(90_572_594, 0, "start_frame"));
            Assert.True(VideoPreparationLimits.Fits(90_572_594, 0, "source_video"));
            Assert.False(VideoPreparationLimits.Fits(VideoPreparationLimits.ClipBytes + 1, 0, "source_video"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Failed_file_preparation_stops_before_interaction(bool failedProcessing)
        {
            var input = MediaRef.ForArtifact(Guid.NewGuid(), "video");
            var request = TestVideoFixtures.DefaultT2vRequest(OmniCapabilities.ModelId, VideoMode.Edit,
                15, startFrame: input).With(options: new OmniOptions());
            var media = new Dictionary<MediaRef, ResolvedMedia> { [input] = new(Clip(), "video/mp4") };
            int sends = 0;
            var http = new Http { Send = m =>
            {
                sends++;
                Assert.Equal("generativelanguage.googleapis.com", m.RequestUri!.Host);
                Assert.Equal("/upload/v1beta/files", m.RequestUri.AbsolutePath);
                var response = Http.Json(200, "{\"file\":{\"name\":\"files/abcd\",\"state\":\"FAILED\"}}");
                response.Headers.Add("X-Goog-Upload-URL", failedProcessing
                    ? m.RequestUri + "?upload_id=opaque" : "https://other.example/upload/v1beta/files?upload_id=opaque");
                return Task.FromResult(response);
            }};
            using var client = new HttpClient(http);
            using var snapshot = VideoPreparedMediaSnapshot.Capture(request, media);
            var outcome = await new OmniProvider(() => "test", client)
                .SubmitPreparedAsync(request, snapshot, () => throw new Exception("Unexpected generation"), default);
            var error = Assert.IsType<FailedSubmitOutcome>(outcome).Error;
            Assert.Contains("No generation", error.Message);
            Assert.Null(VideoSubmissionCoordinator.FallbackReason(error));
            Assert.Equal(failedProcessing ? 2 : 1, sends);
        }

        [Theory]
        [InlineData(true, VideoMode.Edit)]
        [InlineData(false, VideoMode.Edit)]
        [InlineData(true, VideoMode.Extend)]
        [InlineData(false, VideoMode.Extend)]
        public async Task Quote_revalidate_and_stream_on_the_selected_account(bool google, VideoMode mode)
        {
            var bytes = Clip();
            // The last box extends to EOF. Exercise the large-file path for extension.
            if (mode == VideoMode.Extend)
            {
                Array.Clear(bytes, bytes.Length - 18, 4);
                Array.Resize(ref bytes, (int)VideoPreparationLimits.OriginalBytes + 1);
            }
            var input = MediaRef.ForArtifact(Guid.NewGuid(), "video");
            var request = TestVideoFixtures.DefaultT2vRequest(google ? OmniCapabilities.ModelId : FalOmniProviderRegistration.ModelId,
                mode, mode == VideoMode.Edit ? 15 : 8, startFrame: input).With(options: new OmniOptions());
            var intent = VideoRequestIntent.Normalize(request, new JsonObject());
            var media = new VideoRouteQuoteTests.Media();
            media.Values[input] = new ResolvedMedia(bytes, "video/mp4");
            bool uploaded = false, started = false;
            const string file = "https://generativelanguage.googleapis.com/v1beta/files/abcd";
            var http = new Http { Send = async m =>
            {
                var uri = m.RequestUri!;
                if (uri.Host == "rest.fal.ai")
                    return Http.Json(200, "{\"upload_url\":\"https://v3.fal.media/upload/clip\",\"file_url\":\"https://v3.fal.media/files/clip.mp4\"}");
                if (uri.AbsolutePath == "/upload/v1beta/files" && uri.Query == "")
                {
                    Assert.Equal("test", m.Headers.GetValues("x-goog-api-key").Single());
                    var response = Http.Json(200, "{}");
                    response.Headers.Add("X-Goog-Upload-URL", uri + "?upload_id=opaque");
                    return response;
                }
                if (uri.AbsoluteUri == file) return Http.Json(200, "{\"name\":\"files/abcd\",\"state\":\"ACTIVE\"}");
                if (m.Method == HttpMethod.Put || uri.Query != "")
                {
                    Assert.False(started);
                    Assert.False(m.Headers.Contains("x-goog-api-key"));
                    Assert.Equal((long)bytes.Length, m.Content!.Headers.ContentLength);
                    var sent = await m.Content.ReadAsByteArrayAsync();
                    Assert.Equal(mode == VideoMode.Edit ? 15d : 15.04d, Mp4VideoValidation.SourceDurationSeconds(sent));
                    Assert.Equal(mode == VideoMode.Extend, bytes.SequenceEqual(sent));
                    uploaded = true;
                    return Http.Json(200, google ? "{\"file\":{\"name\":\"files/abcd\",\"state\":\"PROCESSING\"}}" : "{}");
                }
                Assert.True(started);
                var body = JsonNode.Parse(await m.Content!.ReadAsStringAsync())!;
                if (google)
                {
                    Assert.Equal(file, body["input"]![0]!["uri"]!.GetValue<string>());
                    Assert.Null(body["input"]![0]!["data"]);
                }
                else Assert.Equal("https://v3.fal.media/files/clip.mp4", body["video_url"]!.GetValue<string>());
                return Http.Json(200, google ? "{\"id\":\"job\"}" : "{\"request_id\":\"job\"}");
            }};
            using var client = new HttpClient(http);
            var registry = new DefaultVideoProviderRegistry(new IVideoProviderRegistration[] {
                new OmniProviderRegistration(new OmniProvider(() => "test", client)),
                new FalOmniProviderRegistration(new FalVideoProvider(() => "test", new FalApiClient(client))) });
            var coordinator = new VideoSubmissionCoordinator(registry, new FalVeoBindingCatalog(),
                new VideoRouteQuoteTests.Secrets { Google = google ? "test" : null, Fal = google ? null : "test" });
            using var cache = new VideoFramingCache();
            var service = new VideoRouteQuoteService(coordinator, media, new FakeVideoJobClock(), new VideoFramingPreparationService(media, cache));
            var result = await service.PrepareSubmissionAsync(intent, default);
            using var held = result.Bundle;
            Assert.Null(result.Error);
            var quote = result.Quote!;
            Assert.Equal(mode == VideoMode.Edit, quote.ClipUploadNote?.Contains("40 ms") == true);
            var selected = coordinator.SelectInitial(quote);
            bool needsNotice = google || mode == VideoMode.Edit;
            Assert.Equal(needsNotice, quote.ClipUploadNote != null);
            foreach (decimal? cap in new decimal?[] { null, quote.MaximumEstimatedCostUsd })
            {
                var error = service.ValidateConfirmation(quote, new(null, cap), selected);
                if (needsNotice) Assert.Contains(quote.ClipUploadNote!, error?.Message);
                else Assert.Null(error);
            }
            Assert.NotNull(service.ValidateConfirmation(quote, new(quote.EstimateFingerprint, null), selected));
            Assert.Equal(request.Model, selected.Model.ModelId);
            using var phase = await new VideoPreparationResources().AcquireAsync(default);
            var current = await service.RevalidateForDispatchAsync(intent, held!, quote,
                new(quote.EstimateFingerprint, quote.MaximumEstimatedCostUsd), selected, phase, default);
            Assert.Null(current.Error);
            Assert.False(uploaded);
            var provider = (IPreparedMediaVideoProvider)selected.Model.Provider;
            var outcome = await provider.SubmitPreparedAsync(request, held!.Prepared, () => { Assert.True(uploaded); started = true; }, default, phase);
            Assert.IsType<QueuedSubmitOutcome>(outcome);
            Assert.Equal(15.04d, held.Originals.Slots.Single().Buffer.Read(Mp4VideoValidation.SourceDurationSeconds));
        }
    }
}
