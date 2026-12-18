"""Pass 2: Stateless command-transaction lineage replay over `GET /session/lineage` frames."""

from __future__ import annotations

import json
import math
from dataclasses import dataclass, field
from typing import Mapping, Sequence

from .bipartite_pass import _shape_log_ratio
from .constants import (
    MAX_LINEAGE_CHAIN_FRAMES,
    encode_derived_from,
    mint_canonical_uuid,
    normalize_uuid_str,
)
from .models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    LineageObjectSummary,
    MatchCandidate,
    MatchOutcome,
    ShapeMetrics,
    UnresolvedCluster,
)


@dataclass(slots=True)
class LineagePassResult:
    outcomes: list[MatchOutcome]
    consumed_before_cids: set[str]
    consumed_after_uuids: set[str]
    truncated_uuids: set[str]
    escalated_clusters: list[UnresolvedCluster] = field(default_factory=list)


def claimed_before_ids(outcomes: Sequence[MatchOutcome]) -> set[str]:
    """Return all before canonical IDs claimed directly or as N:1 lineage-merge parents."""
    claimed: set[str] = set()
    for outcome in outcomes:
        if outcome.before_canonical_id:
            claimed.add(outcome.before_canonical_id)
        if outcome.reason == "lineage_merge" or (
            outcome.identity_source == "command_lineage" and outcome.before_canonical_id is None
        ):
            for parent_cid in outcome.derived_from:
                if parent_cid:
                    claimed.add(parent_cid)
    return claimed


def _envelope_overlap(a: ShapeMetrics | None, b: ShapeMetrics | None, *, scale_factor: float = 0.25) -> bool:
    """Return True when two shapes spatially overlap within a modest command-edit envelope."""
    if a is None or b is None or not a.is_valid or not b.is_valid:
        return True
    if a.bbox_iou(b) > 0.0:
        return True
    pad = max(a.diagonal, b.diagonal, 1e-3) * scale_factor
    return a.overlaps_expanded(b, pad)


def _union_shape(summaries: Sequence[LineageObjectSummary]) -> ShapeMetrics | None:
    acc: ShapeMetrics | None = None
    for s in summaries:
        sh = s.shape
        if sh is None or not sh.is_valid:
            continue
        acc = sh if acc is None else acc.union_with(sh)
    return acc


def resolve_lineage_pass(
    unmatched_before: Mapping[str, CanonicalSnapshotRecord],
    unmatched_after: Mapping[str, CanonicalSnapshotRecord],
    frames: Sequence[LineageFrame],
) -> LineagePassResult:
    """Resolve `1:1`, `1:N`, `N:1`, and bounded multi-frame chains without trusting undone/truncated frames."""
    if not unmatched_before or not unmatched_after or not frames:
        return LineagePassResult(
            outcomes=[],
            consumed_before_cids=set(),
            consumed_after_uuids=set(),
            truncated_uuids=set(),
            escalated_clusters=[],
        )

    # Map known UUIDs -> canonical_ids from baseline `before_snapshot`.
    live_to_roots: dict[str, set[str]] = {}
    for cid, rec in unmatched_before.items():
        live_to_roots.setdefault(cid, set()).add(cid)
        if rec.rhino_object_guid:
            live_to_roots.setdefault(rec.rhino_object_guid, set()).add(cid)

    def _roots_for_summary(summary: LineageObjectSummary) -> set[str]:
        roots = set(live_to_roots.get(summary.uuid, ()))
        if not roots:
            tag_cid = normalize_uuid_str(summary.user_strings.get("rook:canonical_id"))
            if tag_cid and tag_cid in unmatched_before:
                roots.add(tag_cid)
        return roots

    truncated_uuids: set[str] = set()
    cross_frame_uuids: set[str] = set()
    # Orphan deleted entries across bounded consecutive frames for split delete+add workflows
    orphan_deleted: list[tuple[int, str, LineageObjectSummary, set[str]]] = []

    ordered = sorted((f for f in frames if not f.reverted_by_undo), key=lambda f: f.seq)

    for frame_idx, frame in enumerate(ordered):
        if frame.truncated:
            for item in (*frame.deleted, *frame.added, *frame.undeleted):
                if item.uuid:
                    truncated_uuids.add(item.uuid)
            for rep in frame.replaced:
                if rep.old_object.uuid:
                    truncated_uuids.add(rep.old_object.uuid)
                if rep.new_object.uuid:
                    truncated_uuids.add(rep.new_object.uuid)
            continue

        replaced_new_objects: list[LineageObjectSummary] = []
        for rep in frame.replaced:
            old_u = rep.old_object.uuid
            new_u = rep.new_object.uuid
            roots = _roots_for_summary(rep.old_object)
            if roots:
                live_to_roots.setdefault(new_u, set()).update(roots)
            if old_u in cross_frame_uuids:
                cross_frame_uuids.add(new_u)
            replaced_new_objects.append(rep.new_object)

        # Propagate overlapping frame.deleted cutters/co-parents onto frame.replaced survivors
        consumed_deleted_uuids: set[str] = set()
        if frame.deleted and replaced_new_objects:
            for rep_new in replaced_new_objects:
                rep_overlap_roots: set[str] = set()
                for deleted in frame.deleted:
                    if _envelope_overlap(deleted.shape, rep_new.shape, scale_factor=0.35):
                        d_roots = _roots_for_summary(deleted)
                        if d_roots:
                            rep_overlap_roots.update(d_roots)
                            consumed_deleted_uuids.add(deleted.uuid)
                if rep_overlap_roots:
                    live_to_roots.setdefault(rep_new.uuid, set()).update(rep_overlap_roots)

        # In-frame deleted -> added/undeleted propagation
        frame_created = [*frame.added, *frame.undeleted]
        if frame.deleted and frame_created:
            del_union = _union_shape(frame.deleted)
            add_union = _union_shape(frame_created)
            if _envelope_overlap(del_union, add_union, scale_factor=0.35):
                for created in frame_created:
                    matched_roots: set[str] = set()
                    c_shape = created.shape
                    for deleted in frame.deleted:
                        if _envelope_overlap(deleted.shape, c_shape, scale_factor=0.35):
                            matched_roots.update(_roots_for_summary(deleted))
                    # For N:1 boolean/join where bounding sub-parts didn't pairwise overlap created solid,
                    # fall back to all deleted objects in this overlapping transaction union.
                    if not matched_roots:
                        for deleted in frame.deleted:
                            matched_roots.update(_roots_for_summary(deleted))
                    if matched_roots:
                        live_to_roots.setdefault(created.uuid, set()).update(matched_roots)
        elif frame.deleted and not frame_created:
            for deleted in frame.deleted:
                if deleted.uuid in consumed_deleted_uuids:
                    continue
                roots = _roots_for_summary(deleted)
                if roots:
                    orphan_deleted.append((frame_idx, frame.source, deleted, roots))
        elif frame_created and not frame.deleted and orphan_deleted:
            for created in frame_created:
                matched_roots: set[str] = set()
                kept_orphans: list[tuple[int, str, LineageObjectSummary, set[str]]] = []
                for o_idx, o_src, o_sum, o_roots in orphan_deleted:
                    if (
                        (frame_idx - o_idx) <= MAX_LINEAGE_CHAIN_FRAMES
                        and o_src == frame.source
                        and _envelope_overlap(o_sum.shape, created.shape, scale_factor=0.35)
                    ):
                        matched_roots.update(o_roots)
                    else:
                        kept_orphans.append((o_idx, o_src, o_sum, o_roots))
                orphan_deleted = kept_orphans
                if matched_roots:
                    live_to_roots.setdefault(created.uuid, set()).update(matched_roots)
                    cross_frame_uuids.add(created.uuid)

    valid_before = set(unmatched_before.keys())
    candidate_roots_by_after: dict[str, tuple[str, ...]] = {}
    root_fanout_counts: dict[str, int] = {}

    for after_uuid in sorted(unmatched_after.keys()):
        if after_uuid in truncated_uuids:
            continue
        roots = tuple(sorted(cid for cid in live_to_roots.get(after_uuid, ()) if cid in valid_before))
        if not roots:
            continue
        candidate_roots_by_after[after_uuid] = roots
        if len(roots) == 1:
            root_fanout_counts[roots[0]] = root_fanout_counts.get(roots[0], 0) + 1

    # Detect multi-after splits (1:N) vs clean 1:1 and N:1 merges
    outcomes: list[MatchOutcome] = []
    consumed_before: set[str] = set()
    consumed_after: set[str] = set()
    escalated_clusters: list[UnresolvedCluster] = []

    for after_uuid, roots in candidate_roots_by_after.items():
        after_rec = unmatched_after[after_uuid]
        if len(roots) == 1 and root_fanout_counts.get(roots[0], 0) == 1:
            parent_cid = roots[0]
            before_rec = unmatched_before[parent_cid]
            carried_fn: str | None = None
            if before_rec.field_note and not after_rec.field_note:
                carried_fn = before_rec.field_note
            outcomes.append(
                MatchOutcome(
                    after_uuid=after_uuid,
                    before_canonical_id=parent_cid,
                    canonical_id=parent_cid,
                    identity_source="command_lineage",
                    derived_from=before_rec.derived_from,
                    carried_field_note=carried_fn,
                    reason="lineage_1to1",
                )
            )
            consumed_before.add(parent_cid)
            consumed_after.add(after_uuid)
        else:
            # Same-frame atomic commands (_BooleanUnion, _Split) resolve deterministically
            # unless >= 2 distinct non-empty parent field_notes collide on an N:1 merge;
            # multi-frame manual Delete -> Create pairings touching any human field_note
            # escalate explicitly with their parent shortlist for confirmation.
            distinct_parent_notes = {
                unmatched_before[r].field_note.strip()
                for r in roots
                if unmatched_before[r].field_note and unmatched_before[r].field_note.strip()
            }
            is_cross_frame_note = after_uuid in cross_frame_uuids and bool(distinct_parent_notes)
            is_note_collision = len(roots) > 1 and len(distinct_parent_notes) >= 2
            if is_cross_frame_note or is_note_collision:
                reason_str = (
                    "lineage_merge_field_note_conflict"
                    if is_note_collision
                    else "lineage_cross_frame_field_note"
                )
                cands: list[MatchCandidate] = []
                a_sh = after_rec.shape
                for r_cid in roots:
                    b_sh = unmatched_before[r_cid].shape
                    if a_sh and b_sh and a_sh.is_valid and b_sh.is_valid:
                        iou = a_sh.bbox_iou(b_sh)
                        ca, cb = a_sh.centroid, b_sh.centroid
                        dist = math.sqrt((ca[0] - cb[0]) ** 2 + (ca[1] - cb[1]) ** 2 + (ca[2] - cb[2]) ** 2)
                        diag = max(a_sh.diagonal, b_sh.diagonal, 1e-3)
                        dist_norm = min(1.5, dist / diag)
                        log_ratio = _shape_log_ratio(a_sh, b_sh)
                    else:
                        iou = 0.0
                        dist_norm = 0.0
                        log_ratio = 0.0
                    cost = max(
                        0.0,
                        min(
                            1.0,
                            0.5 * (1.0 - iou) + 0.3 * min(1.0, dist_norm) + 0.2 * min(1.0, log_ratio / 2.0),
                        ),
                    )
                    cands.append(
                        MatchCandidate(
                            before_canonical_id=r_cid,
                            cost=round(cost, 4),
                            score=round(max(0.0, 1.0 - cost), 4),
                            bbox_iou=round(iou, 4),
                            centroid_dist_norm=round(dist_norm, 4),
                            shape_log_ratio=round(log_ratio, 4),
                            reason=reason_str,
                        )
                    )
                cands.sort(key=lambda mc: (mc.cost, mc.before_canonical_id))
                escalated_clusters.append(
                    UnresolvedCluster(
                        after_uuids=(after_uuid,),
                        before_canonical_ids=roots,
                        kind="ambiguous_shift",
                        reason=reason_str,
                        shortlist={after_uuid: cands},
                    )
                )
                continue
            # 1:N split or N:1 merge/boolean: mint fresh lowercase UUIDv4 with bounded derived_from
            encoded_df, _ = encode_derived_from(roots)

            derived_tuple = tuple(json.loads(encoded_df))
            new_cid = mint_canonical_uuid()
            outcomes.append(
                MatchOutcome(
                    after_uuid=after_uuid,
                    before_canonical_id=roots[0] if len(roots) == 1 else None,
                    canonical_id=new_cid,
                    identity_source="command_lineage",
                    derived_from=derived_tuple,
                    carried_field_note=None,
                    reason="lineage_split" if len(roots) == 1 else "lineage_merge",
                )
            )
            consumed_before.update(roots)
            consumed_after.add(after_uuid)

    return LineagePassResult(
        outcomes=outcomes,
        consumed_before_cids=consumed_before,
        consumed_after_uuids=consumed_after,
        truncated_uuids=truncated_uuids,
        escalated_clusters=escalated_clusters,
    )
