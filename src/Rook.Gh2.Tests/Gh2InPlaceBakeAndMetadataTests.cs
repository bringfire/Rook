using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Xunit;

namespace Rook.Gh2.Tests;

public sealed class Gh2InPlaceBakeAndMetadataTests
{
    private static PriorSlotState MakePrior(
        Guid? guid = null,
        string geomSha = "aaa",
        bool exactGeom = true,
        string layer = "Canopy::Glulam",
        string? name = "Rib-01",
        int colorSource = 1,
        int colorArgb = unchecked((int)0xFFAABBCC),
        bool bakeKeyValid = true,
        bool bakeKeyMatches = true,
        bool stampValid = true,
        IReadOnlyList<string>? managedKeys = null,
        IReadOnlyDictionary<string, string?>? managedVals = null,
        string? storedCandidateGeomSha = null,
        string? storedCommittedGeomKey = null)
        => new(
            guid ?? Guid.NewGuid(),
            geomSha,
            exactGeom,
            layer,
            name,
            colorSource,
            colorArgb,
            LinetypeSource: 0,
            LinetypeIndex: -1,
            LinetypePatternScale: 1.0,
            PlotColorSource: 0,
            PlotColorArgb: 0,
            PlotWeightSource: 0,
            PlotWeight: 0.0,
            WireDensity: 1,
            Mode: 0,
            bakeKeyValid,
            bakeKeyMatches,
            stampValid,
            managedKeys ?? Array.Empty<string>(),
            managedVals ?? new Dictionary<string, string?>(StringComparer.Ordinal),
            storedCandidateGeomSha,
            storedCommittedGeomKey);

    private static DesiredSlotState MakeDesired(
        string geomSha = "aaa",
        string layer = "Canopy::Glulam",
        string? name = "Rib-01",
        int colorSource = 1,
        int colorArgb = unchecked((int)0xFFAABBCC),
        bool requireStamp = true,
        IReadOnlyDictionary<string, string>? desiredMeta = null,
        string? candidateGeomSha = null)
        => new(
            geomSha,
            layer,
            name,
            colorSource,
            colorArgb,
            LinetypeSource: 0,
            LinetypeIndex: -1,
            LinetypePatternScale: 1.0,
            PlotColorSource: 0,
            PlotColorArgb: 0,
            PlotWeightSource: 0,
            PlotWeight: 0.0,
            WireDensity: 1,
            Mode: 0,
            requireStamp,
            desiredMeta ?? new Dictionary<string, string>(StringComparer.Ordinal),
            candidateGeomSha);

    [Fact]
    public void DecideSlotAction_CoversSkipReplaceAddAndPartIndexNormalization()
    {
        Assert.Equal(0, BakeSlotKey.NormalizePartIndex(-1));
        Assert.Equal(0, BakeSlotKey.NormalizePartIndex(0));
        Assert.Equal(2, BakeSlotKey.NormalizePartIndex(2));

        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["subsystem"] = "Canopy",
            ["material"] = "Glulam",
        };
        var priorVals = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["subsystem"] = "Canopy",
            ["material"] = "Glulam",
        };

        var identicalPrior = MakePrior(
            managedKeys: ["material", "subsystem"],
            managedVals: priorVals);
        var identicalDesired = MakeDesired(desiredMeta: meta);

        // Identical geometry, case-insensitive layer path, display attrs, metadata, BakeKey, stamp -> SkipUnchanged
        Assert.Equal(
            BakeSlotAction.SkipUnchanged,
            Gh2BakePlanner.DecideSlotAction(
                identicalPrior,
                identicalDesired with { LayerFullPath = "canopy::glulam" },
                forceAddNew: false));

        // Null prior or collided slot forces AddNew
        Assert.Equal(BakeSlotAction.AddNew, Gh2BakePlanner.DecideSlotAction(null, identicalDesired, forceAddNew: false));
        Assert.Equal(BakeSlotAction.AddNew, Gh2BakePlanner.DecideSlotAction(identicalPrior, identicalDesired, forceAddNew: true));

        // Geometry change, exactGeom=false, uncreated layer change, color change, managed key change, invalid BakeKey, missing required stamp -> ReplaceInPlace
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior, identicalDesired with { GeometrySha256 = "bbb" }, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior with { ExactGeometryMatches = false }, identicalDesired, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior, identicalDesired with { LayerFullPath = "NewUncreatedLayer" }, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior, identicalDesired with { ColorArgb = unchecked((int)0xFF112233) }, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior with { BakeKeyValid = false }, identicalDesired, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(identicalPrior with { StampProvenanceValid = false }, identicalDesired with { RequireValidStamp = true }, false));

        // Geometry comparison key uses stable Type:DataCRC identity alongside ExactGeometryMatches
        Assert.Equal(
            BakeSlotAction.SkipUnchanged,
            Gh2BakePlanner.DecideSlotAction(
                identicalPrior with { GeometrySha256 = "Rhino.Geometry.Brep:2861188495", ExactGeometryMatches = true },
                identicalDesired with { GeometrySha256 = "Rhino.Geometry.Brep:2861188495" },
                forceAddNew: false));
        Assert.Equal(
            BakeSlotAction.ReplaceInPlace,
            Gh2BakePlanner.DecideSlotAction(
                identicalPrior with { GeometrySha256 = "Rhino.Geometry.Brep:2861188495", ExactGeometryMatches = true },
                identicalDesired with { GeometrySha256 = "Rhino.Geometry.Brep:9999999999" },
                forceAddNew: false));

        // Unstamped slot with RequireValidStamp=false stays SkipUnchanged
        Assert.Equal(
            BakeSlotAction.SkipUnchanged,
            Gh2BakePlanner.DecideSlotAction(
                identicalPrior with { StampProvenanceValid = false },
                identicalDesired with { RequireValidStamp = false },
                false));
    }

    [Fact]
    public void BuildPriorSlotIndex_IsolatesMultiPartsAndFailsClosedOnCollisions()
    {
        var gPart0 = Guid.NewGuid();
        var gPart1 = Guid.NewGuid();
        var gDup1 = Guid.NewGuid();
        var gDup2 = Guid.NewGuid();
        var gOrphan = Guid.NewGuid();

        var index = Gh2BakePlanner.BuildPriorSlotIndex(
        [
            // PartIndex -1 normalizes to 0, colliding if duplicated, distinct from PartIndex 1
            new PriorSlotCandidate(gPart0, new BakeSlotKey("{0}", 0, -1), "provenance_stamp"),
            new PriorSlotCandidate(gPart1, new BakeSlotKey("{0}", 0, 1), "provenance_stamp"),
            new PriorSlotCandidate(gDup1, new BakeSlotKey("{0}", 1, 0), "provenance_stamp"),
            new PriorSlotCandidate(gDup2, new BakeSlotKey("{0}", 1, 0), "bake_key"),
            new PriorSlotCandidate(gOrphan, null, null),
        ]);

        Assert.Equal(gPart0, index.SlotToGuid[new BakeSlotKey("{0}", 0, 0)]);
        Assert.Equal(gPart1, index.SlotToGuid[new BakeSlotKey("{0}", 0, 1)]);
        Assert.Contains(new BakeSlotKey("{0}", 1, 0), index.CollidedSlots);
        Assert.False(index.SlotToGuid.ContainsKey(new BakeSlotKey("{0}", 1, 0)));
        Assert.Contains(gDup1, index.OrphanGuids);
        Assert.Contains(gDup2, index.OrphanGuids);
        Assert.Contains(gOrphan, index.OrphanGuids);
        Assert.Single(index.Warnings);
    }

    [Fact]
    public void MetaDataPassthrough_FiltersFormatsAndAppliesDeterministicBudgets()
    {
        Assert.True(Gh2BakePlanner.IsExcludedGh2Key("Rhino.Layer", isTransient: false));
        Assert.True(Gh2BakePlanner.IsExcludedGh2Key("display.preview", isTransient: false));
        Assert.True(Gh2BakePlanner.IsExcludedGh2Key("custom", isTransient: true));
        Assert.False(Gh2BakePlanner.IsExcludedGh2Key("material", isTransient: false));

        Assert.True(Gh2BakePlanner.IsReservedInfraKey("rook.provenance.v1"));
        Assert.True(Gh2BakePlanner.IsReservedInfraKey("ROOK.custom"));
        Assert.True(Gh2BakePlanner.IsReservedInfraKey("rook:bake_time"));
        Assert.True(Gh2BakePlanner.IsReservedInfraKey("speckle.id"));
        Assert.True(Gh2BakePlanner.IsReservedInfraKey("SPECKLE:prop"));
        Assert.False(Gh2BakePlanner.IsReservedInfraKey("material"));

        Assert.Equal("0", Gh2BakePlanner.FormatDouble(-0.0));
        Assert.Null(Gh2BakePlanner.FormatDouble(double.NaN));
        Assert.Equal("[0,1.5,-2.25]", Gh2BakePlanner.FormatXyzArray(-0.0, 1.5, -2.25));
        Assert.Null(Gh2BakePlanner.FormatXyzArray(0.0, double.PositiveInfinity, 1.0));
        Assert.Equal("[10,20,30,255]", Gh2BakePlanner.FormatRgbaArray(10, 20, 30, 255));

        var rawEntries = new List<(string Key, bool IsTransient, string? FormattedValue)>
        {
            ("Rhino.Layer", false, "Canopy"),
            ("display.hint", false, "shaded"),
            ("transient_prop", true, "temp"),
            ("rook.provenance.v1", false, "{}"),
            ("speckle:tag", false, "bad"),
            ("material", false, "Glulam"),
            ("empty_notes", false, ""), // omitted silently so SetUserString("") deletion never defeats SkipUnchanged
            ("oversized_val", false, new string('v', 513)), // strictly skip+warn, never truncated
            (new string('k', 129), false, "ok"),
        };

        Gh2BakePlanner.ApplyMetaBudgets(rawEntries, out var accepted, out var warnings);
        Assert.Single(accepted);
        Assert.Equal("Glulam", accepted["material"]);
        Assert.Equal(4, warnings.Count); // 2 reserved + 1 value>512 + 1 key>128

        // Test 32-key & 4096-byte total deterministic caps sorted Ordinal
        var manyEntries = Enumerable.Range(0, 40)
            .Reverse()
            .Select(i => ($"key_{i:D2}", false, (string?)$"val_{i:D2}"))
            .ToList();
        Gh2BakePlanner.ApplyMetaBudgets(manyEntries, out var capped32, out var warn32);
        Assert.Equal(32, capped32.Count);
        Assert.True(capped32.ContainsKey("key_00"));
        Assert.False(capped32.ContainsKey("key_39"));
        Assert.Contains(warn32, w => w.Contains("maximum 32 keys"));

        // Test 4096-byte total cap with large valid 400B values
        var largeByteEntries = Enumerable.Range(0, 15)
            .Select(i => ($"b_{i:D2}", false, (string?)new string((char)('a' + i), 400)))
            .ToList();
        Gh2BakePlanner.ApplyMetaBudgets(largeByteEntries, out var cappedBytes, out var warnBytes);
        Assert.Equal(10, cappedBytes.Count); // 10 * (4 + 400) = 4040 <= 4096; 11th = 4444 > 4096
        Assert.Contains(warnBytes, w => w.Contains("4096-byte per-object budget"));
    }

    [Fact]
    public void ComputeManagedMetaDiff_PrunesObsoleteAndResetKeysWithoutTouchingManualOrReservedKeys()
    {
        var priorLiveValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["subsystem"] = "Canopy",
            ["obsolete_tag"] = "old",
            ["field_note"] = "keep manual note",
            ["rook.provenance.v1"] = "{v:1}",
        };

        var diff = Gh2BakePlanner.ComputeManagedMetaDiff(
            ["subsystem", "obsolete_tag", "rook.provenance.v1"],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["subsystem"] = "Canopy",
                ["material_intent"] = "Timber",
            },
            k => priorLiveValues.TryGetValue(k, out var v) ? v : null);

        Assert.False(diff.AllMatch);
        Assert.Equal(["obsolete_tag"], diff.KeysToDelete); // rook.provenance.v1 never deleted; field_note untouched
        Assert.Equal([("material_intent", "Timber")], diff.KeysToSet);
        Assert.Equal(["material_intent", "subsystem"], diff.NextManagedKeys);

        // honor_metadata=false passes empty desiredMetaStrings -> prunes all managed keys & clears tracking list
        var resetDiff = Gh2BakePlanner.ComputeManagedMetaDiff(
            ["subsystem", "material_intent"],
            new Dictionary<string, string>(StringComparer.Ordinal),
            k => priorLiveValues.TryGetValue(k, out var v) ? v : null);
        Assert.False(resetDiff.AllMatch);
        Assert.Equal(["material_intent", "subsystem"], resetDiff.KeysToDelete);
        Assert.Empty(resetDiff.KeysToSet);
        Assert.Empty(resetDiff.NextManagedKeys);
    }

    [Fact]
    public void LockRefusalAndNoUndoRollbackChecks_FailClosedOnLockedAndReplacedObjects()
    {
        var id = Guid.NewGuid();
        Assert.Contains("locked", Gh2BakePlanner.EvaluateLockRefusal(id, true, false, true, false, false, null));
        Assert.Contains("reference", Gh2BakePlanner.EvaluateLockRefusal(id, false, true, true, false, false, null));
        Assert.Contains("out of bounds", Gh2BakePlanner.EvaluateLockRefusal(id, false, false, false, false, false, null));
        Assert.Contains("source layer", Gh2BakePlanner.EvaluateLockRefusal(id, false, false, true, true, false, null));
        Assert.Contains("Canopy::Locked", Gh2BakePlanner.EvaluateLockRefusal(id, false, false, true, false, true, "Canopy::Locked"));
        Assert.Null(Gh2BakePlanner.EvaluateLockRefusal(id, false, false, true, false, false, "Canopy"));

        Assert.True(Gh2BakePlanner.IsNoUndoRecordRollbackSafe(0, 0, 0, 4, 4));
        Assert.False(Gh2BakePlanner.IsNoUndoRecordRollbackSafe(0, 0, 1, 4, 4));
        Assert.False(Gh2BakePlanner.IsNoUndoRecordRollbackSafe(0, 0, 0, 4, 5));
    }

    [Fact]
    public void DecideSlotAction_UsesCommitNormalizedWitnessForUnchangedCurvedGeometry()
    {
        const string candidateSha = "sha256_precommit_curved_brep_v1";
        const string committedKey = "Rhino.Geometry.Brep:1111111111";
        const string preCommitKey = "Rhino.Geometry.Brep:2222222222";

        var priorWithWitness = MakePrior(
            geomSha: committedKey,
            exactGeom: false,
            storedCandidateGeomSha: candidateSha,
            storedCommittedGeomKey: committedKey);
        var desiredMatchingWitness = MakeDesired(
            geomSha: preCommitKey,
            candidateGeomSha: candidateSha);

        // ExactGeometryMatches=false and differing DataCRC(0), but pre-commit candidate SHA + live doc CRC witness + type match -> SkipUnchanged
        Assert.True(Gh2BakePlanner.IsGeometryEqual(priorWithWitness, desiredMatchingWitness));
        Assert.Equal(BakeSlotAction.SkipUnchanged, Gh2BakePlanner.DecideSlotAction(priorWithWitness, desiredMatchingWitness, forceAddNew: false));

        // Fail closed when live Rhino object was manually edited after commit (live CRC != StoredCommittedGeomKey)
        var manualEditPrior = priorWithWitness with { GeometrySha256 = "Rhino.Geometry.Brep:3333333333" };
        Assert.False(Gh2BakePlanner.IsGeometryEqual(manualEditPrior, desiredMatchingWitness));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(manualEditPrior, desiredMatchingWitness, forceAddNew: false));

        // Fail closed when GH2 produced new geometry (CandidateGeomSha != StoredCandidateGeomSha)
        var editedGh2Desired = desiredMatchingWitness with { CandidateGeomSha = "sha256_precommit_curved_brep_v2" };
        Assert.False(Gh2BakePlanner.IsGeometryEqual(priorWithWitness, editedGh2Desired));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness, editedGh2Desired, forceAddNew: false));

        // Fail closed on runtime geometry type mismatch even if hashes collided
        var typeMismatchDesired = desiredMatchingWitness with { GeometrySha256 = "Rhino.Geometry.Mesh:2222222222" };
        Assert.False(Gh2BakePlanner.IsGeometryEqual(priorWithWitness, typeMismatchDesired));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness, typeMismatchDesired, forceAddNew: false));

        // Fail closed on missing/partial witness or malformed key without ':' type prefix
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness with { StoredCandidateGeomSha = null }, desiredMatchingWitness, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness with { StoredCommittedGeomKey = null }, desiredMatchingWitness, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness, desiredMatchingWitness with { CandidateGeomSha = null }, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness with { GeometrySha256 = "no_colon_key", StoredCommittedGeomKey = "no_colon_key" }, desiredMatchingWitness, false));
        Assert.Equal(BakeSlotAction.ReplaceInPlace, Gh2BakePlanner.DecideSlotAction(priorWithWitness, desiredMatchingWitness with { GeometrySha256 = "no_colon_key" }, false));
    }
}
