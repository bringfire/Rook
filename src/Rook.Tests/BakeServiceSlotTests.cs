using System;
using System.Collections.Generic;
using Rook.Handlers;
using Xunit;

namespace Rook.Tests
{
    public class BakeServiceSlotTests
    {
        [Theory]
        [InlineData("guid-1:0", "{0;0}", "0", true)]
        [InlineData("guid-1:2", "{0;1;2}", "42", true)]
        [InlineData("", "{0}", "0", false)]
        [InlineData(null, "{0}", "0", false)]
        [InlineData("guid-1:0", null, "0", false)]
        [InlineData("guid-1:0", "{0}", "", false)]
        [InlineData("guid-1:0", "{0}", "-1", false)]
        [InlineData("guid-1:0", "{0}", "abc", false)]
        public void TryParseSlotKey_ValidatesInputsCorrectly(
            string? source,
            string? branch,
            string? itemIndexText,
            bool expectedValid)
        {
            bool ok = BakeService.TryParseSlotKey(source, branch, itemIndexText, out var key);
            Assert.Equal(expectedValid, ok);
            if (expectedValid)
            {
                Assert.Equal(source!.Trim(), key.BakeSource);
                Assert.Equal(branch!.Trim(), key.BranchPath);
            }
        }

        [Fact]
        public void BakeSlotIndex_PreservesFirstMatchAndSweepsDuplicatesAndShrunkTails()
        {
            var id1 = Guid.NewGuid();
            var idDup = Guid.NewGuid();
            var idTail = Guid.NewGuid();
            var idManual = Guid.NewGuid();

            var index = new BakeSlotIndex<string>();
            index.Add("first-slot-0", id1, "compA:0", "{0}", "0");
            index.Add("dup-slot-0", idDup, "compA:0", "{0}", "0");
            index.Add("shrunk-slot-1", idTail, "compA:0", "{0}", "1");
            index.Add("manual-obj", idManual, null, null, null);

            var matched = new HashSet<Guid>();
            bool found = index.TryTakeMatch(new BakeSlotKey("compA:0", "{0}", 0), matched, out var item, out var matchedId);

            Assert.True(found);
            Assert.Equal("first-slot-0", item);
            Assert.Equal(id1, matchedId);

            var stale = index.GetUnmatched(matched);
            Assert.Equal(new[] { "dup-slot-0", "shrunk-slot-1", "manual-obj" }, stale);
        }

        [Fact]
        public void BakeSlotIndex_SharedLayerPreservesUnrelatedTargetsAcrossMatchCycle()
        {
            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();

            var index = new BakeSlotIndex<string>();
            index.Add("targetA-item0", idA, "compA:0", "{0}", "0");
            index.Add("targetB-item0", idB, "compB:0", "{0}", "0");

            var matched = new HashSet<Guid>();
            Assert.True(index.TryTakeMatch(new BakeSlotKey("compA:0", "{0}", 0), matched, out _, out var mA));
            Assert.Equal(idA, mA);
            Assert.True(index.TryTakeMatch(new BakeSlotKey("compB:0", "{0}", 0), matched, out _, out var mB));
            Assert.Equal(idB, mB);

            Assert.Empty(index.GetUnmatched(matched));
        }

        [Fact]
        public void ValidateClearMode_AcceptsLayerAndRecreateAndRejectsUnknownModes()
        {
            var validSublayer = new BakeRequest
            {
                Targets = new List<BakeTargetDto> { new() { InstanceGuid = "g1", OutputIndex = 0 } },
                CreateSublayers = true,
                ClearExisting = true,
                ClearMode = null,
            };
            Assert.True(BakeService.ValidateClearMode(validSublayer, out var err));
            Assert.Null(err);
            Assert.False(BakeService.ShouldUseRecreateMode(validSublayer));

            var recreateSublayer = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = true,
                ClearExisting = true,
                ClearMode = "recreate",
            };
            Assert.True(BakeService.ValidateClearMode(recreateSublayer, out err));
            Assert.True(BakeService.ShouldUseRecreateMode(recreateSublayer));

            var sharedMissingClearMode = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = false,
                ClearExisting = true,
                ClearMode = null,
            };
            Assert.False(BakeService.ValidateClearMode(sharedMissingClearMode, out err));
            Assert.Contains("recreate", err);

            var sharedLayerMode = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = false,
                ClearExisting = true,
                ClearMode = "layer",
            };
            Assert.True(BakeService.ValidateClearMode(sharedLayerMode, out _));

            var invalidMode = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = true,
                ClearExisting = true,
                ClearMode = "bogus",
            };
            Assert.False(BakeService.ValidateClearMode(invalidMode, out err));
            Assert.Contains("bogus", err);

            var sharedRecreate = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = false,
                ClearExisting = true,
                ClearMode = "recreate",
            };
            Assert.True(BakeService.ValidateClearMode(sharedRecreate, out _));
            Assert.True(BakeService.ShouldUseRecreateMode(sharedRecreate));

            var invalidWithoutClear = new BakeRequest
            {
                Targets = validSublayer.Targets,
                CreateSublayers = true,
                ClearExisting = false,
                ClearMode = "bogus",
            };
            Assert.False(BakeService.ValidateClearMode(invalidWithoutClear, out _));
        }

        [Fact]
        public void ValidateTargets_RejectsEmptyAndDuplicateTargets()
        {
            Assert.False(BakeService.ValidateTargets(new List<BakeTargetDto>(), out var emptyErr));
            Assert.Contains("No targets", emptyErr);

            var distinct = new List<BakeTargetDto>
            {
                new() { InstanceGuid = "aaaa-1111", OutputIndex = 0 },
                new() { InstanceGuid = "aaaa-1111", OutputIndex = 1 },
                new() { InstanceGuid = "bbbb-2222", OutputIndex = 0 },
            };
            Assert.True(BakeService.ValidateTargets(distinct, out var okErr));
            Assert.Null(okErr);

            var dup = new List<BakeTargetDto>
            {
                new() { InstanceGuid = "AAAA-1111", OutputIndex = 0 },
                new() { InstanceGuid = "aaaa-1111", OutputIndex = 0 },
            };
            Assert.False(BakeService.ValidateTargets(dup, out var dupErr));
            Assert.Contains("Duplicate bake target", dupErr);
        }

        [Fact]
        public void DetermineSlotAction_HandlesAddUnchangedAndReplacePaths()
        {
            Assert.False(BakeService.AreGeometriesEqual(null, null));
            Assert.Equal(BakeSlotAction.Add, BakeService.DetermineSlotAction(hasExistingMatch: false, sameLayerTag: true, geometryEqual: true));
            Assert.Equal(BakeSlotAction.SkipUnchanged, BakeService.DetermineSlotAction(hasExistingMatch: true, sameLayerTag: true, geometryEqual: true));
            Assert.Equal(BakeSlotAction.Replace, BakeService.DetermineSlotAction(hasExistingMatch: true, sameLayerTag: false, geometryEqual: true));
            Assert.Equal(BakeSlotAction.Replace, BakeService.DetermineSlotAction(hasExistingMatch: true, sameLayerTag: true, geometryEqual: false));
        }

        [Fact]
        public void ShouldNormalizeSurfaceToBrep_ExcludesNativeExtrusionAndClippingPlaneSurface()
        {
            Assert.True(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.NurbsSurface)));
            Assert.True(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.PlaneSurface)));
            Assert.True(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.RevSurface)));
            Assert.True(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.SumSurface)));

            Assert.False(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.Extrusion)));
            Assert.False(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.ClippingPlaneSurface)));
            Assert.False(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.Brep)));
            Assert.False(BakeService.ShouldNormalizeSurfaceToBrep(typeof(Rhino.Geometry.LineCurve)));
        }
    }
}
