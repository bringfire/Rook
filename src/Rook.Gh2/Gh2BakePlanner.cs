using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

[assembly: InternalsVisibleTo("Rook.Gh2.Tests")]

namespace Rook.Gh2
{
    internal readonly record struct BakeSlotKey(string TwigPath, int ItemIndex, int PartIndex)
    {
        public static int NormalizePartIndex(int partIndex) => partIndex >= 0 ? partIndex : 0;

        public override string ToString() => $"{TwigPath}[{ItemIndex}:{PartIndex}]";
    }

    internal enum BakeSlotAction
    {
        AddNew,
        SkipUnchanged,
        ReplaceInPlace,
        DeleteOrphan,
    }

    internal sealed record PriorSlotCandidate(
        Guid RhinoObjectGuid,
        BakeSlotKey? SlotKey,
        string? ResolutionSource,
        Guid? BakeObjectGuid = null,
        bool IsLedgerOwned = false);

    internal sealed record PriorSlotIndexResult(
        IReadOnlyDictionary<BakeSlotKey, Guid> SlotToGuid,
        IReadOnlyList<Guid> OrphanGuids,
        IReadOnlySet<BakeSlotKey> CollidedSlots,
        IReadOnlyList<string> Warnings,
        IReadOnlySet<Guid> DetachedCloneGuids);

    internal sealed record PriorSlotState(
        Guid RhinoObjectGuid,
        string? GeometrySha256,
        bool ExactGeometryMatches,
        string LayerFullPath,
        string? Name,
        int ColorSource,
        int ColorArgb,
        int LinetypeSource,
        int LinetypeIndex,
        double LinetypePatternScale,
        int PlotColorSource,
        int PlotColorArgb,
        int PlotWeightSource,
        double PlotWeight,
        int WireDensity,
        int Mode,
        bool BakeKeyValid,
        bool BakeKeyMatchesTarget,
        bool StampProvenanceValid,
        IReadOnlyList<string> PriorManagedKeys,
        IReadOnlyDictionary<string, string?> PriorManagedValues,
        string? StoredCandidateGeomSha = null,
        string? StoredCommittedGeomKey = null);

    internal sealed record DesiredSlotState(
        string? GeometrySha256,
        string LayerFullPath,
        string? Name,
        int ColorSource,
        int ColorArgb,
        int LinetypeSource,
        int LinetypeIndex,
        double LinetypePatternScale,
        int PlotColorSource,
        int PlotColorArgb,
        int PlotWeightSource,
        double PlotWeight,
        int WireDensity,
        int Mode,
        bool RequireValidStamp,
        IReadOnlyDictionary<string, string> DesiredMetaStrings,
        string? CandidateGeomSha = null);

    internal sealed record ManagedMetaDiffResult(
        bool AllMatch,
        IReadOnlyList<string> KeysToDelete,
        IReadOnlyList<(string Key, string Value)> KeysToSet,
        string[] NextManagedKeys);

    internal sealed record ReplacedPriorRollbackSnapshot(
        Guid RhinoObjectGuid,
        string? PriorGeomSha,
        int PriorLayerIndex,
        string? PriorName,
        string PriorManagedStringsSha,
        string? PriorRawStamp);

    /// <summary>
    /// Pure-.NET Level 1 slot planner, metadata sanitizer/budgeter, and rollback snapshot verifier.
    /// Kept strictly free of RhinoCommon / Grasshopper2 / Eto references so Rook.Gh2.Tests can test it offline.
    /// </summary>
    internal static class Gh2BakePlanner
    {
        public const string ManagedMetaKeysDictionaryKey = "Rook.ManagedMetaKeys";
        public const string BakeGeomWitnessDictionaryKey = "Rook.BakeGeomWitness";
        public const string ProvenanceUserStringKey = "rook.provenance.v1";

        public const int MaxMetaKeysPerObject = 32;
        public const int MaxMetaKeyUtf8Bytes = 128;
        public const int MaxMetaValueUtf8Bytes = 512;
        public const int MaxMetaTotalUtf8Bytes = 4096;

        public static PriorSlotIndexResult BuildPriorSlotIndex(IEnumerable<PriorSlotCandidate> candidates)
        {
            var slotToCandidates = new Dictionary<BakeSlotKey, List<Guid>>();
            var orphans = new List<Guid>();
            var detachedClones = new HashSet<Guid>();
            var seenGuids = new HashSet<Guid>();

            foreach (var cand in candidates)
            {
                if (cand.RhinoObjectGuid == Guid.Empty || !seenGuids.Add(cand.RhinoObjectGuid))
                    continue;

                if (!cand.IsLedgerOwned &&
                    cand.BakeObjectGuid is { } bog &&
                    bog != Guid.Empty &&
                    bog != cand.RhinoObjectGuid)
                {
                    detachedClones.Add(cand.RhinoObjectGuid);
                    continue;
                }

                if (cand.SlotKey is not { } slot || string.IsNullOrEmpty(slot.TwigPath) || slot.ItemIndex < 0)
                {
                    orphans.Add(cand.RhinoObjectGuid);
                    continue;
                }

                var normSlot = slot with { PartIndex = BakeSlotKey.NormalizePartIndex(slot.PartIndex) };
                if (!slotToCandidates.TryGetValue(normSlot, out var list))
                {
                    list = new List<Guid>(1);
                    slotToCandidates[normSlot] = list;
                }
                list.Add(cand.RhinoObjectGuid);
            }

            var resolved = new Dictionary<BakeSlotKey, Guid>();
            var collided = new HashSet<BakeSlotKey>();
            var warnings = new List<string>();

            foreach (var (slot, guids) in slotToCandidates)
            {
                if (guids.Count == 1)
                {
                    resolved[slot] = guids[0];
                }
                else
                {
                    collided.Add(slot);
                    orphans.AddRange(guids);
                    warnings.Add(
                        $"Duplicate alive Rhino objects ({guids.Count}) resolved to slot {slot}; deleting collided priors and re-baking fresh.");
                }
            }

            return new PriorSlotIndexResult(resolved, orphans, collided, warnings, detachedClones);
        }

        private static readonly HashSet<string> CanonicalIdentityUserStringKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "rook:canonical_id",
            "rook:derived_from",
            "rook:identity_source",
            "rook:identity_epoch",
        };

        public static IReadOnlyDictionary<string, string> BuildFallbackCarryOverMetadata(
            Guid priorRhinoObjectGuid,
            IEnumerable<(string Key, string? Value)> priorUserStrings,
            IEnumerable<string> priorManagedKeys,
            IReadOnlyDictionary<string, string> desiredMetaStrings)
        {
            var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ProvenanceUserStringKey,
                "rook:bake_time",
            };
            foreach (var mk in priorManagedKeys)
            {
                if (!string.IsNullOrWhiteSpace(mk))
                    excluded.Add(mk);
            }
            foreach (var dk in desiredMetaStrings.Keys)
            {
                if (!string.IsNullOrWhiteSpace(dk))
                    excluded.Add(dk);
            }

            var carried = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (rawKey, rawVal) in priorUserStrings)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || string.IsNullOrEmpty(rawVal))
                    continue;
                var key = rawKey.Trim();
                if (CanonicalIdentityUserStringKeys.Contains(key))
                {
                    carried[key] = rawVal;
                    continue;
                }
                if (excluded.Contains(key) ||
                    key.StartsWith("rook.", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("speckle.", StringComparison.OrdinalIgnoreCase) ||
                    key.StartsWith("speckle:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                carried[key] = rawVal;
            }

            if (!carried.TryGetValue("rook:canonical_id", out var existingCanonical) ||
                string.IsNullOrWhiteSpace(existingCanonical))
            {
                if (priorRhinoObjectGuid != Guid.Empty)
                {
                    carried["rook:canonical_id"] = priorRhinoObjectGuid.ToString("D").ToLowerInvariant();
                    if (!carried.ContainsKey("rook:identity_source"))
                        carried["rook:identity_source"] = "gh2_bake_slot";
                }
            }

            return carried;
        }

        public static BakeSlotAction DecideSlotAction(
            PriorSlotState? prior,
            DesiredSlotState desired,
            bool forceAddNew)
        {
            if (forceAddNew || prior == null)
                return BakeSlotAction.AddNew;

            if (!IsGeometryEqual(prior, desired))
                return BakeSlotAction.ReplaceInPlace;

            if (!AreAttributesEqual(prior, desired))
                return BakeSlotAction.ReplaceInPlace;

            var metaDiff = ComputeManagedMetaDiff(
                prior.PriorManagedKeys,
                desired.DesiredMetaStrings,
                k => prior.PriorManagedValues.TryGetValue(k, out var val) ? val : null);
            if (!metaDiff.AllMatch)
                return BakeSlotAction.ReplaceInPlace;

            if (!prior.BakeKeyValid || !prior.BakeKeyMatchesTarget)
                return BakeSlotAction.ReplaceInPlace;

            if (desired.RequireValidStamp && !prior.StampProvenanceValid)
                return BakeSlotAction.ReplaceInPlace;

            return BakeSlotAction.SkipUnchanged;
        }

        internal static bool IsGeometryEqual(PriorSlotState prior, DesiredSlotState desired)
        {
            if (prior.ExactGeometryMatches
                && !string.IsNullOrEmpty(desired.GeometrySha256)
                && string.Equals(prior.GeometrySha256, desired.GeometrySha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // Commit-normalized witness: curved OpenNURBS Breps (e.g., Surface.CreateExtrusion + CapPlanarHoles)
            // normalize on RhinoDoc commit so pre-commit DataCRC(0) differs from doc-committed DataCRC(0).
            if (!string.IsNullOrEmpty(desired.CandidateGeomSha)
                && !string.IsNullOrEmpty(prior.StoredCandidateGeomSha)
                && string.Equals(prior.StoredCandidateGeomSha, desired.CandidateGeomSha, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(prior.GeometrySha256)
                && !string.IsNullOrEmpty(prior.StoredCommittedGeomKey)
                && string.Equals(prior.GeometrySha256, prior.StoredCommittedGeomKey, StringComparison.OrdinalIgnoreCase)
                && HasMatchingGeometryTypePrefix(prior.GeometrySha256, desired.GeometrySha256))
            {
                return true;
            }

            return false;
        }

        private static bool HasMatchingGeometryTypePrefix(string? leftKey, string? rightKey)
        {
            if (string.IsNullOrEmpty(leftKey) || string.IsNullOrEmpty(rightKey))
                return false;
            var leftColon = leftKey.IndexOf(':');
            var rightColon = rightKey.IndexOf(':');
            if (leftColon <= 0 || rightColon <= 0 || leftColon != rightColon)
                return false;
            return string.Equals(
                leftKey.Substring(0, leftColon),
                rightKey.Substring(0, rightColon),
                StringComparison.Ordinal);
        }

        private static bool AreAttributesEqual(PriorSlotState prior, DesiredSlotState desired)
        {
            if (!string.Equals(prior.LayerFullPath, desired.LayerFullPath, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.Equals(prior.Name ?? "", desired.Name ?? "", StringComparison.Ordinal))
                return false;

            if (prior.ColorSource != desired.ColorSource)
                return false;

            // ColorSource == 1 corresponds to ObjectColorSource.ColorFromObject
            if (desired.ColorSource == 1 && prior.ColorArgb != desired.ColorArgb)
                return false;

            if (prior.LinetypeSource != desired.LinetypeSource)
                return false;
            // LinetypeSource == 1 corresponds to ObjectLinetypeSource.LinetypeFromObject
            if (desired.LinetypeSource == 1 && prior.LinetypeIndex != desired.LinetypeIndex)
                return false;
            if (!BitwiseClose(prior.LinetypePatternScale, desired.LinetypePatternScale))
                return false;

            if (prior.PlotColorSource != desired.PlotColorSource)
                return false;
            // PlotColorSource == 1 corresponds to ObjectPlotColorSource.PlotColorFromObject
            if (desired.PlotColorSource == 1 && prior.PlotColorArgb != desired.PlotColorArgb)
                return false;

            if (prior.PlotWeightSource != desired.PlotWeightSource)
                return false;
            // PlotWeightSource == 1 corresponds to ObjectPlotWeightSource.PlotWeightFromObject
            if (desired.PlotWeightSource == 1 && !BitwiseClose(prior.PlotWeight, desired.PlotWeight))
                return false;

            if (prior.WireDensity != desired.WireDensity)
                return false;

            if (prior.Mode != desired.Mode)
                return false;

            return true;
        }

        private static bool BitwiseClose(double a, double b)
            => BitConverter.DoubleToInt64Bits(a == 0.0 ? 0.0 : a) ==
               BitConverter.DoubleToInt64Bits(b == 0.0 ? 0.0 : b);

        public static string? EvaluateLockRefusal(
            Guid objectGuid,
            bool isLocked,
            bool isReference,
            bool sourceLayerValid,
            bool sourceLayerLocked,
            bool targetLayerLocked,
            string? targetLayerPath)
        {
            if (isLocked)
                return $"RhinoDoc refused modifying previously baked object '{objectGuid:D}' (object is locked).";
            if (isReference)
                return $"RhinoDoc refused modifying previously baked object '{objectGuid:D}' (object is a reference object).";
            if (!sourceLayerValid)
                return $"RhinoDoc refused modifying previously baked object '{objectGuid:D}' (source layer index is out of bounds).";
            if (sourceLayerLocked)
                return $"RhinoDoc refused modifying previously baked object '{objectGuid:D}' (source layer is locked).";
            if (targetLayerLocked)
                return $"RhinoDoc refused modifying previously baked object '{objectGuid:D}' (target layer '{targetLayerPath ?? ""}' is locked).";
            return null;
        }

        public static bool IsExcludedGh2Key(string key, bool isTransient)
        {
            if (isTransient || string.IsNullOrWhiteSpace(key))
                return true;

            var trimmed = key.Trim();
            return trimmed.StartsWith("rhino.", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("display.", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsReservedInfraKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return true;

            var trimmed = key.Trim();
            return string.Equals(trimmed, ProvenanceUserStringKey, StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("rook.", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("rook:", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("speckle.", StringComparison.OrdinalIgnoreCase)
                   || trimmed.StartsWith("speckle:", StringComparison.OrdinalIgnoreCase);
        }

        public static double NormalizeZero(double value) => value == 0.0 ? 0.0 : value;

        public static string? FormatDouble(double value)
            => double.IsFinite(value)
                ? NormalizeZero(value).ToString(CultureInfo.InvariantCulture)
                : null;

        public static string? FormatXyzArray(double x, double y, double z)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                return null;
            return string.Create(
                CultureInfo.InvariantCulture,
                $"[{NormalizeZero(x)},{NormalizeZero(y)},{NormalizeZero(z)}]");
        }

        public static string FormatRgbaArray(byte r, byte g, byte b, byte a)
            => string.Create(CultureInfo.InvariantCulture, $"[{r},{g},{b},{a}]");

        public static void ApplyMetaBudgets(
            IEnumerable<(string Key, bool IsTransient, string? FormattedValue)> rawEntries,
            out Dictionary<string, string> accepted,
            out List<string> warnings)
        {
            accepted = new Dictionary<string, string>(StringComparer.Ordinal);
            warnings = new List<string>();
            var candidates = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var (rawKey, isTransient, formattedVal) in rawEntries)
            {
                var key = rawKey?.Trim() ?? "";
                if (string.IsNullOrEmpty(key))
                    continue;

                if (IsExcludedGh2Key(key, isTransient))
                    continue;

                if (IsReservedInfraKey(key))
                {
                    warnings.Add($"Skipped reserved GH2 MetaData key '{key}'.");
                    continue;
                }

                if (string.IsNullOrEmpty(formattedVal))
                    continue;

                var keyBytes = Encoding.UTF8.GetByteCount(key);
                if (keyBytes > MaxMetaKeyUtf8Bytes)
                {
                    warnings.Add($"Skipped GH2 MetaData key '{key}' (key exceeds {MaxMetaKeyUtf8Bytes} UTF-8 bytes).");
                    continue;
                }

                var valBytes = Encoding.UTF8.GetByteCount(formattedVal);
                if (valBytes > MaxMetaValueUtf8Bytes)
                {
                    warnings.Add($"Skipped GH2 MetaData key '{key}' (value exceeds {MaxMetaValueUtf8Bytes} UTF-8 bytes).");
                    continue;
                }

                candidates[key] = formattedVal;
            }

            var totalBytes = 0;
            var keyBudgetHit = false;
            var byteBudgetHit = false;

            foreach (var key in candidates.Keys.OrderBy(k => k, StringComparer.Ordinal))
            {
                if (accepted.Count >= MaxMetaKeysPerObject)
                {
                    keyBudgetHit = true;
                    break;
                }

                var val = candidates[key];
                var entryBytes = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(val);
                if (totalBytes + entryBytes > MaxMetaTotalUtf8Bytes)
                {
                    byteBudgetHit = true;
                    continue;
                }

                accepted[key] = val;
                totalBytes += entryBytes;
            }

            if (keyBudgetHit)
                warnings.Add($"GH2 MetaData truncated to maximum {MaxMetaKeysPerObject} keys per object.");
            if (byteBudgetHit)
                warnings.Add($"GH2 MetaData skipped one or more entries exceeding {MaxMetaTotalUtf8Bytes}-byte per-object budget.");
        }

        public static ManagedMetaDiffResult ComputeManagedMetaDiff(
            IReadOnlyCollection<string> priorManagedKeys,
            IReadOnlyDictionary<string, string> desiredMetaStrings,
            Func<string, string?> readPriorUserString)
        {
            var priorSafeKeys = (priorManagedKeys ?? Array.Empty<string>())
                .Where(k => !string.IsNullOrWhiteSpace(k) && !IsReservedInfraKey(k))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();

            var desiredSafe = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in desiredMetaStrings)
            {
                if (!string.IsNullOrWhiteSpace(k) && !IsReservedInfraKey(k))
                    desiredSafe[k] = v;
            }

            var toDelete = new List<string>();
            foreach (var pk in priorSafeKeys)
            {
                if (!desiredSafe.ContainsKey(pk))
                    toDelete.Add(pk);
            }

            var toSet = new List<(string Key, string Value)>();
            foreach (var (dk, dv) in desiredSafe)
            {
                var current = readPriorUserString(dk);
                if (!string.Equals(current, dv, StringComparison.Ordinal))
                    toSet.Add((dk, dv));
            }

            var keySetChanged = priorSafeKeys.Length != desiredSafe.Count
                                || !priorSafeKeys.SequenceEqual(desiredSafe.Keys, StringComparer.Ordinal);
            var allMatch = !keySetChanged && toDelete.Count == 0 && toSet.Count == 0;

            return new ManagedMetaDiffResult(
                allMatch,
                toDelete,
                toSet,
                desiredSafe.Keys.ToArray());
        }

        public static string ComputeManagedStringsSha256(IEnumerable<KeyValuePair<string, string?>> entries)
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var (k, v) in entries.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                var line = $"{k}={v ?? "<null>"}\n";
                sha.AppendData(Encoding.UTF8.GetBytes(line));
            }
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }

        public static bool IsNoUndoRecordRollbackSafe(
            int addedCount,
            int deletedCount,
            int replacedCount,
            int preLayerCount,
            int postLayerCount)
            => addedCount == 0
               && deletedCount == 0
               && replacedCount == 0
               && preLayerCount == postLayerCount;
    }
}
