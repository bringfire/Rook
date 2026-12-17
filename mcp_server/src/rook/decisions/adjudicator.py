"""Pillar 1 -> Pillar 2 correspondence adjudicator with global 1:1 collision downgrade."""

from __future__ import annotations

import math
from typing import Any, Mapping, Sequence

from ..reconcile.constants import KEY_FIELD_NOTE, mint_canonical_uuid
from ..reconcile.engine import _build_mutation_for_outcome
from ..reconcile.models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    MatchCandidate,
    MatchOutcome,
    ReconcileReport,
    ShapeMetrics,
    UnresolvedCluster,
)
from .calibration import evaluate_correspondence_policy, get_calibration_profile
from .diff_renderer import render_three_view_diff_png
from .models import (
    AdjudicatedReconcileResult,
    ChoiceQuestion,
    ConfirmationProposal,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionQuestion,
    DecisionState,
)
from .provider import DEFAULT_MAX_CONCURRENCY, DecisionProvider

_MAX_SHORTLIST_K = 5


def _clone_report_baseline(report: ReconcileReport) -> ReconcileReport:
    """Return a shallow-safe fresh copy so caller's input `report` stays immutable."""
    return ReconcileReport(
        matched=list(report.matched),
        unchanged_ids=list(report.unchanged_ids),
        copy_minted=list(report.copy_minted),
        new_minted=list(report.new_minted),
        removed_canonical_ids=list(report.removed_canonical_ids),
        unresolved=[],
        mutations=list(report.mutations),
        counts_by_source=dict(report.counts_by_source),
        warning_notes=list(report.warning_notes),
    )


def _summarize_shape(rec: CanonicalSnapshotRecord) -> dict[str, Any]:
    sh = rec.shape
    if sh is None or not sh.is_valid:
        return {"role": rec.role, "subsystem": rec.subsystem, "geometry_type": rec.geometry_type, "bbox_valid": False}
    ext = sh.extents
    cen = sh.centroid
    return {
        "role": rec.role,
        "subsystem": rec.subsystem,
        "material_intent": rec.material_intent,
        "geometry_type": rec.geometry_type,
        "bbox_min_m": [round(x, 4) for x in sh.bbox_min],
        "bbox_max_m": [round(x, 4) for x in sh.bbox_max],
        "centroid_m": [round(x, 4) for x in cen],
        "dims_m": [round(x, 4) for x in ext],
        "area_m2": round(float(sh.area), 4) if sh.area is not None else None,
        "volume_m3": round(float(sh.volume), 5) if sh.volume is not None else None,
        "has_field_note": bool(rec.field_note and rec.field_note.strip()),
    }


def _relevant_lineage_trace(
    uid: str,
    candidate_cids: Sequence[str],
    before_by_cid: Mapping[str, CanonicalSnapshotRecord],
    lineage_frames: Sequence[LineageFrame],
) -> list[dict[str, Any]]:
    tracked_uuids = {uid}
    for cid in candidate_cids:
        tracked_uuids.add(cid)
        b_rec = before_by_cid.get(cid)
        if b_rec and b_rec.rhino_object_guid:
            tracked_uuids.add(b_rec.rhino_object_guid)
    trace: list[dict[str, Any]] = []
    for f in lineage_frames:
        if f.reverted_by_undo:
            continue
        hit = any(
            o.uuid in tracked_uuids
            for o in (*f.deleted, *f.added, *f.undeleted)
        ) or any(
            r.old_object.uuid in tracked_uuids or r.new_object.uuid in tracked_uuids
            for r in f.replaced
        )
        if hit:
            trace.append(
                {
                    "seq": f.seq,
                    "source": f.source,
                    "command": f.command_name,
                    "deleted_count": f.total_deleted_count,
                    "added_count": f.total_added_count,
                    "truncated": f.truncated,
                }
            )
    return trace[-5:]


def _overlapping_before_field_notes(
    after_rec: CanonicalSnapshotRecord,
    cluster_before_cids: Sequence[str],
    before_by_cid: Mapping[str, CanonicalSnapshotRecord],
) -> list[str]:
    notes: list[str] = []
    a_sh = after_rec.shape
    for cid in cluster_before_cids:
        b_rec = before_by_cid.get(cid)
        if b_rec is None or not b_rec.field_note or not b_rec.field_note.strip():
            continue
        if a_sh is None or not a_sh.is_valid or b_rec.shape is None or not b_rec.shape.is_valid:
            notes.append(cid)
        else:
            pad = max(a_sh.diagonal, b_rec.shape.diagonal, 0.25) * 0.5
            if a_sh.overlaps_expanded(b_rec.shape, pad):
                notes.append(cid)
    return notes


def _format_candidate_criterion(
    lbl: str,
    cid: str,
    rec: CanonicalSnapshotRecord | None,
    mc: MatchCandidate | None,
    feats: Mapping[str, Any] | None = None,
) -> str:
    if rec is None:
        score = mc.score if mc is not None else 0.0
        return f"{lbl}: prior element {cid[:8]} (score={score:.2f})"
    desc = f"{lbl}: {rec.role or rec.geometry_type}"
    if feats:
        desc += (
            f" dist={feats.get('centroid_dist_m')}m, overlap3d={feats.get('bboxes_overlap_3d')}, "
            f"iou={feats.get('bbox_iou')}, dims_ratio={feats.get('dims_ratio_max')}, "
            f"vol_ratio={feats.get('vol_ratio')}, role_same={feats.get('role_same')}"
        )
    elif mc is not None and rec.shape and rec.shape.is_valid:
        c = rec.shape.centroid
        desc += f" near ({c[0]:.2f}, {c[1]:.2f}, {c[2]:.2f}), iou={mc.bbox_iou:.2f}, score={mc.score:.2f}"
    if rec.field_note:
        desc += f" [field_note: {rec.field_note[:60]}]"
    return desc


def _compute_pair_deltas(
    target: CanonicalSnapshotRecord,
    cand: CanonicalSnapshotRecord | None,
    mc: MatchCandidate | None,
) -> dict[str, Any]:
    if cand is None or cand.shape is None or not cand.shape.is_valid or target.shape is None or not target.shape.is_valid:
        return {
            "centroid_dist_m": None,
            "delta_xyz_m": None,
            "bbox_iou": round(mc.bbox_iou, 4) if mc else None,
            "bboxes_overlap_3d": False,
            "vol_ratio": None,
            "area_ratio": None,
            "dims_ratio_max": None,
            "role_same": bool(target.role and cand and cand.role and target.role == cand.role),
        }
    st = target.shape
    sc = cand.shape
    ct = st.centroid
    cc = sc.centroid
    dx, dy, dz = ct[0] - cc[0], ct[1] - cc[1], ct[2] - cc[2]
    cdist = math.sqrt(dx * dx + dy * dy + dz * dz)
    iou = st.bbox_iou(sc)
    overlap_3d = bool(iou > 0.0 or st.overlaps_expanded(sc, 0.01))

    vt = st.volume if st.volume and st.volume > 1e-9 else None
    vc = sc.volume if sc.volume and sc.volume > 1e-9 else None
    vol_ratio = round(max(vt, vc) / min(vt, vc), 3) if (vt and vc) else None

    at = st.area if st.area and st.area > 1e-9 else None
    ac = sc.area if sc.area and sc.area > 1e-9 else None
    area_ratio = round(max(at, ac) / min(at, ac), 3) if (at and ac) else None

    ext_t = sorted(max(1e-3, x) for x in st.extents)
    ext_c = sorted(max(1e-3, x) for x in sc.extents)
    dims_ratio_max = round(max(max(a, b) / max(min(a, b), 1e-3) for a, b in zip(ext_t, ext_c)), 3)

    return {
        "centroid_dist_m": round(cdist, 4),
        "delta_xyz_m": [round(dx, 4), round(dy, 4), round(dz, 4)],
        "bbox_iou": round(iou, 4),
        "bboxes_overlap_3d": overlap_3d,
        "vol_ratio": vol_ratio,
        "area_ratio": area_ratio,
        "dims_ratio_max": dims_ratio_max,
        "role_same": bool(target.role and cand.role and target.role == cand.role),
    }


def build_correspondence_features(
    after_rec: CanonicalSnapshotRecord,
    candidate_entries: Sequence[tuple[str, CanonicalSnapshotRecord | None, MatchCandidate | None]],
    *,
    revit_datums: Mapping[str, float] | None = None,
    cluster_kind: str = "",
    cluster_reason: str = "",
    is_topology_change: bool = False,
    lineage_trace: Sequence[Mapping[str, Any]] = (),
) -> tuple[dict[str, Any], ChoiceQuestion]:
    """Build deterministic pairwise-delta `state` and `ChoiceQuestion` shared by prod & Ring 2 eval."""
    raw_deltas: list[tuple[str, CanonicalSnapshotRecord | None, MatchCandidate | None, dict[str, Any]]] = []
    for lbl, b_rec, mc in candidate_entries:
        deltas = _compute_pair_deltas(after_rec, b_rec, mc)
        raw_deltas.append((lbl, b_rec, mc, deltas))

    # Assign 1-based distance rank and gap to next nearest candidate
    dists_valid = sorted(
        (d["centroid_dist_m"] if d["centroid_dist_m"] is not None else 1e9, lbl)
        for lbl, _b, _mc, d in raw_deltas
    )
    rank_by_lbl = {lbl: idx + 1 for idx, (_dist, lbl) in enumerate(dists_valid)}
    gap_next = (
        round(dists_valid[1][0] - dists_valid[0][0], 4)
        if len(dists_valid) >= 2 and dists_valid[0][0] < 1e8 and dists_valid[1][0] < 1e8
        else None
    )

    criteria_map: dict[str, str] = {}
    cand_payload: list[dict[str, Any]] = []
    for lbl, b_rec, mc, deltas in raw_deltas:
        cid = b_rec.canonical_id if b_rec is not None else (mc.before_canonical_id if mc is not None else lbl)
        deltas["distance_rank"] = rank_by_lbl[lbl]
        if rank_by_lbl[lbl] == 1:
            deltas["gap_to_next_nearest_m"] = gap_next
        criteria_map[lbl] = _format_candidate_criterion(lbl, cid, b_rec, mc, deltas)
        entry: dict[str, Any] = {"label": lbl, **deltas}
        if mc is not None:
            entry["bipartite_score"] = mc.score
        if b_rec is not None:
            entry["geometry"] = _summarize_shape(b_rec)
        cand_payload.append(entry)

    labels = [lbl for lbl, _b, _mc, _d in raw_deltas]
    options = tuple([*labels, "NEW_ELEMENT", "ESCALATE"])
    criteria_map["NEW_ELEMENT"] = (
        "Target T1 is genuinely new, shifted into another bay (bboxes_overlap_3d=false, centroid_dist_m >= 1.0m), "
        "topologically redesigned (vol_ratio >= 2.0), or role/aspect mismatched (dims_ratio_max >= 2.0)."
    )
    criteria_map["ESCALATE"] = "Ambiguous evidence; defer to human reviewer."

    state_dict: dict[str, Any] = {
        "cluster_kind": cluster_kind,
        "cluster_reason": cluster_reason,
        "is_topology_change": is_topology_change,
        "target": _summarize_shape(after_rec),
        "candidates": cand_payload,
        "lineage_trace": list(lineage_trace),
    }
    if revit_datums:
        state_dict["revit_datums_m"] = {k: round(float(v), 4) for k, v in revit_datums.items()}

    q = ChoiceQuestion(
        id="correspondence",
        instructions=(
            "Match edited target T1 to C1..Ck ONLY when T1 is a co-located 1:1 edit of that deleted member "
            "(bboxes_overlap_3d=true or very small centroid_dist_m with compatible role, dims_ratio_max < 1.8, vol_ratio < 1.8). "
            "Choose NEW_ELEMENT when T1 jumped bays without 3D overlap, doubled in size/topology, or swapped aspect/role."
        ),
        options=options,
        criteria=criteria_map,
        escape_options=("NEW_ELEMENT", "ESCALATE"),
        require_escape=True,
    )
    return state_dict, q


def adjudicate_unresolved_clusters(
    report: ReconcileReport,
    before_snapshot: Sequence[CanonicalSnapshotRecord],
    after_snapshot: Sequence[CanonicalSnapshotRecord],
    lineage_frames: Sequence[LineageFrame] = (),
    *,
    provider: DecisionProvider | None = None,
    context_records: Sequence[CanonicalSnapshotRecord] = (),
    revit_datums: Mapping[str, float] | None = None,
    epoch: int = 1,
    mint_new_for_unmatched: bool = False,
    render_images: bool = True,
    max_concurrency: int = DEFAULT_MAX_CONCURRENCY,
) -> AdjudicatedReconcileResult:
    """Resolve Milestone 1 `UnresolvedCluster` shortlists cleanly via Pillar 2 `DecisionProvider`."""
    out_report = _clone_report_baseline(report)
    result = AdjudicatedReconcileResult(report=out_report)
    if not report.unresolved:
        return result

    epoch_str = str(epoch)
    before_by_cid = {r.canonical_id: r for r in before_snapshot}
    after_by_uuid = {(r.rhino_object_guid or r.canonical_id): r for r in after_snapshot}
    consumed_before_cids: set[str] = {
        m.before_canonical_id for m in out_report.matched if m.before_canonical_id
    } | {
        c.before_canonical_id for c in out_report.copy_minted if c.before_canonical_id
    }

    context_shapes: list[ShapeMetrics] = [
        r.shape for r in (context_records or after_snapshot) if r.shape is not None and r.shape.is_valid
    ]

    include_imgs = bool(
        render_images
        and provider is not None
        and provider.calibration_profile.include_images_default
    )
    profile = (
        provider.calibration_profile
        if provider is not None
        else get_calibration_profile("unconfigured")
    )

    pending_calls: list[
        tuple[
            UnresolvedCluster,
            CanonicalSnapshotRecord,
            str,
            dict[str, str],  # label -> canonical_id
            list[MatchCandidate],
            DecisionState,
            ChoiceQuestion,
            bytes | None,
        ]
    ] = []

    unresolved_item_map: dict[str, tuple[UnresolvedCluster, list[MatchCandidate]]] = {}

    for cluster in report.unresolved:
        is_topo = len(cluster.before_canonical_ids) != len(cluster.after_uuids)
        for uid in cluster.after_uuids:
            after_rec = after_by_uuid.get(uid)
            if after_rec is None:
                continue
            cands = list(cluster.shortlist.get(uid) or [])[:_MAX_SHORTLIST_K]
            unresolved_item_map[uid] = (cluster, cands)

            # P0-2.3: Empty shortlist short-circuits BEFORE any DecisionProvider API call
            if not cands:
                overlap_notes = _overlapping_before_field_notes(
                    after_rec, cluster.before_canonical_ids, before_by_cid
                )
                if overlap_notes:
                    prop = ConfirmationProposal(
                        after_uuid=uid,
                        candidate_canonical_ids=tuple(cluster.before_canonical_ids),
                        proposed_canonical_id=None,
                        selected_option=None,
                        probability=0.0,
                        runner_up_margin=None,
                        has_field_note_conflict=True,
                        is_topology_change=is_topo,
                        reason="unmatched_with_overlapping_field_note",
                        calibrated=False,
                        provider_id="",
                    )
                    result.confirmations.append(prop)
                    out_report.unresolved.append(
                        UnresolvedCluster(
                            after_uuids=(uid,),
                            before_canonical_ids=tuple(cluster.before_canonical_ids),
                            kind=cluster.kind,
                            reason="empty_shortlist_field_note_escalation",
                            shortlist={uid: []},
                        )
                    )
                elif mint_new_for_unmatched:
                    fresh_cid = mint_canonical_uuid()
                    out = MatchOutcome(
                        after_uuid=uid,
                        before_canonical_id=None,
                        canonical_id=fresh_cid,
                        identity_source="new_mint",
                        reason="unmatched_empty_shortlist_new_mint",
                    )
                    out_report.new_minted.append(out)
                    out_report.counts_by_source["new_mint"] = (
                        out_report.counts_by_source.get("new_mint", 0) + 1
                    )
                    mut = _build_mutation_for_outcome(after_rec, out, epoch_str=epoch_str)
                    if mut is not None:
                        out_report.mutations.append(mut)
                    result.clean_escapes.append(uid)
                else:
                    result.clean_escapes.append(uid)
                continue

            # P1-1: Visual-to-option label binding ("C1".."Ck") + explicit escape options
            label_to_cid: dict[str, str] = {}
            cand_entries: list[tuple[str, CanonicalSnapshotRecord | None, MatchCandidate | None]] = []
            cand_shapes: list[tuple[str, ShapeMetrics]] = []
            for idx, mc in enumerate(cands):
                lbl = f"C{idx + 1}"
                label_to_cid[lbl] = mc.before_canonical_id
                b_rec = before_by_cid.get(mc.before_canonical_id)
                cand_entries.append((lbl, b_rec, mc))
                if b_rec is not None and b_rec.shape is not None and b_rec.shape.is_valid:
                    cand_shapes.append((lbl, b_rec.shape))

            img_asset = (
                render_three_view_diff_png(
                    title=f"Target T1 ({after_rec.role or after_rec.geometry_type}) vs C1..C{len(cand_entries)}",
                    target_shape=after_rec.shape,
                    candidate_shapes=cand_shapes,
                    context_shapes=context_shapes,
                    revit_datums=revit_datums,
                    target_label="T1",
                )
                if include_imgs
                else None
            )

            state_dict, q = build_correspondence_features(
                after_rec,
                cand_entries,
                revit_datums=revit_datums,
                cluster_kind=cluster.kind,
                cluster_reason=cluster.reason,
                is_topology_change=is_topo,
                lineage_trace=_relevant_lineage_trace(
                    uid, list(label_to_cid.values()), before_by_cid, lineage_frames
                ),
            )
            d_state = DecisionState(
                state=state_dict,
                images=(img_asset,) if img_asset is not None else (),
                state_id=uid,
            )
            pending_calls.append(
                (
                    cluster,
                    after_rec,
                    uid,
                    label_to_cid,
                    cands,
                    d_state,
                    q,
                    img_asset.data if img_asset else None,
                )
            )

    # Evaluate queued shortlist questions
    batch_results: list[DecisionBatchResult] = []
    if pending_calls and provider is not None:
        batch_results = provider.evaluate_many(
            [(item[5], (item[6],)) for item in pending_calls],
            max_concurrency=max_concurrency,
        )
    else:
        for item in pending_calls:
            batch_results.append(
                DecisionBatchResult(
                    answers={
                        item[6].id: DecisionAnswer(
                            question_id=item[6].id,
                            question_type="choice",
                            selected=None,
                            probability=0.0,
                            calibrated=False,
                            provider_id="",
                            model_id="",
                            error="provider_unconfigured" if provider is None else None,
                        )
                    },
                    provider_id="",
                    model_id="",
                    calibrated=False,
                )
            )

    # First pass over provider outputs: collect tentative decisions and track global 1:1 collisions
    tentative: list[dict[str, Any]] = []
    auto_claim_counts: dict[str, int] = {}

    for call_item, b_res in zip(pending_calls, batch_results):
        cluster, after_rec, uid, label_to_cid, cands, _d_state, q, png_bytes = call_item
        result.total_latency_ms += float(b_res.api_latency_ms)
        result.total_input_tokens += int(b_res.input_tokens)
        result.total_output_tokens += int(b_res.output_tokens)
        if b_res.degraded_from:
            result.degraded_calls += 1
        result.warnings.extend(b_res.warnings)

        ans = b_res.answers.get(q.id) or DecisionAnswer(
            question_id=q.id,
            question_type="choice",
            selected=None,
            probability=0.0,
            calibrated=False,
            error="missing_answer",
        )
        selected = ans.selected if isinstance(ans.selected, str) else None
        is_escape_sel = selected in ("NEW_ELEMENT", "ESCALATE")
        chosen_before_cid = label_to_cid.get(selected) if (selected and not is_escape_sel) else None
        is_topo = len(cluster.before_canonical_ids) != len(cluster.after_uuids)

        # Scoped has_field_note_conflict (Astra Round 2 note)
        before_notes_in_cluster = [
            cid
            for cid in cluster.before_canonical_ids
            if (b := before_by_cid.get(cid)) is not None and b.field_note and b.field_note.strip()
        ]
        selected_before_rec = before_by_cid.get(chosen_before_cid) if chosen_before_cid else None
        selected_note = (
            selected_before_rec.field_note.strip()
            if (selected_before_rec and selected_before_rec.field_note)
            else ""
        )
        after_note = after_rec.field_note.strip() if after_rec.field_note else ""

        overlap_notes = (
            _overlapping_before_field_notes(after_rec, cluster.before_canonical_ids, before_by_cid)
            if is_escape_sel
            else []
        )
        has_note_conflict = bool(
            (is_escape_sel and overlap_notes)
            or (chosen_before_cid and selected_note and after_note and selected_note != after_note)
            or (len(before_notes_in_cluster) >= 2)
        )
        # Topological ambiguity only blocks silent merge when 2+ items compete or note conflict exists on split/merge
        topo_block = bool(is_topo and (len(before_notes_in_cluster) >= 1 or is_escape_sel and overlap_notes))

        disp = evaluate_correspondence_policy(
            ans,
            profile,
            escape_options=("NEW_ELEMENT", "ESCALATE"),
            has_field_note_conflict=has_note_conflict,
            is_topology_change=topo_block,
        )
        if disp == "decision_auto" and chosen_before_cid:
            if chosen_before_cid in consumed_before_cids:
                disp = "needs_confirmation"
            else:
                auto_claim_counts[chosen_before_cid] = auto_claim_counts.get(chosen_before_cid, 0) + 1

        tentative.append(
            {
                "cluster": cluster,
                "after_rec": after_rec,
                "uid": uid,
                "cands": cands,
                "candidate_cids": tuple(label_to_cid.values()),
                "ans": ans,
                "selected": selected,
                "chosen_before_cid": chosen_before_cid,
                "disp": disp,
                "has_note_conflict": has_note_conflict,
                "is_topo": is_topo,
                "png_bytes": png_bytes,
            }
        )

    # Resolve collisions and register consumed_before_cids BEFORE emitting any UnresolvedCluster
    # so item order never leaks an auto-merged canonical_id into an earlier item's unresolved cluster.
    resolved_actions: list[tuple[dict[str, Any], str, str]] = []
    for item in tentative:
        disp = item["disp"]
        chosen_before_cid = item["chosen_before_cid"]
        if disp == "decision_auto" and chosen_before_cid and auto_claim_counts.get(chosen_before_cid, 0) > 1:
            disp = "needs_confirmation"
            item_reason = f"global_1to1_collision_downgrade:{chosen_before_cid}"
        else:
            item_reason = f"decision_policy:{disp}"

        if disp == "decision_auto" and chosen_before_cid:
            if chosen_before_cid not in before_by_cid:
                disp = "needs_confirmation"
                item_reason = f"missing_before_canonical:{chosen_before_cid}"
            else:
                consumed_before_cids.add(chosen_before_cid)
        resolved_actions.append((item, disp, item_reason))

    # Materialize outputs
    for item, disp, item_reason in resolved_actions:
        chosen_before_cid = item["chosen_before_cid"]
        uid = item["uid"]
        after_rec = item["after_rec"]
        cluster = item["cluster"]
        ans = item["ans"]

        if disp == "decision_auto" and chosen_before_cid:
            b_rec = before_by_cid[chosen_before_cid]
            carried_fn = b_rec.field_note if (b_rec.field_note and not after_rec.field_note) else None
            outcome = MatchOutcome(
                after_uuid=uid,
                before_canonical_id=chosen_before_cid,
                canonical_id=chosen_before_cid,
                identity_source="decision_auto",
                derived_from=b_rec.derived_from,
                carried_field_note=carried_fn,
                reason="decision_provider_auto",
            )
            out_report.matched.append(outcome)
            result.auto_accepted.append(outcome)
            out_report.counts_by_source["decision_auto"] = (
                out_report.counts_by_source.get("decision_auto", 0) + 1
            )
            mut = _build_mutation_for_outcome(after_rec, outcome, epoch_str=epoch_str)
            if mut is not None:
                out_report.mutations.append(mut)
        elif disp == "clean_escape":
            result.clean_escapes.append(uid)
            if mint_new_for_unmatched:
                fresh_cid = mint_canonical_uuid()
                out = MatchOutcome(
                    after_uuid=uid,
                    before_canonical_id=None,
                    canonical_id=fresh_cid,
                    identity_source="new_mint",
                    reason="decision_clean_escape_new_mint",
                )
                out_report.new_minted.append(out)
                out_report.counts_by_source["new_mint"] = (
                    out_report.counts_by_source.get("new_mint", 0) + 1
                )
                mut = _build_mutation_for_outcome(after_rec, out, epoch_str=epoch_str)
                if mut is not None:
                    out_report.mutations.append(mut)
        else:
            reason_str = (
                "escape_with_overlapping_field_note"
                if (item["selected"] in ("NEW_ELEMENT", "ESCALATE") and item["has_note_conflict"])
                else (ans.error or item_reason)
            )
            result.confirmations.append(
                ConfirmationProposal(
                    after_uuid=uid,
                    candidate_canonical_ids=item["candidate_cids"],
                    proposed_canonical_id=chosen_before_cid,
                    selected_option=item["selected"],
                    probability=float(ans.probability),
                    runner_up_margin=ans.runner_up_margin,
                    has_field_note_conflict=item["has_note_conflict"],
                    is_topology_change=item["is_topo"],
                    reason=reason_str,
                    calibrated=ans.calibrated,
                    provider_id=ans.provider_id,
                    render_png=item["png_bytes"],
                )
            )
            out_report.unresolved.append(
                UnresolvedCluster(
                    after_uuids=(uid,),
                    before_canonical_ids=tuple(
                        cid for cid in cluster.before_canonical_ids if cid not in consumed_before_cids
                    ),
                    kind=cluster.kind,
                    reason=reason_str,
                    shortlist={uid: item["cands"]},
                )
            )

    # P0-2.2: Deterministically recompute removed_canonical_ids across resolved/partially resolved clusters
    remaining_unresolved_before = {
        cid for uc in out_report.unresolved for cid in uc.before_canonical_ids
    }
    out_report.removed_canonical_ids = sorted(
        cid
        for cid in before_by_cid
        if cid not in consumed_before_cids and cid not in remaining_unresolved_before
    )
    return result
