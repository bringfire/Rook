using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Framing;
using Xunit;
using Http = Rook.Tests.Services.Vision.Video.Fal.FalVeoQueueAdapterTests.Http;

namespace Rook.Tests.Services.Vision.Video.Fal
{
    public class FalOmniProviderTests
    {
        private const string Model = "google/gemini-omni-flash/v1.2";
        private const string Queue = "https://queue.fal.run/";
        private const string Job = Queue + "google/gemini-omni-flash/requests/job1";

        private static VideoGenerationRequest Request(VideoMode mode = VideoMode.T2V, MediaRef? start = null, MediaRef? end = null) =>
            TestVideoFixtures.DefaultT2vRequest(Model, mode, mode == VideoMode.Edit ? 15 : 8,
                startFrame: start, endFrame: end).With(options: new OmniOptions());

        [Fact]
        public async Task RecoversQueueUrlsFromRequestIdWithoutResubmission()
        {
            var sends = new List<string>();
            var http = new Http { Send = async m =>
            {
                sends.Add(m.Method + " " + m.RequestUri!.AbsoluteUri);
                if (m.Method == HttpMethod.Post)
                {
                    Assert.Equal("1", m.Headers.GetValues("X-Fal-No-Retry").Single());
                    var payload = JsonNode.Parse(await m.Content!.ReadAsStringAsync());
                    Assert.True(JsonNode.DeepEquals(payload, new JsonObject
                    {
                        ["duration"] = 8, ["prompt"] = "a clip", ["resolution"] = "720p", ["aspect_ratio"] = "16:9",
                    }));
                    return Http.Json(200, "{\"request_id\":\"job1\"}");
                }
                return m.RequestUri.AbsoluteUri.EndsWith("/status")
                    ? Http.Json(200, "{\"status\":\"COMPLETED\"}")
                    : Http.Json(200, "{\"video\":{\"url\":\"https://v3b.fal.media/clip.mp4\",\"content_type\":\"video/mp4\"}}");
            } };
            var provider = new FalVideoProvider(() => "test", new FalApiClient(new HttpClient(http)));
            var registry = new DefaultVideoProviderRegistry(new[] { new FalOmniProviderRegistration(provider) });
            Assert.True(registry.TryResolve(Model, out var model));
            Assert.Equal(.6552m, new VideoCostEstimator().Estimate(model, Request()).Estimate!.DollarsUsd);
            var accepted = Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(Request(), new Dictionary<MediaRef, ResolvedMedia>(), default));
            Assert.IsType<ProviderCompleteStatusOutcome>(await provider.GetStatusAsync(Model, accepted.Handle, default));
            Assert.IsType<SuccessResultOutcome>(await provider.FetchResultAsync(Model, accepted.Handle, default));
            Assert.Equal(new[] { "POST " + Queue + Model + "/text-to-video", "GET " + Job + "/status", "GET " + Job }, sends);
        }

        private static byte[] LargeFrame()
        {
            // A high-detail, incompressible PNG exercises the actual decoder without a large fixture.
            using var bitmap = new Bitmap(2304, 1296, PixelFormat.Format24bppRgb);
            var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                var pixels = new byte[data.Stride * bitmap.Height];
                new Random(42).NextBytes(pixels);
                System.Runtime.InteropServices.Marshal.Copy(pixels, 0, data.Scan0, pixels.Length);
            }
            finally { bitmap.UnlockBits(data); }
            using var stream = new MemoryStream();
            bitmap.Save(stream, ImageFormat.Png);
            return stream.ToArray();
        }

        [Theory]
        [InlineData(16385, 512)]
        [InlineData(8000, 4001)]
        public void OmniRejectsOversizedRasterBeforeUpload(int width, int height)
        {
            var input = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            var request = Request(VideoMode.I2V, input);
            var png = Rook.Tests.Services.Vision.Fal.NanoBanana3SupportTests.MakePngWithHeaderDimensions(width, height);
            using var media = VideoPreparedMediaSnapshot.Capture(request, new Dictionary<MediaRef, ResolvedMedia>
                { [input] = new(png, "image/png") });
            var error = FalOmniProviderRegistration.Validate(FalVeoCompatibility.DispatchIntent(request), media);
            Assert.Equal("start_frame", error?.Field);
            Assert.Contains("32 million", error!.Message);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LargeOmniFrameStaysOnFalAndUploadsOriginalBytes(bool googleConfigured)
        {
            var bytes = LargeFrame();
            Assert.InRange(bytes.Length, 8_000_001, (int)VideoPreparationLimits.OriginalBytes);
            var input = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            var request = Request(VideoMode.I2V, input);
            var media = new VideoRouteQuoteTests.Media();
            media.Values[input] = new ResolvedMedia(bytes, "image/png");
            var registry = new DefaultVideoProviderRegistry(new IVideoProviderRegistration[] {
                new OmniProviderRegistration(new FakeVideoProvider()),
                new FalOmniProviderRegistration(new FalVideoProvider(() => "test"))
            });
            var coordinator = new VideoSubmissionCoordinator(registry, new FalVeoBindingCatalog(),
                new VideoRouteQuoteTests.Secrets { Google = googleConfigured ? "test" : null });
            var service = new VideoRouteQuoteService(coordinator, media, new FakeVideoJobClock());
            var result = await service.QuoteAsync(FalVeoCompatibility.DispatchIntent(request), default);
            Assert.Null(result.Error);
            var selected = coordinator.SelectInitial(result.Quote!);
            Assert.Equal("fal", selected.Model.ProviderName);

            var http = new Http { Send = async message => {
                if (message.RequestUri!.Host == "rest.fal.ai")
                    return Http.Json(200, "{\"upload_url\":\"https://v3.fal.media/upload/frame\",\"file_url\":\"https://v3.fal.media/files/frame.png\"}");
                Assert.Equal(HttpMethod.Put, message.Method);
                var uploaded = await message.Content!.ReadAsByteArrayAsync();
                Assert.True(bytes.SequenceEqual(uploaded));
                return Http.Json(200, "{}");
            } };
            using var snapshot = VideoPreparedMediaSnapshot.Capture(request, media.Values);
            var transport = new FalSourceFrameTransport(new FalApiClient(new HttpClient(http)));
            var upload = await transport.ResolveAndUploadVeoAsync(selected.Binding!, request, snapshot, "test", default);
            Assert.Null(upload.Error);
            Assert.Equal("https://v3.fal.media/files/frame.png", upload.Urls!.Start);
        }

        [Theory]
        [InlineData(VideoMode.I2V, "image-to-video")]
        [InlineData(VideoMode.Interp, "image-to-video")]
        [InlineData(VideoMode.T2V, "reference-to-video")]
        public async Task PreservesSourceRolesWithoutVeoOptions(VideoMode mode, string endpoint)
        {
            var input = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            var request = mode == VideoMode.T2V ? Request().With(referenceFrames: new[] { input, input })
                : Request(mode, input, mode == VideoMode.Interp ? input : null);
            using var snapshot = VideoPreparedMediaSnapshot.Capture(request, new Dictionary<MediaRef, ResolvedMedia>
            {
                [input] = FalVeoCompatibilityTests.Image(1280, 720),
            });
            var http = new Http { Send = async m =>
            {
                Assert.Equal(Queue + Model + "/" + endpoint, m.RequestUri!.AbsoluteUri);
                var body = JsonNode.Parse(await m.Content!.ReadAsStringAsync())!.AsObject();
                Assert.Equal(8, body["duration"]!.GetValue<int>());
                Assert.False(body.ContainsKey("generate_audio"));
                Assert.Equal(mode != VideoMode.T2V, body.ContainsKey("image_url"));
                Assert.Equal(mode == VideoMode.Interp, body.ContainsKey("end_image_url"));
                Assert.Equal(mode == VideoMode.T2V ? 2 : 0, body["image_urls"]?.AsArray().Count ?? 0);
                return Http.Json(200, "{\"request_id\":\"job1\"}");
            } };
            var adapter = new FalVeoQueueAdapter(() => "test", new FalApiClient(new HttpClient(http)),
                new FalVeoBindingCatalog(), new FalVeoQueueAdapterTests.Uploads());
            using var phase = await new VideoPreparationResources().AcquireAsync(default);
            Assert.IsType<QueuedSubmitOutcome>(await adapter.SubmitPreparedAsync(request, snapshot, () => { }, default, phase));
        }

        [Theory]
        [InlineData(VideoMode.Edit, "edit")]
        [InlineData(VideoMode.Extend, "extend")]
        public async Task UploadsMp4BeforeDispatchAndOmitsInheritedSettings(VideoMode mode, string endpoint)
        {
            var video = MediaRef.ForArtifact(Guid.NewGuid(), "video");
            var request = Request(mode, video);
            var bytes = VideoFalFallbackManagerTests.ValidVideoBytes();
            using var media = VideoPreparedMediaSnapshot.Capture(request, new Dictionary<MediaRef, ResolvedMedia>
            {
                [video] = new ResolvedMedia(bytes, "video/mp4"),
            });
            var steps = new List<string>();
            var http = new Http { Send = async m =>
            {
                if (m.RequestUri!.Host == "rest.fal.ai")
                    return Http.Json(200, "{\"upload_url\":\"https://v3.fal.media/upload/source\",\"file_url\":\"https://v3.fal.media/files/source.mp4\"}");
                if (m.Method == HttpMethod.Put)
                {
                    Assert.Equal(bytes, await m.Content!.ReadAsByteArrayAsync());
                    Assert.Equal("video/mp4", m.Content.Headers.ContentType!.MediaType);
                    steps.Add("upload");
                    return Http.Json(200, "{}");
                }
                steps.Add("submit");
                Assert.Equal(Queue + Model + "/" + endpoint, m.RequestUri.AbsoluteUri);
                var body = JsonNode.Parse(await m.Content!.ReadAsStringAsync())!.AsObject();
                Assert.Equal("https://v3.fal.media/files/source.mp4", body["video_url"]!.GetValue<string>());
                Assert.False(body.ContainsKey("aspect_ratio"));
                Assert.False(body.ContainsKey("image_url"));
                Assert.Equal(mode == VideoMode.Extend ? 8 : (int?)null, body["duration"]?.GetValue<int>());
                return Http.Json(200, "{\"request_id\":\"job1\"}");
            } };
            IPreparedMediaVideoProvider provider = new FalVideoProvider(() => "test", new FalApiClient(new HttpClient(http)));
            using var phase = await new VideoPreparationResources().AcquireAsync(default);
            Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitPreparedAsync(request, media, () => steps.Add("intent"), default, phase));
            Assert.Equal(new[] { "upload", "intent", "submit" }, steps);
        }

        [Fact]
        public async Task RecoversTransientStatusAndResultFailuresUsingOnlyTheAcceptedJob()
        {
            var sends = new List<string>();
            var http = new Http { Send = m =>
            {
                sends.Add(m.Method + " " + m.RequestUri!.AbsoluteUri);
                return Task.FromResult(sends.Count switch
                {
                    1 => Http.Json(200, """{"request_id":"job1"}"""),
                    2 => throw new HttpRequestException("Connection interrupted"),
                    3 => Http.Json(200, """{"status":"COMPLETED"}"""),
                    4 => Http.Json(429, "{}"),
                    5 => Http.Json(200, """{"video":{"url":"https://v3b.fal.media/clip.mp4","content_type":"video/mp4"}}"""),
                    _ => throw new InvalidOperationException()
                });
            } };
            var provider = new FalVideoProvider(() => "test", new FalApiClient(new HttpClient(http)));
            var accepted = Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(Request(), new Dictionary<MediaRef, ResolvedMedia>(), default));
            Assert.IsType<ProviderCompleteStatusOutcome>(await provider.GetStatusAsync(Model, accepted.Handle, default));
            Assert.IsType<SuccessResultOutcome>(await provider.FetchResultAsync(Model, accepted.Handle, default));
            Assert.Equal(new[] { "POST " + Queue + Model + "/text-to-video",
                "GET " + Job + "/status", "GET " + Job + "/status", "GET " + Job, "GET " + Job }, sends);
        }

        [Theory]
        [InlineData(401, "rook.fal.key_rejected")]
        [InlineData(503, "submission_unknown")]
        [InlineData(200, "submission_unknown")]
        public async Task DistinguishesRejectedKeysFromAmbiguousSubmission(int status, string code)
        {
            int sends = 0;
            var http = new Http { Send = _ => { sends++; return Task.FromResult(Http.Json(status, "{}")); } };
            var provider = new FalVideoProvider(() => "test", new FalApiClient(new HttpClient(http)));
            var error = Assert.IsType<FailedSubmitOutcome>(await provider.SubmitAsync(Request(), new Dictionary<MediaRef, ResolvedMedia>(), default));
            Assert.Equal(code, error.Error.ProviderErrorCode);
            Assert.Equal(1, sends);
        }

        [Fact]
        public async Task ChecksCurrentCredentialBeforePollingOrCancellingAcceptedJob()
        {
            string? key = "test";
            var sends = new List<string>();
            var http = new Http { Send = m =>
            {
                sends.Add(m.Method + " " + m.RequestUri!.AbsoluteUri);
                return Task.FromResult(m.Method == HttpMethod.Put
                    ? Http.Json(202, "{\"status\":\"CANCELLATION_REQUESTED\"}")
                    : Http.Json(200, "{\"request_id\":\"job1\"}"));
            } };
            var provider = new FalVideoProvider(() => key, new FalApiClient(new HttpClient(http)));
            var accepted = Assert.IsType<QueuedSubmitOutcome>(await provider.SubmitAsync(Request(), new Dictionary<MediaRef, ResolvedMedia>(), default));
            key = null;
            var status = Assert.IsType<FailedStatusOutcome>(await provider.GetStatusAsync(Model, accepted.Handle, default));
            var cancel = Assert.IsType<FailedCancelOutcome>(await provider.CancelAsync(Model, accepted.Handle, default));
            Assert.Equal("rook.fal.key_missing", status.Error.ProviderErrorCode);
            Assert.Equal("rook.fal.key_missing", cancel.Error.ProviderErrorCode);
            key = "restored";
            Assert.IsType<CanceledOutcome>(await provider.CancelAsync(Model, accepted.Handle, default));
            Assert.Equal(new[] { "POST " + Queue + Model + "/text-to-video", "PUT " + Job + "/cancel" }, sends);
        }
    }
}
