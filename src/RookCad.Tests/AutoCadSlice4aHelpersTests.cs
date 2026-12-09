using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Rook.Cad;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadSlice4aHelpersTests
    {
        [Fact]
        public void TemplateDirectoryAndDosDeviceGuards_ValidateCorrectly()
        {
            Assert.True(AutoCadFileIdentity.IsReservedDosDeviceName("CON"));
            Assert.True(AutoCadFileIdentity.IsReservedDosDeviceName("NUL.dwg"));
            Assert.True(AutoCadFileIdentity.IsReservedDosDeviceName("lpt9.dwg"));
            Assert.False(AutoCadFileIdentity.IsReservedDosDeviceName("CONDO.dwg"));

            Assert.False(AutoCadFileIdentity.TryValidateLocalTemplatePath(@"\\unc\tpl.dwt", out _, out var uncErr));
            Assert.Equal(CadErrorCode.InvalidPathPolicy, uncErr!.ErrorCode);

            Assert.False(AutoCadFileIdentity.TryValidateLocalTemplatePath(@"C:\temp\bad.txt", out _, out var extErr));
            Assert.Equal(CadErrorCode.InvalidRequest, extErr!.ErrorCode);

            var tmpDir = Path.Combine(Path.GetTempPath(), "rookcad_s4a_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                var dwt = Path.Combine(tmpDir, "tpl.dwt");
                File.WriteAllText(dwt, "stub");
                Assert.True(AutoCadFileIdentity.TryValidateLocalTemplatePath(dwt, out var resolvedDwt, out _));
                Assert.Equal(Path.GetFullPath(dwt), resolvedDwt);

                Assert.True(AutoCadFileIdentity.TryValidateLocalDirectoryPath(tmpDir, out var resolvedDir, out _));
                Assert.Equal(Path.GetFullPath(tmpDir), resolvedDir);

                var baseline = AutoCadFileIdentity.CaptureDirectoryBaseline(tmpDir);
                Assert.Empty(baseline.ExistingDwgs);

                Assert.False(AutoCadSlice4aHelpers.TryRenderOutputDwgFileName("{parentLayer}.dwg", "CON", tmpDir, out _, out var dosErr));
                Assert.Equal(400, dosErr!.HttpStatus);
            }
            finally
            {
                Directory.Delete(tmpDir, true);
            }
        }

        [Fact]
        public void ReceiptStore_RetainsBoundedDetailsAcrossFailureReplayAndLookup()
        {
            var store = new CadOperationReceiptStore();
            var fp = CadOperationReceiptStore.ComputeFingerprint("edit_dwg", new { handle = "1A" });
            var resv = store.ReserveOrLookup("edit_dwg", "op-det-1", fp);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, resv.Status);

            var details = new { operationIndex = 2, op = "set_layer", handle = "1A", targetErrorCode = "layer_locked" };
            var fail = CadApiResponse.Fail(CadErrorCode.EditOperationFailed, "Locked", 422, details: details, retryable: false, outcome: "not_committed");
            store.CompleteFailure("op-det-1", fail, "edit_operation_failed", "not_committed", "Locked");

            var replay = store.ReserveOrLookup("edit_dwg", "op-det-1", fp);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Replay, replay.Status);
            Assert.NotNull(replay.ImmediateResponse!.Data);

            var lookup = store.Lookup("op-det-1");
            Assert.True(lookup.Success);
            var receipt = Assert.IsType<CadOperationReceiptResponse>(lookup.Data);
            Assert.NotNull(receipt.Details);
        }

        [Fact]
        public void LayerNamingOverridePrecedenceAndTransparency_MatchContract()
        {
            var dict = new Dictionary<string, CadWriteLayerOverride>(StringComparer.OrdinalIgnoreCase)
            {
                ["A::B"] = new CadWriteLayerOverride { ColorAci = 1 },
                ["A-B"] = new CadWriteLayerOverride { ColorAci = 2 },
            };

            Assert.Equal("A-B", AutoCadSlice4aHelpers.ComputeTargetLayerName("A::B", "A", "flatten_dash"));
            Assert.Equal("B", AutoCadSlice4aHelpers.ComputeTargetLayerName("A::B", "A", "strip_parent_root"));
            Assert.Equal("C", AutoCadSlice4aHelpers.ComputeTargetLayerName("A::B::C", "A", "leaf"));

            Assert.True(AutoCadSlice4aHelpers.IsAncestorOrDescendantLayerPath("Arch", "Arch::Walls"));
            Assert.True(AutoCadSlice4aHelpers.IsAncestorOrDescendantLayerPath("Arch::Walls", "Arch"));
            Assert.False(AutoCadSlice4aHelpers.IsAncestorOrDescendantLayerPath("Arch", "Structure::Beams"));

            Assert.Equal("A_B_C", AutoCadSlice4aHelpers.SanitizeAutoCadSymbolName("A<B>C"));

            var winner = AutoCadSlice4aHelpers.ResolveLayerOverrideWithPrecedence("A-B", "A::B", dict);
            Assert.Equal(2, winner!.ColorAci);

            Assert.True(AutoCadSlice4aHelpers.AreLayerOverridesEquivalent(
                new CadWriteLayerOverride { ColorAci = 2, ColorRgb = new[] { 10, 20, 30 } },
                new CadWriteLayerOverride { ColorAci = 2, ColorRgb = new[] { 10, 20, 30 } }));

            Assert.Equal((byte)128, AutoCadSlice4aHelpers.ComputeAutoCadTransparencyAlpha(50));
        }

        [Fact]
        public void MTextAndXDataHelpers_EnforceEscapingAndByteCaps()
        {
            Assert.Equal(@"a\\b\{c\}\Pd\U+0025%p", AutoCadSlice4aHelpers.EncodeLiteralMTextContents("a\\b{c}\nd%%p"));
            Assert.True(AutoCadSlice4aHelpers.ContainsAutoCadPercentControlSequence("Dia %%c 50"));

            Assert.False(AutoCadSlice4aHelpers.TryValidateXDataKey("rook_custom", allowReservedPrefix: false, out _));
            Assert.True(AutoCadSlice4aHelpers.TryValidateXDataKey("rook_rhino_id", allowReservedPrefix: true, out _));
            Assert.False(AutoCadSlice4aHelpers.TryValidateXDataKey("bad=key", allowReservedPrefix: false, out _));

            var prov = new[] { new KeyValuePair<string, string>("rook_rhino_id", Guid.NewGuid().ToString("D")) };
            var userPairs = new[] { new KeyValuePair<string, string>("k", new string('é', 200)) };
            Assert.True(AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                "ROOKCAD", prov, userPairs, existingOtherRegAppsBytes: 0, failOnOversized: false, targetEncoding: null,
                out var items, out var warnings, out _));
            Assert.Equal(2, items.Count);
            Assert.StartsWith("rook_rhino_id=", items[0], StringComparison.Ordinal);
            Assert.NotEmpty(warnings);
            Assert.True(Encoding.UTF8.GetByteCount(items[1]) <= AutoCadSlice4aHelpers.MaxXDataAsciiItemBytes);

            Assert.False(AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                "ROOKCAD",
                new[] { new KeyValuePair<string, string>(new string('k', 255), "v") },
                null,
                existingOtherRegAppsBytes: 0,
                failOnOversized: false,
                targetEncoding: null,
                out _,
                out _,
                out var keyErr));
            Assert.Contains("255-byte limit", keyErr);

            // UTF-16 scalar truncation never splits surrogate pairs
            var emojiStr = string.Concat(System.Linq.Enumerable.Repeat("\U0001F600", 10));
            var truncatedEmoji = AutoCadSlice4aHelpers.TruncateToUtf16ScalarBoundaryByBytes(emojiStr, 9, Encoding.UTF8);
            Assert.Equal(8, Encoding.UTF8.GetByteCount(truncatedEmoji));
        }

        [Fact]
        public void FilterUserXDataPairs_SkipsOnlyConfiguredReservedHatchBoundaryKey()
        {
            var guidStr = Guid.NewGuid().ToString("D");
            var input = new[]
            {
                new KeyValuePair<string, string>("ROOK_BOUNDARY_IDS", guidStr),
                new KeyValuePair<string, string>("tag", "W-01"),
                new KeyValuePair<string, string>("rook_custom", "bad"),
            };

            // 1. Default rook_boundary_ids filtered (case-insensitive), while tag + OTHER rook_* remain
            var filteredDefault = AutoCadSlice4aHelpers.FilterUserXDataPairs(input, "rook_boundary_ids");
            Assert.NotNull(filteredDefault);
            Assert.Equal(2, filteredDefault!.Count);
            Assert.Equal("tag", filteredDefault[0].Key);
            Assert.Equal("rook_custom", filteredDefault[1].Key);

            // Other rook_* keys still fail TryBuildRookXDataPayloads reserved-prefix check
            Assert.False(AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                "ROOKCAD", null, filteredDefault, 0, failOnOversized: false, targetEncoding: null,
                out _, out _, out var err));
            Assert.Contains("rook_custom", err);

            // Clean input (only rook_boundary_ids + tag) succeeds once filtered
            var validInput = new[]
            {
                new KeyValuePair<string, string>("rook_boundary_ids", guidStr),
                new KeyValuePair<string, string>("tag", "W-01"),
            };
            var filteredValid = AutoCadSlice4aHelpers.FilterUserXDataPairs(validInput, "rook_boundary_ids");
            Assert.True(AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                "ROOKCAD", null, filteredValid, 0, failOnOversized: false, targetEncoding: null,
                out var validItems, out _, out _));
            Assert.Single(validItems);
            Assert.Equal("tag=W-01", validItems[0]);

            // 2. Non-reserved custom boundaryReferenceKey (e.g. tier1_b_ids) is NOT stripped
            var customInput = new[]
            {
                new KeyValuePair<string, string>("tier1_b_ids", guidStr),
                new KeyValuePair<string, string>("tag", "W-01"),
            };
            var filteredCustom = AutoCadSlice4aHelpers.FilterUserXDataPairs(customInput, "tier1_b_ids");
            Assert.Same(customInput, filteredCustom);
        }

        [Fact]
        public void SampleBulgeArcInteriorPoints2d_AndLegacyCodePageLookup_MatchExpectedGeometryAndCodePages()
        {
            // Semicircle from (0,0) to (10,0) with bulge=+1.0 (CCW -> arcs downward to (5, -5))
            var semiDown = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(0, 0, 10, 0, 1.0, sampleCount: 3);
            Assert.True(semiDown.Count >= 3);
            Assert.Contains(semiDown, p => Math.Abs(p.X - 5.0) < 1e-6 && Math.Abs(p.Y + 5.0) < 1e-6);

            // Semicircle with bulge=-1.0 (CW -> arcs upward to (5, +5))
            var semiUp = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(0, 0, 10, 0, -1.0, sampleCount: 3);
            Assert.Contains(semiUp, p => Math.Abs(p.X - 5.0) < 1e-6 && Math.Abs(p.Y - 5.0) < 1e-6);

            // Oblique radius-100 semicircle starting at 22.5 deg (sweeping 180 deg CCW to 202.5 deg):
            // cardinal extremum pi/2 (0, 100) MUST be captured even though equidistant samples miss it!
            var aStart = 22.5 * Math.PI / 180.0;
            var aEnd = 202.5 * Math.PI / 180.0;
            var obliqueSemi = AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(
                100.0 * Math.Cos(aStart),
                100.0 * Math.Sin(aStart),
                100.0 * Math.Cos(aEnd),
                100.0 * Math.Sin(aEnd),
                1.0,
                sampleCount: 3);
            Assert.Contains(obliqueSemi, p => Math.Abs(p.X) < 1e-6 && Math.Abs(p.Y - 100.0) < 1e-6);

            // Straight segment (zero bulge) produces empty interior list
            Assert.Empty(AutoCadSlice4aHelpers.SampleBulgeArcInteriorPoints2d(0, 0, 10, 0, 0.0, sampleCount: 3));

            // 2D point-in-polygon classification for disjoint region / hole nesting
            var squareOuter = new[] { (0.0, 0.0), (10.0, 0.0), (10.0, 10.0), (0.0, 10.0) };
            Assert.True(AutoCadSlice4aHelpers.IsPointInPolygon2d(5.0, 5.0, squareOuter));
            Assert.False(AutoCadSlice4aHelpers.IsPointInPolygon2d(15.0, 5.0, squareOuter));

            // Atomic manifest replacement preserves clean file without lingering .tmp.* files
            var manDir = Path.Combine(Path.GetTempPath(), "rook_man_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(manDir);
            try
            {
                var manPath = Path.Combine(manDir, "partial_publication_manifest.json");
                Assert.True(AutoCadMutationPublicationHelper.TryWriteManifest(manPath, new { failedIndex = 0 }, out _));
                Assert.True(AutoCadMutationPublicationHelper.TryWriteManifest(manPath, new { failedIndex = 1 }, out _));
                Assert.Contains("1", File.ReadAllText(manPath));
                Assert.Empty(Directory.GetFiles(manDir, "*.tmp.*"));
            }
            finally
            {
                Directory.Delete(manDir, true);
            }

            // Legacy code page lookup resolves Windows CP 932 cleanly
            Assert.True(AutoCadFileIdentity.TryMapLegacyCodePageIdToWindowsCodePage(22, out var cp932a));
            Assert.Equal(932, cp932a);

            // Receipt store supports freezing committed receipt immediately after swap then refreshing with reload warnings
            var store = new CadOperationReceiptStore();
            var fp = CadOperationReceiptStore.ComputeFingerprint("edit_dwg", new { handle = "1A" });
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, store.ReserveOrLookup("edit_dwg", "op-update-1", fp).Status);
            store.CompleteSuccess("op-update-1", CadApiResponse.Ok(new { commitState = "committed", stage = "pre_reload" }), "Committed");
            store.CompleteSuccess("op-update-1", CadApiResponse.Ok(new { commitState = "committed", stage = "post_reload" }), "Committed with reload");
            var replay = store.ReserveOrLookup("edit_dwg", "op-update-1", fp);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Replay, replay.Status);
            Assert.True(replay.ImmediateResponse!.Success);
        }

        [Fact]
        public void ChildXrefCandidateValidation_RejectsUncAndInvalidPolicyPathsBeforeProbe()
        {
            var localParent = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);

            Assert.False(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                localParent, @"\\server\share\ref.dwg", out var uncCandidate, out var uncRejected, out _));
            Assert.Null(uncCandidate);
            Assert.True(uncRejected);

            Assert.False(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                localParent, @"C:\drawings\CON.dwg", out var conCandidate, out var conRejected, out _));
            Assert.Null(conCandidate);
            Assert.True(conRejected);

            Assert.False(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                localParent, @"..\notes.txt", out var txtCandidate, out var txtRejected, out _));
            Assert.Null(txtCandidate);
            Assert.True(txtRejected);

            Assert.False(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                localParent, @"C:\drawings\x.dwg:stream", out var adsCandidate, out var adsRejected, out _));
            Assert.Null(adsCandidate);
            Assert.True(adsRejected);

            Assert.True(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                localParent, @"sub\child.dwg", out var okCandidate, out var okRejected, out _));
            Assert.False(okRejected);
            Assert.Equal(Path.GetFullPath(Path.Combine(localParent, "sub", "child.dwg")), okCandidate);
        }

        [Fact]
        public void DistanceToBulgeSegment2dAndPolylineLoop2d_HandleStraightArcsAndObliqueExtrema()
        {
            // Straight segment from (0,0) to (10,0): perpendicular projection and endpoint distance
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(4.0, 3.0, 0.0, 0.0, 10.0, 0.0, 0.0), 3.0 - 1e-9, 3.0 + 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(-3.0, 4.0, 0.0, 0.0, 10.0, 0.0, 0.0), 5.0 - 1e-9, 5.0 + 1e-9);

            // Oblique radius-100 semicircle (22.5 deg -> 202.5 deg CCW, bulge = +1.0):
            // cardinal extremum pi/2 at (0, 100) lies strictly on arc (distance ~0);
            // radial exterior point (0, 105) is distance 5.0 from the arc;
            // center (0, 0) is distance 100.0; point opposite the swept arc (5, -5) snaps to closest endpoint.
            var aStart = 22.5 * Math.PI / 180.0;
            var aEnd = 202.5 * Math.PI / 180.0;
            var x0 = 100.0 * Math.Cos(aStart);
            var y0 = 100.0 * Math.Sin(aStart);
            var x1 = 100.0 * Math.Cos(aEnd);
            var y1 = 100.0 * Math.Sin(aEnd);

            Assert.InRange(AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(0.0, 100.0, x0, y0, x1, y1, 1.0), 0.0, 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(0.0, 105.0, x0, y0, x1, y1, 1.0), 5.0 - 1e-9, 5.0 + 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(0.0, 0.0, x0, y0, x1, y1, 1.0), 100.0 - 1e-9, 100.0 + 1e-9);

            var missedEndpointDist = Math.Min(
                Math.Sqrt(((0.0 - x0) * (0.0 - x0)) + ((-100.0 - y0) * (-100.0 - y0))),
                Math.Sqrt(((0.0 - x1) * (0.0 - x1)) + ((-100.0 - y1) * (-100.0 - y1))));
            Assert.InRange(
                AutoCadSlice4aHelpers.DistanceToBulgeSegment2d(0.0, -100.0, x0, y0, x1, y1, 1.0),
                missedEndpointDist - 1e-9,
                missedEndpointDist + 1e-9);

            // Closed 2-vertex circle loop of radius 100 centered at origin
            var circleVerts = new[] { (100.0, 0.0, 1.0), (-100.0, 0.0, 1.0) };
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToPolylineLoop2d(0.0, 100.0, circleVerts), 0.0, 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToPolylineLoop2d(0.0, -100.0, circleVerts), 0.0, 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToPolylineLoop2d(60.0, 80.0, circleVerts), 0.0, 1e-9);
            Assert.InRange(AutoCadSlice4aHelpers.DistanceToPolylineLoop2d(0.0, 102.0, circleVerts), 2.0 - 1e-9, 2.0 + 1e-9);
        }
    }
}
