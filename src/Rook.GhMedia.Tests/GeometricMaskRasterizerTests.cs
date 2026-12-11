using System.Linq;
using Rhino.Geometry;
using Rook.GhMedia.Masking;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class GeometricMaskRasterizerTests
    {
        [Fact]
        public void RasterizeTriangle_FillsInsideAndLeavesOutsideBlack()
        {
            var tri = new Triangle2F(
                new Point2F(16, 16),
                new Point2F(48, 16),
                new Point2F(32, 48));

            var buf = GeometricMaskRasterizer.RasterizeToGrayscaleBuffer(
                width: 64,
                height: 64,
                triangles: new[] { tri });

            Assert.Equal(255, buf[26 * 64 + 32]);
            Assert.Equal(0, buf[2 * 64 + 2]);
        }

        [Fact]
        public void Dilate_IncreasesWhitePixelCount_AndInvertFlipsValues()
        {
            var tri = new Triangle2F(
                new Point2F(20, 20),
                new Point2F(44, 20),
                new Point2F(32, 44));

            var baseBuf = GeometricMaskRasterizer.RasterizeToGrayscaleBuffer(64, 64, new[] { tri });
            var dilatedBuf = GeometricMaskRasterizer.RasterizeToGrayscaleBuffer(64, 64, new[] { tri }, dilatePx: 3);
            var invertedBuf = GeometricMaskRasterizer.RasterizeToGrayscaleBuffer(64, 64, new[] { tri }, invert: true);

            int baseWhite = baseBuf.Count(b => b == 255);
            int dilatedWhite = dilatedBuf.Count(b => b == 255);

            Assert.True(dilatedWhite > baseWhite, $"Expected dilated white pixels ({dilatedWhite}) > base ({baseWhite}).");
            Assert.Equal(0, invertedBuf[26 * 64 + 32]);
            Assert.Equal(255, invertedBuf[2 * 64 + 2]);
        }

        [Fact]
        public void Feather_ProducesIntermediateGrayscaleValues_AndEncodesValidPng()
        {
            var tri = new Triangle2F(
                new Point2F(20, 20),
                new Point2F(44, 20),
                new Point2F(32, 44));

            var feathered = GeometricMaskRasterizer.RasterizeToGrayscaleBuffer(64, 64, new[] { tri }, featherPx: 2);
            Assert.Contains(feathered, b => b > 0 && b < 255);

            var png = GeometricMaskRasterizer.RasterizeToPng(64, 64, new[] { tri }, featherPx: 2);
            Assert.True(png.Length > 24);
            Assert.Equal(0x89, png[0]);
            Assert.Equal(0x50, png[1]);
            Assert.Equal(0x4E, png[2]);
            Assert.Equal(0x47, png[3]);
        }

        [Fact]
        public void ClipPolygonAgainstNearPlane_ClipsBehindCameraVertexToNearPlaneQuad()
        {
            var camLoc = new Point3d(0, 0, 0);
            var camDir = new Vector3d(0, 0, 1);
            const double nearDist = 1.0;

            // Two vertices in front (z = 3), one behind camera (z = -1).
            var clipped = RhinoCameraProjector.ClipPolygonAgainstNearPlane(
                new[]
                {
                    new Point3d(-2, 0, 3),
                    new Point3d(2, 0, 3),
                    new Point3d(0, 0, -1),
                },
                camLoc,
                camDir,
                nearDist);

            Assert.Equal(4, clipped.Count);
            Assert.All(clipped, p => Assert.True(p.Z >= nearDist - 1e-9));
        }
    }
}
