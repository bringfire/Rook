using System;
using System.Collections.Generic;
using Xunit;

namespace Rook.Gh2.Tests;

public sealed class Gh2ReconcileIdentityTests
{
    [Fact]
    public void BuildPriorSlotIndex_SeparatesDetachedUserCopiesFromSlotOwner()
    {
        var origGuid = Guid.NewGuid();
        var cloneGuid = Guid.NewGuid();
        var slot = new BakeSlotKey("{0}", 3, 0);

        var index = Gh2BakePlanner.BuildPriorSlotIndex(
        [
            new PriorSlotCandidate(origGuid, slot, "provenance_stamp", BakeObjectGuid: origGuid, IsLedgerOwned: true),
            new PriorSlotCandidate(cloneGuid, slot, "provenance_stamp", BakeObjectGuid: origGuid, IsLedgerOwned: false),
        ]);

        Assert.Equal(origGuid, index.SlotToGuid[slot]);
        Assert.DoesNotContain(slot, index.CollidedSlots);
        Assert.DoesNotContain(cloneGuid, index.OrphanGuids);
        Assert.Contains(cloneGuid, index.DetachedCloneGuids);
        Assert.Empty(index.Warnings);
    }

    [Fact]
    public void BuildPriorSlotIndex_ProtectsDetachedCloneEvenWhenOriginalWasDeleted()
    {
        var deletedOrigGuid = Guid.NewGuid();
        var survivingCloneGuid = Guid.NewGuid();
        var slot = new BakeSlotKey("{0}", 0, 0);

        var index = Gh2BakePlanner.BuildPriorSlotIndex(
        [
            new PriorSlotCandidate(survivingCloneGuid, slot, "bake_key", BakeObjectGuid: deletedOrigGuid, IsLedgerOwned: false),
        ]);

        Assert.False(index.SlotToGuid.ContainsKey(slot));
        Assert.DoesNotContain(survivingCloneGuid, index.OrphanGuids);
        Assert.Contains(survivingCloneGuid, index.DetachedCloneGuids);
    }

    [Fact]
    public void BuildFallbackCarryOverMetadata_PreservesCanonicalAndFieldNoteAndFiltersObsoleteMeta()
    {
        var priorGuid = Guid.Parse("11111111-2222-4333-8444-555555555555");
        var priorStrings = new List<(string Key, string? Value)>
        {
            ("rook:canonical_id", "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee"),
            ("rook:derived_from", "[\"00000000-0000-4000-8000-000000000001\"]"),
            ("rook:identity_source", "command_lineage"),
            ("rook:identity_epoch", "3"),
            ("rook:bake_time", "2026-12-16T00:00:00Z"),
            ("rook.provenance.v1", "{\"v\":1}"),
            ("rook.speckle.project", "proj-1"),
            ("speckle.id", "sp-1"),
            ("obsolete_gh2_param", "old_val"),
            ("role", "VaultRib"),
            ("field_note", "Principal approved pin-base detail"),
        };
        var priorManagedKeys = new[] { "obsolete_gh2_param", "role" };
        var desiredMeta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["role"] = "VaultRib_Updated",
        };

        var carried = Gh2BakePlanner.BuildFallbackCarryOverMetadata(
            priorGuid,
            priorStrings,
            priorManagedKeys,
            desiredMeta);

        Assert.Equal("aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee", carried["rook:canonical_id"]);
        Assert.Equal("[\"00000000-0000-4000-8000-000000000001\"]", carried["rook:derived_from"]);
        Assert.Equal("command_lineage", carried["rook:identity_source"]);
        Assert.Equal("3", carried["rook:identity_epoch"]);
        Assert.Equal("Principal approved pin-base detail", carried["field_note"]);
        Assert.False(carried.ContainsKey("obsolete_gh2_param"));
        Assert.False(carried.ContainsKey("role"));
        Assert.False(carried.ContainsKey("rook.provenance.v1"));
        Assert.False(carried.ContainsKey("rook.speckle.project"));
        Assert.False(carried.ContainsKey("speckle.id"));
        Assert.False(carried.ContainsKey("rook:bake_time"));
    }

    [Fact]
    public void BuildFallbackCarryOverMetadata_SynthesizesPriorGuidWhenCanonicalMissing()
    {
        var priorGuid = Guid.Parse("ABCDEF01-2345-4678-89AB-CDEF01234567");
        var carried = Gh2BakePlanner.BuildFallbackCarryOverMetadata(
            priorGuid,
            new (string Key, string? Value)[] { ("field_note", "Inspect weld") },
            Array.Empty<string>(),
            new Dictionary<string, string>());

        Assert.Equal("abcdef01-2345-4678-89ab-cdef01234567", carried["rook:canonical_id"]);
        Assert.Equal("gh2_bake_slot", carried["rook:identity_source"]);
        Assert.Equal("Inspect weld", carried["field_note"]);
    }
}
