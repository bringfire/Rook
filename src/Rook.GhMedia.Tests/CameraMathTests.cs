using System;
using System.Collections.Generic;
using Rook.GhMedia.Camera;
using Rook.GhMedia.Tokens;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class CameraMathTests
    {
        public static IEnumerable<object[]> AppliedCameraHashParityVectors()
        {
            yield return new object[]
            {
                "perspective",
                10.5, -20.25, 3.0,
                0.0, 2.0, -0.5,
                0.0, 0.0, 4.0,
                -2.4e-5, 2.4e-5, -1.35e-5, 1.35e-5, 1.0e-3, 500.0,
                "ea44fd45dc6777fe08328783e544fb0f26b39892f88c2cfef947d04bf5f78480" // checked against canonical string helper below
            };
        }

        [Fact]
        public void ComputeRightHandedFrame_Plus90DegreeRoll_BanksRightLookingAlongForward()
        {
            var eye = new Vec3(0, -10, 0);
            var aim = new Vec3(0, 0, 0);

            var zeroRoll = CameraMath.ComputeRightHandedFrame(eye, aim, rollDegrees: 0.0);
            Assert.InRange(Math.Abs(zeroRoll.Right.X - 1.0), 0.0, 1e-9);
            Assert.InRange(Math.Abs(zeroRoll.Up.Z - 1.0), 0.0, 1e-9);

            // Looking along +Y: +90 deg CW roll turns Right (+X) to -Z, Up (+Z) to +X.
            var rolled = CameraMath.ComputeRightHandedFrame(eye, aim, rollDegrees: 90.0);
            Assert.InRange(Math.Abs(rolled.Forward.Y - 1.0), 0.0, 1e-9);
            Assert.InRange(Math.Abs(rolled.Right.Z - (-1.0)), 0.0, 1e-9);
            Assert.InRange(Math.Abs(rolled.Up.X - 1.0), 0.0, 1e-9);
            // Right x Up == -Forward (camera Z points toward viewer)
            var camZ = rolled.Right.Cross(rolled.Up);
            Assert.InRange((camZ + rolled.Forward).Length, 0.0, 1e-9);
        }

        [Fact]
        public void AuthorCamera_Perspective50mm_UsesRhino12mmFilmGate()
        {
            var token = CameraMath.AuthorCamera(
                eye: new Vec3(0, -25, 4),
                aimPoint: new Vec3(0, 0, 4),
                projection: CameraProjection.Perspective,
                lensMm: 50.0);

            double near = token.FrustumNear;
            double expectedHalf = near * (12.0 / 50.0);
            Assert.InRange(Math.Abs(token.FrustumRight - expectedHalf), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.FrustumLeft + expectedHalf), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.FrustumTop - expectedHalf), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.FrustumBottom + expectedHalf), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.AxialTargetDistance - 25.0), 0.0, 1e-6);
        }

        [Fact]
        public void AuthorCamera_TwoPoint_ShiftsFrustumVerticallyAndRejectsInvalidVerticalOrRoll()
        {
            var token = CameraMath.AuthorCamera(
                eye: new Vec3(0, -20, 2),
                aimPoint: new Vec3(0, 0, 12),
                projection: CameraProjection.TwoPoint,
                lensMm: 35.0);

            Assert.Equal("two_point", token.Projection);
            Assert.InRange(Math.Abs(token.UpZ - 1.0), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.DirectionZ), 0.0, 1e-9);
            Assert.InRange(Math.Abs(token.AxialTargetDistance - 20.0), 0.0, 1e-6);

            double half = token.FrustumNear * (12.0 / 35.0);
            double expectedShift = token.FrustumNear * (10.0 / 20.0);
            Assert.InRange(Math.Abs(token.FrustumTop - (half + expectedShift)), 0.0, 1e-6);
            Assert.InRange(Math.Abs(token.FrustumBottom - (-half + expectedShift)), 0.0, 1e-6);

            Assert.Throws<ArgumentException>(() => CameraMath.AuthorCamera(
                new Vec3(0, 0, 0), new Vec3(0, 0, 20), CameraProjection.TwoPoint));
            Assert.Throws<ArgumentException>(() => CameraMath.AuthorCamera(
                new Vec3(0, -10, 0), new Vec3(0, 0, 0), CameraProjection.TwoPoint, rollDegrees: 5.0));
        }

        [Fact]
        public void AuthorCamera_Parallel_Uses24mmFilmHeightEquivalenceWhenWidthOmitted()
        {
            var token = CameraMath.AuthorCamera(
                eye: new Vec3(0, -100, 0),
                aimPoint: new Vec3(0, 0, 0),
                projection: CameraProjection.Parallel,
                lensMm: 24.0);

            Assert.Equal("parallel", token.Projection);
            // d * (24 / 24) = 100 -> half = 50.
            Assert.InRange(Math.Abs(token.FrustumRight - 50.0), 0.0, 1e-6);
            Assert.InRange(Math.Abs(token.FrustumLeft + 50.0), 0.0, 1e-6);
        }

        [Fact]
        public void AdaptFrustumToAspect_PreservesOffCenterShiftedCenter()
        {
            var shifted = CameraMath.AdaptFrustumToAspect(-0.2, 0.2, 0.1, 0.5, width: 1600, height: 900);
            double cx = 0.5 * (shifted.Left + shifted.Right);
            double cy = 0.5 * (shifted.Bottom + shifted.Top);
            Assert.InRange(Math.Abs(cx - 0.0), 0.0, 1e-12);
            Assert.InRange(Math.Abs(cy - 0.3), 0.0, 1e-12);
            Assert.InRange(Math.Abs(((shifted.Right - shifted.Left) / (shifted.Top - shifted.Bottom)) - (1600.0 / 900.0)), 0.0, 1e-12);

            var portrait = CameraMath.AdaptFrustumToAspect(-0.2, 0.2, 0.1, 0.5, width: 768, height: 1376);
            Assert.InRange(Math.Abs(0.5 * (portrait.Bottom + portrait.Top) - 0.3), 0.0, 1e-12);
            Assert.InRange(Math.Abs(((portrait.Right - portrait.Left) / (portrait.Top - portrait.Bottom)) - (768.0 / 1376.0)), 0.0, 1e-12);
        }

        [Fact]
        public void ComputeTargetDistance_UsesMidClipFallbackWhenUnsetOrBehindEye()
        {
            var eye = new Vec3(0, 0, 0);
            var dir = new Vec3(0, 1, 0);
            Assert.Equal(50.5, CameraMath.ComputeTargetDistance(eye, dir, null, 1.0, 100.0));
            Assert.Equal(50.5, CameraMath.ComputeTargetDistance(eye, dir, new Vec3(0, -10, 0), 1.0, 100.0));
            Assert.Equal(25.0, CameraMath.ComputeTargetDistance(eye, dir, new Vec3(0, 25, 5), 1.0, 100.0));
        }

        [Fact]
        public void CameraToken_HashExcludesNameAndAimTarget_AndMatchesAppliedHashVector()
        {
            var camA = CameraMath.AuthorCamera(new Vec3(10, -20, 3), new Vec3(10, 0, 3), CameraProjection.Perspective, 50.0, name: "Shot A");
            var camB = camA with { Name = "Shot B (Renamed)", AimTargetX = 999.0 };
            Assert.Equal(camA.Hash, camB.Hash);

            var hash1 = RecipeHasher.ComputeAppliedCameraHash(
                "perspective",
                -0.0, 123456.789, 2.4e-5,
                0.0, 2.0, -0.5,
                0.0, 0.0, 4.0,
                -2.4e-5, 2.4e-5, -1.35e-5, 1.35e-5, 0.001, 500.0);

            var hash2 = RecipeHasher.ComputeAppliedCameraHash(
                "PERSPECTIVE",
                0.0, 123456.789, 2.4e-5,
                0.0, 1.0, -0.25,
                0.0, 0.0, 1.0,
                -2.4e-5, 2.4e-5, -1.35e-5, 1.35e-5, 0.001, 500.0);

            // Scaling (l, r, b, t, near) by an OpenGL clip nudge preserves cam_v2 hash in perspective/two_point.
            const double scale = 0.9999675;
            var hash3 = RecipeHasher.ComputeAppliedCameraHash(
                "perspective",
                0.0, 123456.789, 2.4e-5,
                0.0, 1.0, -0.25,
                0.0, 0.0, 1.0,
                -2.4e-5 * scale, 2.4e-5 * scale, -1.35e-5 * scale, 1.35e-5 * scale, 0.001 * scale, 500.0 * 1.02);

            Assert.Equal(hash1, hash2);
            Assert.Equal(hash1, hash3);

            const string expectedCanonical =
                "cam_v2|perspective|0.000000e+00,1.234568e+05,2.400000e-05|" +
                "0.000000e+00,9.701425e-01,-2.425356e-01|" +
                "0.000000e+00,0.000000e+00,1.000000e+00|" +
                "-2.400000e-02,2.400000e-02,-1.350000e-02,1.350000e-02";
            var expectedHash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(expectedCanonical)))
                .ToLowerInvariant();
            Assert.Equal(expectedHash, hash1);

            // Round-half-to-even midpoint & boundary parity across GH, C#, and C++
            Assert.Equal("1.234568e+06", RecipeHasher.FormatCanonicalDouble(1234568.5));
            Assert.Equal("1.234568e+06", RecipeHasher.FormatCanonicalDouble(1234567.5));
            Assert.Equal("-1.234568e+06", RecipeHasher.FormatCanonicalDouble(-1234568.5));
            Assert.Equal("1.000000e+00", RecipeHasher.FormatCanonicalDouble(0.99999996));
            Assert.Equal("2.400000e-05", RecipeHasher.FormatCanonicalDouble(2.4e-5));
            Assert.Equal("0.000000e+00", RecipeHasher.FormatCanonicalDouble(-0.0));

            var segs = CameraMath.BuildFrustumWireframeSegments(camA, 20.0, 1376, 768);
            Assert.Equal(17, segs.Count);
        }
    }
}
