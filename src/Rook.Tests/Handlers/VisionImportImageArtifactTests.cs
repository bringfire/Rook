using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Vision;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class VisionImportImageArtifactTests : IDisposable
    {
        private readonly string _tempRoot;

        public VisionImportImageArtifactTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "rook-import-image-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempRoot, recursive: true); } catch { }
        }

        private VisionHandler CreateHandler(out ArtifactStore store)
        {
            store = new ArtifactStore(Path.Combine(_tempRoot, "artifacts"));
            return new VisionHandler(
                store,
                new InMemoryGenerationSecretStore(),
                new PromptEnhancer(),
                new ViewportHandler(),
                new DefaultImageProviderRegistry(Array.Empty<IImageProviderRegistration>()));
        }

        private static byte[] CreateValidBitmapBytes(ImageFormat format, int width = 4, int height = 4)
        {
            using var bmp = new Bitmap(width, height);
            using var g = Graphics.FromImage(bmp);
            g.Clear(Color.White);
            using var ms = new MemoryStream();
            bmp.Save(ms, format);
            return ms.ToArray();
        }

        private static byte[] CreateValidWebpBytes()
        {
            // Minimal RIFF WEBP VP8L lossless 1x1 container matching declared RIFF chunk size.
            return new byte[]
            {
                0x52, 0x49, 0x46, 0x46, // RIFF
                0x1A, 0x00, 0x00, 0x00, // chunk size = 26 (total 34 bytes)
                0x57, 0x45, 0x42, 0x50, // WEBP
                0x56, 0x50, 0x38, 0x4C, // VP8L
                0x0E, 0x00, 0x00, 0x00, // VP8L payload size
                0x2F, 0x00, 0x00, 0x00, 0x00, 0x07, 0x10, 0x11, 0x11, 0x88, 0x88, 0xFE, 0x07, 0x00,
            };
        }

        [Fact]
        public void ViewportPreview_OnlyCurrentPreviewCanBeSavedAndReusesTheExactImage()
        {
            var handler = CreateHandler(out _);
            var path = Path.Combine(_tempRoot, "viewport.png");
            var png = CreateValidBitmapBytes(ImageFormat.Png);
            File.WriteAllBytes(path, png);
            string Preview()
            {
                var preview = handler.CreateViewportPreview(new Dictionary<string, object?>
                {
                    ["filePath"] = path, ["viewName"] = "Perspective"
                });
                var data = Assert.IsType<Dictionary<string, object?>>(preview.Data);
                Assert.False(data.ContainsKey("artifact_id"));
                return JsonSerializer.Serialize(new { op = "save_viewport_preview", preview_id = data["preview_id"] });
            }

            var old = Preview();
            var current = Preview();
            Assert.False(handler.DispatchOffUi(old).Success);
            var saved = Assert.IsType<Dictionary<string, object?>>(handler.DispatchOffUi(current).Data);
            Assert.Equal("captured_viewport", saved["kind"]);
            Assert.Equal(png, File.ReadAllBytes(Assert.IsType<string>(saved["file_path"])));
            Assert.True(File.Exists(path));
            var again = Assert.IsType<Dictionary<string, object?>>(handler.DispatchOffUi(current).Data);
            Assert.Equal(saved["artifact_id"], again["artifact_id"]);
        }

        [Fact]
        public void ImportImageArtifact_ValidPngMask_CreatesMaskArtifactAndEnvelope()
        {
            var handler = CreateHandler(out var store);
            var parentId = Guid.NewGuid();
            var png = CreateValidBitmapBytes(ImageFormat.Png);
            var body = JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(png),
                kind = "mask",
                parent_ids = new[] { parentId.ToString("D") },
                metadata = new { source = "gh_geometric_mask", width = 1024 },
            });

            var resp = handler.DispatchOffUi(body);

            Assert.True(resp.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
            Assert.Equal("mask", data["kind"]);
            var idStr = Assert.IsType<string>(data["artifact_id"]);
            Assert.True(Guid.TryParseExact(idStr, "D", out var artifactId));
            var filePath = Assert.IsType<string>(data["file_path"]);
            Assert.True(File.Exists(filePath));
            Assert.EndsWith(".png", filePath, StringComparison.OrdinalIgnoreCase);

            var stored = store.Get(artifactId);
            Assert.NotNull(stored);
            Assert.Equal("mask", stored!.Kind);
            Assert.Single(stored.ParentIds);
            Assert.Equal(parentId, stored.ParentIds[0]);
            Assert.Equal("image/png", stored.Metadata["mime_type"]?.GetValue<string>());
        }

        [Fact]
        public void ImportImageArtifact_ValidJpegAndWebp_CreatesImportedImageArtifact()
        {
            var handler = CreateHandler(out _);
            var jpeg = CreateValidBitmapBytes(ImageFormat.Jpeg);
            var jpegResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(jpeg),
            }));

            Assert.True(jpegResp.Success);
            var jpegData = Assert.IsType<Dictionary<string, object?>>(jpegResp.Data);
            Assert.Equal("imported_image", jpegData["kind"]);
            Assert.EndsWith(".jpg", Assert.IsType<string>(jpegData["file_path"]), StringComparison.OrdinalIgnoreCase);

            var webpResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(CreateValidWebpBytes()),
            }));
            Assert.True(webpResp.Success);
            var webpData = Assert.IsType<Dictionary<string, object?>>(webpResp.Data);
            Assert.EndsWith(".webp", Assert.IsType<string>(webpData["file_path"]), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void ImportImageArtifact_TruncatedPngJpegAndWebp_FailValidation()
        {
            var handler = CreateHandler(out _);
            var truncatedPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00 };
            var pngResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(truncatedPng),
            }));
            Assert.False(pngResp.Success);

            var truncatedJpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
            var jpgResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(truncatedJpeg),
            }));
            Assert.False(jpgResp.Success);

            var truncatedWebp = CreateValidWebpBytes();
            Array.Resize(ref truncatedWebp, truncatedWebp.Length - 4);
            var webpResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(truncatedWebp),
            }));
            Assert.False(webpResp.Success);
        }

        [Fact]
        public void ImportImageArtifact_OversizedPngAndWebpHeaders_FailBeforeDecode()
        {
            var handler = CreateHandler(out var store);

            // Forged PNG IHDR claiming 9000x9000 inside minimal 33-byte header (rejected pre-decode).
            var forgedPng = new byte[]
            {
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x23, 0x28, // 9000
                0x00, 0x00, 0x23, 0x28, // 9000
                0x08, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            };
            var pngResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(forgedPng),
            }));
            Assert.False(pngResp.Success);
            Assert.Contains("dimensions", Assert.IsType<string>(pngResp.Data), StringComparison.OrdinalIgnoreCase);

            // Forged WEBP VP8L claiming 10000x10000 (width-1 = 9999 = 0x270F).
            var forgedWebp = CreateValidWebpBytes();
            uint bits = 9999u | (9999u << 14);
            BitConverter.GetBytes(bits).CopyTo(forgedWebp, 21);
            var webpResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(forgedWebp),
            }));
            Assert.False(webpResp.Success);
            Assert.Contains("dimensions", Assert.IsType<string>(webpResp.Data), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(store.List());
        }

        [Fact]
        public void ImportImageArtifact_OversizedDimensionsAndMetadata_FailBeforeCommit()
        {
            var handler = CreateHandler(out var store);
            var hugePng = CreateValidBitmapBytes(ImageFormat.Png, 8193, 2);
            var dimResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(hugePng),
            }));
            Assert.False(dimResp.Success);
            Assert.Contains("dimensions", Assert.IsType<string>(dimResp.Data), StringComparison.OrdinalIgnoreCase);

            var validPng = CreateValidBitmapBytes(ImageFormat.Png);
            var bigMetaResp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(validPng),
                metadata = new { blob = new string('x', 9000) },
            }));
            Assert.False(bigMetaResp.Success);
            Assert.Contains("metadata", Assert.IsType<string>(bigMetaResp.Data), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(store.List());
        }

        [Fact]
        public void ImportImageArtifact_InvalidBase64AndDisallowedKind_Fail()
        {
            var handler = CreateHandler(out _);
            var bad64 = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = "not-valid-base64!!!",
            }));
            Assert.False(bad64.Success);

            var badKind = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(CreateValidBitmapBytes(ImageFormat.Png)),
                kind = "generated_video",
            }));
            Assert.False(badKind.Success);
        }

        [Fact]
        public void ImportImageArtifact_WebpVp8xWithoutImageChunk_FailsBeforeCommit()
        {
            var handler = CreateHandler(out var store);
            // RIFF WEBP containing only a VP8X metadata chunk (no VP8/VP8L/ANMF image payload).
            byte[] vp8xOnly =
            {
                0x52, 0x49, 0x46, 0x46, // RIFF
                0x16, 0x00, 0x00, 0x00, // chunk size = 22 (total 30 bytes)
                0x57, 0x45, 0x42, 0x50, // WEBP
                0x56, 0x50, 0x38, 0x58, // VP8X
                0x0A, 0x00, 0x00, 0x00, // VP8X payload size = 10
                0x00, 0x00, 0x00, 0x00, // flags
                0x0F, 0x00, 0x00,       // width - 1 = 15 (16px)
                0x0F, 0x00, 0x00,       // height - 1 = 15 (16px)
            };

            var resp = handler.DispatchOffUi(JsonSerializer.Serialize(new
            {
                op = "import_image_artifact",
                image_base64 = Convert.ToBase64String(vp8xOnly),
            }));

            Assert.False(resp.Success);
            Assert.Empty(store.List());
        }

        [Fact]
        public void CaptureDepth_NativeZBufferGrayBytes_CreatesResizedMetricDepthArtifact()
        {
            var handler = CreateHandler(out var store);
            var rawGray = new byte[4 * 4];
            for (int i = 0; i < rawGray.Length; i++)
                rawGray[i] = (byte)(i * 15);

            var resp = handler.Dispatch(JsonSerializer.Serialize(new
            {
                op = "capture_depth",
                width = 128,
                height = 128,
                native_depth_gray8_base64 = Convert.ToBase64String(rawGray),
                native_depth_width = 4,
                native_depth_height = 4,
                native_depth_near = 1200.5,
                native_depth_far = 14500.25,
                native_depth_valid_pixels = 16,
                native_depth_units = "millimeters",
                native_depth_invert = true,
                native_depth_resolved_view = "Perspective",
            }));

            Assert.True(resp.Success);
            var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
            Assert.Equal("depth_map", data["kind"]);
            var artifactId = Guid.ParseExact(Assert.IsType<string>(data["artifact_id"]), "D");
            var stored = store.Get(artifactId);
            Assert.NotNull(stored);
            Assert.Equal("zbuffer_metric", stored!.Metadata["resolved_mode"]?.GetValue<string>());
            Assert.Equal(128, stored.Metadata["width"]?.GetValue<int>());
            Assert.Equal(128, stored.Metadata["height"]?.GetValue<int>());
            Assert.Equal("near_white_far_black", stored.Metadata["orientation"]?.GetValue<string>());

            var pngPath = Assert.IsType<string>(data["file_path"]);
            Assert.True(File.Exists(pngPath));
            using var img = Image.FromFile(pngPath);
            Assert.Equal(128, img.Width);
            Assert.Equal(128, img.Height);
        }
        [Fact]
        public void ImportImageArtifact_ImportedImageWithCompositeOrContactSheetSource_ReturnsArtifactId()
        {
            var handler = CreateHandler(out _);
            var parentId = Guid.NewGuid();
            var png = CreateValidBitmapBytes(ImageFormat.Png, 16, 16);

            foreach (var source in new[] { "gh_composite", "gh_contact_sheet" })
            {
                var body = JsonSerializer.Serialize(new
                {
                    op = "import_image_artifact",
                    image_base64 = Convert.ToBase64String(png),
                    kind = "imported_image",
                    role = "image",
                    parent_ids = new[] { parentId.ToString("D") },
                    metadata = new { source, cell_count = 4 },
                });

                var resp = handler.DispatchOffUi(body);
                Assert.True(resp.Success);
                var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
                Assert.Equal("imported_image", data["kind"]);
                Assert.True(Guid.TryParseExact(Assert.IsType<string>(data["artifact_id"]), "D", out _));
            }
        }

        [Fact]
        public void ImportImage_RejectsStaleExpectedSha256WithConflict409()
        {
            var handler = CreateHandler(out _);
            var imgPath = Path.Combine(_tempRoot, "changed.png");
            File.WriteAllBytes(imgPath, CreateValidBitmapBytes(ImageFormat.Png, 8, 8));

            var body = JsonSerializer.Serialize(new
            {
                op = "import_image",
                file_path = imgPath,
                expected_sha256 = new string('0', 64),
            });

            var resp = handler.DispatchOffUi(body);
            Assert.False(resp.Success);
            Assert.Equal(409, resp.HttpStatus);
        }

        [Fact]
        public void CaptureDepth_WithCameraAndRequireZBufferFalse_StillReturns422WhenNativeUnavailable()
        {
            var handler = CreateHandler(out _);
            var body = JsonSerializer.Serialize(new
            {
                op = "capture_depth",
                width = 512,
                height = 512,
                require_zbuffer = false,
                camera = new
                {
                    projection = "perspective",
                    location = new[] { 0.0, -10.0, 2.0 },
                    direction = new[] { 0.0, 1.0, 0.0 },
                    up = new[] { 0.0, 0.0, 1.0 },
                    frustum = new[] { -0.24, 0.24, -0.24, 0.24, 1.0, 100.0 },
                    axial_target_distance = 10.0,
                    lens_mm = 50.0,
                },
            });

            var resp = handler.Dispatch(body);
            Assert.False(resp.Success);
            Assert.Equal(422, resp.HttpStatus);
        }

        [Fact]
        public void ImportImage_ForwardsClientMetadataWithoutOverwritingServerFields()
        {
            var handler = CreateHandler(out var store);
            var imgPath = Path.Combine(_tempRoot, "meta_test.png");
            var pngBytes = CreateValidBitmapBytes(ImageFormat.Png, 8, 8);
            File.WriteAllBytes(imgPath, pngBytes);

            var body = JsonSerializer.Serialize(new
            {
                op = "import_image",
                file_path = imgPath,
                metadata = new
                {
                    source = "gh_load_image",
                    content_sha256 = "abc123",
                    width = 9999, // must NOT overwrite server-verified width=8
                    mime_type = "text/plain", // must NOT overwrite server-verified image/png
                },
            });

            var resp = handler.DispatchOffUi(body);
            Assert.True(resp.Success);

            var data = Assert.IsType<Dictionary<string, object?>>(resp.Data);
            var artifactIdStr = Assert.IsType<string>(data["artifact_id"]);
            Assert.True(Guid.TryParseExact(artifactIdStr, "D", out var artifactId));
            var stored = store.Get(artifactId);
            Assert.NotNull(stored);
            Assert.Equal("gh_load_image", stored!.Metadata["source"]?.GetValue<string>());
            Assert.Equal("abc123", stored.Metadata["content_sha256"]?.GetValue<string>());
            Assert.Equal("8", stored.Metadata["width"]?.ToJsonString());
            Assert.Equal("image/png", stored.Metadata["mime_type"]?.GetValue<string>());
        }
    }
}
