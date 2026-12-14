using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.InternalBridge;
using Rook.Services.Vision;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Rook.Services.Vision.Image.Fal;
using Rook.Services.Vision.Image.Gemini;
using Rook.Services.Vision.Image.Jobs;
using Rook.Services.Vision.Video.Framing;
using Rook.Tests.Services.Vision.Image;
using Xunit;

namespace Rook.Tests.Services.Vision.Fal
{
    public class NanoBanana3SupportTests
    {
        private static string RepoRoot => FalConfiguredConformanceTests.Repo;

        private static string CuratedModelsRoot =>
            Path.Combine(RepoRoot, "src", "Rook", "Services", "Vision", "Fal", "Models");

        internal static byte[] MakePngWithHeaderDimensions(int width, int height)
        {
            var bytes = (byte[])FalMediaPreparationTests.ValidPng.Clone();
            bytes[16] = (byte)((width >> 24) & 0xff);
            bytes[17] = (byte)((width >> 16) & 0xff);
            bytes[18] = (byte)((width >> 8) & 0xff);
            bytes[19] = (byte)(width & 0xff);
            bytes[20] = (byte)((height >> 24) & 0xff);
            bytes[21] = (byte)((height >> 16) & 0xff);
            bytes[22] = (byte)((height >> 8) & 0xff);
            bytes[23] = (byte)(height & 0xff);
            uint crc = ImageDimensionValidator.ComputeCrc32(bytes, 12, 17);
            bytes[29] = (byte)((crc >> 24) & 0xff);
            bytes[30] = (byte)((crc >> 16) & 0xff);
            bytes[31] = (byte)((crc >> 8) & 0xff);
            bytes[32] = (byte)(crc & 0xff);
            return bytes;
        }

        private static byte[] MakeRealJpeg(int width, int height)
        {
            using var bmp = new System.Drawing.Bitmap(width, height);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            return ms.ToArray();
        }

        private static byte[] MakeRealGif(int width, int height)
        {
            using var bmp = new System.Drawing.Bitmap(width, height);
            using var ms = new MemoryStream();
            bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Gif);
            return ms.ToArray();
        }

        private static byte[] MakeLossyWebp(int width, int height)
        {
            var buf = new byte[30];
            Encoding.ASCII.GetBytes("RIFF").CopyTo(buf, 0);
            BitConverter.GetBytes(22).CopyTo(buf, 4);
            Encoding.ASCII.GetBytes("WEBPVP8 ").CopyTo(buf, 8);
            BitConverter.GetBytes(10).CopyTo(buf, 16);
            buf[23] = 0x9d;
            buf[24] = 0x01;
            buf[25] = 0x2a;
            ushort w = (ushort)(width & 0x3FFF);
            ushort h = (ushort)(height & 0x3FFF);
            buf[26] = (byte)(w & 0xFF);
            buf[27] = (byte)((w >> 8) & 0xFF);
            buf[28] = (byte)(h & 0xFF);
            buf[29] = (byte)((h >> 8) & 0xFF);
            return buf;
        }

        private static ResultArtifact RemoteArtifact(string url, string role = "image", string? mime = "image/png") =>
            new(role, new RemoteArtifactBody(new Uri(url)), mime, new Dictionary<string, JsonNode>());

        // ─── 1. Curated Catalog, Compiler, Mapper, Normalizer & Quotes ───────

        [Fact]
        public void Curated_catalog_compiles_all_9_models_and_quotes_every_admitted_resolution()
        {
            var result = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>());
            Assert.Empty(result.Diagnostics);
            Assert.NotNull(result.Catalog);
            Assert.Equal(9, result.Catalog!.Definitions.Count);

            var byId = result.Catalog.Definitions.ToDictionary(d => d.ModelId, StringComparer.Ordinal);
            var projector = new FalDescriptorProjector();
            foreach (var id in new[]
            {
                "google/nano-banana-3",
                "google/nano-banana-3/upsample",
                "google/nano-banana-3/segment",
                "google/nano-banana-3/layer-decomposition",
                "google/nano-banana-3/dense-perception"
            })
            {
                Assert.True(byId.TryGetValue(id, out var model), $"Missing {id}");
                foreach (var op in model!.Operations)
                {
                    var descriptor = projector.Describe(op, null).ToJson();
                    var caps = descriptor["capabilities"]!;
                    if (id == "google/nano-banana-3/layer-decomposition")
                    {
                        Assert.True(caps["multi_output"]!.GetValue<bool>());
                        Assert.Equal(3, caps["min_outputs"]!.GetValue<int>());
                        Assert.Equal(6, caps["max_outputs"]!.GetValue<int>());
                    }

                    var resField = op.Fields.FirstOrDefault(f => f.Key == "resolution");
                    Assert.NotNull(resField);
                    Assert.NotEmpty(resField!.Values);

                    var mediaInputs = new List<FalMediaInput>();
                    var sources = new Dictionary<MediaRef, ResolvedMedia>();
                    foreach (var mediaSpec in op.Media.Where(m => m.MinCount > 0))
                    {
                        var mr = MediaRef.ForArtifact(Guid.NewGuid(), "image");
                        mediaInputs.Add(new FalMediaInput(mediaSpec.Role, 0, mr));
                        sources[mr] = new ResolvedMedia(id == "google/nano-banana-3/upsample"
                            ? MakePngWithHeaderDimensions(2048, 2048) : FalMediaPreparationTests.ValidPng, "image/png");
                    }

                    foreach (var res in resField.Values)
                    {
                        var reqFields = new JsonObject { ["resolution"] = res };
                        if (op.Fields.Any(f => f.Key == "prompt" && f.Required))
                            reqFields["prompt"] = "test architectural facade";
                        var optFields = new JsonObject();
                        if (id == "google/nano-banana-3/dense-perception")
                            optFields["task"] = "metric_depth";

                        var normalized = new FalModelNormalizer().Normalize(
                            op,
                            new FalModelInput(reqFields, optFields, op.OperationId, mediaInputs));
                        Assert.True(normalized.Success, $"{id}/{op.OperationId} @ {res}: {string.Join("; ", normalized.Errors.Select(e => e.Message))}");

                        using var snapshot = FalMediaSnapshot.Capture(normalized.Request!, sources, new VideoPreparationResources());
                        var quote = new FalQuoteService().Estimate(normalized.Request!, snapshot);
                        Assert.True(quote.Success, $"{id}/{op.OperationId} quote @ {res}: {quote.Error?.Message}");
                        Assert.True(quote.Quote!.MaximumEstimatedCostUsd > 0m);
                    }
                }
            }
        }

        [Fact]
        public void Catalog_compiler_enforces_min_max_cardinality_rules()
        {
            void AssertInvalid(Action<JsonObject> mutate, string expectedFragment)
            {
                using var f = new CatalogFiles();
                var resultObj = f.Operation["result"]!.AsObject();
                resultObj.Remove("cardinality");
                resultObj["min_cardinality"] = 3;
                resultObj["max_cardinality"] = 6;
                mutate(resultObj);
                f.Save();
                var compile = f.Compile();
                Assert.Contains(compile.Diagnostics, d => d.Message.Contains(expectedFragment));
            }

            AssertInvalid(r => r["cardinality"] = 1, "cannot declare both");
            AssertInvalid(r => r.Remove("max_cardinality"), "Both min_cardinality");
            AssertInvalid(r => { r["min_cardinality"] = 0; }, "1 <= min_cardinality");
            AssertInvalid(r => { r["min_cardinality"] = 5; r["max_cardinality"] = 4; }, "1 <= min_cardinality");
            AssertInvalid(r => { r["max_cardinality"] = 1; }, "1 <= min_cardinality");
            AssertInvalid(r => { r["max_cardinality"] = 17; }, "1 <= min_cardinality");
            AssertInvalid(r => { r.Remove("collection_pointer"); }, "Scalar-object results do not declare min_cardinality");

            using (var vf = new CatalogFiles(CatalogFiles.VideoJson))
            {
                var vr = vf.Operation["result"]!.AsObject();
                vr["collection_pointer"] = "/videos";
                vr["min_cardinality"] = 2;
                vr["max_cardinality"] = 4;
                vr["url_pointer"] = "/videos/0/url";
                vf.Save();
                Assert.Contains(vf.Compile().Diagnostics, d => d.Message.Contains("only supported for image collections"));
            }
        }

        [Fact]
        public void Payload_mapper_handles_multi_output_order_direct_urls_root_mime_single_video_and_cdn_allowlist()
        {
            // 1. Multi-output element order + item-relative mime + ; param normalization + valid roles
            using (var f = new CatalogFiles())
            {
                var r = f.Operation["result"]!.AsObject();
                r.Remove("cardinality");
                r["collection_pointer"] = "/layers";
                r["min_cardinality"] = 3;
                r["max_cardinality"] = 6;
                r["url_pointer"] = "/layers/0/url";
                r["mime_pointer"] = "/layers/0/content_type";
                f.Save();
                var binding = FalModelNormalizerTests.Binding(f);
                var adapter = new FalAdapterRegistry().Resolve(binding.AdapterId, 1);

                var mapped = Assert.IsType<SuccessResultOutcome>(adapter.MapResult(binding, JsonNode.Parse("""
                {"layers":[
                    {"url":"https://v3.fal.media/files/b/layer0.png","content_type":"image/png; charset=utf-8"},
                    {"url":"https://fal.media/files/b/layer1.webp","content_type":"image/webp"},
                    {"url":"https://storage.googleapis.com/falserverless/app/layer2.jpg","content_type":"image/jpeg"}
                ]}
                """)!.AsObject())).Envelope;
                Assert.Equal(new[] { "image", "layer_1", "layer_2" }, mapped.Artifacts.Select(a => a.Role));
                Assert.Equal(new[] { "image/png", "image/webp", "image/jpeg" }, mapped.Artifacts.Select(a => a.DeclaredMimeType));
                Assert.Equal(new[]
                {
                    "https://v3.fal.media/files/b/layer0.png",
                    "https://fal.media/files/b/layer1.webp",
                    "https://storage.googleapis.com/falserverless/app/layer2.jpg"
                }, mapped.Artifacts.Select(a => ((RemoteArtifactBody)a.Body).Url.ToString()));
            }

            // 2. Direct array string URL (url_pointer == collection_pointer + "/0") + root mime_pointer
            using (var f = new CatalogFiles())
            {
                var r = f.Operation["result"]!.AsObject();
                r["collection_pointer"] = "/images";
                r["cardinality"] = 1;
                r["url_pointer"] = "/images/0";
                r["mime_pointer"] = "/format";
                f.Save();
                var binding = FalModelNormalizerTests.Binding(f);
                var adapter = new FalAdapterRegistry().Resolve(binding.AdapterId, 1);
                var mapped = Assert.IsType<SuccessResultOutcome>(adapter.MapResult(binding, JsonNode.Parse("""
                {"images":["https://v3.fal.media/files/x/out.png"],"format":"image/gif"}
                """)!.AsObject())).Envelope;
                var single = Assert.Single(mapped.Artifacts);
                Assert.Equal("image", single.Role);
                Assert.Equal("image/gif", single.DeclaredMimeType);
            }

            // 3. Single-item video collection keeps "video" role
            using (var f = new CatalogFiles(CatalogFiles.VideoJson))
            {
                var r = f.Operation["result"]!.AsObject();
                r["collection_pointer"] = "/videos";
                r["cardinality"] = 1;
                r["url_pointer"] = "/videos/0/url";
                r["mime_pointer"] = "/videos/0/content_type";
                f.Save();
                var binding = FalModelNormalizerTests.Binding(f);
                var adapter = new FalAdapterRegistry().Resolve(binding.AdapterId, 1);
                var mapped = Assert.IsType<SuccessResultOutcome>(adapter.MapResult(binding, JsonNode.Parse("""
                {"videos":[{"url":"https://fal.media/files/v/clip.mp4","content_type":"video/mp4"}]}
                """)!.AsObject())).Envelope;
                Assert.Equal("video", Assert.Single(mapped.Artifacts).Role);
            }

            // 4. Reject image/avif & untrusted result URLs
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("http://v3.fal.media/a.png")));
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://v3.fal.media:8443/a.png")));
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://user:pass@v3.fal.media/a.png")));
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://127.0.0.1/a.png")));
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://storage.googleapis.com/otherbucket/a.png")));
            Assert.False(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://evil.example.com/a.png")));
            Assert.True(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://fal.media/a.png")));
            Assert.True(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://v3b.fal.media/files/a.png")));
            Assert.True(FalPayloadMapper.IsAllowedFalResultUrl(new Uri("https://storage.googleapis.com/falserverless/model_outputs/a.png")));

            using (var f = new CatalogFiles())
            {
                var binding = FalModelNormalizerTests.Binding(f);
                var adapter = new FalAdapterRegistry().Resolve(binding.AdapterId, 1);
                Assert.IsType<FailedResultOutcome>(adapter.MapResult(binding, JsonNode.Parse("""{"images":[{"url":"https://fal.media/a.avif","content_type":"image/avif"}]}""")!.AsObject()));
                Assert.IsType<FailedResultOutcome>(adapter.MapResult(binding, JsonNode.Parse("""{"images":[{"url":"https://evil.example.com/a.png","content_type":"image/png"}]}""")!.AsObject()));
            }
        }

        [Theory]
        [InlineData(818, 647, "8K", false)]
        [InlineData(818, 647, "4K", true)]
        [InlineData(2048, 1024, "8K", false)]
        [InlineData(4096, 512, "8K", true)]
        [InlineData(2720, 1530, "8K", true)]
        public void Upsample_checks_source_tier_before_quote(int width, int height, string target, bool allowed)
        {
            var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
            var op = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3/upsample").Operations.Single();
            var source = MediaRef.ForArtifact(Guid.NewGuid(), "image");
            var request = new FalModelNormalizer().Normalize(op, new FalModelInput(
                new JsonObject { ["resolution"] = target }, media: new[] { new FalMediaInput("primary_image", 0, source) })).Request!;
            using var snapshot = FalMediaSnapshot.Capture(request, new Dictionary<MediaRef, ResolvedMedia>
                { [source] = new(MakePngWithHeaderDimensions(width, height), "image/png") }, new VideoPreparationResources());
            var result = new FalQuoteService().Estimate(request, snapshot);
            Assert.Equal(allowed, result.Success);
            if (!allowed) Assert.Contains("2K first", result.Error!.Message);
        }

        [Fact]
        public void Normalizer_enforces_min_length_non_whitespace_promptless_upsample_omit_when_and_transparent_jpeg()
        {
            var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
            var byId = catalog.Definitions.ToDictionary(d => d.ModelId, StringComparer.Ordinal);
            var mr = MediaRef.ForArtifact(Guid.NewGuid(), "image");

            // segment: prompt has min_length: 1 -> whitespace rejected
            var segmentOp = byId["google/nano-banana-3/segment"].Operations.Single();
            var wsSegment = new FalModelNormalizer().Normalize(segmentOp, new FalModelInput(
                new JsonObject { ["prompt"] = "     " }, media: new[] { new FalMediaInput("primary_image", 0, mr) }));
            Assert.False(wsSegment.Success);
            Assert.Contains(wsSegment.Errors, e => e.Field == "request.prompt");

            // legacy binding without min_length keeps whitespace undisturbed
            using (var f = new CatalogFiles())
            {
                var binding = FalModelNormalizerTests.Binding(f);
                var wsLegacy = new FalModelNormalizer().Normalize(binding, new FalModelInput(new JsonObject { ["prompt"] = "   " }));
                Assert.True(wsLegacy.Success);
            }

            // upsample: promptless passes; explicit prompt rejected
            var upsampleOp = byId["google/nano-banana-3/upsample"].Operations.Single();
            var upOk = new FalModelNormalizer().Normalize(upsampleOp, new FalModelInput(
                new JsonObject { ["resolution"] = "4K" }, media: new[] { new FalMediaInput("primary_image", 0, mr) }));
            Assert.True(upOk.Success);
            var upWithPrompt = new FalModelNormalizer().Normalize(upsampleOp, new FalModelInput(
                new JsonObject { ["resolution"] = "4K", ["prompt"] = "upscale" }, media: new[] { new FalMediaInput("primary_image", 0, mr) }));
            Assert.False(upWithPrompt.Success);
            Assert.Contains(upWithPrompt.Errors, e => e.Field == "request.prompt");

            // dense-perception: explicit target rejected when task=metric_depth, empty default permitted
            var dpOp = byId["google/nano-banana-3/dense-perception"].Operations.Single();
            var dpDefaultTarget = new FalModelNormalizer().Normalize(dpOp, new FalModelInput(
                new JsonObject { ["resolution"] = "2K" },
                new JsonObject { ["task"] = "metric_depth" },
                media: new[] { new FalMediaInput("primary_image", 0, mr) }));
            Assert.True(dpDefaultTarget.Success);
            var dpExplicitTarget = new FalModelNormalizer().Normalize(dpOp, new FalModelInput(
                new JsonObject { ["resolution"] = "2K" },
                new JsonObject { ["task"] = "metric_depth", ["target"] = "car" },
                media: new[] { new FalMediaInput("primary_image", 0, mr) }));
            Assert.False(dpExplicitTarget.Success);
            Assert.Contains(dpExplicitTarget.Errors, e => e.Field == "options.target");

            // nano-banana-3: transparent + jpeg rejected
            var nb3Op = byId["google/nano-banana-3"].Operations.First(o => o.OperationId == "text_to_image");
            var transparentJpeg = new FalModelNormalizer().Normalize(nb3Op, new FalModelInput(
                new JsonObject { ["prompt"] = "glass pavilion" },
                new JsonObject { ["background"] = "transparent", ["output_format"] = "jpeg" },
                operationId: "text_to_image"));
            Assert.False(transparentJpeg.Success);
        }

        // ─── 2. Materializer, FalApiClient Transport & ImageDimensionValidator ──

        [Fact]
        public void Image_dimension_validator_bounds_png_jpeg_gif_and_webp()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook-dim-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string Write(string name, byte[] bytes)
                {
                    var p = Path.Combine(dir, name);
                    File.WriteAllBytes(p, bytes);
                    return p;
                }

                // 22528x2816 and 2816x22528 (~63.4M px <= 75M px single, <= 24576 edge) pass single output limit
                Assert.True(ImageDimensionValidator.TryValidateFile(
                    Write("wide.png", MakePngWithHeaderDimensions(22528, 2816)),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out var wideDim, out _));
                Assert.Equal(22528, wideDim.Width);
                Assert.True(ImageDimensionValidator.TryValidateFile(
                    Write("tall.png", MakePngWithHeaderDimensions(2816, 22528)),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));

                // Edge > 24576 rejected
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("edge.png", MakePngWithHeaderDimensions(24577, 1)),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));

                // Single > 75M px rejected (10000 x 8000 = 80M)
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("area_single.png", MakePngWithHeaderDimensions(10000, 8000)),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));

                // Layer > 25M px rejected (5000 x 5001)
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("area_layer.png", MakePngWithHeaderDimensions(5000, 5001)),
                    "image/png", ImageDimensionValidator.MaxLayerPixelArea, out _, out _));

                // Truncated PNG (24-byte header only or missing IDAT/IEND) & bad IHDR CRC rejected (P2-11)
                var valid = MakePngWithHeaderDimensions(64, 64);
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("trunc24.png", valid.Take(24).ToArray()),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("no_iend.png", valid.Take(valid.Length - 12).ToArray()),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));
                var badCrc = (byte[])valid.Clone();
                badCrc[30] ^= 0xFF;
                Assert.False(ImageDimensionValidator.TryValidateFile(
                    Write("badcrc.png", badCrc),
                    "image/png", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));

                // Real JPEG, GIF, and VP8 WebP headers pass
                Assert.True(ImageDimensionValidator.TryValidateFile(
                    Write("a.jpg", MakeRealJpeg(32, 24)), "image/jpeg", ImageDimensionValidator.MaxSingleOutputPixelArea, out var jpgDim, out _));
                Assert.Equal(32, jpgDim.Width);
                Assert.True(ImageDimensionValidator.TryValidateFile(
                    Write("a.gif", MakeRealGif(16, 12)), "image/gif", ImageDimensionValidator.MaxSingleOutputPixelArea, out var gifDim, out _));
                Assert.Equal(16, gifDim.Width);
                Assert.True(ImageDimensionValidator.TryValidateFile(
                    Write("a.webp", MakeLossyWebp(40, 20)), "image/webp", ImageDimensionValidator.MaxSingleOutputPixelArea, out var webpDim, out _));
                Assert.Equal(new ValidatedImageDimensions(40, 20), webpDim);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task Materializer_enforces_legacy_vs_configured_caps_midstream_abort_redirects_and_stalled_timeout()
        {
            Assert.Equal(25L * 1024 * 1024, ImageArtifactMaterializer.MaxGeneratedImageBytes);
            Assert.Equal(150L * 1024 * 1024, ImageArtifactMaterializer.MaxConfiguredImageBytes);
            Assert.Equal(256L * 1024 * 1024, ImageJobManager.MaxConfiguredOutputAggregateBytes);

            var dir = Path.Combine(Path.GetTempPath(), "rook-mat-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var authSeen = false;
                var hopHandler = new TestHttpHandler((req, ct) =>
                {
                    if (req.Headers.Authorization != null) authSeen = true;
                    var seg = req.RequestUri!.AbsolutePath;
                    if (seg == "/hop0") return Task.FromResult(Redirect("https://v3.fal.media/hop1"));
                    if (seg == "/hop1") return Task.FromResult(Redirect("https://v3.fal.media/hop2"));
                    if (seg == "/hop2") return Task.FromResult(Redirect("https://v3.fal.media/hop3"));
                    if (seg == "/hop3") return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                    if (seg == "/hop-over") return Task.FromResult(Redirect("https://v3.fal.media/hop0"));
                    if (seg == "/hop-evil") return Task.FromResult(Redirect("https://evil.example.com/payload.png"));
                    if (seg == "/exact")
                    {
                        var exact = new byte[4096];
                        FalMediaPreparationTests.ValidPng.CopyTo(exact, 0);
                        return Task.FromResult(BinaryOk(exact, "image/png"));
                    }
                    if (seg == "/over")
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new ChunkedStream(1024, 10))
                            {
                                Headers = { ContentType = new MediaTypeHeaderValue("image/png") }
                            }
                        });
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                });

                var materializer = new ImageArtifactMaterializer(hopHandler);

                // 3 hops OK, no Auth leaked
                var dest3 = Path.Combine(dir, "hop3.png");
                var ok3 = await materializer.MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/hop0"),
                    dest3, 4096, CancellationToken.None);
                Assert.True(ok3.Success, ok3.Error?.Message);
                Assert.False(authSeen);

                // 4th hop rejected
                var fail4 = await materializer.MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/hop-over"),
                    Path.Combine(dir, "hop4.png"), 4096, CancellationToken.None);
                Assert.False(fail4.Success);

                // Disallowed redirect target rejected
                var failEvil = await materializer.MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/hop-evil"),
                    Path.Combine(dir, "hopevil.png"), 4096, CancellationToken.None);
                Assert.False(failEvil.Success);

                // Exact cap succeeds; chunked >cap fails mid-stream & deletes partial file
                var okExact = await materializer.MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/exact"),
                    Path.Combine(dir, "exact.png"), 4096, CancellationToken.None);
                Assert.True(okExact.Success);
                Assert.Equal(4096, okExact.ByteLength);

                var failOverPath = Path.Combine(dir, "over.png");
                var failOver = await materializer.MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/over"),
                    failOverPath, 4096, CancellationToken.None);
                Assert.False(failOver.Success);
                Assert.False(File.Exists(failOverPath));

                // Stalled body hits download timeout, disposes stream & returns Retryable DependencyUnavailable
                var stallStream = new TrackingStallStream();
                var stallHandler = new TestHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(stallStream) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } }
                }));
                var stallRes = await new ImageArtifactMaterializer(stallHandler).MaterializeConfiguredToFileAsync(
                    RemoteArtifact("https://fal.media/stall.png"),
                    Path.Combine(dir, "stall.png"), 4096, CancellationToken.None, downloadTimeout: TimeSpan.FromMilliseconds(80));
                Assert.False(stallRes.Success);
                Assert.True(stallRes.Error!.Retryable);
                Assert.True(stallStream.Disposed);
            }
            finally { Directory.Delete(dir, true); }
        }

        [Fact]
        public async Task FalApiClient_enforces_4mib_cap_and_recovers_after_stalled_status_body()
        {
            Assert.Equal(4 * 1024 * 1024, FalApiClient.MaxLifecycleJsonBytes);

            int attempts = 0;
            var handler = new TestHttpHandler((req, ct) =>
            {
                var path = req.RequestUri!.AbsolutePath;
                if (path == "/oversize-err")
                {
                    return Task.FromResult(new HttpResponseMessage((HttpStatusCode)422)
                    {
                        Content = new StreamContent(new ChunkedStream(1024 * 1024, 5)) // 5 MiB > 4 MiB
                    });
                }
                if (path == "/status")
                {
                    int n = Interlocked.Increment(ref attempts);
                    if (n == 1)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StreamContent(new StallingStream())
                        });
                    }
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"status\":\"COMPLETED\"}")
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            });

            using var http = new HttpClient(handler);
            var client = new FalApiClient(http);

            await Assert.ThrowsAsync<InvalidDataException>(() => client.SendAsync(
                "test-key", HttpMethod.Get, new Uri("https://queue.fal.run/oversize-err"),
                null, TimeSpan.FromSeconds(5), CancellationToken.None));

            // Attempt 1 stalls after headers arrive -> times out cleanly
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(
                "test-key", HttpMethod.Get, new Uri("https://queue.fal.run/status"),
                null, TimeSpan.FromMilliseconds(80), CancellationToken.None));

            // Attempt 2 on same handle succeeds
            var second = await client.SendAsync(
                "test-key", HttpMethod.Get, new Uri("https://queue.fal.run/status"),
                null, TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(200, second.StatusCode);
            Assert.Equal("COMPLETED", JsonNode.Parse(second.Body)!["status"]!.GetValue<string>());
        }

        // ─── 3. Layer Count, Polling Retries, Coordinated Cancel & Leases ─────

        [Fact]
        public async Task Layer_decomposition_count_validation_and_mismatched_dimensions_fail_before_publish()
        {
            var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
            var layerModel = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3/layer-decomposition");
            var mr = MediaRef.ForArtifact(Guid.NewGuid(), "image");

            async Task<(ImageJobStatusResult status, ArtifactStore store, string root)> RunWithLayerResponseAsync(
                int? requestedNumLayers,
                Func<int, byte[]> layerBytesForIndex,
                int returnedLayerCount)
            {
                var root = Path.Combine(Path.GetTempPath(), "rook-layer-run-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                int downloads = 0;
                var handler = new TestHttpHandler((req, _) =>
                {
                    if (req.RequestUri!.Host == "rest.fal.ai")
                        return Task.FromResult(JsonOk("{\"upload_url\":\"https://upload.fal.media/u\",\"file_url\":\"https://v3.fal.media/files/src.png\"}"));
                    if (req.Method == HttpMethod.Put && req.RequestUri.Host == "upload.fal.media")
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(JsonOk("{\"request_id\":\"req-1\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/req-1/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/req-1\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/req-1/cancel\"}"));
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    if (req.RequestUri!.Host == "fal.media")
                    {
                        Interlocked.Increment(ref downloads);
                        var file = Path.GetFileNameWithoutExtension(req.RequestUri.AbsolutePath);
                        int idx = int.Parse(file.Substring("layer".Length));
                        return Task.FromResult(BinaryOk(layerBytesForIndex(idx), "image/png"));
                    }
                    var layers = new JsonArray();
                    for (int i = 0; i < returnedLayerCount; i++)
                        layers.Add(new JsonObject { ["url"] = $"https://fal.media/files/layer{i}.png", ["content_type"] = "image/png" });
                    return Task.FromResult(JsonOk(new JsonObject { ["layers"] = layers }.ToJsonString()));
                });
                using var http = new HttpClient(handler);
                var exec = new FalConfiguredExecutor(new FalApiClient(http), () => "test-key");
                var registry = new DefaultImageProviderRegistry(new[]
                {
                    new ConfiguredFalImageRegistration(layerModel, exec, new FalAdapterRegistry(), new StubPricing())
                });
                using var manager = new ImageJobManager(registry, store, null, null, TimeSpan.FromMilliseconds(10), 2,
                    new ImageArtifactMaterializer(handler), null, new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl")));

                var optJson = requestedNumLayers.HasValue ? new JsonObject { ["num_layers"] = requestedNumLayers.Value } : new JsonObject();
                var input = new FalModelInput(new JsonObject { ["resolution"] = "2K" }, optJson,
                    "image_to_image", new[] { new FalMediaInput("primary_image", 0, mr) });
                var norm = new FalModelNormalizer().Normalize(layerModel.Operations.Single(), input).Request!;
                var resolved = new Dictionary<MediaRef, ResolvedMedia> { [mr] = new(FalMediaPreparationTests.ValidPng, "image/png") };
                using var mediaSnap = FalMediaSnapshot.Capture(norm, resolved, new VideoPreparationResources());
                var quote = new FalQuoteService().Estimate(norm, mediaSnap).Quote!;
                var submit = await manager.SubmitAsync(new ImageJobStartRequest(
                    new ImageGenerationRequest(layerModel.ModelId, "", "2K", "auto", 1, new[] { mr }, new FalModelOptions(input, "image_to_image")),
                    resolved, Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: mediaSnap,
                    configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                Assert.Null(submit.Error);
                var status = await WaitTerminal(manager, submit.JobId!.Value);
                if (returnedLayerCount == 4 && requestedNumLayers == 6)
                    Assert.Equal(0, downloads);
                return (status, store, root);
            }

            var (st4, store4, r4) = await RunWithLayerResponseAsync(null, _ => FalMediaPreparationTests.ValidPng, 4);
            try
            {
                Assert.Equal(ImageJobState.Complete, st4.State);
                Assert.Equal(new[] { "image", "layer_1", "layer_2", "layer_3" }, store4.Get(st4.ResultArtifactId!.Value)!.Files.Select(f => f.Role));
            }
            finally { Directory.Delete(r4, true); }

            var (st6, store6, r6) = await RunWithLayerResponseAsync(6, _ => FalMediaPreparationTests.ValidPng, 6);
            try
            {
                Assert.Equal(ImageJobState.Complete, st6.State);
                Assert.Equal(6, store6.Get(st6.ResultArtifactId!.Value)!.Files.Count);
            }
            finally { Directory.Delete(r6, true); }

            var (stMismatch, storeMismatch, rm) = await RunWithLayerResponseAsync(6, _ => FalMediaPreparationTests.ValidPng, 4);
            try
            {
                Assert.Equal(ImageJobState.Error, stMismatch.State);
                Assert.Empty(storeMismatch.List());
            }
            finally { Directory.Delete(rm, true); }

            var (stDimMismatch, storeDimMismatch, rdm) = await RunWithLayerResponseAsync(3, idx => MakePngWithHeaderDimensions(idx == 0 ? 64 : 128, 64), 3);
            try
            {
                Assert.Equal(ImageJobState.Error, stDimMismatch.State);
                Assert.Empty(storeDimMismatch.List());
            }
            finally { Directory.Delete(rdm, true); }
        }

        [Fact]
        public async Task Status_polling_recovers_from_transient_retryable_errors_without_killing_job()
        {
            var root = Path.Combine(Path.GetTempPath(), "rook-retry-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                using var f = new CatalogFiles(CatalogFiles.ImageJson);
                f.Operation["invocation"] = "queue";
                f.Operation["lifecycle_root"] = "fal-ai/synthetic";
                f.Save();
                var model = f.Compile().Catalog!.Definitions.Single();
                int posts = 0, pollCount = 0;
                var handler = new TestHttpHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                    {
                        Interlocked.Increment(ref posts);
                        return Task.FromResult(JsonOk("{\"request_id\":\"id1\",\"status_url\":\"https://queue.fal.run/fal-ai/synthetic/requests/id1/status\",\"response_url\":\"https://queue.fal.run/fal-ai/synthetic/requests/id1\",\"cancel_url\":\"https://queue.fal.run/fal-ai/synthetic/requests/id1/cancel\"}"));
                    }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                    {
                        int n = Interlocked.Increment(ref pollCount);
                        if (n <= 2)
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"detail\":\"busy\"}") });
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    }
                    if (req.RequestUri.Host == "fal.media")
                        return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                    return Task.FromResult(JsonOk("{\"images\":[{\"url\":\"https://fal.media/ok.png\",\"content_type\":\"image/png\"}]}"));
                });
                using var http = new HttpClient(handler);
                var exec = new FalConfiguredExecutor(new FalApiClient(http), () => "key");
                var registry = new DefaultImageProviderRegistry(new[]
                {
                    new ConfiguredFalImageRegistration(model, exec, new FalAdapterRegistry(), new StubPricing())
                });
                using var mgr = new ImageJobManager(registry, store, null, null, TimeSpan.FromMilliseconds(10), 2,
                    new ImageArtifactMaterializer(handler), null, new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl")));
                var norm = new FalModelNormalizer().Normalize(model.Operations.Single(), new FalModelInput(new JsonObject { ["prompt"] = "p" })).Request!;
                using var media = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var q = new FalQuoteService().Estimate(norm, media).Quote!;
                var sub = await mgr.SubmitAsync(new ImageJobStartRequest(
                    new ImageGenerationRequest(model.ModelId, "p", "1K", "1:1", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                    new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: media,
                    configuredConfirmation: new FalSubmitConfirmation(q.Fingerprint, q.MaximumEstimatedCostUsd)), CancellationToken.None);
                var terminal = await WaitTerminal(mgr, sub.JobId!.Value);
                Assert.Equal(ImageJobState.Complete, terminal.State);
                Assert.Equal(1, posts);
                Assert.Equal(3, pollCount);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Multi_instance_leases_and_jsonl_locking_protect_live_jobs_and_defer_cross_instance_stop()
        {
            var root = Path.Combine(Path.GetTempPath(), "rook-lease-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var ledgerPath = Path.Combine(root, "image-jobs.jsonl");
                var store1 = new ArtifactStore(Path.Combine(root, "artifacts"));
                var store2 = new ArtifactStore(Path.Combine(root, "artifacts"));
                using var entered = new ManualResetEventSlim();
                using var release = new ManualResetEventSlim();
                var provider1 = new FakeImageProvider
                {
                    OnSubmit = (_, _) =>
                    {
                        entered.Set();
                        release.Wait(5000);
                        return FakeImageProvider.Queued("live-1");
                    }
                };
                var reg1 = new DefaultImageProviderRegistry(new[] { new SimpleImageReg(provider1, "fake", "m1") });
                var reg2 = new DefaultImageProviderRegistry(new[] { new SimpleImageReg(new FakeImageProvider(), "fake", "m1") });

                // Simultaneous appends on two independent ledgers succeed without IOException sharing violations
                var ledgerA = new JsonlImageJobLedger(ledgerPath);
                var ledgerB = new JsonlImageJobLedger(ledgerPath);
                await Task.WhenAll(
                    Enumerable.Range(0, 10).Select(i => Task.Run(() =>
                        (i % 2 == 0 ? ledgerA : ledgerB).Append(new ImageJobLedgerRecord(
                            ImageJobLedgerRecordFactory.CurrentSchemaVersion, Guid.NewGuid(), "fake", "m1", null,
                            ImageJobState.Complete, Guid.NewGuid(), null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)))));
                Assert.Equal(10, ledgerA.ReadAll().Records.Count);

                using (var mgr1 = new ImageJobManager(reg1, store1, null, null, TimeSpan.FromMilliseconds(10), 1,
                    new ImageArtifactMaterializer(), null, new JsonlImageJobLedger(ledgerPath)))
                {
                    var req = new ImageGenerationRequest("m1", "test", "1K", "1:1", 1, Array.Empty<MediaRef>(), new GeminiImageOptions());
                    var job1 = await mgr1.SubmitAsync(new ImageJobStartRequest(req, new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>()), CancellationToken.None);
                    Assert.True(entered.Wait(5000));
                    var job2 = await mgr1.SubmitAsync(new ImageJobStartRequest(req, new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>()), CancellationToken.None);

                    using (var mgr2 = new ImageJobManager(reg2, store2, null, null, TimeSpan.FromMilliseconds(10), 1,
                        new ImageArtifactMaterializer(), null, new JsonlImageJobLedger(ledgerPath)))
                    {
                        mgr2.ReconcileInterruptedJobs();
                        var s1 = await mgr2.GetStatusAsync(job1.JobId!.Value, CancellationToken.None);
                        var s2 = await mgr2.GetStatusAsync(job2.JobId!.Value, CancellationToken.None);
                        Assert.NotEqual(ImageJobState.Interrupted, s1.State);
                        Assert.Equal(ImageJobState.Queued, s2.State);

                        var cancelFromPeer = await mgr2.CancelAsync(job1.JobId.Value, CancellationToken.None);
                        Assert.NotNull(cancelFromPeer.Error);
                        Assert.Contains("another running Rhino instance", cancelFromPeer.Error!.Message);
                    }

                    release.Set();
                    await WaitTerminal(mgr1, job1.JobId.Value);
                    await WaitTerminal(mgr1, job2.JobId.Value);
                }

                // Unfinished job with NO live lease -> restart marks Interrupted with 0 POSTs
                var orphanId = Guid.NewGuid();
                new JsonlImageJobLedger(ledgerPath).Append(new ImageJobLedgerRecord(
                    ImageJobLedgerRecordFactory.CurrentSchemaVersion, orphanId, "fake", "m1", "remote-orphan",
                    ImageJobState.Polling, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                int postsAfterRestart = 0;
                var regAfter = new DefaultImageProviderRegistry(new[]
                {
                    new SimpleImageReg(new FakeImageProvider { OnSubmit = (_, _) => { Interlocked.Increment(ref postsAfterRestart); return FakeImageProvider.Queued("nope"); } }, "fake", "m1")
                });
                using var mgrRestart = new ImageJobManager(regAfter, new ArtifactStore(Path.Combine(root, "artifacts")), null, null, null, 2,
                    new ImageArtifactMaterializer(), null, new JsonlImageJobLedger(ledgerPath));
                mgrRestart.ReconcileInterruptedJobs();
                Assert.Equal(0, postsAfterRestart);
                var orphanStatus = await mgrRestart.GetStatusAsync(orphanId, CancellationToken.None);
                Assert.Equal(ImageJobState.Interrupted, orphanStatus.State);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void Deadline_eligibility_StopError_and_fal_submission_unknown_precedence()
        {
            Assert.Equal(TimeSpan.FromMinutes(10), ImageJobManager.ConfiguredQueueExecutionDeadline);
            Assert.Equal(TimeSpan.FromSeconds(180), ImageJobManager.ExecutionDeadline);
            Assert.True(ImageRoutingCodec.IsAffected("fal", FalImageCapabilities.NanoBanana2));
            Assert.False(ImageRoutingCodec.IsAffected("openai", "gpt-image-1"));

            var stopErrorMethod = typeof(ImageJobManager).GetMethod("StopError", BindingFlags.Static | BindingFlags.NonPublic)!;
            var configuredSnapshot = FalExecutionSnapshotTests.Snapshot().WithDispatchState("unknown", null);
            var unknownErr = (GenerationError)stopErrorMethod.Invoke(null, new object?[] { null })!;
            Assert.Equal(GenerationErrorCode.Cancelled, unknownErr.Code);
            Assert.True(configuredSnapshot.OutcomeUnknown);
        }

        // ─── 4. Ownership, Visibility, Tombstones, Media Resolver & Native Compaction ───

        [Fact]
        public async Task Visibility_tombstone_sweep_and_missing_layer_guard_are_enforced_across_all_consumers()
        {
            var root = Path.Combine(Path.GetTempPath(), "rook-vis-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var ledgerPath = Path.Combine(root, "jobs.jsonl");
                var ledger = new JsonlImageJobLedger(ledgerPath);
                var registry = new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>());

                var jobId = Guid.NewGuid();
                var stg = Path.Combine(root, "stg");
                Directory.CreateDirectory(stg);
                var p0 = Path.Combine(stg, "image.png");
                var p1 = Path.Combine(stg, "layer_1.png");
                File.WriteAllBytes(p0, FalMediaPreparationTests.ValidPng);
                File.WriteAllBytes(p1, FalMediaPreparationTests.ValidPng);
                var artifact = store.CreateFromFiles(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobFileInput("image", p0, "png"), new BlobFileInput("layer_1", p1, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["prompt"] = "test", ["image_job_id"] = jobId.ToString("D") },
                    ownerJobId: jobId);

                var orphan = store.CreateFromFiles(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobFileInput("image", WriteCopy(stg, "o.png"), "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = Guid.NewGuid().ToString("D") },
                    ownerJobId: Guid.NewGuid());
                var jobTmpDir = Path.Combine(store.Root, DateTime.UtcNow.ToString("yyyy-MM-dd"), $"{Guid.NewGuid():D}.job-{Guid.NewGuid():D}.tmp");
                Directory.CreateDirectory(jobTmpDir);
                File.WriteAllText(Path.Combine(jobTmpDir, "partial.bin"), "x");
                var legacyTmpDir = Path.Combine(store.Root, DateTime.UtcNow.ToString("yyyy-MM-dd"), Guid.NewGuid().ToString("D") + ".tmp");
                Directory.CreateDirectory(legacyTmpDir);
                File.WriteAllText(Path.Combine(legacyTmpDir, "video.bin"), "x");

                using (var mgr = new ImageJobManager(registry, store, null, null, null, 2, null, null, ledger))
                {
                    var vision = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                        imageArtifactIsVisible: mgr.IsArtifactVisible);
                    Assert.False(mgr.IsArtifactVisible(artifact));
                    Assert.Empty(ListIds(vision.DispatchOffUi("{\"op\":\"list_artifacts\"}")));
                    Assert.False(vision.DispatchOffUi(JsonSerializer.Serialize(new { op = "get_artifact", artifact_id = artifact.Id.ToString("D") })).Success);
                    var resolvedMissing = await new ArtifactImageMediaResolver(
                        store, VisionHandler.MaxConfiguredInputImageBytes, VisionHandler.MaxConfiguredAggregateImageBytes,
                        false, mgr.IsArtifactVisible).ResolveAllAsync(
                        new[] { MediaRef.ForArtifact(artifact.Id, "image") }, CancellationToken.None);
                    Assert.False(resolvedMissing.Success);
                }

                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, jobId, "fal",
                    "google/nano-banana-3/layer-decomposition", null, ImageJobState.Complete, artifact.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                using (var mgr = new ImageJobManager(registry, store, null, null, null, 2, null, null, ledger))
                {
                    mgr.ReconcileInterruptedJobs();
                    Assert.Null(store.Get(orphan.Id));
                    Assert.False(Directory.Exists(jobTmpDir));
                    Assert.True(Directory.Exists(legacyTmpDir)); // P1-2: unmarked non-job *.tmp is preserved
                    Assert.True(mgr.IsArtifactVisible(artifact));

                    var vision = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                        imageArtifactIsVisible: mgr.IsArtifactVisible);
                    Assert.Contains(artifact.Id.ToString("D"), ListIds(vision.DispatchOffUi("{\"op\":\"list_artifacts\"}")));
                    var getResp = vision.DispatchOffUi(JsonSerializer.Serialize(new { op = "get_artifact", artifact_id = artifact.Id.ToString("D") }));
                    Assert.True(getResp.Success);
                    var filesArr = JsonNode.Parse(JsonSerializer.Serialize(getResp.Data))!["files"]!.AsArray();
                    Assert.True(filesArr[0]!["size_bytes"]!.GetValue<long>() > 0);

                    var layer1Path = store.GetBlobAbsolutePath(artifact.Id, "layer_1")!;
                    using (new FileStream(layer1Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        var del = vision.DispatchOffUi(JsonSerializer.Serialize(new { op = "delete_artifact", artifact_id = artifact.Id.ToString("D") }));
                        Assert.False(del.Success);
                        Assert.True(store.HasDeletingMarker(artifact.Id));
                        Assert.Empty(ListIds(vision.DispatchOffUi("{\"op\":\"list_artifacts\"}")));
                        Assert.False(mgr.IsArtifactVisible(artifact));
                        var fetched = await mgr.FetchResultAsync(jobId, CancellationToken.None);
                        Assert.NotNull(fetched.Error);
                    }

                    mgr.ReconcileInterruptedJobs();
                    Assert.Null(store.Get(artifact.Id));
                }

                var brokenJobId = Guid.NewGuid();
                var brokenArt = store.CreateFromFiles(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobFileInput("image", WriteCopy(stg, "b0.png"), "png"), new BlobFileInput("layer_1", WriteCopy(stg, "b1.png"), "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = brokenJobId.ToString("D") }, ownerJobId: brokenJobId);
                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, brokenJobId, "fal",
                    "google/nano-banana-3/layer-decomposition", null, ImageJobState.Complete, brokenArt.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                File.Delete(store.GetBlobAbsolutePath(brokenArt.Id, "layer_1")!);
                using (var mgr = new ImageJobManager(registry, store, null, null, null, 2, null, null, ledger))
                {
                    Assert.False(mgr.IsArtifactVisible(brokenArt));
                    Assert.NotNull((await mgr.FetchResultAsync(brokenJobId, CancellationToken.None)).Error);
                    Assert.False((await new ArtifactImageMediaResolver(
                        store, VisionHandler.MaxConfiguredInputImageBytes, VisionHandler.MaxConfiguredAggregateImageBytes,
                        false, mgr.IsArtifactVisible)
                        .ResolveAllAsync(new[] { MediaRef.ForArtifact(brokenArt.Id, "image") }, CancellationToken.None)).Success);
                }
            }
            finally { Directory.Delete(root, true); }

            static string WriteCopy(string d, string n)
            {
                var p = Path.Combine(d, n);
                File.WriteAllBytes(p, FalMediaPreparationTests.ValidPng);
                return p;
            }
            static IReadOnlyList<string> ListIds(ApiResponse resp) =>
                JsonNode.Parse(JsonSerializer.Serialize(resp.Data))!["artifacts"]!.AsArray()
                    .Select(a => a!["artifact_id"]!.GetValue<string>()).ToArray();
        }

        [Fact]
        public async Task Configured_input_media_allows_30mb_single_64mb_aggregate_and_native_50x8k_history_fits_under_1mb()
        {
            Assert.Equal(30L * 1024 * 1024, VisionHandler.MaxConfiguredInputImageBytes);
            Assert.Equal(64L * 1024 * 1024, VisionHandler.MaxConfiguredAggregateImageBytes);

            var root = Path.Combine(Path.GetTempPath(), "rook-handler-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
                var secrets = new TestSecrets();
                secrets.SetSecret(GenerationSecretKeys.FalApiKey, "test-fal-key");
                var registry = new DefaultImageProviderRegistry(
                    VisionProviderRegistrations.CreateImageRegistrations(
                        () => null, () => "test-fal-key", () => null, catalog: catalog,
                        configuredExecutor: new FalConfiguredExecutor(new FalApiClient(new HttpClient()), () => "test-fal-key")),
                    catalog);
                using var manager = new ImageJobManager(registry, store, null, null, null, 2,
                    new ImageArtifactMaterializer(), null, new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl")));
                var vision = new VisionHandler(store, secrets, new PromptEnhancer(), new ViewportHandler(), registry, null);
                var opHandler = new ImageJobOpHandler(manager, vision, new VideoPreparationResources());

                var big12 = new byte[12 * 1024 * 1024];
                FalMediaPreparationTests.ValidPng.CopyTo(big12, 0);
                var big31 = new byte[31 * 1024 * 1024];
                FalMediaPreparationTests.ValidPng.CopyTo(big31, 0);
                var art12 = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png"), new BlobInput("layer_1", big12, "png") });
                var art12b = store.Create(VisionHandler.ArtifactKindGeneratedImage, new[] { new BlobInput("image", big12, "png") });
                var art31 = store.Create(VisionHandler.ArtifactKindGeneratedImage, new[] { new BlobInput("image", big31, "png") });

                var est12 = opHandler.DispatchOffUi(new JsonObject
                {
                    ["op"] = "image_estimate",
                    ["model"] = "google/nano-banana-3",
                    ["operation"] = "image_to_image",
                    ["prompt"] = "edit layer",
                    ["media"] = new JsonArray(new JsonObject
                    {
                        ["semantic_role"] = "primary_image",
                        ["artifact_id"] = art12.Id.ToString("D"),
                        ["artifact_role"] = "layer_1"
                    })
                }.ToJsonString());
                Assert.True(est12.Success, JsonSerializer.Serialize(est12.Data));

                var est31 = opHandler.DispatchOffUi(new JsonObject
                {
                    ["op"] = "image_estimate",
                    ["model"] = "google/nano-banana-3",
                    ["operation"] = "image_to_image",
                    ["prompt"] = "edit layer",
                    ["media"] = new JsonArray(new JsonObject
                    {
                        ["semantic_role"] = "primary_image",
                        ["artifact_id"] = art31.Id.ToString("D"),
                        ["artifact_role"] = "image"
                    })
                }.ToJsonString());
                Assert.False(est31.Success);

                var refs64 = new JsonArray(new JsonObject
                {
                    ["semantic_role"] = "primary_image",
                    ["artifact_id"] = art12.Id.ToString("D"),
                    ["artifact_role"] = "layer_1"
                });
                for (int i = 0; i < 6; i++)
                    refs64.Add(new JsonObject
                    {
                        ["semantic_role"] = "reference_image",
                        ["artifact_id"] = art12b.Id.ToString("D"),
                        ["artifact_role"] = "image"
                    });
                var estAgg = opHandler.DispatchOffUi(new JsonObject
                {
                    ["op"] = "image_estimate",
                    ["model"] = "google/nano-banana-3",
                    ["operation"] = "image_to_image",
                    ["prompt"] = "combine",
                    ["media"] = refs64
                }.ToJsonString());
                Assert.False(estAgg.Success);

                var bigPrompt = new string('P', 8000);
                var ledger = new JsonlImageJobLedger(Path.Combine(root, "native50.jsonl"));
                Guid sampleJobId = Guid.Empty;
                var editOp = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3").Operations.First(o => o.OperationId == "image_to_image");
                var inputRef = MediaRef.ForArtifact(art12.Id, "image");
                for (int i = 0; i < 50; i++)
                {
                    var jid = Guid.NewGuid();
                    if (i == 25) sampleJobId = jid;
                    var norm = new FalModelNormalizer().Normalize(editOp, new FalModelInput(
                        new JsonObject { ["prompt"] = bigPrompt },
                        null, "image_to_image",
                        new[] { new FalMediaInput("primary_image", 0, inputRef) })).Request!;
                    using var m = FalMediaSnapshot.Capture(norm,
                        new Dictionary<MediaRef, ResolvedMedia> { [inputRef] = new(FalMediaPreparationTests.ValidPng, "image/png") },
                        new VideoPreparationResources());
                    var snap = FalExecutionSnapshot.Create(norm, m).WithCancellation(
                        new FalCancellationSnapshot(true, "confirmed_cancelled", true));
                    ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, jid, "fal",
                        "google/nano-banana-3", null, ImageJobState.Cancelled, null, null,
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                        null, null, null,
                        FalExecutionSnapshotCodec.Deserialize(FalExecutionSnapshotCodec.Serialize(snap))));
                }

                using var nativeMgr = new ImageJobManager(registry, store, null, null, null, 2, null, null, ledger);
                var nativeOps = new ImageJobOpHandler(nativeMgr, vision, new VideoPreparationResources());
                var offUiCallback = typeof(NativeGhBridgeRegistrar).GetMethod("ExecuteOffUiApiResponseCallback",
                    BindingFlags.Static | BindingFlags.NonPublic)!;
                const int capacity = 1048576; // 1 MiB native GrasshopperProxyHandler buffer
                var buf = Marshal.AllocHGlobal(capacity);
                var lenPtr = Marshal.AllocHGlobal(4);
                var statusPtr = Marshal.AllocHGlobal(4);
                try
                {
                    Func<string, ApiResponse> dispatch = body => nativeOps.DispatchOffUi(body);
                    int listRc;
                    using (var worker = new BlockingTestWorker<object?>(_ => offUiCallback.Invoke(null,
                        new object?[] { buf, capacity, lenPtr, statusPtr, "{\"op\":\"image_jobs\",\"limit\":50}", dispatch, 30 })))
                        listRc = Assert.IsType<int>(await worker.Task);
                    Assert.Equal(0, listRc);
                    int listLen = Marshal.ReadInt32(lenPtr);
                    Assert.InRange(listLen, 100, capacity - 1);
                    var listBytes = new byte[listLen];
                    Marshal.Copy(buf, listBytes, 0, listLen);
                    var listJson = JsonNode.Parse(Encoding.UTF8.GetString(listBytes))!;
                    Assert.True(listJson["success"]!.GetValue<bool>());
                    Assert.True(listJson["data"]!["jobs"]!.AsArray().Count >= 40);

                    int stRc;
                    var statusReq = JsonSerializer.Serialize(new { op = "image_job_status", job_id = sampleJobId.ToString("D") });
                    using (var worker = new BlockingTestWorker<object?>(_ => offUiCallback.Invoke(null,
                        new object?[] { buf, capacity, lenPtr, statusPtr, statusReq, dispatch, 30 })))
                        stRc = Assert.IsType<int>(await worker.Task);
                    Assert.Equal(0, stRc);
                    var stBytes = new byte[Marshal.ReadInt32(lenPtr)];
                    Marshal.Copy(buf, stBytes, 0, stBytes.Length);
                    var stJson = JsonNode.Parse(Encoding.UTF8.GetString(stBytes))!;
                    var stExec = stJson["data"]!["configured_fal_execution"]!;
                    Assert.Equal(bigPrompt, stExec["effective_request"]!["prompt"]!.GetValue<string>());
                    Assert.Equal("confirmed_cancelled", stExec["cancellation"]!["remote_disposition"]!.GetValue<string>());
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                    Marshal.FreeHGlobal(lenPtr);
                    Marshal.FreeHGlobal(statusPtr);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Coordinated_cancel_issues_single_put_on_stop_race_and_rejects_mismatched_lifecycle_root()
        {
            var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
            var nb3 = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3");
            var t2iOp = nb3.Operations.First(o => o.OperationId == "text_to_image");

            // Mismatched lifecycle root in POST response fails with fal_submission_unknown disposition
            var badRootHandler = new TestHttpHandler((_, _) => Task.FromResult(JsonOk(
                "{\"request_id\":\"r1\",\"status_url\":\"https://queue.fal.run/other/model/requests/r1/status\",\"response_url\":\"https://queue.fal.run/other/model/requests/r1\",\"cancel_url\":\"https://queue.fal.run/other/model/requests/r1/cancel\"}")));
            using (var http = new HttpClient(badRootHandler))
            {
                var exec = new FalConfiguredExecutor(new FalApiClient(http), () => "test-key");
                var norm = new FalModelNormalizer().Normalize(t2iOp, new FalModelInput(new JsonObject { ["prompt"] = "pavilion" })).Request!;
                using var snap = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var observer = new FalDurableExecutionObserver((_, _) => { });
                var outcome = await exec.SubmitAsync(norm, snap, observer, CancellationToken.None);
                var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
                Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
            }

            // Coordinated single-PUT cleanup when Stop races Polling
            int putCount = 0;
            var pollEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pollRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceHandler = new TestHttpHandler(async (req, _) =>
            {
                if (req.Method == HttpMethod.Post)
                    return JsonOk("{\"request_id\":\"r2\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2/cancel\"}");
                if (req.Method == HttpMethod.Put)
                {
                    Interlocked.Increment(ref putCount);
                    return JsonOk("{\"status\":\"OK\"}");
                }
                pollEntered.TrySetResult(true);
                await pollRelease.Task;
                return JsonOk("{\"status\":\"IN_QUEUE\"}");
            });

            var root = Path.Combine(Path.GetTempPath(), "rook-single-put-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                using var http = new HttpClient(raceHandler);
                var exec = new FalConfiguredExecutor(new FalApiClient(http), () => "test-key");
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var reg = new DefaultImageProviderRegistry(new[]
                {
                    new ConfiguredFalImageRegistration(nb3, exec, new FalAdapterRegistry(), new StubPricing())
                });
                using var mgr = new ImageJobManager(reg, store, null, null, TimeSpan.FromMilliseconds(10), 2,
                    new ImageArtifactMaterializer(raceHandler), null, new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl")));
                var norm = new FalModelNormalizer().Normalize(t2iOp, new FalModelInput(new JsonObject { ["prompt"] = "pavilion" })).Request!;
                using var snap = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var quote = new FalQuoteService().Estimate(norm, snap).Quote!;
                var sub = await mgr.SubmitAsync(new ImageJobStartRequest(
                    new ImageGenerationRequest(nb3.ModelId, "pavilion", "2K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                    new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snap,
                    configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                Assert.Same(pollEntered.Task, await Task.WhenAny(pollEntered.Task, Task.Delay(5000)));
                var c1 = mgr.CancelAsync(sub.JobId!.Value, CancellationToken.None);
                var c2 = mgr.CancelAsync(sub.JobId.Value, CancellationToken.None);
                pollRelease.TrySetResult(true);
                var r1 = await c1;
                var r2 = await c2;
                await WaitTerminal(mgr, sub.JobId.Value);
                Assert.Equal(1, putCount);
                Assert.False(r1.ConfiguredCancellation?.Automatic ?? true);
                Assert.NotNull(r2.ConfiguredCancellation);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Astra_round1_regressions_stale_reconcile_cross_instance_stop_body_cancel_io_retry_and_legacy_visibility()
        {
            var root = Path.Combine(Path.GetTempPath(), "rook-astra1-reg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                // 1. P1-1 & P2-13: Stale-ledger sweep race in ReconcileInterruptedJobs + image_publication finalized
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var ledgerPath = Path.Combine(root, "jobs.jsonl");
                var matEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var matRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var job1Handler = new TestHttpHandler(async (req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return JsonOk("{\"request_id\":\"r1\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r1/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r1\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r1/cancel\"}");
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                        return JsonOk("{\"status\":\"COMPLETED\"}");
                    if (req.RequestUri!.Host == "fal.media")
                    {
                        matEntered.TrySetResult(true);
                        await matRelease.Task;
                        return BinaryOk(FalMediaPreparationTests.ValidPng, "image/png");
                    }
                    return JsonOk("{\"images\":[{\"url\":\"https://fal.media/files/out.png\",\"content_type\":\"image/png\"}]}");
                });
                var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
                var nb3 = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3");
                var t2iOp = nb3.Operations.First(o => o.OperationId == "text_to_image");
                using var http1 = new HttpClient(job1Handler);
                var exec1 = new FalConfiguredExecutor(new FalApiClient(http1), () => "test-key");
                var reg1 = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(nb3, exec1, new FalAdapterRegistry(), new StubPricing()) });
                using var mgrA = new ImageJobManager(reg1, store, null, null, TimeSpan.FromMilliseconds(10), 2,
                    new ImageArtifactMaterializer(job1Handler), null, new JsonlImageJobLedger(ledgerPath));
                var norm = new FalModelNormalizer().Normalize(t2iOp, new FalModelInput(new JsonObject { ["prompt"] = "pavilion" })).Request!;
                using var snap = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var quote = new FalQuoteService().Estimate(norm, snap).Quote!;
                var sub = await mgrA.SubmitAsync(new ImageJobStartRequest(
                    new ImageGenerationRequest(nb3.ModelId, "pavilion", "1K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                    new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snap,
                    configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                Assert.Same(matEntered.Task, await Task.WhenAny(matEntered.Task, Task.Delay(5000)));

                using (var mgrB = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null, new JsonlImageJobLedger(ledgerPath)))
                {
                    // Pause B right after snapshot read; let A finish & release lease; then B runs sweep!
                    mgrB.BeforeArtifactSweepForTests = () =>
                    {
                        matRelease.TrySetResult(true);
                        var terminal = WaitTerminal(mgrA, sub.JobId!.Value).GetAwaiter().GetResult();
                        Assert.Equal(ImageJobState.Complete, terminal.State);
                    };
                    mgrB.ReconcileInterruptedJobs();
                }
                var finalSt = await mgrA.GetStatusAsync(sub.JobId!.Value, CancellationToken.None);
                var completedArtifact = store.Get(finalSt.ResultArtifactId!.Value);
                Assert.NotNull(completedArtifact);
                Assert.Equal("published", completedArtifact!.Flags["image_publication"]?.ToString());

                // 2. P1-4: Cross-instance Stop acquires exclusive lease even on Cancelled state & avoids duplicate PUT
                var statusEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var putEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var putRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int stopPuts = 0;
                var putRaceHandler = new TestHttpHandler(async (req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return JsonOk("{\"request_id\":\"r2\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r2/cancel\"}");
                    if (req.Method == HttpMethod.Put)
                    {
                        Interlocked.Increment(ref stopPuts);
                        putEntered.TrySetResult(true);
                        await putRelease.Task;
                        return JsonOk("{\"status\":\"OK\"}");
                    }
                    statusEntered.TrySetResult(true);
                    return JsonOk("{\"status\":\"IN_QUEUE\"}");
                });
                using var httpRace = new HttpClient(putRaceHandler);
                var execRace = new FalConfiguredExecutor(new FalApiClient(httpRace), () => "test-key");
                var regRace = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(nb3, execRace, new FalAdapterRegistry(), new StubPricing()) });
                var raceLedgerPath = Path.Combine(root, "race-jobs.jsonl");
                using var raceA = new ImageJobManager(regRace, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null, new JsonlImageJobLedger(raceLedgerPath));
                using var snapRace = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var rSub = await raceA.SubmitAsync(new ImageJobStartRequest(
                    new ImageGenerationRequest(nb3.ModelId, "pavilion", "1K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                    new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snapRace,
                    configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                Assert.True(rSub.JobId.HasValue, rSub.Error?.Message);
                Assert.Same(statusEntered.Task, await Task.WhenAny(statusEntered.Task, Task.Delay(5000)));
                var cancelA = raceA.CancelAsync(rSub.JobId!.Value, CancellationToken.None);
                Assert.Same(putEntered.Task, await Task.WhenAny(putEntered.Task, Task.Delay(5000)));
                using (var raceB = new ImageJobManager(regRace, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null,
                    new JsonlImageJobLedger(raceLedgerPath), configuredRecovery: new FalExecutionRecovery(execRace)))
                {
                    var peerDuringPut = await raceB.CancelAsync(rSub.JobId.Value, CancellationToken.None);
                    Assert.NotNull(peerDuringPut.Error); // Defers to live owner holding lease during PUT
                    Assert.Equal(1, stopPuts);
                    putRelease.TrySetResult(true);
                    await cancelA;
                    await WaitTerminal(raceA, rSub.JobId.Value);
                }
                // Wait until A's worker finishes completely & releases its lease, then B inspects terminal record with 0 new PUTs
                using (var raceB2 = new ImageJobManager(regRace, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null,
                    new JsonlImageJobLedger(raceLedgerPath), configuredRecovery: new FalExecutionRecovery(execRace)))
                {
                    var peerAfter = await raceB2.CancelAsync(rSub.JobId.Value, CancellationToken.None);
                    Assert.Equal("confirmed_cancelled", peerAfter.ConfiguredCancellation?.RemoteDisposition);
                    Assert.Equal(1, stopPuts);
                }

                // 3. P1-5 & P1-6: Post-headers GET cancellation aborts immediately; 4 consecutive retryable IOExceptions recover on poll #5
                using var stallCancelCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
                var stallGetHandler = new TestHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new StallingStream())
                }));
                using (var stallHttp = new HttpClient(stallGetHandler))
                {
                    var apiClient = new FalApiClient(stallHttp);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => apiClient.SendAsync(
                        "test-key", HttpMethod.Get, new Uri("https://queue.fal.run/google/nano-banana-3/requests/x/status"),
                        null, TimeSpan.FromSeconds(30), stallCancelCts.Token));
                    sw.Stop();
                    Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
                }

                int ioPolls = 0;
                var retry4Handler = new TestHttpHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(JsonOk("{\"request_id\":\"r3\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r3/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r3\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r3/cancel\"}"));
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                    {
                        if (Interlocked.Increment(ref ioPolls) <= 4)
                            throw new IOException("connection reset");
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    }
                    if (req.RequestUri.Host == "fal.media")
                        return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                    return Task.FromResult(JsonOk("{\"images\":[{\"url\":\"https://fal.media/files/retry4.png\",\"content_type\":\"image/png\"}]}"));
                });
                using (var rHttp = new HttpClient(retry4Handler))
                {
                    var rExec = new FalConfiguredExecutor(new FalApiClient(rHttp), () => "test-key");
                    var rReg = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(nb3, rExec, new FalAdapterRegistry(), new StubPricing()) });
                    using var rMgr = new ImageJobManager(rReg, store, null, null, TimeSpan.FromMilliseconds(5), 2,
                        new ImageArtifactMaterializer(retry4Handler), null, new JsonlImageJobLedger(Path.Combine(root, "retry4.jsonl")));
                    using var snapR4 = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                    var r4Sub = await rMgr.SubmitAsync(new ImageJobStartRequest(
                        new ImageGenerationRequest(nb3.ModelId, "pavilion", "1K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                        new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snapR4,
                        configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                    Assert.True(r4Sub.JobId.HasValue, r4Sub.Error?.Message);
                    var r4Term = await WaitTerminal(rMgr, r4Sub.JobId!.Value);
                    Assert.Equal(ImageJobState.Complete, r4Term.State);
                    Assert.Equal(5, ioPolls);
                }

                // 4. P2-10: Legacy VisionHandler.generate rejects artifact with deleted secondary layer
                var brokenJob = Guid.NewGuid();
                var stg = Path.Combine(root, "legacy-stg");
                Directory.CreateDirectory(stg);
                var lp0 = Path.Combine(stg, "i.png");
                var lp1 = Path.Combine(stg, "l1.png");
                File.WriteAllBytes(lp0, FalMediaPreparationTests.ValidPng);
                File.WriteAllBytes(lp1, FalMediaPreparationTests.ValidPng);
                var brokenArt = store.CreateFromFiles(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobFileInput("image", lp0, "png"), new BlobFileInput("layer_1", lp1, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = brokenJob.ToString("D") }, ownerJobId: brokenJob);
                var visLedger = new JsonlImageJobLedger(Path.Combine(root, "vis-legacy.jsonl"));
                visLedger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, brokenJob, "fal",
                    "google/nano-banana-3/layer-decomposition", null, ImageJobState.Complete, brokenArt.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                File.Delete(store.GetBlobAbsolutePath(brokenArt.Id, "layer_1")!);
                using (var visMgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, visLedger))
                {
                    var visSecrets = new TestSecrets();
                    visSecrets.SetSecret(GenerationSecretKeys.FalApiKey, "test-fal");
                    var legacyHandler = new VisionHandler(store, visSecrets, new PromptEnhancer(), new ViewportHandler(),
                        new DefaultImageProviderRegistry(new[] { new SimpleImageReg(new FakeImageProvider(), "fal", "fal-ai/flux/schnell") }),
                        imageArtifactIsVisible: visMgr.IsArtifactVisible);
                    var legacyResp = await legacyHandler.DispatchAsync(new JsonObject
                    {
                        ["op"] = "generate",
                        ["model"] = "fal-ai/flux/schnell",
                        ["prompt"] = "test",
                        ["input_artifact_id"] = brokenArt.Id.ToString("D")
                    }.ToJsonString());
                    Assert.False(legacyResp.Success);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Astra_round2_regressions_missing_ledger_post_midbody_already_completed_marker_repair_and_video_integrity()
        {
            var root = Path.Combine(Path.GetTempPath(), $"rook-astra2-reg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
                var nb3 = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3");
                var t2iOp = nb3.Operations.First(o => o.OperationId == "text_to_image");
                var norm = new FalModelNormalizer().Normalize(t2iOp, new FalModelInput(new JsonObject { ["prompt"] = "pavilion" })).Request!;
                using var quoteSnap = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                var quote = new FalQuoteService().Estimate(norm, quoteSnap).Quote!;

                // 1. P1-1 & P2-3: Missing ledger preserves image_publication=published, deletes provisional, & fast path skips per-image ledger reads
                var publishedNoLedger = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = Guid.NewGuid().ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("published")! });
                var provisionalNoLedger = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = Guid.NewGuid().ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("provisional")! });

                var fastPathLedgerPath = Path.Combine(root, "fastpath-jobs.jsonl");
                var underlyingFastLedger = new JsonlImageJobLedger(fastPathLedgerPath);
                for (int i = 0; i < 3; i++)
                {
                    var jId = Guid.NewGuid();
                    var art = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                        new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                        metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = jId.ToString("D") },
                        flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("published")! },
                        ownerJobId: jId);
                    underlyingFastLedger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, jId,
                        "fal", nb3.ModelId, null, ImageJobState.Complete, art.Id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                }
                // P2-8: Byte-backed Create(ownerJobId) uses <id>.job-<owner>.tmp so abandoned crash temp is swept
                var deadJob = Guid.NewGuid();
                var dayBucket = Path.Combine(store.Root, DateTime.UtcNow.ToString("yyyy-MM-dd"));
                Directory.CreateDirectory(dayBucket);
                var deadTempDir = Path.Combine(dayBucket, $"{Guid.NewGuid():D}.job-{deadJob:D}.tmp");
                Directory.CreateDirectory(deadTempDir);
                File.WriteAllBytes(Path.Combine(deadTempDir, "image.png"), FalMediaPreparationTests.ValidPng);

                var countingLedger = new CountingLedger(underlyingFastLedger);
                using (var reconcileMgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, countingLedger))
                {
                    reconcileMgr.ReconcileInterruptedJobs();
                }
                Assert.NotNull(store.Get(publishedNoLedger.Id));
                Assert.Null(store.Get(provisionalNoLedger.Id));
                Assert.False(Directory.Exists(deadTempDir));
                // 1 initial snapshot + 2 missing-ledger artifacts; 0 per-image re-reads for all 3 completed published artifacts
                Assert.Equal(3, countingLedger.ReadAllCount);

                // 2. P1-2: POST cancellation between chunk 1 & chunk 2 finishes small JSON receipt under bounded grace; GET aborts cleanly
                var firstChunkRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseSecondChunk = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var postBytes = Encoding.UTF8.GetBytes("{\"request_id\":\"mid-post-1\"}");
                var midBodyHandler = new TestHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new TwoChunkStream(
                        postBytes.Take(12).ToArray(),
                        postBytes.Skip(12).ToArray(),
                        firstChunkRead,
                        releaseSecondChunk))
                }));
                using (var postHttp = new HttpClient(midBodyHandler))
                using (var postCancelCts = new CancellationTokenSource())
                {
                    var apiClient = new FalApiClient(postHttp);
                    var postTask = apiClient.SendAsync("test-key", HttpMethod.Post,
                        new Uri("https://queue.fal.run/google/nano-banana-3"), "{}", TimeSpan.FromSeconds(30), postCancelCts.Token);
                    Assert.Same(firstChunkRead.Task, await Task.WhenAny(firstChunkRead.Task, Task.Delay(5000)));
                    postCancelCts.Cancel();
                    releaseSecondChunk.TrySetResult(true);
                    var postResp = await postTask;
                    Assert.Equal("{\"request_id\":\"mid-post-1\"}", postResp.Body);
                }

                var getChunkRead = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var getRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var getMidHandler = new TestHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new TwoChunkStream(
                        Encoding.UTF8.GetBytes("{\"status\":"),
                        Encoding.UTF8.GetBytes("\"IN_QUEUE\"}"),
                        getChunkRead,
                        getRelease))
                }));
                using (var getHttp = new HttpClient(getMidHandler))
                using (var getCancelCts = new CancellationTokenSource())
                {
                    var apiClient = new FalApiClient(getHttp);
                    var getTask = apiClient.SendAsync("test-key", HttpMethod.Get,
                        new Uri("https://queue.fal.run/google/nano-banana-3/requests/x/status"), null, TimeSpan.FromSeconds(30), getCancelCts.Token);
                    Assert.Same(getChunkRead.Task, await Task.WhenAny(getChunkRead.Task, Task.Delay(5000)));
                    getCancelCts.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => getTask);
                    getRelease.TrySetResult(true);
                }

                // 3. P2-4: Cross-instance Stop preserves already_completed without issuing a 2nd PUT
                var statusEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                int alreadyPuts = 0;
                var alreadyHandler = new TestHttpHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(JsonOk("{\"request_id\":\"r-done\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-done/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-done\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-done/cancel\"}"));
                    if (req.Method == HttpMethod.Put)
                    {
                        if (Interlocked.Increment(ref alreadyPuts) > 1)
                            throw new InvalidOperationException("Duplicate PUT must not be issued after already_completed.");
                        return Task.FromResult(new HttpResponseMessage((HttpStatusCode)400)
                        {
                            Content = new StringContent("{\"status\":\"ALREADY_COMPLETED\"}", Encoding.UTF8, "application/json")
                        });
                    }
                    statusEntered.TrySetResult(true);
                    return Task.FromResult(JsonOk("{\"status\":\"IN_QUEUE\"}"));
                });
                using var httpAlready = new HttpClient(alreadyHandler);
                var execAlready = new FalConfiguredExecutor(new FalApiClient(httpAlready), () => "test-key");
                var regAlready = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(nb3, execAlready, new FalAdapterRegistry(), new StubPricing()) });
                var alreadyLedgerPath = Path.Combine(root, "already-jobs.jsonl");
                Guid alreadyJobId;
                using (var mgrAlreadyA = new ImageJobManager(regAlready, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null, new JsonlImageJobLedger(alreadyLedgerPath)))
                {
                    using var snapAlready = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                    var subA = await mgrAlreadyA.SubmitAsync(new ImageJobStartRequest(
                        new ImageGenerationRequest(nb3.ModelId, "pavilion", "1K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                        new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snapAlready,
                        configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                    alreadyJobId = subA.JobId!.Value;
                    Assert.Same(statusEntered.Task, await Task.WhenAny(statusEntered.Task, Task.Delay(5000)));
                    var cancelFirst = await mgrAlreadyA.CancelAsync(alreadyJobId, CancellationToken.None);
                    Assert.Equal("already_completed", cancelFirst.ConfiguredCancellation?.RemoteDisposition);
                    await WaitTerminal(mgrAlreadyA, alreadyJobId);
                }
                using (var mgrAlreadyB = new ImageJobManager(regAlready, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null,
                    new JsonlImageJobLedger(alreadyLedgerPath), configuredRecovery: new FalExecutionRecovery(execAlready)))
                {
                    var cancelSecond = await mgrAlreadyB.CancelAsync(alreadyJobId, CancellationToken.None);
                    Assert.Equal("already_completed", cancelSecond.ConfiguredCancellation?.RemoteDisposition);
                    Assert.Equal("fal_already_completed", cancelSecond.Error?.ProviderErrorCode);
                    Assert.Equal(1, alreadyPuts);
                }

                // 4. P2-5: Failed manifest SetFlag preserves durable Complete status, hides provisional artifact, and repairs on next Fetch
                var markerHandler = new TestHttpHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                        return Task.FromResult(JsonOk("{\"request_id\":\"r-mk\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-mk/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-mk\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/r-mk/cancel\"}"));
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    if (req.RequestUri.Host == "fal.media")
                        return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                    return Task.FromResult(JsonOk("{\"images\":[{\"url\":\"https://fal.media/files/mk.png\",\"content_type\":\"image/png\"}]}"));
                });
                using (var mkHttp = new HttpClient(markerHandler))
                {
                    var mkExec = new FalConfiguredExecutor(new FalApiClient(mkHttp), () => "test-key");
                    var mkReg = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(nb3, mkExec, new FalAdapterRegistry(), new StubPricing()) });
                    using var mkMgr = new ImageJobManager(mkReg, store, null, null, TimeSpan.FromMilliseconds(5), 2,
                        new ImageArtifactMaterializer(markerHandler), null, new JsonlImageJobLedger(Path.Combine(root, "marker.jsonl")));
                    mkMgr.TrySetPublicationFlagOverrideForTests = _ => false;
                    using var snapMk = FalMediaSnapshot.Capture(norm, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                    var mkSub = await mkMgr.SubmitAsync(new ImageJobStartRequest(
                        new ImageGenerationRequest(nb3.ModelId, "pavilion", "1K", "auto", 1, Array.Empty<MediaRef>(), new FalModelOptions(norm.SuppliedInput)),
                        new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: norm, configuredMedia: snapMk,
                        configuredConfirmation: new FalSubmitConfirmation(quote.Fingerprint, quote.MaximumEstimatedCostUsd)), CancellationToken.None);
                    var mkSt = await WaitTerminal(mkMgr, mkSub.JobId!.Value);
                    Assert.Equal(ImageJobState.Complete, mkSt.State);
                    var mkArtId = mkSt.ResultArtifactId!.Value;
                    Assert.False(mkMgr.IsArtifactVisible(store.Get(mkArtId)!));
                    var fetchBlocked = await mkMgr.FetchResultAsync(mkSub.JobId.Value, CancellationToken.None);
                    Assert.Equal(ImageJobState.Error, fetchBlocked.State);
                    Assert.True(fetchBlocked.Error?.Retryable);
                    Assert.Equal("provisional", store.Get(mkArtId)!.Flags["image_publication"]?.ToString());

                    mkMgr.TrySetPublicationFlagOverrideForTests = null;
                    var fetchRepaired = await mkMgr.FetchResultAsync(mkSub.JobId.Value, CancellationToken.None);
                    Assert.Equal(ImageJobState.Complete, fetchRepaired.State);
                    Assert.True(mkMgr.IsArtifactVisible(store.Get(mkArtId)!));
                    Assert.Equal("published", store.Get(mkArtId)!.Flags["image_publication"]?.ToString());
                }

                // 5. P2-9: Video artifact with .deleting marker is hidden by VisionHandler even if delegate returns true
                var vidJobId = Guid.NewGuid();
                var vidArt = store.Create("generated_video",
                    new[] { new BlobInput("video", new byte[] { 0, 0, 0, 1 }, "mp4") },
                    metadata: new Dictionary<string, JsonNode?> { ["video_job_id"] = vidJobId.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["video_publication"] = JsonValue.Create("complete")! });
                var vidDir = Path.GetDirectoryName(store.GetBlobAbsolutePath(vidArt.Id, "video"))!;
                File.WriteAllText(Path.Combine(vidDir, ".deleting"), vidArt.Id.ToString("D"));
                var vidHandler = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                    new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    videoArtifactIsVisible: _ => true);
                var listVid = vidHandler.DispatchOffUi(new JsonObject { ["op"] = "list_artifacts", ["kind"] = "generated_video" }.ToJsonString());
                Assert.True(listVid.Success, listVid.Data?.ToString());
                Assert.DoesNotContain(vidArt.Id.ToString("D"), JsonSerializer.Serialize(listVid.Data), StringComparison.OrdinalIgnoreCase);
                var getVid = vidHandler.DispatchOffUi(new JsonObject { ["op"] = "get_artifact", ["artifact_id"] = vidArt.Id.ToString("D") }.ToJsonString());
                Assert.False(getVid.Success);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void Astra_round3_regressions_partial_ledger_first_repair_response_locked_delete_and_thumb_sweep()
        {
            var root = Path.Combine(Path.GetTempPath(), $"rook-astra3-reg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var ledgerPath = Path.Combine(root, "jobs.jsonl");
                var ledger = new JsonlImageJobLedger(ledgerPath);
                var thumbsDir = Path.Combine(store.Root, "thumbs");
                Directory.CreateDirectory(thumbsDir);

                // 1. P1-1: Partial ledger ending at Materializing -> Interrupted preserves published manifest artifact
                var partialJobId = Guid.NewGuid();
                var publishedArt = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = partialJobId.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("published")! },
                    ownerJobId: partialJobId);
                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, partialJobId,
                    "fal", "google/nano-banana-3", null, ImageJobState.Materializing, null, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

                // 2. P2-7: Seed surviving thumb and orphan thumb
                var survivingThumb = Path.Combine(thumbsDir, $"{publishedArt.Id:D}_image_512.png");
                var orphanThumb = Path.Combine(thumbsDir, $"{Guid.NewGuid():D}_image_512.png");
                File.WriteAllBytes(survivingThumb, FalMediaPreparationTests.ValidPng);
                File.WriteAllBytes(orphanThumb, FalMediaPreparationTests.ValidPng);

                using (var mgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger))
                {
                    mgr.ReconcileInterruptedJobs();
                    var st = mgr.GetStatusAsync(partialJobId, CancellationToken.None).GetAwaiter().GetResult();
                    Assert.Equal(ImageJobState.Interrupted, st.State);
                }
                Assert.NotNull(store.Get(publishedArt.Id));
                Assert.True(File.Exists(survivingThumb));
                Assert.False(File.Exists(orphanThumb));

                // 3. P2-2: Very first get_artifact and list_artifacts calls triggering provisional->published repair serialize "published"
                var jGet = Guid.NewGuid();
                var artGet = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = jGet.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("provisional")! },
                    ownerJobId: jGet);
                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, jGet,
                    "fal", "google/nano-banana-3", null, ImageJobState.Complete, artGet.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

                var jList = Guid.NewGuid();
                var artList = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = jList.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("provisional")! },
                    ownerJobId: jList);
                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, jList,
                    "fal", "google/nano-banana-3", null, ImageJobState.Complete, artList.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

                using (var mgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger))
                {
                    var handler = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                        new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                        imageArtifactIsVisible: mgr.IsArtifactVisible);
                    var firstGet = handler.DispatchOffUi(new JsonObject { ["op"] = "get_artifact", ["artifact_id"] = artGet.Id.ToString("D") }.ToJsonString());
                    Assert.True(firstGet.Success);
                    var getNode = JsonNode.Parse(JsonSerializer.Serialize(firstGet.Data))!;
                    Assert.Equal("published", getNode["flags"]!["image_publication"]!.GetValue<string>());

                    var firstList = handler.DispatchOffUi(new JsonObject { ["op"] = "list_artifacts", ["kind"] = VisionHandler.ArtifactKindGeneratedImage }.ToJsonString());
                    Assert.True(firstList.Success);
                    var listArr = JsonNode.Parse(JsonSerializer.Serialize(firstList.Data))!["artifacts"]!.AsArray();
                    var listEntry = listArr.First(a => string.Equals(a!["artifact_id"]!.GetValue<string>(), artList.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))!;
                    Assert.Equal("published", listEntry["flags"]!["image_publication"]!.GetValue<string>());
                }

                // 4. P2-3: Locked sole blob throws on Delete without leaving .deleting behind; partial 2-blob failure keeps .deleting
                var lockedArt = store.Create("generated_image",
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") });
                var lockedPath = store.GetBlobAbsolutePath(lockedArt.Id, "image")!;
                using (var fsLock = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Throws<IOException>(() => store.Delete(lockedArt.Id));
                }
                Assert.False(store.HasDeletingMarker(lockedArt.Id));
                Assert.NotNull(store.Get(lockedArt.Id));
                Assert.True(store.Delete(lockedArt.Id));

                var partialArt = store.Create("generated_image",
                    new[] { new BlobInput("a_first", FalMediaPreparationTests.ValidPng, "png"), new BlobInput("z_locked", FalMediaPreparationTests.ValidPng, "png") });
                var lockedSecondPath = store.GetBlobAbsolutePath(partialArt.Id, "z_locked")!;
                using (var fsLock2 = new FileStream(lockedSecondPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Throws<IOException>(() => store.Delete(partialArt.Id));
                }
                Assert.True(store.HasDeletingMarker(partialArt.Id));
                using (var reconcilePartial = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger))
                {
                    reconcilePartial.ReconcileInterruptedJobs();
                }
                Assert.Null(store.Get(partialArt.Id));

                // 5. P2-6: ArtifactOnlyVideoMediaResolver accepts layer_1 and input_image, rejects viewport & partially deleted artifacts
                var layeredVidInput = store.Create("generated_image",
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png"), new BlobInput("layer_1", FalMediaPreparationTests.ValidPng, "png") });
                var viewportInput = store.Create("captured_viewport",
                    new[] { new BlobInput("viewport", FalMediaPreparationTests.ValidPng, "png") });
                var vidMediaResolver = new Rook.Services.Vision.Video.ArtifactOnlyVideoMediaResolver(store);
                using (var okLayer = vidMediaResolver.ResolveAllAsync(new[] { MediaRef.ForArtifact(layeredVidInput.Id, "layer_1") }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    Assert.True(okLayer.Success, okLayer.Error?.Message);
                }
                using (var badViewport = vidMediaResolver.ResolveAllAsync(new[] { MediaRef.ForArtifact(viewportInput.Id, "viewport") }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    Assert.False(badViewport.Success);
                }
                File.Delete(store.GetBlobAbsolutePath(layeredVidInput.Id, "image")!);
                using (var deletedLayer = vidMediaResolver.ResolveAllAsync(new[] { MediaRef.ForArtifact(layeredVidInput.Id, "layer_1") }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    Assert.False(deletedLayer.Success);
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public void Astra_round4_regressions_retry_delete_marker_video_image_visibility_and_list_efficiency()
        {
            var root = Path.Combine(Path.GetTempPath(), $"rook-astra4-reg-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var ledger = new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl"));

                // 1. P2-1: Second failed Delete while blob #2 is still locked preserves pre-existing .deleting marker
                var retryArt = store.Create("generated_image",
                    new[] { new BlobInput("a_first", FalMediaPreparationTests.ValidPng, "png"), new BlobInput("z_locked", FalMediaPreparationTests.ValidPng, "png") });
                var lockPath = store.GetBlobAbsolutePath(retryArt.Id, "z_locked")!;
                using (var lockStream = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Throws<IOException>(() => store.Delete(retryArt.Id));
                    Assert.True(store.HasDeletingMarker(retryArt.Id));
                    Assert.Throws<IOException>(() => store.Delete(retryArt.Id));
                    Assert.True(store.HasDeletingMarker(retryArt.Id));
                }
                using (var reconcileMgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger))
                {
                    reconcileMgr.ReconcileInterruptedJobs();
                }
                Assert.Null(store.Get(retryArt.Id));

                // 2. P2-2: ArtifactOnlyVideoMediaResolver applies image visibility gate before opening source blobs
                var unpubJobId = Guid.NewGuid();
                var unpubImg = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = unpubJobId.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("provisional")! },
                    ownerJobId: unpubJobId);
                var pubJobId = Guid.NewGuid();
                var pubImg = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                    new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png"), new BlobInput("layer_1", FalMediaPreparationTests.ValidPng, "png") },
                    metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = pubJobId.ToString("D") },
                    flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create("published")! },
                    ownerJobId: pubJobId);
                ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, pubJobId,
                    "fal", "google/nano-banana-3", null, ImageJobState.Complete, pubImg.Id, null,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));

                using var visMgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger);
                var gatedVideoResolver = new Rook.Services.Vision.Video.ArtifactOnlyVideoMediaResolver(
                    store, VideoPreparationResources.Shared, imageArtifactIsVisible: visMgr.IsArtifactVisible);
                using (var blockedRes = gatedVideoResolver.ResolveAllAsync(new[] { MediaRef.ForArtifact(unpubImg.Id, "image") }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    Assert.False(blockedRes.Success);
                }
                using (var allowedRes = gatedVideoResolver.ResolveAllAsync(new[] { MediaRef.ForArtifact(pubImg.Id, "layer_1") }, CancellationToken.None).GetAwaiter().GetResult())
                {
                    Assert.True(allowedRes.Success, allowedRes.Error?.Message);
                }

                // 3. P2-7: kind-filtered list_artifacts filters Kind before calling imageArtifactIsVisible & returns size_bytes
                var vp = store.Create("captured_viewport",
                    new[] { new BlobInput("viewport", FalMediaPreparationTests.ValidPng, "png") });
                var seenKinds = new List<string>();
                var countHandler = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                    new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    imageArtifactIsVisible: art => { seenKinds.Add(art.Kind); return visMgr.IsArtifactVisible(art); });
                var vpList = countHandler.DispatchOffUi(new JsonObject { ["op"] = "list_artifacts", ["kind"] = "captured_viewport" }.ToJsonString());
                Assert.True(vpList.Success);
                Assert.Single(seenKinds);
                Assert.Equal("captured_viewport", seenKinds[0]);
                var vpArr = JsonNode.Parse(JsonSerializer.Serialize(vpList.Data))!["artifacts"]!.AsArray();
                Assert.True(vpArr[0]!["files"]![0]!["size_bytes"]!.GetValue<long>() > 0);
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Astra_pr659_regressions_result_get_and_layer_download_retries_do_not_resubmit()
        {
            var root = Path.Combine(Path.GetTempPath(), $"rook-pr659-p1-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                var catalog = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>()).Catalog!;
                var imageModel = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3");
                var layerModel = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3/layer-decomposition");

                // Part A: Retryable 503 on result GET recovers on same handle with 1 POST
                var storeA = new ArtifactStore(Path.Combine(root, "artifacts-a"));
                int postsA = 0, resultGetsA = 0;
                var handlerA = new TestHttpHandler((req, _) =>
                {
                    if (req.Method == HttpMethod.Post)
                    {
                        Interlocked.Increment(ref postsA);
                        return Task.FromResult(JsonOk("{\"request_id\":\"res-1\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/res-1/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/res-1\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/res-1/cancel\"}"));
                    }
                    if (req.RequestUri!.AbsolutePath.EndsWith("/status"))
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    if (req.RequestUri.Host == "fal.media")
                        return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                    int n = Interlocked.Increment(ref resultGetsA);
                    if (n == 1)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"detail\":\"busy\"}") });
                    return Task.FromResult(JsonOk("{\"images\":[{\"url\":\"https://fal.media/ok.png\",\"content_type\":\"image/png\"}]}"));
                });
                using (var httpA = new HttpClient(handlerA))
                {
                    var execA = new FalConfiguredExecutor(new FalApiClient(httpA), () => "test-key");
                    var regA = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(imageModel, execA, new FalAdapterRegistry(), new StubPricing()) });
                    using var mgrA = new ImageJobManager(regA, storeA, null, null, TimeSpan.FromMilliseconds(10), 2,
                        new ImageArtifactMaterializer(handlerA), null, new JsonlImageJobLedger(Path.Combine(root, "jobs-a.jsonl")));
                    var t2iOp = imageModel.Operations.Single(o => o.OperationId == "text_to_image");
                    var normA = new FalModelNormalizer().Normalize(t2iOp, new FalModelInput(new JsonObject { ["prompt"] = "pavilion" })).Request!;
                    using var mediaA = FalMediaSnapshot.Capture(normA, new Dictionary<MediaRef, ResolvedMedia>(), new VideoPreparationResources());
                    var quoteA = new FalQuoteService().Estimate(normA, mediaA).Quote!;
                    var subA = await mgrA.SubmitAsync(new ImageJobStartRequest(
                        new ImageGenerationRequest(imageModel.ModelId, "pavilion", "1K", "1:1", 1, Array.Empty<MediaRef>(), new FalModelOptions(normA.SuppliedInput, "text_to_image")),
                        new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>(), configuredRequest: normA, configuredMedia: mediaA,
                        configuredConfirmation: new FalSubmitConfirmation(quoteA.Fingerprint, quoteA.MaximumEstimatedCostUsd)), CancellationToken.None);
                    var termA = await WaitTerminal(mgrA, subA.JobId!.Value);
                    Assert.Equal(ImageJobState.Complete, termA.State);
                    Assert.Equal(1, postsA);
                    Assert.Equal(2, resultGetsA);
                }

                // Part B: 3-layer decomposition gets HTTP 503 on layer 2 first download, retries only that layer and completes with 1 POST
                var storeB = new ArtifactStore(Path.Combine(root, "artifacts-b"));
                int postsB = 0, layer0Gets = 0, layer1Gets = 0, layer2Gets = 0;
                var mr = MediaRef.ForArtifact(Guid.NewGuid(), "image");
                var handlerB = new TestHttpHandler((req, _) =>
                {
                    if (req.RequestUri!.Host == "rest.fal.ai")
                        return Task.FromResult(JsonOk("{\"upload_url\":\"https://upload.fal.media/u\",\"file_url\":\"https://v3.fal.media/files/src.png\"}"));
                    if (req.Method == HttpMethod.Put && req.RequestUri.Host == "upload.fal.media")
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
                    if (req.Method == HttpMethod.Post)
                    {
                        Interlocked.Increment(ref postsB);
                        return Task.FromResult(JsonOk("{\"request_id\":\"decomp-1\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/decomp-1/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/decomp-1\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/decomp-1/cancel\"}"));
                    }
                    if (req.RequestUri.AbsolutePath.EndsWith("/status"))
                        return Task.FromResult(JsonOk("{\"status\":\"COMPLETED\"}"));
                    if (req.RequestUri.Host == "fal.media")
                    {
                        var file = Path.GetFileName(req.RequestUri.AbsolutePath);
                        if (file == "layer0.png") { Interlocked.Increment(ref layer0Gets); return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png")); }
                        if (file == "layer1.png") { Interlocked.Increment(ref layer1Gets); return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png")); }
                        if (file == "layer2.png")
                        {
                            int g2 = Interlocked.Increment(ref layer2Gets);
                            if (g2 == 1)
                                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("transient 503") });
                            return Task.FromResult(BinaryOk(FalMediaPreparationTests.ValidPng, "image/png"));
                        }
                    }
                    return Task.FromResult(JsonOk("{\"layers\":[{\"url\":\"https://fal.media/files/layer0.png\",\"content_type\":\"image/png\"},{\"url\":\"https://fal.media/files/layer1.png\",\"content_type\":\"image/png\"},{\"url\":\"https://fal.media/files/layer2.png\",\"content_type\":\"image/png\"}]}"));
                });
                using (var httpB = new HttpClient(handlerB))
                {
                    var execB = new FalConfiguredExecutor(new FalApiClient(httpB), () => "test-key");
                    var regB = new DefaultImageProviderRegistry(new[] { new ConfiguredFalImageRegistration(layerModel, execB, new FalAdapterRegistry(), new StubPricing()) });
                    using var mgrB = new ImageJobManager(regB, storeB, null, null, TimeSpan.FromMilliseconds(10), 2,
                        new ImageArtifactMaterializer(handlerB), null, new JsonlImageJobLedger(Path.Combine(root, "jobs-b.jsonl")));
                    var decompInput = new FalModelInput(new JsonObject { ["resolution"] = "2K" }, new JsonObject { ["num_layers"] = 3 },
                        "image_to_image", new[] { new FalMediaInput("primary_image", 0, mr) });
                    var normB = new FalModelNormalizer().Normalize(layerModel.Operations.Single(), decompInput).Request!;
                    var resolvedB = new Dictionary<MediaRef, ResolvedMedia> { [mr] = new(FalMediaPreparationTests.ValidPng, "image/png") };
                    using var mediaB = FalMediaSnapshot.Capture(normB, resolvedB, new VideoPreparationResources());
                    var quoteB = new FalQuoteService().Estimate(normB, mediaB).Quote!;
                    var subB = await mgrB.SubmitAsync(new ImageJobStartRequest(
                        new ImageGenerationRequest(layerModel.ModelId, "", "2K", "auto", 1, new[] { mr }, new FalModelOptions(decompInput, "image_to_image")),
                        resolvedB, Array.Empty<Guid>(), configuredRequest: normB, configuredMedia: mediaB,
                        configuredConfirmation: new FalSubmitConfirmation(quoteB.Fingerprint, quoteB.MaximumEstimatedCostUsd)), CancellationToken.None);
                    var termB = await WaitTerminal(mgrB, subB.JobId!.Value);
                    Assert.Equal(ImageJobState.Complete, termB.State);
                    Assert.Equal(1, postsB);
                    Assert.Equal(1, layer0Gets);
                    Assert.Equal(1, layer1Gets);
                    Assert.Equal(2, layer2Gets);
                    var artB = storeB.Get(termB.ResultArtifactId!.Value)!;
                    Assert.Equal(new[] { "image", "layer_1", "layer_2" }, artB.Files.Select(f => f.Role));
                }
            }
            finally { Directory.Delete(root, true); }
        }

        [Fact]
        public async Task Astra_pr659_regressions_gallery_list_zero_bucket_scans_jpeg_eof_and_shutdown_admission()
        {
            var root = Path.Combine(Path.GetTempPath(), $"rook-pr659-p2-{Guid.NewGuid():N}");
            Directory.CreateDirectory(root);
            try
            {
                // Part A: Gallery list_artifacts across multiple date buckets performs ZERO FindFinalizedDirs bucket scans
                var store = new ArtifactStore(Path.Combine(root, "artifacts"));
                var ledger = new JsonlImageJobLedger(Path.Combine(root, "jobs.jsonl"));

                Artifact CreateInBucket(string dayBucket, Guid ownerJobId, string publication)
                {
                    var art = store.Create(VisionHandler.ArtifactKindGeneratedImage,
                        new[] { new BlobInput("image", FalMediaPreparationTests.ValidPng, "png") },
                        metadata: new Dictionary<string, JsonNode?> { ["image_job_id"] = ownerJobId.ToString("D") },
                        flags: new Dictionary<string, JsonNode> { ["image_publication"] = JsonValue.Create(publication)! },
                        ownerJobId: ownerJobId);
                    ledger.Append(new ImageJobLedgerRecord(ImageJobLedgerRecordFactory.CurrentSchemaVersion, ownerJobId,
                        "fal", "google/nano-banana-3", null, ImageJobState.Complete, art.Id, null,
                        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                    var currentDir = store.TryFindFinalizedDir(art.Id)!;
                    var targetDayDir = Path.Combine(store.Root, dayBucket);
                    Directory.CreateDirectory(targetDayDir);
                    var targetDir = Path.Combine(targetDayDir, art.Id.ToString("D"));
                    if (!string.Equals(currentDir, targetDir, StringComparison.OrdinalIgnoreCase))
                        Directory.Move(currentDir, targetDir);
                    return art;
                }

                var pubA = CreateInBucket("2026-12-09", Guid.NewGuid(), "published");
                var provB = CreateInBucket("2026-12-10", Guid.NewGuid(), "provisional");
                var vp = store.Create("captured_viewport", new[] { new BlobInput("viewport", FalMediaPreparationTests.ValidPng, "png") });

                using (var mgr = new ImageJobManager(new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                    store, null, null, null, 2, null, null, ledger))
                {
                    var handler = new VisionHandler(store, new TestSecrets(), new PromptEnhancer(), new ViewportHandler(),
                        new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()),
                        imageArtifactIsVisible: art => mgr.IsArtifactVisible(art),
                        imageArtifactIsVisibleWithDir: (art, dir) => dir != null ? mgr.IsImagePublicationVisible(art, dir) : mgr.IsArtifactVisible(art));

                    store.ResetFindFinalizedDirsCallCountForTests();
                    var listAll = handler.DispatchOffUi(new JsonObject { ["op"] = "list_artifacts" }.ToJsonString());
                    Assert.True(listAll.Success);
                    var arr = JsonNode.Parse(JsonSerializer.Serialize(listAll.Data))!["artifacts"]!.AsArray();
                    Assert.Equal(3, arr.Count);
                    var repaired = arr.First(x => string.Equals(x!["artifact_id"]!.GetValue<string>(), provB.Id.ToString("D"), StringComparison.OrdinalIgnoreCase))!;
                    Assert.Equal("published", repaired["flags"]!["image_publication"]!.GetValue<string>());
                    Assert.Equal(0, store.FindFinalizedDirsCallCountForTests);
                }

                // Part B: Truncated JPEG (after SOF0 or before EOI) and truncated WebP RIFF fail validation
                var imgDir = Path.Combine(root, "imgs");
                Directory.CreateDirectory(imgDir);
                byte[] minimalJpeg =
                {
                    0xFF, 0xD8, // SOI
                    0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x03, 0x00, 0x02, 0x01, 0x01, 0x11, 0x00, // SOF0 2x3
                    0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, // SOS
                    0xAA, 0xFF, 0x00, 0x55, // scan data with stuffed FF 00
                    0xFF, 0xD9 // EOI
                };
                string JpegWrite(string name, byte[] b) { var p = Path.Combine(imgDir, name); File.WriteAllBytes(p, b); return p; }
                Assert.True(ImageDimensionValidator.TryValidateFile(JpegWrite("ok.jpg", minimalJpeg), "image/jpeg", ImageDimensionValidator.MaxSingleOutputPixelArea, out var okJpg, out _));
                Assert.Equal(new ValidatedImageDimensions(2, 3), okJpg);
                Assert.False(ImageDimensionValidator.TryValidateFile(JpegWrite("after-sof.jpg", minimalJpeg.Take(15).ToArray()), "image/jpeg", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));
                Assert.False(ImageDimensionValidator.TryValidateFile(JpegWrite("no-eoi.jpg", minimalJpeg.Take(minimalJpeg.Length - 2).ToArray()), "image/jpeg", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));
                var badWebp = MakeLossyWebp(40, 20);
                BitConverter.GetBytes(badWebp.Length + 100).CopyTo(badWebp, 4);
                Assert.False(ImageDimensionValidator.TryValidateFile(JpegWrite("bad-riff.webp", badWebp), "image/webp", ImageDimensionValidator.MaxSingleOutputPixelArea, out _, out _));

                // Part C: Dispose() overlapping blocked SubmitAsync ledger append never throws ObjectDisposedException or strands Queued job
                var slowLedgerPath = Path.Combine(root, "slow-jobs.jsonl");
                using var appendEntered = new ManualResetEventSlim(false);
                using var releaseAppend = new ManualResetEventSlim(false);
                var blockingLedger = new BlockingFirstAppendLedger(new JsonlImageJobLedger(slowLedgerPath), appendEntered, releaseAppend);
                var slowReg = new DefaultImageProviderRegistry(new[] { new SimpleImageReg(new FakeImageProvider(), "fal", "fal-ai/nano-banana-2") });
                var slowMgr = new ImageJobManager(slowReg, store, null, null, TimeSpan.FromMilliseconds(10), 2, null, null, blockingLedger);

                var submitTask = Task.Run(() => slowMgr.SubmitAsync(
                    new ImageJobStartRequest(new ImageGenerationRequest("fal-ai/nano-banana-2", "test", "1K", "1:1", 1, Array.Empty<MediaRef>(), new GeminiImageOptions()),
                        new Dictionary<MediaRef, ResolvedMedia>(), Array.Empty<Guid>()),
                    CancellationToken.None));
                Assert.True(appendEntered.Wait(5000));

                var disposeTask = Task.Run(() => slowMgr.Dispose());
                await Task.Delay(80);
                releaseAppend.Set();

                var submitRes = await submitTask;
                await disposeTask;
                Assert.Null(submitRes.Error);
                var submittedId = submitRes.JobId!.Value;
                var durableRecords = new JsonlImageJobLedger(slowLedgerPath).ReadAll().Records;
                var finalRec = durableRecords.Last(r => r.JobId == submittedId);
                Assert.Equal(ImageJobState.Interrupted, finalRec.State);

                // Exclusive job lock was released and deleted by worker unwind
                Assert.False(File.Exists(Path.Combine(slowLedgerPath + ".locks", $"{submittedId:D}.lock")));
            }
            finally { Directory.Delete(root, true); }
        }

        private sealed class BlockingFirstAppendLedger : ICancellationAwareImageJobLedger
        {
            private readonly ICancellationAwareImageJobLedger _inner;
            private readonly ManualResetEventSlim _entered;
            private readonly ManualResetEventSlim _release;
            private int _blockedOnce;

            public BlockingFirstAppendLedger(ICancellationAwareImageJobLedger inner, ManualResetEventSlim entered, ManualResetEventSlim release)
            {
                _inner = inner;
                _entered = entered;
                _release = release;
            }

            public void Append(ImageJobLedgerRecord record) => Append(record, CancellationToken.None);

            public void Append(ImageJobLedgerRecord record, CancellationToken ct)
            {
                if (Interlocked.Exchange(ref _blockedOnce, 1) == 0)
                {
                    _entered.Set();
                    _release.Wait(5000);
                }
                _inner.Append(record, ct);
            }

            public ImageJobLedgerReadResult ReadAll() => _inner.ReadAll();
            public ImageJobLedgerReadResult ReadAll(CancellationToken ct) => _inner.ReadAll(ct);
        }

        // ─── Local Test Helpers ─────────────────────────────────────────────────

        private sealed class SimpleImageReg : IImageProviderRegistration
        {
            public SimpleImageReg(IImageProvider provider, string providerName, string modelId)
            {
                Provider = provider;
                ProviderName = providerName;
                Models = new Dictionary<string, (ImageCapability, IPricingModel<ImageGenerationRequest, ImageCapability>)>
                {
                    [modelId] = (
                        new ImageCapability(modelId, modelId, "preview", new[] { "1K" }, new[] { "1:1" }, 0, true, true),
                        new GeminiImagePricingModel()),
                };
            }
            public string ProviderName { get; }
            public ImageSubmissionMode SubmissionMode => ImageSubmissionMode.Sync;
            public IImageProvider Provider { get; }
            public IProviderOptionsCodec<ImageGenerationRequest, ImageCapability> OptionsCodec { get; } = new GeminiImageOptionsCodec();
            public IReadOnlyDictionary<string, (ImageCapability Capability, IPricingModel<ImageGenerationRequest, ImageCapability> PricingModel)> Models { get; }
            public IReadOnlyList<ProviderSecretRequirement> SecretRequirements { get; } = Array.Empty<ProviderSecretRequirement>();
        }

        private sealed class TestSecrets : IGenerationSecretStore
        {
            private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
            public string? GetSecret(string key) => _values.TryGetValue(key, out var v) ? v : null;
            public void SetSecret(string key, string value) => _values[key] = value;
            public void RemoveSecret(string key) => _values.Remove(key);
            public bool HasSecret(string key) => _values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v);
            public string? GetPreview(string key) => HasSecret(key) ? "***" : null;
        }

        private static async Task<ImageJobStatusResult> WaitTerminal(ImageJobManager manager, Guid jobId)
        {
            for (int i = 0; i < 400; i++)
            {
                var st = await manager.GetStatusAsync(jobId, CancellationToken.None);
                if (st.State is ImageJobState.Complete or ImageJobState.Error or ImageJobState.Cancelled or ImageJobState.Interrupted)
                    return st;
                await Task.Delay(15);
            }
            throw new TimeoutException($"Job {jobId} did not settle.");
        }

        private static HttpResponseMessage JsonOk(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static HttpResponseMessage BinaryOk(byte[] bytes, string mime) =>
            new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(mime) } } };

        private static HttpResponseMessage Redirect(string url) =>
            new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };

        private sealed class TestHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _fn;
            internal TestHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) => _fn = fn;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                _fn(request, cancellationToken);
        }

        private sealed class StubPricing : IPricingModel<ImageGenerationRequest, ImageCapability>
        {
            public string PricingSource => "test";
            public PricingMetadataLocation MetadataLocation => PricingMetadataLocation.NotApplicable;
            public PricingResult Estimate(ImageGenerationRequest request, ImageCapability capability) =>
                PricingResult.Fail(new GenerationError(GenerationErrorCode.InvalidRequest, "stub", false));
            public Rook.Services.Vision.Generation.JobPricing? ExtractActualSpend(IReadOnlyDictionary<string, IReadOnlyList<string>> headers, JsonNode? body) => null;
        }

        private sealed class ChunkedStream : Stream
        {
            private long _remainingBytes;
            internal ChunkedStream(int chunkSize, int chunks) => _remainingBytes = (long)chunkSize * chunks;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_remainingBytes <= 0) return 0;
                int n = (int)Math.Min(count, _remainingBytes);
                _remainingBytes -= n;
                Array.Clear(buffer, offset, n);
                return n;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class StallingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class TrackingStallStream : Stream
        {
            internal bool Disposed;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                return 0;
            }
            protected override void Dispose(bool disposing)
            {
                Disposed = true;
                base.Dispose(disposing);
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class CountingLedger : IImageJobLedger
        {
            private readonly IImageJobLedger _inner;
            internal int ReadAllCount;
            internal CountingLedger(IImageJobLedger inner) => _inner = inner;
            public void Append(ImageJobLedgerRecord record) => _inner.Append(record);
            public ImageJobLedgerReadResult ReadAll()
            {
                Interlocked.Increment(ref ReadAllCount);
                return _inner.ReadAll();
            }
        }

        private sealed class TwoChunkStream : Stream
        {
            private readonly byte[] _first;
            private readonly byte[] _second;
            private readonly TaskCompletionSource<bool> _firstDone;
            private readonly TaskCompletionSource<bool> _releaseSecond;
            private int _stage;
            private int _disposed;

            internal TwoChunkStream(byte[] first, byte[] second,
                TaskCompletionSource<bool> firstDone, TaskCompletionSource<bool> releaseSecond)
            {
                _first = first;
                _second = second;
                _firstDone = firstDone;
                _releaseSecond = releaseSecond;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => 0;
            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            {
                if (_disposed != 0) throw new ObjectDisposedException(nameof(TwoChunkStream));
                if (_stage == 0)
                {
                    _stage = 1;
                    int n = Math.Min(count, _first.Length);
                    Buffer.BlockCopy(_first, 0, buffer, offset, n);
                    _firstDone.TrySetResult(true);
                    return n;
                }
                if (_stage == 1)
                {
                    _stage = 2;
                    await _releaseSecond.Task.ConfigureAwait(false);
                    if (_disposed != 0) throw new ObjectDisposedException(nameof(TwoChunkStream));
                    int n = Math.Min(count, _second.Length);
                    Buffer.BlockCopy(_second, 0, buffer, offset, n);
                    return n;
                }
                return 0;
            }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing)
            {
                Interlocked.Exchange(ref _disposed, 1);
                _releaseSecond.TrySetResult(true);
                base.Dispose(disposing);
            }
        }
    }
}
