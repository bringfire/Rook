using System;
using System.Text.Json;
using Rook.Handlers;
using Xunit;

namespace Rook.Tests.Handlers
{
    public class CameraOverrideHelperTests
    {
        [Fact]
        public void TryParseCameraOverride_AcceptsValidSpec_AndRejectsInvalidShapes()
        {
            const string validJson = """
            {
              "projection": "two_point",
              "location": [10.0, -20.0, 5.0],
              "direction": [0.0, 1.0, 0.0],
              "up": [0.0, 0.0, 1.0],
              "frustum": [-0.24, 0.24, -0.14, 0.34, 1.0, 200.0],
              "axial_target_distance": 20.0,
              "lens_mm": 50.0
            }
            """;
            using (var doc = JsonDocument.Parse(validJson))
            {
                Assert.True(CameraOverrideHelper.TryParseCameraOverride(doc.RootElement, out var spec, out var err));
                Assert.Null(err);
                Assert.NotNull(spec);
                Assert.Equal(1, spec!.ProjectionKind);
                Assert.Equal(50.0, spec.LensMm);
            }

            foreach (var badJson in new[]
            {
                "null",
                "123",
                """{"projection":"ortho"}""",
                """{"projection":"perspective","location":[1,2,3],"direction":[0,0,0],"up":[0,0,1],"frustum":[-1,1,-1,1,1,10],"axial_target_distance":5,"lens_mm":50}""",
                """{"projection":"perspective","location":[1,2,3],"direction":[0,0,1],"up":[0,0,1],"frustum":[-1,1,-1,1,1,10],"axial_target_distance":5,"lens_mm":50}""",
                """{"projection":"perspective","location":[1,2,3],"direction":[0,1,0],"up":[0,0,1],"frustum":[1,-1,-1,1,1,10],"axial_target_distance":5,"lens_mm":50}""",
                """{"projection":"perspective","location":[1,2,3],"direction":[0,1,0],"up":[0,0,1],"frustum":[-1,1,-1,1,0,10],"axial_target_distance":5,"lens_mm":50}""",
                """{"projection":"perspective","location":[1,2,3],"direction":[0,1,0],"up":[0,0,1],"frustum":[-1,1,-1,1,1,10],"axial_target_distance":-1,"lens_mm":50}""",
            })
            {
                using var doc = JsonDocument.Parse(badJson);
                Assert.False(CameraOverrideHelper.TryParseCameraOverride(doc.RootElement, out var badSpec, out var badErr));
                Assert.Null(badSpec);
                Assert.False(string.IsNullOrEmpty(badErr));
            }
        }

        [Fact]
        public void ParseRequest_RejectsCameraWithZoomExtents_AndRejectsNullCamera()
        {
            const string withZoom = """
            {
              "captureBackend": "tier3",
              "zoomExtents": true,
              "camera": {
                "projection": "perspective",
                "location": [0, -10, 0],
                "direction": [0, 1, 0],
                "up": [0, 0, 1],
                "frustum": [-0.24, 0.24, -0.24, 0.24, 1.0, 100.0],
                "axial_target_distance": 10.0,
                "lens_mm": 50.0
              }
            }
            """;
            Assert.Throws<ArgumentException>(() => ViewportHandler.ParseRequest(withZoom));

            const string nullCam = """
            {
              "captureBackend": "tier3",
              "camera": null
            }
            """;
            Assert.Throws<ArgumentException>(() => ViewportHandler.ParseRequest(nullCam));
        }

        [Fact]
        public void AdaptFrustumToAspect_PreservesFrustumCenter()
        {
            CameraOverrideHelper.AdaptFrustumToAspect(-0.2, 0.2, 0.1, 0.5, 1376, 768,
                out var l, out var r, out var b, out var t);
            Assert.InRange(Math.Abs(0.5 * (l + r) - 0.0), 0.0, 1e-12);
            Assert.InRange(Math.Abs(0.5 * (b + t) - 0.3), 0.0, 1e-12);
            Assert.InRange(Math.Abs(((r - l) / (t - b)) - (1376.0 / 768.0)), 0.0, 1e-12);
        }

        [Fact]
        public void ComputeAppliedCameraHash_MatchesCrossLanguageCanonicalVector()
        {
            // Pinned SHA-256 of:
            // cam_v2|perspective|0.000000e+00,1.234568e+05,2.400000e-05|0.000000e+00,9.701425e-01,-2.425356e-01|0.000000e+00,0.000000e+00,1.000000e+00|-2.400000e-02,2.400000e-02,-1.350000e-02,1.350000e-02
            var hash = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective",
                -0.0, 123456.789, 2.4e-5,
                0.0, 2.0, -0.5,
                0.0, 0.0, 4.0,
                -2.4e-5, 2.4e-5, -1.35e-5, 1.35e-5, 0.001, 500.0);

            var hashNormalized = CameraOverrideHelper.ComputeAppliedCameraHash(
                "PERSPECTIVE",
                0.0, 123456.789, 2.4e-5,
                0.0, 1.0, -0.25,
                0.0, 0.0, 1.0,
                -2.4e-5, 2.4e-5, -1.35e-5, 1.35e-5, 0.001, 500.0);

            // Proportional near-plane nudge (matching OpenGL / Z-buffer auto-tightening) preserves cam_v2 hash.
            const double scale = 0.9999675;
            var hashScaledClip = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective",
                0.0, 123456.789, 2.4e-5,
                0.0, 1.0, -0.25,
                0.0, 0.0, 1.0,
                -2.4e-5 * scale, 2.4e-5 * scale, -1.35e-5 * scale, 1.35e-5 * scale, 0.001 * scale, 500.0 * 1.02);

            Assert.Equal(64, hash.Length);
            Assert.Equal(hash, hashNormalized);
            Assert.Equal(hash, hashScaledClip);

            // Shifting parallel clip planes also preserves cam_v2 hash while preserving world extents.
            var par1 = CameraOverrideHelper.ComputeAppliedCameraHash(
                "parallel", 10, 20, 30, 0, 1, 0, 0, 0, 1,
                -1000.0, 1000.0, -500.0, 500.0, 10582.0, 33657.0);
            var par2 = CameraOverrideHelper.ComputeAppliedCameraHash(
                "parallel", 10, 20, 30, 0, 1, 0, 0, 0, 1,
                -1000.0, 1000.0, -500.0, 500.0, 9556.0, 34455.0);
            Assert.Equal(par1, par2);

            // Compute SHA-256 directly from the pinned canonical UTF-8 string to lock cross-language formatting.
            const string expectedCanonical =
                "cam_v2|perspective|0.000000e+00,1.234568e+05,2.400000e-05|" +
                "0.000000e+00,9.701425e-01,-2.425356e-01|" +
                "0.000000e+00,0.000000e+00,1.000000e+00|" +
                "-2.400000e-02,2.400000e-02,-1.350000e-02,1.350000e-02";
            using var sha = System.Security.Cryptography.SHA256.Create();
            var expectedHash = BitConverter.ToString(
                sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(expectedCanonical)))
                .Replace("-", string.Empty)
                .ToLowerInvariant();
            Assert.Equal(expectedHash, hash);

            // Round-half-to-even midpoint & boundary parity across C#, GH, and C++
            Assert.Equal("1.234568e+06", CameraOverrideHelper.FormatCanonicalDouble(1234568.5));
            Assert.Equal("1.234568e+06", CameraOverrideHelper.FormatCanonicalDouble(1234567.5));
            Assert.Equal("-1.234568e+06", CameraOverrideHelper.FormatCanonicalDouble(-1234568.5));
            Assert.Equal("1.000000e+00", CameraOverrideHelper.FormatCanonicalDouble(0.99999996));
            Assert.Equal("2.400000e-05", CameraOverrideHelper.FormatCanonicalDouble(2.4e-5));
            Assert.Equal("0.000000e+00", CameraOverrideHelper.FormatCanonicalDouble(-0.0));
        }

        [Fact]
        public void ClipBoundsPolicy_CustomRenderMeshExtensionChangesClipFarWithoutCorruptingOpticalHash()
        {
            // Mirrors C++ CRhinoDoc::BoundingBox(false, true, true) vs RhinoCommon BoundingBoxVisible:
            // custom render meshes extend clipFar while clip-plane-invariant cam_v2 hash stays aligned.
            double minNear = 1e-3;
            double baseBbNear = 10.0;
            double baseBbFar = 100.0;
            double displacedMeshBbFar = 160.0;

            double clipNear = Math.Max(minNear, baseBbNear * 0.99);
            double clipFarBase = Math.Max(baseBbFar * 1.01, clipNear * 1.05);
            double clipFarWithCustomMesh = Math.Max(displacedMeshBbFar * 1.01, clipNear * 1.05);

            Assert.True(clipFarWithCustomMesh > clipFarBase);

            var baseHash = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective", 0, 0, 10, 0, 1, 0, 0, 0, 1,
                -1, 1, -1, 1, clipNear, clipFarBase);
            var meshHash = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective", 0, 0, 10, 0, 1, 0, 0, 0, 1,
                -1, 1, -1, 1, clipNear, clipFarWithCustomMesh);

            Assert.Equal(baseHash, meshHash);

            // Verify native depth in VisionHandler.cpp uses BoundingBox(false, true, true)
            // so custom render meshes match RhinoCommon's doc.Objects.BoundingBoxVisible.
            var dir = AppContext.BaseDirectory;
            string? cppPath = null;
            for (int up = 0; up < 8 && dir != null; up++)
            {
                var candidate = System.IO.Path.Combine(dir, "src", "RookNative", "Handlers", "VisionHandler.cpp");
                if (System.IO.File.Exists(candidate))
                {
                    cppPath = candidate;
                    break;
                }
                dir = System.IO.Directory.GetParent(dir)?.FullName;
            }
            Assert.NotNull(cppPath);
            var cppSource = System.IO.File.ReadAllText(cppPath!);
            Assert.Contains("pDoc->BoundingBox(false, true, true)", cppSource, StringComparison.Ordinal);
            Assert.Contains("RookNative_GetVisibleDocumentBoundingBox", cppSource, StringComparison.Ordinal);
            Assert.DoesNotContain("pDoc->BoundingBox(false, false, true)", cppSource, StringComparison.Ordinal);

            var rootDir = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(cppPath!))))!;
            var helperCs = System.IO.File.ReadAllText(System.IO.Path.Combine(rootDir, "src", "Rook", "Handlers", "CameraOverrideHelper.cs"));
            var projectorCs = System.IO.File.ReadAllText(System.IO.Path.Combine(rootDir, "src", "Rook.GhMedia", "Masking", "RhinoCameraProjector.cs"));
            Assert.Contains("TryGetVisibleDocumentBoundingBox", helperCs, StringComparison.Ordinal);
            Assert.Contains("TryGetVisibleDocumentBoundingBox", projectorCs, StringComparison.Ordinal);
        }

        [Fact]
        public void IsDetachedProjectionAccepted_RejectsLockedDetailHashMismatchOrFailedSet()
        {
            var expected = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective", 10, -20, 5, 0, 1, 0, 0, 0, 1,
                -1, 1, -1, 1, 0.1, 100.0);
            var unchangedLockedDetailHash = CameraOverrideHelper.ComputeAppliedCameraHash(
                "perspective", 0, -50, 12, 0, 1, 0, 0, 0, 1,
                -1, 1, -1, 1, 0.1, 100.0);

            Assert.False(CameraOverrideHelper.IsDetachedProjectionAccepted(false, true, expected, expected));
            Assert.False(CameraOverrideHelper.IsDetachedProjectionAccepted(true, true, expected, unchangedLockedDetailHash));
            Assert.False(CameraOverrideHelper.IsDetachedProjectionAccepted(true, false, expected, expected));
            Assert.True(CameraOverrideHelper.IsDetachedProjectionAccepted(true, true, expected, expected));
        }

        [Fact]
        public void VisionHandler_ScopedZBufferVisibilityId_RestoresOriginalUuidInsteadOfClearingLiveViewport()
        {
            var dir = AppContext.BaseDirectory;
            string? cppPath = null;
            for (int up = 0; up < 8 && dir != null; up++)
            {
                var candidate = System.IO.Path.Combine(dir, "src", "RookNative", "Handlers", "VisionHandler.cpp");
                if (System.IO.File.Exists(candidate))
                {
                    cppPath = candidate;
                    break;
                }
                dir = System.IO.Directory.GetParent(dir)?.FullName;
            }
            Assert.NotNull(cppPath);
            var cppSource = System.IO.File.ReadAllText(cppPath!);

            var start = cppSource.IndexOf("struct ScopedZBufferVisibilityId", StringComparison.Ordinal);
            Assert.True(start >= 0, "ScopedZBufferVisibilityId struct not found in VisionHandler.cpp");
            var end = cppSource.IndexOf("zbuffer.Capture()", start, StringComparison.Ordinal);
            Assert.True(end > start, "zbuffer.Capture() boundary not found after ScopedZBufferVisibilityId");
            var snippet = cppSource.Substring(start, end - start);

            Assert.Contains("ChangeViewportId(originalId)", snippet, StringComparison.Ordinal);
            Assert.Contains("pZVp != &captureViewport", snippet, StringComparison.Ordinal);
            Assert.Contains("currentId != visibilityViewportId", snippet, StringComparison.Ordinal);
            Assert.DoesNotContain("vp->m_v.m_vp.ChangeViewportId(ON_nil_uuid)", snippet, StringComparison.Ordinal);
        }
    }
}
