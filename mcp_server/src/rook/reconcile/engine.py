"""Pass 1-3 orchestrator and atomic batch UserStrings writer for Rook 2.0 Pillar 1."""

from __future__ import annotations

import math
from typing import Any, Callable, Mapping, Sequence

from .bipartite_pass import resolve_bipartite_pass
from .constants import (
    BATCH_CHUNK_SIZE,
    KEY_CANONICAL_ID,
    KEY_DERIVED_FROM,
    KEY_FIELD_NOTE,
    KEY_GH2_BAKE_TIME,
    KEY_GH2_PROVENANCE,
    KEY_IDENTITY_EPOCH,
    KEY_IDENTITY_SOURCE,
    MAX_LINEAGE_CHAIN_FRAMES,
    encode_derived_from,
    mint_canonical_uuid,
    normalize_uuid_str,
)
from .lineage_pass import resolve_lineage_pass
from .models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    MatchOutcome,
    ReconcileReport,
    TagMutationItem,
    UnresolvedCluster,
)


def _displacement(a: CanonicalSnapshotRecord, b: CanonicalSnapshotRecord) -> float:
    if a.shape and b.shape and a.shape.is_valid and b.shape.is_valid:
        ca, cb = a.shape.centroid, b.shape.centroid
        return math.sqrt((ca[0] - cb[0]) ** 2 + (ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2)
    return 1e9


def _pick_canonical_owner(
    claimed_cid: str,
    group: Sequence[CanonicalSnapshotRecord],
    before_rec: CanonicalSnapshotRecord | None,
) -> CanonicalSnapshotRecord:
    """Pick the single rightful live owner when multiple objects claim the same canonical_id."""
    def _rank(rec: CanonicalSnapshotRecord) -> tuple[int, int, int, float, str]:
        live = rec.rhino_object_guid or ""
        # 1. Exact self-match: live Rhino m_uuid == claimed canonical_id or GH2 BakeObjectGuid
        self_or_bog = 0 if (
            live == claimed_cid
            or (rec.bake_object_guid is not None and live == rec.bake_object_guid)
        ) else 1
        # 2. Matches baseline rhino_object_guid
        matches_before_live = 0 if (
            before_rec is not None and before_rec.rhino_object_guid == live
        ) else 1
        # 3. Matches baseline geometry hash (when available)
        matches_geom = 0 if (
            before_rec is not None
            and before_rec.geometry_hash
            and rec.geometry_hash == before_rec.geometry_hash
        ) else 1
        disp = _displacement(rec, before_rec) if before_rec is not None else 0.0
        return (self_or_bog, matches_before_live, matches_geom, disp, live)

    return min(group, key=_rank)


def _build_mutation_for_outcome(
    after_rec: CanonicalSnapshotRecord,
    outcome: MatchOutcome,
    *,
    epoch_str: str,
    strip_field_note: bool = False,
    strip_provenance: bool = False,
) -> TagMutationItem | None:
    """Construct a UserStrings delta ONLY when tags actually need changing (zero-write on unchanged)."""
    live_uuid = after_rec.rhino_object_guid or after_rec.canonical_id
    desired: dict[str, str] = {
        KEY_CANONICAL_ID: outcome.canonical_id,
        KEY_IDENTITY_SOURCE: outcome.identity_source,
    }
    if outcome.derived_from:
        encoded_df, _ = encode_derived_from(outcome.derived_from)
        desired[KEY_DERIVED_FROM] = encoded_df
    if outcome.carried_field_note:
        desired[KEY_FIELD_NOTE] = outcome.carried_field_note

    existing = after_rec.user_strings
    diff_set: dict[str, str] = {}
    for k, v in desired.items():
        if existing.get(k) != v:
            diff_set[k] = v

    delete_keys: list[str] = []
    if strip_field_note and KEY_FIELD_NOTE in existing:
        delete_keys.append(KEY_FIELD_NOTE)
    if strip_provenance:
        if KEY_GH2_PROVENANCE in existing:
            delete_keys.append(KEY_GH2_PROVENANCE)
        if KEY_GH2_BAKE_TIME in existing:
            delete_keys.append(KEY_GH2_BAKE_TIME)

    if not diff_set and not delete_keys:
        return None

    # Only bump/write identity_epoch when canonical_id is newly written or changed
    if KEY_CANONICAL_ID in diff_set and existing.get(KEY_IDENTITY_EPOCH) != epoch_str:
        diff_set[KEY_IDENTITY_EPOCH] = epoch_str

    return TagMutationItem(
        object_id=live_uuid,
        user_strings=diff_set,
        delete_keys=tuple(delete_keys),
    )


def _find_destructive_created_uuids(
    lineage_frames: Sequence[LineageFrame],
    before_live_uuids: set[str],
) -> set[str]:
    """Identify newly minted UUIDs born in destructive frames (`deleted` -> `added`/`undeleted`).

    Rhino copies parent `ObjectAttributes` (including `rook:canonical_id` and `field_note`) onto
    `_BooleanUnion`, `_Split`, and `_Explode` outputs. Deferring those newly minted UUIDs out of
    Pass 1 ensures Pass 2 lineage replay captures `1:N` splits and `N:1` merges cleanly.
    """
    if not lineage_frames:
        return set()
    ordered = sorted((f for f in lineage_frames if not f.reverted_by_undo), key=lambda f: f.seq)
    destructive: set[str] = set()
    orphan_deletes: list[tuple[int, str]] = []  # (frame_idx, source)

    for idx, frame in enumerate(ordered):
        if frame.truncated:
            continue
        created = [*frame.added, *frame.undeleted]
        if frame.deleted and created:
            for item in created:
                if item.uuid and item.uuid not in before_live_uuids:
                    destructive.add(item.uuid)
        elif frame.deleted and not created:
            if any(o.uuid in before_live_uuids for o in frame.deleted):
                orphan_deletes.append((idx, frame.source))
        elif created and not frame.deleted and orphan_deletes:
            if any((idx - d_idx) <= MAX_LINEAGE_CHAIN_FRAMES and d_src == frame.source for d_idx, d_src in orphan_deletes):
                for item in created:
                    if item.uuid and item.uuid not in before_live_uuids:
                        destructive.add(item.uuid)
    return destructive


def reconcile_changes(
    before_snapshot: Sequence[CanonicalSnapshotRecord],
    after_snapshot: Sequence[CanonicalSnapshotRecord],
    lineage_frames: Sequence[LineageFrame] = (),
    *,
    epoch: int = 1,
    mint_new_for_unmatched: bool = False,
) -> ReconcileReport:
    """Run deterministic Pass 1 -> Pass 2 -> Pass 3 reconciliation with zero AI."""
    report = ReconcileReport()
    epoch_str = str(epoch)

    before_by_cid: dict[str, CanonicalSnapshotRecord] = {}
    before_by_live: dict[str, CanonicalSnapshotRecord] = {}
    for rec in before_snapshot:
        before_by_cid[rec.canonical_id] = rec
        if rec.rhino_object_guid:
            before_by_live[rec.rhino_object_guid] = rec

    matched_before_cids: set[str] = set()
    matched_after_uuids: set[str] = set()
    destructive_created_uuids = _find_destructive_created_uuids(
        lineage_frames, set(before_by_live.keys())
    )

    # ── Pass 1: Duplicate-Canonical-ID Guard + Exact Identity Match ─────
    groups_by_explicit_cid: dict[str, list[CanonicalSnapshotRecord]] = {}
    ungrouped_after: list[CanonicalSnapshotRecord] = []
    surviving_explicit_cids: set[str] = {
        cid
        for rec in after_snapshot
        if (rec.rhino_object_guid or rec.canonical_id) not in destructive_created_uuids
        for cid in (normalize_uuid_str(rec.user_strings.get(KEY_CANONICAL_ID)),)
        if cid
    }

    for rec in after_snapshot:
        after_uuid = rec.rhino_object_guid or rec.canonical_id
        explicit_cid = normalize_uuid_str(rec.user_strings.get(KEY_CANONICAL_ID))
        if after_uuid in destructive_created_uuids and (
            not explicit_cid or explicit_cid not in surviving_explicit_cids
        ):
            ungrouped_after.append(rec)
            continue
        if explicit_cid:
            groups_by_explicit_cid.setdefault(explicit_cid, []).append(rec)
        else:
            ungrouped_after.append(rec)

    for claimed_cid, group in sorted(groups_by_explicit_cid.items()):
        before_rec = before_by_cid.get(claimed_cid)
        if len(group) == 1:
            rec = group[0]
            after_uuid = rec.rhino_object_guid or rec.canonical_id
            if before_rec is not None:
                matched_before_cids.add(before_rec.canonical_id)
                matched_after_uuids.add(after_uuid)
                is_exact_same_guid = (before_rec.rhino_object_guid == after_uuid)
                source = "exact_uuid" if is_exact_same_guid else (rec.identity_source or "gh2_bake_slot")
                outcome = MatchOutcome(
                    after_uuid=after_uuid,
                    before_canonical_id=before_rec.canonical_id,
                    canonical_id=before_rec.canonical_id,
                    identity_source=source,
                    derived_from=rec.derived_from,
                    reason="pass1_exact_canonical",
                )
                report.matched.append(outcome)
                report.counts_by_source[source] = report.counts_by_source.get(source, 0) + 1
                if rec.user_strings.get(KEY_CANONICAL_ID) != claimed_cid:
                    mut = _build_mutation_for_outcome(rec, outcome, epoch_str=epoch_str)
                    if mut is not None:
                        report.mutations.append(mut)
                    else:
                        report.unchanged_ids.append(after_uuid)
                else:
                    report.unchanged_ids.append(after_uuid)
            else:
                matched_after_uuids.add(after_uuid)
                outcome = MatchOutcome(
                    after_uuid=after_uuid,
                    before_canonical_id=None,
                    canonical_id=claimed_cid,
                    identity_source=rec.identity_source or "exact_uuid",
                    derived_from=rec.derived_from,
                    reason="pass1_retained_stamped_id",
                )
                report.matched.append(outcome)
                if rec.user_strings.get(KEY_CANONICAL_ID) != claimed_cid:
                    mut = _build_mutation_for_outcome(rec, outcome, epoch_str=epoch_str)
                    if mut is not None:
                        report.mutations.append(mut)
                    else:
                        report.unchanged_ids.append(after_uuid)
                else:
                    report.unchanged_ids.append(after_uuid)
        else:
            # Duplicate-Canonical-ID Guard: retain owner, mint copy_mint clones & isolate field_note
            owner = _pick_canonical_owner(claimed_cid, group, before_rec)
            owner_uuid = owner.rhino_object_guid or owner.canonical_id
            matched_after_uuids.add(owner_uuid)
            if before_rec is not None:
                matched_before_cids.add(before_rec.canonical_id)
            owner_src = "exact_uuid" if (before_rec and before_rec.rhino_object_guid == owner_uuid) else "gh2_bake_slot"
            report.matched.append(
                MatchOutcome(
                    after_uuid=owner_uuid,
                    before_canonical_id=before_rec.canonical_id if before_rec else None,
                    canonical_id=claimed_cid,
                    identity_source=owner_src,
                    derived_from=owner.derived_from,
                    reason="pass1_duplicate_owner_retained",
                )
            )
            report.unchanged_ids.append(owner_uuid)
            report.counts_by_source[owner_src] = report.counts_by_source.get(owner_src, 0) + 1

            for clone in group:
                clone_uuid = clone.rhino_object_guid or clone.canonical_id
                if clone_uuid == owner_uuid:
                    continue
                matched_after_uuids.add(clone_uuid)
                fresh_cid = mint_canonical_uuid()
                had_fn = KEY_FIELD_NOTE in clone.user_strings
                had_prov = (KEY_GH2_PROVENANCE in clone.user_strings) or (KEY_GH2_BAKE_TIME in clone.user_strings)
                clone_outcome = MatchOutcome(
                    after_uuid=clone_uuid,
                    before_canonical_id=claimed_cid,
                    canonical_id=fresh_cid,
                    identity_source="copy_mint",
                    derived_from=(claimed_cid,),
                    stripped_field_note=had_fn,
                    stripped_provenance=had_prov,
                    reason="pass1_copy_mint",
                )
                report.copy_minted.append(clone_outcome)
                report.counts_by_source["copy_mint"] = report.counts_by_source.get("copy_mint", 0) + 1
                mut = _build_mutation_for_outcome(
                    clone,
                    clone_outcome,
                    epoch_str=epoch_str,
                    strip_field_note=had_fn,
                    strip_provenance=had_prov,
                )
                if mut is not None:
                    report.mutations.append(mut)

    # Also match unstamped objects whose live Rhino m_uuid exists in before_by_live
    # AND detect clones via shared `bake_object_guid` when untagged with rook:canonical_id.
    still_ungrouped: list[CanonicalSnapshotRecord] = []
    for rec in ungrouped_after:
        after_uuid = rec.rhino_object_guid or rec.canonical_id
        b_match = before_by_live.get(after_uuid)
        if b_match is not None and b_match.canonical_id not in matched_before_cids:
            matched_before_cids.add(b_match.canonical_id)
            matched_after_uuids.add(after_uuid)
            # Zero write if baseline canonical_id == live Rhino m_uuid!
            outcome = MatchOutcome(
                after_uuid=after_uuid,
                before_canonical_id=b_match.canonical_id,
                canonical_id=b_match.canonical_id,
                identity_source="exact_uuid",
                derived_from=b_match.derived_from,
                reason="pass1_exact_live_uuid",
            )
            report.matched.append(outcome)
            report.counts_by_source["exact_uuid"] = report.counts_by_source.get("exact_uuid", 0) + 1
            if b_match.canonical_id == after_uuid and KEY_CANONICAL_ID not in rec.user_strings:
                report.unchanged_ids.append(after_uuid)
            else:
                mut = _build_mutation_for_outcome(rec, outcome, epoch_str=epoch_str)
                if mut is not None:
                    report.mutations.append(mut)
                else:
                    report.unchanged_ids.append(after_uuid)
        elif (
            rec.bake_object_guid
            and rec.bake_object_guid != after_uuid
            and rec.bake_object_guid in before_by_live
        ):
            # GH2 DetachedCloneGuids (copied baked object that lacked rook:canonical_id)
            parent_cid = before_by_live[rec.bake_object_guid].canonical_id
            matched_after_uuids.add(after_uuid)
            fresh_cid = mint_canonical_uuid()
            had_fn = KEY_FIELD_NOTE in rec.user_strings
            had_prov = (KEY_GH2_PROVENANCE in rec.user_strings) or (KEY_GH2_BAKE_TIME in rec.user_strings)
            clone_outcome = MatchOutcome(
                after_uuid=after_uuid,
                before_canonical_id=parent_cid,
                canonical_id=fresh_cid,
                identity_source="copy_mint",
                derived_from=(parent_cid,),
                stripped_field_note=had_fn,
                stripped_provenance=had_prov,
                reason="pass1_gh2_detached_clone_mint",
            )
            report.copy_minted.append(clone_outcome)
            report.counts_by_source["copy_mint"] = report.counts_by_source.get("copy_mint", 0) + 1
            mut = _build_mutation_for_outcome(
                rec,
                clone_outcome,
                epoch_str=epoch_str,
                strip_field_note=had_fn,
                strip_provenance=had_prov,
            )
            if mut is not None:
                report.mutations.append(mut)
        else:
            still_ungrouped.append(rec)

    # ── Pass 2: Stateless Command-Transaction Lineage Replay ────────────
    after_by_uuid = {
        (rec.rhino_object_guid or rec.canonical_id): rec for rec in still_ungrouped
    }
    remaining_before = {
        cid: rec for cid, rec in before_by_cid.items() if cid not in matched_before_cids
    }
    remaining_after = {
        uid: rec for uid, rec in after_by_uuid.items() if uid not in matched_after_uuids
    }

    p2 = resolve_lineage_pass(remaining_before, remaining_after, lineage_frames)
    if p2.truncated_uuids:
        report.warning_notes.append(
            f"Pass 2 skipped {len(p2.truncated_uuids)} UUID(s) from truncated lineage frames into Pass 3."
        )
    for outcome in p2.outcomes:
        rec = remaining_after[outcome.after_uuid]
        report.matched.append(outcome)
        report.counts_by_source[outcome.identity_source] = (
            report.counts_by_source.get(outcome.identity_source, 0) + 1
        )
        mut = _build_mutation_for_outcome(rec, outcome, epoch_str=epoch_str)
        if mut is not None:
            report.mutations.append(mut)

    matched_before_cids.update(p2.consumed_before_cids)
    matched_after_uuids.update(p2.consumed_after_uuids)
    report.unresolved.extend(p2.escalated_clusters)
    p2_escalated_after = {uid for uc in p2.escalated_clusters for uid in uc.after_uuids}
    p2_escalated_before = {cid for uc in p2.escalated_clusters for cid in uc.before_canonical_ids}

    # ── Pass 3: Class-Scoped Hungarian Bipartite Matcher ──────────────
    remaining_before = {
        cid: rec
        for cid, rec in before_by_cid.items()
        if cid not in matched_before_cids and cid not in p2_escalated_before
    }
    remaining_after = {
        uid: rec
        for uid, rec in after_by_uuid.items()
        if uid not in matched_after_uuids and uid not in p2_escalated_after
    }

    p3 = resolve_bipartite_pass(remaining_before, remaining_after)
    for outcome in p3.outcomes:
        rec = remaining_after[outcome.after_uuid]
        report.matched.append(outcome)
        report.counts_by_source[outcome.identity_source] = (
            report.counts_by_source.get(outcome.identity_source, 0) + 1
        )
        mut = _build_mutation_for_outcome(rec, outcome, epoch_str=epoch_str)
        if mut is not None:
            report.mutations.append(mut)

    matched_before_cids.update(p3.consumed_before_cids)
    matched_after_uuids.update(p3.consumed_after_uuids)

    escalated_after: set[str] = set(p2_escalated_after)
    for cluster in p3.unresolved:
        if any(uid in p2.truncated_uuids for uid in cluster.after_uuids):
            cluster = UnresolvedCluster(
                after_uuids=cluster.after_uuids,
                before_canonical_ids=cluster.before_canonical_ids,
                kind="truncated_lineage",
                reason=cluster.reason,
                shortlist=cluster.shortlist,
            )
        report.unresolved.append(cluster)
        escalated_after.update(cluster.after_uuids)

    # Remaining before/after outside unresolved clusters
    escalated_before: set[str] = set()
    for cluster in report.unresolved:
        escalated_before.update(cluster.before_canonical_ids)

    for uid in sorted(remaining_after.keys()):
        if uid in matched_after_uuids or uid in escalated_after:
            continue
        if mint_new_for_unmatched:
            rec = remaining_after[uid]
            fresh_cid = mint_canonical_uuid()
            new_outcome = MatchOutcome(
                after_uuid=uid,
                before_canonical_id=None,
                canonical_id=fresh_cid,
                identity_source="new_mint",
                reason="unmatched_new_element",
            )
            report.new_minted.append(new_outcome)
            report.counts_by_source["new_mint"] = report.counts_by_source.get("new_mint", 0) + 1
            mut = _build_mutation_for_outcome(rec, new_outcome, epoch_str=epoch_str)
            if mut is not None:
                report.mutations.append(mut)
        else:
            report.unresolved.append(
                UnresolvedCluster(
                    after_uuids=(uid,),
                    before_canonical_ids=(),
                    kind="ambiguous_shift",
                    reason=(
                        "bipartite_cutoff_unmatched"
                        if uid in p3.cutoff_after_uuids
                        else "unmatched_after_no_before_class_candidate"
                    ),
                    shortlist={uid: []},
                )
            )

    report.removed_canonical_ids = sorted(
        cid
        for cid in before_by_cid
        if cid not in matched_before_cids and cid not in escalated_before
    )
    return report


def apply_tag_mutations(
    post_fn: Callable[[str, dict[str, Any]], Mapping[str, Any]],
    *,
    document_serial: int,
    mutations: Sequence[TagMutationItem],
    undo_description: str = "Rook Reconcile Tag Batch",
    chunk_size: int = BATCH_CHUNK_SIZE,
) -> list[Mapping[str, Any]]:
    """Apply reconciled UserStrings updates in atomic <= 500-item `/usertext/object-set-batch` chunks."""
    if not mutations:
        return []
    responses: list[Mapping[str, Any]] = []
    step = max(1, min(chunk_size, BATCH_CHUNK_SIZE))
    for idx in range(0, len(mutations), step):
        batch = mutations[idx : idx + step]
        payload = {
            "documentSerialNumber": document_serial,
            "undoDescription": undo_description,
            "items": [m.to_wire_dict() for m in batch],
        }
        responses.append(post_fn("/usertext/object-set-batch", payload))
    return responses
