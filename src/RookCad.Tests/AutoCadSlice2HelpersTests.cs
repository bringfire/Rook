using System;
using Rook.Cad;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadSlice2HelpersTests
    {
        [Theory]
        [InlineData("1A4F", true, 0x1A4F)]
        [InlineData("0x2b", true, 0x2B)]
        [InlineData("0", false, 0)]
        [InlineData("", false, 0)]
        [InlineData("XYZ", false, 0)]
        public void TryParseHexHandle_ValidatesAndNormalizesHex(string raw, bool expectedOk, long expectedVal)
        {
            var ok = AutoCadDocumentResolver.TryParseHexHandle(raw, out var val);
            Assert.Equal(expectedOk, ok);
            if (expectedOk)
            {
                Assert.Equal(expectedVal, val);
            }
        }

        [Theory]
        [InlineData("", "none")]
        [InlineData(@"C:\proj\xrefs\A.dwg", "absolute")]
        [InlineData(@"\\server\share\A.dwg", "absolute")]
        [InlineData(@"..\xrefs\A.dwg", "relative")]
        [InlineData("xrefs/A.dwg", "relative")]
        [InlineData("A.dwg", "saved_path_only")]
        public void XrefService_ClassifyPathType_IsZeroIoAndDeterministic(string path, string expected)
        {
            Assert.Equal(expected, AutoCadXrefService.ClassifyPathType(path));
        }

        [Fact]
        public void XrefService_DecomposeTransformMatrix_ExtractsTranslationScaleAndRotation()
        {
            var cos = Math.Cos(Math.PI / 2.0);
            var sin = Math.Sin(Math.PI / 2.0);
            // Scale (2, 3, 1), rotate +90deg around Z, translate (10, 20, 5).
            var matrix16 = new[]
            {
                2.0 * cos, -3.0 * sin, 0.0, 10.0,
                2.0 * sin,  3.0 * cos, 0.0, 20.0,
                0.0,        0.0,       1.0,  5.0,
                0.0,        0.0,       0.0,  1.0,
            };

            AutoCadXrefService.DecomposeTransformMatrix(matrix16, out var pt, out var scale, out var rot);
            Assert.Equal(10.0, pt[0], 6);
            Assert.Equal(20.0, pt[1], 6);
            Assert.Equal(5.0, pt[2], 6);
            Assert.Equal(2.0, scale[0], 6);
            Assert.Equal(3.0, scale[1], 6);
            Assert.Equal(1.0, scale[2], 6);
            Assert.Equal(Math.PI / 2.0, rot, 6);
        }

        [Fact]
        public void EntityQueryService_TypeLayerSpaceAndXdataMatchers_WorkAcrossXrefPrefixesAndAliases()
        {
            Assert.True(AutoCadEntityQueryService.MatchesEntityType("DBText", new[] { "text" }));
            Assert.True(AutoCadEntityQueryService.MatchesEntityType("Polyline", new[] { "lwpolyline" }));
            Assert.True(AutoCadEntityQueryService.MatchesEntityType("BlockReference", new[] { "insert" }));
            Assert.False(AutoCadEntityQueryService.MatchesEntityType("Circle", new[] { "line" }));

            var rawLayer = "X-ARCH|A-WALL-CORE";
            var effective = AutoCadEntityQueryService.SplitXrefLayer(rawLayer);
            Assert.Equal("A-WALL-CORE", effective);
            Assert.True(AutoCadEntityQueryService.MatchesLayer(rawLayer, effective, new[] { "A-WALL-*" }));
            Assert.True(AutoCadEntityQueryService.MatchesLayer(rawLayer, effective, new[] { "X-ARCH|*" }));
            Assert.False(AutoCadEntityQueryService.MatchesLayer(rawLayer, effective, new[] { "A-DOOR-*" }));

            Assert.True(AutoCadEntityQueryService.MatchesSpace("model_space", null));
            Assert.True(AutoCadEntityQueryService.MatchesSpace("paper_space:A-101", new[] { "paper_space" }));
            Assert.True(AutoCadEntityQueryService.MatchesSpace("paper_space:A-101", new[] { "paper_space:A-101" }));
            Assert.False(AutoCadEntityQueryService.MatchesSpace("paper_space:A-102", new[] { "paper_space:A-101" }));

            var xdata = AutoCadEntityQueryService.DecodeXdataTypedValues(new[]
            {
                (1001, (object?)"ROOK_APP"),
                (1000, "UNIT:201"),
                (1070, 42),
            });
            var app = Assert.Single(xdata);
            Assert.Equal("ROOK_APP", app.AppName);
            Assert.Equal(2, app.Entries.Count);
            Assert.True(AutoCadEntityQueryService.MatchesXdata(xdata, "rook_app", "201"));
            Assert.False(AutoCadEntityQueryService.MatchesXdata(xdata, "OTHER_APP", "201"));
        }

        [Fact]
        public void EntityQueryService_TransformBoundingBox_HandlesRotationAndTranslation()
        {
            // Box [0..2, 0..1, 0..0], rotate +90deg around Z, translate (5, 0, 0) => X in [4..5], Y in [0..2].
            var matrix16 = new[]
            {
                0.0, -1.0, 0.0, 5.0,
                1.0,  0.0, 0.0, 0.0,
                0.0,  0.0, 1.0, 0.0,
                0.0,  0.0, 0.0, 1.0,
            };
            var box = AutoCadEntityQueryService.TransformBoundingBox(new[] { 0.0, 0.0, 0.0 }, new[] { 2.0, 1.0, 0.0 }, matrix16);
            Assert.Equal(4.0, box.Min[0], 6);
            Assert.Equal(0.0, box.Min[1], 6);
            Assert.Equal(5.0, box.Max[0], 6);
            Assert.Equal(2.0, box.Max[1], 6);
        }

        [Fact]
        public void UiSyncService_ComputeDcsZoomBox_AppliesAspectAndPadding()
        {
            var (cx, cy, w, h) = AutoCadUiSyncService.ComputeDcsZoomBox(
                min: new[] { 10.0, 20.0, 0.0 },
                max: new[] { 30.0, 30.0, 0.0 },
                target: new[] { 0.0, 0.0, 0.0 },
                viewDirection: new[] { 0.0, 0.0, 1.0 },
                viewTwistRadians: 0.0,
                currentViewWidth: 200.0,
                currentViewHeight: 100.0,
                paddingFactor: 1.2);

            Assert.Equal(20.0, cx, 6);
            Assert.Equal(25.0, cy, 6);
            Assert.Equal(24.0, w, 6);
            Assert.Equal(12.0, h, 6);
        }

        [Fact]
        public void UiSyncService_ComputeDcsZoomBox_HandlesNearVerticalArbitraryAxisSwitch()
        {
            // ViewDirection within 1/64 in X & Y switches arbitrary axis reference to +Y,
            // so DX is along +X (because (+Y) x (+Z) = +X) and DY is along +Y ((+Z) x (+X) = +Y).
            var (cx, cy, w, h) = AutoCadUiSyncService.ComputeDcsZoomBox(
                min: new[] { 0.0, 0.0, 0.0 },
                max: new[] { 10.0, 4.0, 2.0 },
                target: new[] { 0.0, 0.0, 0.0 },
                viewDirection: new[] { 0.005, 0.005, 1.0 },
                viewTwistRadians: 0.0,
                currentViewWidth: 100.0,
                currentViewHeight: 100.0,
                paddingFactor: 1.0);

            Assert.InRange(cx, 4.9, 5.1);
            Assert.InRange(cy, 1.9, 2.1);
            Assert.Equal(w, h, 6);
            Assert.True(w >= 10.0);
        }

        [Fact]
        public void UiSyncService_ComputeDcsZoomBox_AppliesTwistAndObliqueView()
        {
            // View from +X looking at origin: un-twisted DX = +Y, DY = +Z.
            // With 90 deg twist, horizontal spans Z instead of Y.
            var (cx, cy, w, h) = AutoCadUiSyncService.ComputeDcsZoomBox(
                min: new[] { 0.0, 0.0, 0.0 },
                max: new[] { 2.0, 10.0, 4.0 },
                target: new[] { 1.0, 5.0, 2.0 },
                viewDirection: new[] { 1.0, 0.0, 0.0 },
                viewTwistRadians: Math.PI / 2.0,
                currentViewWidth: 100.0,
                currentViewHeight: 100.0,
                paddingFactor: 1.0);

            Assert.Equal(0.0, cx, 6);
            Assert.Equal(0.0, cy, 6);
            Assert.Equal(10.0, w, 6);
            Assert.Equal(10.0, h, 6);
        }

        [Fact]
        public void UiSyncService_ComputePerspectiveZoom_TargetsBoxCenterAndBacksOffCamera()
        {
            var (target, dir, width, height) = AutoCadUiSyncService.ComputePerspectiveZoom(
                min: new[] { 0.0, 0.0, 0.0 },
                max: new[] { 10.0, 10.0, 10.0 },
                viewDirection: new[] { 0.0, 0.0, 1.0 },
                viewTwistRadians: 0.0,
                lensLengthMm: 50.0,
                currentViewWidth: 200.0,
                currentViewHeight: 100.0,
                paddingFactor: 1.2);

            Assert.Equal(5.0, target[0], 6);
            Assert.Equal(5.0, target[1], 6);
            Assert.Equal(5.0, target[2], 6);
            Assert.Equal(12.0, height, 6);
            Assert.Equal(24.0, width, 6);
            // Distance must exceed half-depth (5) + halfHeight / (12 / 50) = 5 + 25 = 30.
            Assert.Equal(0.0, dir[0], 6);
            Assert.Equal(0.0, dir[1], 6);
            Assert.True(dir[2] >= 30.0 - 1e-6);
        }

        [Fact]
        public void DocumentResolver_EvaluateAutoCadIdle_FailsClosedOnCmdActiveErrorAndChecksCmdNamesIndependently()
        {
            var idleOk = AutoCadDocumentResolver.EvaluateAutoCadIdle(
                name => name == "CMDACTIVE" ? 0 : throw new InvalidOperationException("CMDNAMES unavailable"),
                out var okErr);
            Assert.True(idleOk);
            Assert.Null(okErr);

            var busyWithoutNames = AutoCadDocumentResolver.EvaluateAutoCadIdle(
                name => name == "CMDACTIVE" ? 1 : throw new InvalidOperationException("CMDNAMES unavailable"),
                out var busyErr);
            Assert.False(busyWithoutNames);
            Assert.NotNull(busyErr);
            Assert.Equal(CadErrorCode.AutoCadNotIdle, busyErr!.ErrorCode);
            Assert.Equal(409, busyErr.HttpStatus);

            var failedCmdActive = AutoCadDocumentResolver.EvaluateAutoCadIdle(
                _ => throw new InvalidOperationException("CMDACTIVE read failed"),
                out var failClosedErr);
            Assert.False(failedCmdActive);
            Assert.NotNull(failClosedErr);
            Assert.Equal(CadErrorCode.AutoCadNotIdle, failClosedErr!.ErrorCode);
            Assert.Equal(409, failClosedErr.HttpStatus);
        }

        [Fact]
        public void EntityQueryService_ShouldTraverseXref_DescendsIntoAncestorsForNestedPatterns()
        {
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("A", "A", new[] { "A>B" }));
            Assert.False(AutoCadEntityQueryService.MatchesXrefNameFilter("A", "A", new[] { "A>B" }));
            Assert.True(AutoCadEntityQueryService.MatchesXrefNameFilter("B", "A>B", new[] { "A>B" }));

            // Leaf filter without '>' traverses A so it can reach A>B.
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("A", "A", new[] { "B" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("X", "X", new[] { "C>D" }));

            // Nested '*' wildcard spans '>' so ancestors like A>B>C keep traversing for A>*>D.
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("C", "A>B>C", new[] { "A>*>D" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("B", "X>B", new[] { "A>*>D" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("C", "A>B>C", new[] { "A>B>X" }));

            // '?' wildcard can also span '>' (MatchesGlob maps '?' to '.'), so ancestors keep traversing.
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("A", "A", new[] { "A?B>C" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("X", "X", new[] { "A?B>C" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("X", "A>X", new[] { "A?B>C" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("AX", "AX", new[] { "A?B>C" }));

            // Nested multi-character wildcard and terminal '>' pruning.
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("AXZ", "AXZ", new[] { "A*Z>D" }));
            Assert.True(AutoCadEntityQueryService.ShouldTraverseXref("B", "A>B", new[] { "A>*" }));
            Assert.False(AutoCadEntityQueryService.ShouldTraverseXref("A", "A", new[] { "A>" }));
            Assert.True(AutoCadEntityQueryService.CanMatchDescendant("A", "A>B"));
            Assert.False(AutoCadEntityQueryService.CanMatchDescendant("A>X", "A?B>C"));
        }

        [Fact]
        public void EntityQueryService_MatchesGlob_IsLinearTimeAndCultureConsistent()
        {
            var pathologicalInput = new string('a', 60) + "b";
            var pathologicalPattern = "*a*a*a*a*a*a*a*a*a*a*c";
            var kmpInput = new string('a', 4000);
            var kmpPattern1 = "*" + new string('a', 2000) + "b";
            var kmpPattern2 = "*" + new string('a', 2000) + "b*";

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.False(AutoCadEntityQueryService.MatchesGlob(pathologicalInput, pathologicalPattern));
            Assert.False(AutoCadEntityQueryService.MatchesGlob(kmpInput, kmpPattern1));
            Assert.False(AutoCadEntityQueryService.MatchesGlob(kmpInput, kmpPattern2));
            Assert.True(sw.ElapsedMilliseconds < 250, $"MatchesGlob took {sw.ElapsedMilliseconds}ms");

            Assert.False(AutoCadEntityQueryService.MatchesGlob("a\nb", "*"));
            Assert.True(AutoCadEntityQueryService.MatchesGlob("a\nb", "*\n*"));
            Assert.True(AutoCadEntityQueryService.MatchesGlob("A>B>C", "A>*>C"));

            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
                Assert.Equal(
                    AutoCadEntityQueryService.CanMatchDescendant("İ", "i>D"),
                    AutoCadEntityQueryService.MatchesGlob("İ>D", "i>D"));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = prevCulture;
            }
        }

        [Fact]
        public void EntityQueryService_MatchesHostXrefHandle_MatchesExactChainOrRootSegment()
        {
            Assert.True(AutoCadEntityQueryService.MatchesHostXrefHandle("10>20", null));
            Assert.True(AutoCadEntityQueryService.MatchesHostXrefHandle("10>20", "10>20"));
            Assert.False(AutoCadEntityQueryService.MatchesHostXrefHandle("10>21", "10>20"));
            Assert.True(AutoCadEntityQueryService.MatchesHostXrefHandle("10>20", "10"));
            Assert.False(AutoCadEntityQueryService.MatchesHostXrefHandle("10>20", "20"));
        }

        [Fact]
        public void XrefService_DecomposeTransformMatrix_PreservesNegativeMirrorScaleSign()
        {
            // Scale (-1, 1, 1), rotation 0, translate (4, 5, 0).
            var matrix16 = new[]
            {
                -1.0, 0.0, 0.0, 4.0,
                 0.0, 1.0, 0.0, 5.0,
                 0.0, 0.0, 1.0, 0.0,
                 0.0, 0.0, 0.0, 1.0,
            };

            AutoCadXrefService.DecomposeTransformMatrix(matrix16, out var pt, out var scale, out var rot);
            Assert.Equal(4.0, pt[0], 6);
            Assert.Equal(5.0, pt[1], 6);
            Assert.Equal(-1.0, scale[0], 6);
            Assert.Equal(1.0, scale[1], 6);
            Assert.Equal(1.0, scale[2], 6);
            Assert.Equal(0.0, rot, 6);
        }

        [Fact]
        public void EntityQueryService_DecodeXdataTypedValues_EncodesBinaryChunksAsHex()
        {
            var records = AutoCadEntityQueryService.DecodeXdataTypedValues(new (int, object?)[]
            {
                (1001, "MYAPP"),
                (1004, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }),
                (1000, "tag"),
            });

            var app = Assert.Single(records);
            Assert.Equal("MYAPP", app.AppName);
            Assert.Equal(2, app.Entries.Count);
            Assert.Equal("DEADBEEF", app.Entries[0].Value);
            Assert.Equal("tag", app.Entries[1].Value);
        }
    }
}
