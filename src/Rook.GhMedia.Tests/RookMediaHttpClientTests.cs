using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Client;
using Rook.GhMedia.Tokens;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class RookMediaHttpClientTests
    {
        private sealed class FakeHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, string?, (HttpStatusCode Status, string Json)> _handler;
            public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

            public FakeHttpMessageHandler(Func<HttpRequestMessage, string?, (HttpStatusCode, string)> handler)
            {
                _handler = handler;
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                // Enforce the same pre-routing gate as RookServer.cpp.
                if (!request.Headers.Contains(RookMediaHttpClient.ClientHeaderName))
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"success\":false,\"error\":\"client_header_required\"}", Encoding.UTF8, "application/json"),
                    };
                }

                string? body = request.Content != null
                    ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                    : null;
                Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
                var (status, json) = _handler(request, body);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
        }

        [Fact]
        public async Task CaptureViewportDepthAndImportMask_EnforceClientHeaderAndParseEnvelopes()
        {
            var vpId = Guid.NewGuid();
            var depthId = Guid.NewGuid();
            var maskId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                return req.RequestUri!.AbsolutePath switch
                {
                    "/vision/capture-viewport" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = vpId.ToString("D"),
                            kind = "captured_viewport",
                            file_path = @"C:\data\vp\image.png",
                            files = new[] { new { role = "image", path = "image.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { width = 1024 },
                        }
                    })),
                    "/vision/capture-depth" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = depthId.ToString("D"),
                            kind = "depth_map",
                            file_path = @"C:\data\depth\image.png",
                            files = new[] { new { role = "image", path = "image.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { width = 1024, height = 768 },
                        }
                    })),
                    "/vision/artifacts/import-image-bytes" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = maskId.ToString("D"),
                            kind = "mask",
                            file_path = @"C:\data\mask\image.png",
                            files = new[] { new { role = "image", path = "image.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { source = "gh_geometric_mask" },
                        }
                    })),
                    _ => (HttpStatusCode.NotFound, "{\"success\":false,\"data\":\"not found\"}"),
                };
            });

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var vp = await client.CaptureViewportAsync(new ViewportCaptureRequestDto("Perspective", "Rendered", 1024, 768, DocumentSerialNumber: 7u));
            Assert.Equal(vpId, vp.ArtifactId);
            Assert.Equal("captured_viewport", vp.Kind);
            Assert.Contains("\"documentSerialNumber\":7", handler.Requests[0].Body);

            var depth = await client.CaptureDepthAsync(new DepthCaptureRequestDto("Perspective", 1024, 1024, 768, DocumentSerialNumber: 7u));
            Assert.Equal(depthId, depth.ArtifactId);
            Assert.Contains("\"view\":\"Perspective\"", handler.Requests[1].Body);
            Assert.Contains("\"width\":1024", handler.Requests[1].Body);
            Assert.Contains("\"height\":768", handler.Requests[1].Body);
            Assert.Contains("\"documentSerialNumber\":7", handler.Requests[1].Body);

            var mask = await client.ImportImageArtifactAsync(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, kind: "mask");
            Assert.Equal(maskId, mask.ArtifactId);
        }

        [Fact]
        public async Task ImageConfiguredFalQuote_ParsesMaxEstimatedCostUsdAndSubmitsConfirmation()
        {
            var jobId = Guid.NewGuid();
            var refId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                return req.RequestUri!.AbsolutePath switch
                {
                    "/vision/image/estimate" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            model = "fal-ai/flux-2",
                            quote_fingerprint = "fp-123",
                            max_estimated_cost_usd = 0.015m,
                        }
                    })),
                    "/vision/image/jobs" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new { job_id = jobId.ToString("D"), state = "queued" }
                    })),
                    _ => (HttpStatusCode.BadRequest, "{\"success\":false,\"data\":\"unexpected\"}"),
                };
            });

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var est = await client.EstimateImageAsync(new ImageEstimateRequestDto("fal-ai/flux-2", "timber facade"));
            Assert.True(est.Supported);
            Assert.Equal("fp-123", est.QuoteFingerprint);
            Assert.Equal(0.015m, est.MaximumEstimatedCostUsd);

            var sub = await client.StartImageJobAsync(new ImageJobStartRequestDto(
                "fal-ai/flux-2",
                "timber facade",
                InputImage: new ArtifactRefDto(refId, "image"),
                QuoteFingerprint: est.QuoteFingerprint,
                MaxEstimatedCostUsd: est.MaximumEstimatedCostUsd));
            Assert.Equal(jobId, sub.JobId);

            Assert.Contains("\"quote_fingerprint\":\"fp-123\"", handler.Requests[1].Body);
            Assert.Contains("\"max_estimated_cost_usd\":0.015", handler.Requests[1].Body);
            Assert.Contains("\"media\":", handler.Requests[1].Body);

            await client.StartImageJobAsync(new ImageJobStartRequestDto(
                "nano-banana-pro",
                "timber facade",
                Seed: 42,
                InputImage: new ArtifactRefDto(refId, "image")));
            Assert.Contains("\"input_image\":", handler.Requests[2].Body);
            Assert.DoesNotContain("\"seed\":", handler.Requests[2].Body);
        }

        [Fact]
        public async Task ImageWithMask_IsRejectedBeforeSendingInvalidPayload()
        {
            var handler = new FakeHttpMessageHandler((_, _) => (HttpStatusCode.OK, "{}"));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);

            var ex = await Assert.ThrowsAsync<RookMediaClientException>(() =>
                client.StartImageJobAsync(new ImageJobStartRequestDto(
                    "nano-banana-pro",
                    "replace window",
                    MaskImage: new ArtifactRefDto(Guid.NewGuid(), "image"))));

            Assert.Equal("unsupported_mask_channel", ex.ErrorCode);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task VideoArtifact_ResolvesPosterAndEndFrameRolesDistinctly()
        {
            var vidId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((_, _) =>
                (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        artifact_id = vidId.ToString("D"),
                        kind = "generated_video",
                        file_path = @"C:\artifacts\shot1\video.mp4",
                        files = new[]
                        {
                            new { role = "video", path = "video.mp4" },
                            new { role = "poster", path = "poster.png" },
                            new { role = "start_frame", path = "start_frame.png" },
                            new { role = "end_frame", path = "end_frame.png" },
                        },
                        parent_ids = Array.Empty<string>(),
                        metadata = new { model = "fal-ai/pixverse/v6" },
                    }
                })));

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var env = await client.GetArtifactAsync(vidId);
            var token = MediaToken.FromArtifactEnvelope(env, MediaKind.Video, "hash-1");

            Assert.Equal(@"C:\artifacts\shot1\video.mp4", token.FilePath);
            Assert.Equal(@"C:\artifacts\shot1\poster.png", token.PreviewImagePath);
            Assert.Equal(@"C:\artifacts\shot1\end_frame.png", token.GetPathForRole("end_frame"));
            Assert.NotEqual(token.GetPathForRole("poster"), token.GetPathForRole("end_frame"));
        }

        [Fact]
        public async Task Flux2_MapsAspectRatioToOptionsImageSize_AndRejectsUnsupportedAspectRatio()
        {
            var handler = new FakeHttpMessageHandler((_, _) => (HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                success = true,
                data = new { supported = true, quote_fingerprint = "fp-flux2", max_estimated_cost_usd = 0.02 }
            })));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);

            await client.EstimateImageAsync(new ImageEstimateRequestDto("fal-ai/flux-2", "pavilion", AspectRatio: "16:9", Resolution: "2K"));
            Assert.Single(handler.Requests);
            var body = handler.Requests[0].Body!;
            Assert.Contains("\"image_size\":\"landscape_16_9\"", body);
            Assert.DoesNotContain("\"aspect_ratio\":", body);
            Assert.DoesNotContain("\"resolution\":", body);

            var ex = await Assert.ThrowsAsync<RookMediaClientException>(() =>
                client.EstimateImageAsync(new ImageEstimateRequestDto("fal-ai/flux-2", "pavilion", AspectRatio: "21:9")));
            Assert.Equal("unsupported_aspect_ratio", ex.ErrorCode);
        }

        [Fact]
        public void FromArtifactEnvelope_StrictPrimaryRole_AndPathStrippedSerializationPreserveRolePresence()
        {
            var env = new ArtifactEnvelopeDto(
                ArtifactId: Guid.NewGuid(),
                Kind: "generated_video",
                FilePath: @"C:\artifacts\v1\video.mp4",
                RolePaths: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["video"] = @"C:\artifacts\v1\video.mp4",
                    ["poster"] = @"C:\artifacts\v1\poster.png",
                },
                ParentIds: Array.Empty<Guid>(),
                Metadata: new Dictionary<string, string?>());

            var missingEndFrame = MediaToken.FromArtifactEnvelope(env, MediaKind.Video, "hash-v1", primaryRole: "end_frame");
            Assert.Null(missingEndFrame.FilePath);
            Assert.False(missingEndFrame.HasRole("end_frame"));
            Assert.True(missingEndFrame.HasRole("poster"));

            var stripped = missingEndFrame.WithStrippedLocalPaths();
            Assert.True(stripped.HasRole("poster"));
            Assert.Null(stripped.GetPathForRole("poster"));
            Assert.Null(stripped.FilePath);
            Assert.Null(stripped.PreviewImagePath);
        }

        [Theory]
        [InlineData("t2v", null)]
        [InlineData("i2v", "allow_adult")]
        [InlineData("interp", "disallow")]
        public async Task VertexVeo_EstimateAndSubmitUseTheSamePeoplePolicyWithoutFraming(string mode, string? people)
        {
            const string model = "vertex_ai/veo-3.1-fast-generate-001";
            var handler = new FakeHttpMessageHandler((req, _) => (HttpStatusCode.OK,
                req.RequestUri!.AbsolutePath.EndsWith("/estimate")
                    ? """{"success":true,"data":{"pricing_status":"unavailable","dollars_usd":null}}"""
                    : JsonSerializer.Serialize(new { success = true, data = new { job_id = Guid.NewGuid() } })));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var start = mode == "t2v" ? null : new ArtifactRefDto(Guid.NewGuid(), "image");
            var end = mode == "interp" ? new ArtifactRefDto(Guid.NewGuid(), "end_frame") : null;
            var quote = await client.EstimateVideoAsync(new VideoEstimateRequestDto(
                model, mode, 8, "1080p", "16:9", "Camera glide", start, end) { PersonGeneration = people });
            Assert.Null(quote.DollarsUsd);
            Assert.Null(quote.MaximumEstimatedCostUsd);
            await client.StartVideoJobAsync(new VideoJobStartRequestDto(
                model, mode, 8, "1080p", "16:9", "Camera glide", start, end,
                MaxEstimatedCostUsd: quote.MaximumEstimatedCostUsd, SourceFraming: "fill") { PersonGeneration = people });

            Assert.Equal(handler.Requests[0].Body, handler.Requests[1].Body);
            using var json = JsonDocument.Parse(handler.Requests[0].Body!);
            var body = json.RootElement;
            Assert.Equal(people ?? "allow_adult", body.GetProperty("options").GetProperty("person_generation").GetString());
            Assert.False(body.TryGetProperty("source_framing", out _));
            Assert.False(body.TryGetProperty("max_estimated_cost_usd", out _));
            Assert.Equal(start != null, body.TryGetProperty("start_frame", out _));
            Assert.Equal(end != null, body.TryGetProperty("end_frame", out _));
        }

        [Fact]
        public async Task VertexVeo_LegacyExternalZeroIsUnknownButPricedZeroRemainsNumeric()
        {
            var handler = new FakeHttpMessageHandler((_, body) => (HttpStatusCode.OK,
                body!.Contains("vertex_ai/")
                    ? """{"success":true,"data":{"dollars_usd":0,"pricing":{"pricing_source":"vertex-project-billing-unpriced"}}}"""
                    : """{"success":true,"data":{"dollars_usd":0}}"""));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var request = new VideoEstimateRequestDto("vertex_ai/veo-3.1-fast-generate-001", "t2v", 4, "720p", "16:9", "Orbit");
            Assert.Null((await client.EstimateVideoAsync(request)).MaximumEstimatedCostUsd);
            Assert.Equal(0m, (await client.EstimateVideoAsync(request with { Model = "fal-ai/veo3.1/fast" })).MaximumEstimatedCostUsd);
        }

        [Fact]
        public async Task Omni_SevenReferencesRetainQuotedProviderAndCompatibilityReason()
        {
            var handler = new FakeHttpMessageHandler((_, _) => (HttpStatusCode.OK, """
                {"success":true,"data":{
                    "model":"google/gemini-omni-flash/v1.2","primary_provider":"fal",
                    "maximum_estimated_cost_usd":1.25,"estimate_fingerprint":"quote",
                    "candidate_routes":[
                        {"provider":"gemini","eligible":false,"incompatible_field":"reference_frames",
                         "incompatible_reason":"At most six reference images."},
                        {"provider":"fal","eligible":true}
                    ]
                }}
                """));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var refs = new List<ArtifactRefDto>();
            for (int i = 0; i < 7; i++) refs.Add(new ArtifactRefDto(Guid.NewGuid(), "image"));
            var quote = await client.EstimateVideoAsync(new VideoEstimateRequestDto(
                "gemini-omni-1.2-flash", "t2v", 8, "720p", "16:9", "Orbit", ReferenceFrames: refs));

            Assert.Equal("fal", quote.PrimaryProvider);
            Assert.Equal("fal.ai", quote.QuotedProvider);
            Assert.Contains("Google AI Studio", quote.RouteNote);
            Assert.Contains("six reference images", quote.RouteNote);
            Assert.Equal(1.25m, quote.EstimatedMaximum);
            Assert.Equal("quote", quote.EstimateFingerprint);
        }

        [Fact]
        public async Task VideoClient_IncludesSourceFramingFill_OnlyForVeo31I2vAndInterp()
        {
            var startId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/vision/video/estimate")
                {
                    return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            estimate_fingerprint = "v1:" + new string('a', 64),
                            maximum_estimated_cost_usd = 0.60m,
                            dollars_usd = 0.60m,
                        }
                    }));
                }
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { job_id = jobId.ToString("D"), state = "queued" }
                }));
            });

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var est = await client.EstimateVideoAsync(new VideoEstimateRequestDto(
                "fal-ai/veo3.1/fast",
                "i2v",
                4,
                "720p",
                "16:9",
                "dolly in",
                StartFrame: new ArtifactRefDto(startId, "image")));
            Assert.Equal(0.60m, est.MaximumEstimatedCostUsd);
            Assert.Contains("\"source_framing\":\"fill\"", handler.Requests[0].Body);

            await client.StartVideoJobAsync(new VideoJobStartRequestDto(
                "fal-ai/veo3.1/fast",
                "i2v",
                4,
                "720p",
                "16:9",
                "dolly in",
                StartFrame: new ArtifactRefDto(startId, "image"),
                EstimateFingerprint: est.EstimateFingerprint,
                MaxEstimatedCostUsd: est.MaximumEstimatedCostUsd));
            Assert.Contains("\"source_framing\":\"fill\"", handler.Requests[1].Body);
            Assert.Contains("\"max_estimated_cost_usd\":0.60", handler.Requests[1].Body);

            await client.EstimateVideoAsync(new VideoEstimateRequestDto(
                "fal-ai/veo3.1/fast", "t2v", 4, "720p", "16:9", "prompt"));
            Assert.DoesNotContain("\"source_framing\"", handler.Requests[2].Body);

            await client.EstimateVideoAsync(new VideoEstimateRequestDto(
                "bytedance/seedance-2.0/image-to-video",
                "i2v",
                4,
                "720p",
                "16:9",
                "dolly in",
                StartFrame: new ArtifactRefDto(startId, "image")));
            Assert.DoesNotContain("\"source_framing\"", handler.Requests[3].Body);
        }

        [Fact]
        public async Task Flux2_EditRequest_SendsPrimaryAndReferenceMediaWithImageSize()
        {
            var primaryId = Guid.NewGuid();
            var refId = Guid.NewGuid();
            var jobId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/vision/image/estimate")
                {
                    return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new { supported = true, quote_fingerprint = "fp-flux2-edit", max_estimated_cost_usd = 0.024m }
                    }));
                }
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { job_id = jobId.ToString("D"), state = "queued" }
                }));
            });

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var primary = new ArtifactRefDto(primaryId, "image");
            var refs = new[] { new ArtifactRefDto(refId, "image") };

            var est = await client.EstimateImageAsync(new ImageEstimateRequestDto(
                "fal-ai/flux-2",
                "re-render pavilion in twilight",
                AspectRatio: "16:9",
                InputImage: primary,
                ReferenceImages: refs));
            Assert.Equal("fp-flux2-edit", est.QuoteFingerprint);
            var estBody = handler.Requests[0].Body!;
            Assert.Contains("\"image_size\":\"landscape_16_9\"", estBody);
            Assert.Contains("\"semantic_role\":\"primary_image\"", estBody);
            Assert.Contains($"\"artifact_id\":\"{primaryId:D}\"", estBody);
            Assert.Contains("\"semantic_role\":\"reference_image\"", estBody);
            Assert.Contains($"\"artifact_id\":\"{refId:D}\"", estBody);

            await client.StartImageJobAsync(new ImageJobStartRequestDto(
                "fal-ai/flux-2",
                "re-render pavilion in twilight",
                AspectRatio: "16:9",
                InputImage: primary,
                ReferenceImages: refs,
                QuoteFingerprint: est.QuoteFingerprint,
                MaxEstimatedCostUsd: est.MaximumEstimatedCostUsd));
            var jobBody = handler.Requests[1].Body!;
            Assert.Contains("\"quote_fingerprint\":\"fp-flux2-edit\"", jobBody);
            Assert.Contains("\"semantic_role\":\"primary_image\"", jobBody);
            Assert.Contains("\"semantic_role\":\"reference_image\"", jobBody);
        }

        [Fact]
        public async Task CameraCaptureAndImportFromPath_SerializeCameraAndRequireZBufferFlags()
        {
            var camId = Guid.NewGuid();
            var depthId = Guid.NewGuid();
            var impId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                return req.RequestUri!.AbsolutePath switch
                {
                    "/vision/capture-viewport" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = camId.ToString("D"),
                            kind = "captured_viewport",
                            file_path = @"C:\data\vp\cam.png",
                            files = new[] { new { role = "image", path = "cam.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { applied_camera_hash = "abc123", resolved_display_mode = "Arctic" },
                        }
                    })),
                    "/vision/capture-depth" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = depthId.ToString("D"),
                            kind = "depth_map",
                            file_path = @"C:\data\depth\cam_depth.png",
                            files = new[] { new { role = "image", path = "cam_depth.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { applied_camera_hash = "abc123", depth_source = "zbuffer_metric" },
                        }
                    })),
                    "/vision/artifacts/import-image" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            artifact_id = impId.ToString("D"),
                            kind = "imported",
                            file_path = @"C:\data\imported\ref.png",
                            files = new[] { new { role = "image", path = "ref.png" } },
                            parent_ids = Array.Empty<string>(),
                            metadata = new { content_sha256 = "deadbeef" },
                        }
                    })),
                    _ => (HttpStatusCode.NotFound, "{\"success\":false,\"data\":\"not found\"}"),
                };
            });

            var camDto = new CameraSpecDto(
                Projection: "perspective",
                Location: new[] { 1.0, -10.0, 2.0 },
                Direction: new[] { 0.0, 1.0, 0.0 },
                Up: new[] { 0.0, 0.0, 1.0 },
                Frustum: new[] { -0.24, 0.24, -0.24, 0.24, 1.0, 100.0 },
                AxialTargetDistance: 10.0,
                LensMm: 50.0);

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var vp = await client.CaptureViewportAsync(new ViewportCaptureRequestDto(
                DisplayMode: "Arctic",
                Width: 1024,
                Height: 768,
                DocumentSerialNumber: 7u,
                ViewId: "42",
                Camera: camDto));
            Assert.Equal("abc123", vp.Metadata["applied_camera_hash"]);
            Assert.Equal("Arctic", vp.Metadata["resolved_display_mode"]);
            Assert.Contains("\"view_id\":\"42\"", handler.Requests[0].Body);
            Assert.Contains("\"camera\":{", handler.Requests[0].Body);
            Assert.Contains("\"prefer_detached_draw\":true", handler.Requests[0].Body);

            var depth = await client.CaptureDepthAsync(new DepthCaptureRequestDto(
                Width: 1024,
                Height: 768,
                DocumentSerialNumber: 7u,
                ViewId: "42",
                Camera: camDto,
                RequireZBuffer: true));
            Assert.Equal("zbuffer_metric", depth.Metadata["depth_source"]);
            Assert.Contains("\"require_zbuffer\":true", handler.Requests[1].Body);
            Assert.Contains("\"view_id\":\"42\"", handler.Requests[1].Body);
            Assert.Contains("\"camera\":{", handler.Requests[1].Body);

            var imported = await client.ImportImageFromPathAsync(
                @"C:\images\ref.png",
                kind: "imported_image",
                metadata: new Dictionary<string, object?> { ["source"] = "gh_load_image" },
                expectedSha256: "abc");
            Assert.Equal(impId, imported.ArtifactId);
            Assert.Contains("\"file_path\":\"C:\\\\images\\\\ref.png\"", handler.Requests[2].Body);
            Assert.Contains("\"expected_sha256\":\"abc\"", handler.Requests[2].Body);
        }

        [Theory]
        [InlineData("nano-banana-3", false, false)]
        [InlineData("gemini-nano-banana-3", false, false)]
        [InlineData("google/nano-banana-3", false, true)]
        [InlineData("nano-banana-3-layer-decomposition", true, true)]
        [InlineData("gemini-nano-banana-3/layer-decomposition", true, false)]
        [InlineData("google/nano-banana-3/layer-decomposition", true, true)]
        public async Task NanoBanana3_PreservesMediaAndOptionsAcrossEstimateAndSubmit(string model, bool layers, bool configured)
        {
            var handler = new FakeHttpMessageHandler((req, _) => (HttpStatusCode.OK,
                req.RequestUri!.AbsolutePath.EndsWith("/estimate")
                    ? JsonSerializer.Serialize(new { success = true, data = new { quote_fingerprint = configured ? "fp" : null, max_estimated_cost_usd = 0.35m } })
                    : JsonSerializer.Serialize(new { success = true, data = new { job_id = Guid.NewGuid() } })));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var source = new ArtifactRefDto(Guid.NewGuid());
            var prompt = layers ? "Separate the furniture" : "Isolate the chair";
            int? count = layers ? 5 : null;
            int? seed = configured ? 42 : null;
            var estimate = await client.EstimateImageAsync(new ImageEstimateRequestDto(model, prompt,
                InputImage: source, Seed: seed, Transparent: !layers, NumLayers: count));
            await client.StartImageJobAsync(new ImageJobStartRequestDto(model, prompt, InputImage: source,
                QuoteFingerprint: estimate.QuoteFingerprint, MaxEstimatedCostUsd: estimate.MaximumEstimatedCostUsd,
                Seed: seed, Transparent: !layers, NumLayers: count));

            foreach (var req in handler.Requests)
            {
                using var parsed = JsonDocument.Parse(req.Body!);
                var body = parsed.RootElement;
                Assert.Equal(model, body.GetProperty("model").GetString());
                Assert.Equal(prompt, body.GetProperty("prompt").GetString());
                Assert.Equal(source.ArtifactId, body.GetProperty("media")[0].GetProperty("artifact_id").GetGuid());
                if (configured) Assert.Equal(42, body.GetProperty("seed").GetInt32());
                else Assert.False(body.TryGetProperty("seed", out _));
                var options = body.GetProperty("options");
                if (layers)
                    Assert.Equal(5, options.GetProperty("num_layers").GetInt32());
                else
                {
                    Assert.Equal("transparent", options.GetProperty("background").GetString());
                    Assert.Equal("png", options.GetProperty("output_format").GetString());
                }
                if (req.Path.EndsWith("/jobs"))
                {
                    Assert.Equal(0.35m, body.GetProperty("max_estimated_cost_usd").GetDecimal());
                    Assert.Equal(configured, body.TryGetProperty("quote_fingerprint", out _));
                }
            }
        }

        [Theory]
        [InlineData("omni", "edit")]
        [InlineData("google/gemini-omni-flash/v1.2", "extend")]
        [InlineData("gemini-omni-1.2-flash", "edit")]
        public async Task Omni_UsesClipAndInheritedSettingsForEstimateAndSubmit(string model, string mode)
        {
            var handler = new FakeHttpMessageHandler((req, _) => (HttpStatusCode.OK,
                req.RequestUri!.AbsolutePath.EndsWith("/estimate")
                    ? JsonSerializer.Serialize(new { success = true, data = new { estimate_fingerprint = "estimate", maximum_estimated_cost_usd = 1.23m, clip_upload_note = "Audio adjustment" } })
                    : JsonSerializer.Serialize(new { success = true, data = new { job_id = Guid.NewGuid() } })));
            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var clip = new ArtifactRefDto(Guid.NewGuid(), "video");
            var estimate = await client.EstimateVideoAsync(new VideoEstimateRequestDto(model, mode, 4, "720p", "16:9", "Dusk", clip));
            Assert.Equal("Audio adjustment", estimate.ClipUploadNote);
            await client.StartVideoJobAsync(new VideoJobStartRequestDto(model, mode, 4, "720p", "16:9", "Dusk", clip,
                EstimateFingerprint: estimate.EstimateFingerprint, MaxEstimatedCostUsd: estimate.MaximumEstimatedCostUsd));
            foreach (var req in handler.Requests)
            {
                using var parsed = JsonDocument.Parse(req.Body!);
                var body = parsed.RootElement;
                Assert.Equal(clip.ArtifactId, body.GetProperty("source_video").GetProperty("artifact_id").GetGuid());
                Assert.Equal("video", body.GetProperty("source_video").GetProperty("role").GetString());
                Assert.False(body.TryGetProperty("start_frame", out _));
                Assert.False(body.TryGetProperty("source_framing", out _));
                Assert.False(body.TryGetProperty("aspect_ratio", out _));
                Assert.Equal(mode == "extend", body.TryGetProperty("duration_seconds", out _));
                if (req.Path.EndsWith("/jobs"))
                {
                    Assert.Equal("estimate", body.GetProperty("estimate_fingerprint").GetString());
                    Assert.Equal(1.23m, body.GetProperty("max_estimated_cost_usd").GetDecimal());
                }
            }
        }

        [Fact]
        public async Task Upsample_OmitsPromptAndAspectRatioInEstimateAndSubmit_AndMarksPromptOptional()
        {
            Assert.True(RookMediaHttpClient.IsPromptlessImageModel("google/nano-banana-3/upsample"));
            Assert.False(RookMediaHttpClient.IsPromptlessImageModel("google/nano-banana-3"));

            var jobId = Guid.NewGuid();
            var srcId = Guid.NewGuid();
            var handler = new FakeHttpMessageHandler((req, _) =>
            {
                return req.RequestUri!.AbsolutePath switch
                {
                    "/vision/image/estimate" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new
                        {
                            model = "google/nano-banana-3/upsample",
                            quote_fingerprint = "fp-upsample",
                            max_estimated_cost_usd = 0.18m,
                        }
                    })),
                    "/vision/image/jobs" => (HttpStatusCode.OK, JsonSerializer.Serialize(new
                    {
                        success = true,
                        data = new { job_id = jobId.ToString("D"), state = "queued" }
                    })),
                    _ => (HttpStatusCode.BadRequest, "{\"success\":false,\"data\":\"unexpected\"}"),
                };
            });

            using var client = new RookMediaHttpClient(new Uri("http://127.0.0.1:50000/"), handler);
            var est = await client.EstimateImageAsync(new ImageEstimateRequestDto(
                Model: "google/nano-banana-3/upsample",
                Prompt: "",
                Resolution: "2K",
                AspectRatio: "16:9",
                InputImage: new ArtifactRefDto(srcId, "image")));
            Assert.True(est.Supported);
            Assert.Equal("fp-upsample", est.QuoteFingerprint);

            var sub = await client.StartImageJobAsync(new ImageJobStartRequestDto(
                Model: "google/nano-banana-3/upsample",
                Prompt: "ignored prompt",
                Resolution: "2K",
                AspectRatio: "16:9",
                Seed: 123,
                InputImage: new ArtifactRefDto(srcId, "image"),
                QuoteFingerprint: est.QuoteFingerprint,
                MaxEstimatedCostUsd: est.MaximumEstimatedCostUsd));
            Assert.Equal(jobId, sub.JobId);

            foreach (var req in handler.Requests)
            {
                Assert.DoesNotContain("\"prompt\"", req.Body!);
                Assert.DoesNotContain("\"aspect_ratio\"", req.Body!);
                Assert.DoesNotContain("\"seed\"", req.Body!);
                Assert.Contains("\"resolution\":\"2K\"", req.Body!);
                Assert.Contains("\"semantic_role\":\"primary_image\"", req.Body!);
            }

            var comp = new Rook.GhMedia.Components.ImageGenerateComponent();
            Assert.True(comp.Params.Input[0].Optional);
        }
    }
}
