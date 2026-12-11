using System;
using System.Collections.Generic;
using Rhino;
using Rhino.Geometry;
using Rook.Cad;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class CadImportDiffHelpersTests
    {
        [Fact]
        public void UsSurveyUnitsAndStandalone3dmFallback_ComputeExactScales()
        {
            Assert.True(CadImportDiffHelpers.TryGetMetersPerUnitTag("us_survey_feet", out var usFtM, out var usFtLabel));
            Assert.Equal("us_survey_feet", usFtLabel);
            Assert.Equal(1200.0 / 3937.0, usFtM, 12);

            Assert.True(CadImportDiffHelpers.TryGetMetersPerUnitTag("us_survey_inches", out var usInM, out _));
            Assert.Equal((1200.0 / 3937.0) / 12.0, usInM, 12);

            // Standalone .3dm omitting targetUnits with US Survey source falls back to Meters with exact survey-to-meter scale
            Assert.True(CadImportDiffHelpers.TryResolveImportTargetUnitsBySourceTag(
                isStandalone3dm: true,
                liveRhinoUnit: null,
                liveMetersPerCustomUnit: null,
                requestedTargetUnits: null,
                sourceUnitTag: "us_survey_feet",
                out var targetUnit,
                out var targetLabel,
                out var unitScale,
                out var err));
            Assert.Null(err);
            Assert.Equal(UnitSystem.Meters, targetUnit);
            Assert.Equal("meters", targetLabel);
            Assert.Equal(1200.0 / 3937.0, unitScale, 12);

            // Standalone .3dm omitting targetUnits with standard CAD unit maps directly at 1.0
            Assert.True(CadImportDiffHelpers.TryResolveImportTargetUnitsBySourceTag(
                isStandalone3dm: true,
                liveRhinoUnit: null,
                liveMetersPerCustomUnit: null,
                requestedTargetUnits: null,
                sourceUnitTag: "millimeters",
                out var mmUnit,
                out var mmLabel,
                out var mmScale,
                out var mmErr));
            Assert.Null(mmErr);
            Assert.Equal(UnitSystem.Millimeters, mmUnit);
            Assert.Equal("millimeters", mmLabel);
            Assert.Equal(1.0, mmScale, 12);

            // Live Rhino rejects conflicting explicit targetUnits
            Assert.False(CadImportDiffHelpers.TryResolveImportTargetUnitsBySourceTag(
                isStandalone3dm: false,
                liveRhinoUnit: UnitSystem.Millimeters,
                liveMetersPerCustomUnit: null,
                requestedTargetUnits: "meters",
                sourceUnitTag: "feet",
                out _,
                out _,
                out _,
                out var conflictErr));
            Assert.Equal(CadErrorCode.InvalidRequest, conflictErr!.ErrorCode);
        }

        [Fact]
        public void TransformsAndPlanarAreaJacobian_ComputeExactConjugationAndAreaScale()
        {
            const double scale = 0.001; // mm -> m
            var m = Transform.Identity;
            m.M00 = 2.0; m.M11 = 2.0; m.M22 = 2.0;
            m.M03 = 1000.0; m.M13 = 2000.0; m.M23 = 0.0;
            var insertXf = CadImportDiffHelpers.ComputeInsertDestTransform(scale, m);
            // Insert translation must be S * translation = (1.0, 2.0, 0.0), scale remains 2.0 via S*M*S^-1
            Assert.Equal(1.0, insertXf.M03, 9);
            Assert.Equal(2.0, insertXf.M13, 9);
            Assert.Equal(2.0, insertXf.M00, 9);

            var scaleTwo = Transform.Identity;
            scaleTwo.M00 = 2.0; scaleTwo.M11 = 2.0; scaleTwo.M22 = 2.0;
            var entXf = CadImportDiffHelpers.ComputeEntityDestTransform(0.3048, scaleTwo);
            var areaJac = CadImportDiffHelpers.ComputePlanarAreaScale(entXf, Vector3d.ZAxis);
            Assert.Equal(0.3048 * 0.3048 * 4.0, areaJac, 10);
        }

        [Fact]
        public void PeriodicNurbsSpec_HandlesWeightedUniformAndRejectsNonUniformForInterpolation()
        {
            var pts = new[]
            {
                new Point3d(1, 0, 0),
                new Point3d(0, 1, 0),
                new Point3d(-1, 0, 0),
                new Point3d(0, -1, 0),
            };
            var weights = new[] { 1.0, 2.0, 1.0, 2.0 };
            var uniformKnots = new[] { 0.0, 1.0, 2.0, 3.0, 4.0 };

            Assert.True(CadImportDiffHelpers.TryBuildPeriodicNurbsSpec(
                degree: 3,
                isRational: true,
                rawPoints: pts,
                rawWeights: weights,
                rawKnots: uniformKnots,
                out var spec,
                out var reqInterp,
                out var err));
            Assert.False(reqInterp);
            Assert.Null(err);
            Assert.True(spec.IsRational);
            Assert.Equal(4, spec.DistinctCount);
            Assert.Equal(7, spec.ControlPoints.Count); // distinctCount + degree
            Assert.Equal(7, spec.Weights.Count);
            Assert.Equal(2.0, spec.Weights[5]); // wrapped index 1 (weighted!)
            Assert.Equal(9, spec.UniformKnots.Count); // distinctCount + 2*degree - 1

            var nonUniformKnots = new[] { 0.0, 0.5, 2.0, 3.0, 4.0 };
            Assert.False(CadImportDiffHelpers.TryBuildPeriodicNurbsSpec(
                degree: 3,
                isRational: false,
                rawPoints: pts,
                rawWeights: Array.Empty<double>(),
                rawKnots: nonUniformKnots,
                out _,
                out var needsInterp,
                out _));
            Assert.True(needsInterp);
        }

        [Fact]
        public void HatchLoopStyleClassifier_HandlesNormalOuterAndIgnoreNesting()
        {
            IReadOnlyList<(double X, double Y)> Square(double half) =>
                new[] { (-half, -half), (half, -half), (half, half), (-half, half) };

            var loops = new[]
            {
                (Square(10), 400.0), // depth 0 (outer)
                (Square(6), 144.0),  // depth 1 (hole)
                (Square(2), 16.0),   // depth 2 (island)
            };

            var normal = CadImportDiffHelpers.ClassifyHatchLoopsByLoopStyle(loops, CadHatchLoopStyle.Normal);
            Assert.Equal(2, normal.OuterLoopIndices.Count); // depth 0 and depth 2
            Assert.Equal(0, normal.DroppedLoopCount);

            var outerStyle = CadImportDiffHelpers.ClassifyHatchLoopsByLoopStyle(loops, CadHatchLoopStyle.Outer);
            Assert.Single(outerStyle.OuterLoopIndices);
            Assert.Single(outerStyle.OuterToInnerLoopIndices[0]); // depth 1 hole attached to depth 0
            Assert.Equal(1, outerStyle.DroppedLoopCount); // depth 2 dropped

            var ignoreStyle = CadImportDiffHelpers.ClassifyHatchLoopsByLoopStyle(loops, CadHatchLoopStyle.Ignore);
            Assert.Single(ignoreStyle.OuterLoopIndices);
            Assert.Empty(ignoreStyle.OuterToInnerLoopIndices[0]);
            Assert.Equal(2, ignoreStyle.DroppedLoopCount);
        }

        [Fact]
        public void IdentityReconciliationPlanner_PreservesGuidsAcrossGrowShrinkAndDuplicates()
        {
            var g0 = Guid.NewGuid();
            var g1 = Guid.NewGuid();
            var g1Dup = Guid.NewGuid();
            var g2 = Guid.NewGuid();

            var existing = new[]
            {
                new ReconciliationExistingObject { ObjectId = g0, PartIndex = 0, GeometryClass = "Hatch" },
                new ReconciliationExistingObject { ObjectId = g1Dup, PartIndex = 1, GeometryClass = "Hatch" },
                new ReconciliationExistingObject { ObjectId = g1, PartIndex = 1, GeometryClass = "Hatch" },
                new ReconciliationExistingObject { ObjectId = g2, PartIndex = 2, GeometryClass = "Hatch" },
            };

            // Shrink {0,1,2} -> {0,1}
            var shrinkPlan = CadImportDiffHelpers.PlanIdentityReconciliation(
                existing,
                new[] { (0, "Hatch"), (1, "Hatch") });
            Assert.Equal(2, shrinkPlan.Matches.Count);
            Assert.Empty(shrinkPlan.Additions);
            Assert.Single(shrinkPlan.DuplicateDeletions);
            Assert.Single(shrinkPlan.Deletions);
            Assert.Equal(g2, shrinkPlan.Deletions[0]);

            // InstanceObject updates in-place via Replace(InstanceReferenceGeometry) to preserve GUID
            var blockPlan = CadImportDiffHelpers.PlanIdentityReconciliation(
                new[] { new ReconciliationExistingObject { ObjectId = g0, PartIndex = 0, GeometryClass = "InstanceObject" } },
                new[] { (0, "InstanceObject") });
            Assert.Single(blockPlan.Matches);
            Assert.Equal(g0, blockPlan.Matches[0].ReuseObjectId);
            Assert.Empty(blockPlan.Additions);
            Assert.Empty(blockPlan.Deletions);
        }

        [Fact]
        public void FilterUserXDataPairs_AllowsRookCadPrefixes_WhileRejectingForeignRookPrefixes()
        {
            var merged = CadImportDiffHelpers.BuildImportedUserStrings(
                new Dictionary<string, string> { ["rook_cad_entity_key"] = "host:1A" },
                new[] { new KeyValuePair<string, string>("room_no", "101") },
                new[]
                {
                    new CadImportAttributeEntry { Tag = "NUM", Value = "D-01" },
                    new CadImportAttributeEntry { Tag = "NUM", Value = "D-02", IsInvisible = true },
                });

            Assert.True(merged.ContainsKey("rook_cad_attrs_json"));
            Assert.False(merged.ContainsKey("rook_cad_attr_NUM")); // repeated tag uses lossless JSON only

            var list = new List<KeyValuePair<string, string>>();
            foreach (var kv in merged)
            {
                list.Add(kv);
            }

            var filtered = AutoCadSlice4aHelpers.FilterUserXDataPairs(list, internalReservedKeyToSkip: null);
            Assert.NotNull(filtered);
            Assert.Single(filtered!);
            Assert.Equal("room_no", filtered[0].Key);

            // Foreign rook_* prefix must still be rejected cleanly when encoding XData
            var bad = new[] { new KeyValuePair<string, string>("rook_rhino_id", "fake") };
            Assert.False(AutoCadSlice4aHelpers.TryBuildRookXDataPayloads(
                "ROOKCAD",
                mandatoryProvenance: null,
                userPairs: bad,
                existingOtherRegAppsBytes: 0,
                failOnOversized: true,
                targetEncoding: System.Text.Encoding.UTF8,
                out _,
                out _,
                out var badErr));
            Assert.NotNull(badErr);
        }

        [Fact]
        public void DiffHelpers_EnforceStrictAreaTolerance_OwnershipPrecedence_AndSplitConsolidation()
        {
            // Area tolerance is strictly > threshold (0.001 * 100.1 = 0.1001, so delta = 0.1001 passes; 0.1002 fails)
            Assert.False(CadImportDiffHelpers.IsAreaMismatch(100.0, 100.1, 0.001, 0.0001, out _));
            Assert.True(CadImportDiffHelpers.IsAreaMismatch(100.0, 100.1002, 0.001, 0.0001, out _));

            // Ownership precedence: exact > longest glob > lexicographical > defaultOwner
            var manifest = new CadDiffOwnershipManifest
            {
                DefaultOwner = "shared",
                Layers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Master::*"] = "rhino_owned",
                    ["Master::Units*"] = "dwg_owned",
                    ["Master::Units::Special"] = "ignored",
                },
            };

            Assert.Equal("ignored", CadImportDiffHelpers.ResolveExplicitLayerOwner("Master::Units::Special", manifest.Layers));
            Assert.Equal("dwg_owned", CadImportDiffHelpers.ResolveExplicitLayerOwner("Master::Units::A", manifest.Layers));
            Assert.Equal("rhino_owned", CadImportDiffHelpers.ResolveExplicitLayerOwner("Master::Core", manifest.Layers));
            Assert.Null(CadImportDiffHelpers.ResolveExplicitLayerOwner("OtherLayer", manifest.Layers));

            CadImportDiffHelpers.ResolveEffectiveOwnership("Master::Core", "UnmatchedCad", manifest, out var soleOwner, out var conflict1, out _);
            Assert.False(conflict1);
            Assert.Equal("rhino_owned", soleOwner);

            CadImportDiffHelpers.ResolveEffectiveOwnership("Master::Core", "Master::Units::A", manifest, out var conflOwner, out var conflict2, out var conflList);
            Assert.True(conflict2);
            Assert.Equal("conflict", conflOwner);
            Assert.Equal(2, conflList!.Count);

            // "ignored" short-circuits "conflict" on either side
            CadImportDiffHelpers.ResolveEffectiveOwnership("Master::Core", "Master::Units::Special", manifest, out var ignoredWins, out var conflictIgnored, out _);
            Assert.False(conflictIgnored);
            Assert.Equal("ignored", ignoredWins);

            // Multi-layer group ownership is deterministic regardless of member order
            CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                new[] { "Master::Core", "Master::Units::A" },
                new[] { "UnmatchedCad" },
                manifest,
                out var grpOwner1,
                out var grpConfl1,
                out var grpList1);
            CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                new[] { "Master::Units::A", "Master::Core" },
                new[] { "UnmatchedCad" },
                manifest,
                out var grpOwner2,
                out var grpConfl2,
                out var grpList2);
            Assert.True(grpConfl1);
            Assert.True(grpConfl2);
            Assert.Equal("conflict", grpOwner1);
            Assert.Equal("conflict", grpOwner2);
            Assert.Equal(grpList1, grpList2);

            CadImportDiffHelpers.ResolveGroupEffectiveOwnership(
                new[] { "Master::Core", "Master::Units::Special" },
                new[] { "Master::Units::A" },
                manifest,
                out var grpIgnored,
                out var grpConflIgnored,
                out _);
            Assert.False(grpConflIgnored);
            Assert.Equal("ignored", grpIgnored);

            // Selective incomplete-scope suppression ignores unrelated xrefs and requires matching handle chain prefix
            var incompleteScopes = new[]
            {
                new CadIncompleteScopeInfo
                {
                    RootSource = "root.dwg",
                    XrefChain = "SITE",
                    InsertionHandleChain = "10",
                    ReasonCode = "unloaded_xref",
                },
            };
            Assert.False(CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                scopeComplete: false,
                incompleteScopes,
                rhinoRootSource: "root.dwg",
                rhinoEntityKey: "host:1A",
                isMasterWithoutCad: false,
                isGroupWithIncompleteMember: false));
            Assert.False(CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                scopeComplete: false,
                incompleteScopes,
                rhinoRootSource: "root.dwg",
                rhinoEntityKey: "xref:SITE2@20:2B",
                isMasterWithoutCad: false,
                isGroupWithIncompleteMember: false));
            Assert.False(CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                scopeComplete: false,
                incompleteScopes,
                rhinoRootSource: "root.dwg",
                rhinoEntityKey: "xref:SITE@99:2B",
                isMasterWithoutCad: false,
                isGroupWithIncompleteMember: false));
            Assert.True(CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                scopeComplete: false,
                incompleteScopes,
                rhinoRootSource: "root.dwg",
                rhinoEntityKey: "xref:SITE@10/blk:AA:2B",
                isMasterWithoutCad: false,
                isGroupWithIncompleteMember: false));
            Assert.True(CadImportDiffHelpers.ShouldSuppressAsIncompleteScope(
                scopeComplete: false,
                incompleteScopes,
                rhinoRootSource: "root.dwg",
                rhinoEntityKey: "xref:SITE>SUB@10>20:2B",
                isMasterWithoutCad: false,
                isGroupWithIncompleteMember: false));
            var groups = CadImportDiffHelpers.ValidateAndConsolidateSplitHatchGroups(new[]
            {
                new SplitHatchConsolidationItem { GroupKey = "g1", PartIndex = 0, PartCount = 3, ItemId = "a" },
                new SplitHatchConsolidationItem { GroupKey = "g1", PartIndex = 1, PartCount = 3, ItemId = "b" },
            });
            Assert.Single(groups);
            Assert.False(groups[0].IsValidCompleteSet);
            Assert.Equal("missing_split_hatch_part", groups[0].ErrorReason);
        }

        [Fact]
        public void ReplaceUserStringMerge_RemovesDeletedCadKeys_PreservesRhinoKeys_AndStampsImportedKeyManifest()
        {
            var initial = CadImportDiffHelpers.BuildImportedUserStrings(
                new Dictionary<string, string> { ["rook_cad_entity_key"] = "host:10" },
                new[]
                {
                    new KeyValuePair<string, string>("ZONE", "A"),
                    new KeyValuePair<string, string>("UNIT", "101"),
                },
                Array.Empty<CadImportAttributeEntry>());

            Assert.Equal("[\"UNIT\",\"ZONE\"]", initial["rook_cad_imported_keys"]);
            initial["rhino_note"] = "authored-in-rhino";

            // CAD removes ZONE and updates UNIT -> 102
            var updatedIncoming = CadImportDiffHelpers.BuildImportedUserStrings(
                new Dictionary<string, string> { ["rook_cad_entity_key"] = "host:10" },
                new[] { new KeyValuePair<string, string>("UNIT", "102") },
                Array.Empty<CadImportAttributeEntry>());

            var merged = CadImportDiffHelpers.MergeReplacedUserStrings(initial, updatedIncoming);
            Assert.Equal("102", merged["UNIT"]);
            Assert.False(merged.ContainsKey("ZONE"));
            Assert.Equal("authored-in-rhino", merged["rhino_note"]);
            Assert.Equal("[\"UNIT\"]", merged["rook_cad_imported_keys"]);

            // Removing all CAD ordinary pairs omits rook_cad_imported_keys and cleans remaining CAD keys
            var bareIncoming = CadImportDiffHelpers.BuildImportedUserStrings(
                new Dictionary<string, string> { ["rook_cad_entity_key"] = "host:10" },
                Array.Empty<KeyValuePair<string, string>>(),
                Array.Empty<CadImportAttributeEntry>());
            Assert.False(bareIncoming.ContainsKey("rook_cad_imported_keys"));

            var cleared = CadImportDiffHelpers.MergeReplacedUserStrings(merged, bareIncoming);
            Assert.False(cleared.ContainsKey("UNIT"));
            Assert.False(cleared.ContainsKey("rook_cad_imported_keys"));
            Assert.Equal("authored-in-rhino", cleared["rhino_note"]);

            // Malformed manifest is cleared safely without losing Rhino keys
            var malformedExisting = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rook_cad_imported_keys"] = "{not-json",
                ["rhino_note"] = "keep-me",
            };
            var recovered = CadImportDiffHelpers.MergeReplacedUserStrings(malformedExisting, bareIncoming);
            Assert.False(recovered.ContainsKey("rook_cad_imported_keys"));
            Assert.Equal("keep-me", recovered["rhino_note"]);
        }

        [Fact]
        public void ImportTargetUnits_AcceptsExtendedStandardLengthUnits_AndUndefinedInsunitsErrorReturns400()
        {
            foreach (var (tag, expectedUnit, expectedScale) in new[]
            {
                ("yards", UnitSystem.Yards, 1.0 / 0.9144),
                ("yd", UnitSystem.Yards, 1.0 / 0.9144),
                ("kilometers", UnitSystem.Kilometers, 1.0 / 1000.0),
                ("miles", UnitSystem.Miles, 1.0 / 1609.344),
            })
            {
                Assert.True(CadImportDiffHelpers.TryResolveImportTargetUnitsBySourceTag(
                    isStandalone3dm: true,
                    liveRhinoUnit: null,
                    liveMetersPerCustomUnit: null,
                    requestedTargetUnits: tag,
                    sourceUnitTag: "meters",
                    out var unit,
                    out _,
                    out var scale,
                    out var err));
                Assert.Null(err);
                Assert.Equal(expectedUnit, unit);
                Assert.Equal(expectedScale, scale, 10);
            }

            var err400 = CadImportDiffHelpers.CreateMissingSourceUnitsError("Undefined");
            Assert.False(err400.Success);
            Assert.Equal(400, err400.HttpStatus);
            Assert.Equal(CadErrorCode.InvalidRequest, err400.ErrorCode);
            Assert.Equal("not_started", err400.Outcome);
        }
    }
}
