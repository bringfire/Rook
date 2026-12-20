"""Pillar 1 -> Pillar 2 correspondence adjudicator with global 1:1 collision downgrade."""

from __future__ import annotations

import math
from typing import Any, Mapping, Sequence

from ..reconcile.bipartite_pass import (
    has_field_note_change as _has_field_note_change,
    valid_obb_extents as _valid_obb_extents,
)
from ..reconcile.constants import KEY_FIELD_NOTE, mint_canonical_uuid
from ..reconcile.engine import _build_mutation_for_outcome
from ..reconcile.lineage_pass import claimed_before_ids
from ..reconcile.models import (
    CanonicalSnapshotRecord,
    LineageFrame,
    MatchCandidate,
    MatchOutcome,
    ReconcileReport,
    ShapeMetrics,
    UnresolvedCluster,
)
from .calibration import evaluate_correspondence_policy, evaluate_noul_gate, get_calibration_profile
from .diff_renderer import render_three_view_diff_png
from .micro_graph import MicroDecisionGraphRunner, MicroDecisionItemContext, MicroDecisionStage
from .models import (
    AdjudicatedReconcileResult,
    ChoiceQuestion,
    ConfirmationProposal,
    DecisionAnswer,
    DecisionQuestion,
    DecisionState,
    NoulQuestion,
)
from .provider import DEFAULT_MAX_CONCURRENCY, DecisionProvider

_MAX_SHORTLIST_K = 5


def _wrapped_yaw_delta_deg(a_deg: float | None, b_deg: float | None) -> float | None:
    """Return shortest angular difference in [0.0, 90.0] for undirected [0, 180) OBB azimuths."""
    if a_deg is None or b_deg is None or isinstance(a_deg, bool) or isinstance(b_deg, bool):
        return None
    if not (math.isfinite(a_deg) and math.isfinite(b_deg)):
        return None
    raw = abs((float(a_deg) - float(b_deg)) % 180.0)
    return round(min(raw, 180.0 - raw), 2)


def _abs_finite_delta(a: float | None, b: float | None, *, digits: int = 2) -> float | None:
    if a is None or b is None or isinstance(a, bool) or isinstance(b, bool):
        return None
    if not (math.isfinite(a) and math.isfinite(b)):
        return None
    return round(abs(float(a) - float(b)), digits)


def _pos_finite(val: float | None) -> float | None:
    if val is None or isinstance(val, bool) or not math.isfinite(val) or val <= 1e-9:
        return None
    return float(val)


def _topology_match_dict(target: CanonicalSnapshotRecord, cand: CanonicalSnapshotRecord | None) -> dict[str, Any]:
    if cand is None:
        return {}
    topo: dict[str, Any] = {}
    if isinstance(target.is_solid, bool) and isinstance(cand.is_solid, bool):
        topo["solid_match"] = bool(target.is_solid == cand.is_solid)
    if isinstance(target.is_closed, bool) and isinstance(cand.is_closed, bool):
        topo["closed_match"] = bool(target.is_closed == cand.is_closed)
    p_delta = _abs_finite_delta(target.planar_face_ratio, cand.planar_face_ratio, digits=3)
    if p_delta is not None:
        topo["planar_face_ratio_delta"] = p_delta
    c_delta = _abs_finite_delta(target.curved_face_ratio, cand.curved_face_ratio, digits=3)
    if c_delta is not None:
        topo["curved_face_ratio_delta"] = c_delta
    if target.block_name or cand.block_name:
        topo["block_name_match"] = bool(target.block_name == cand.block_name)
    return topo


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
    obb_ext = _valid_obb_extents(rec.obb_extents)
    extras: dict[str, Any] = {}
    if obb_ext is not None:
        extras["obb_extents_m"] = [round(x, 4) for x in sorted(obb_ext, reverse=True)]
    if rec.obb_pitch_deg is not None and math.isfinite(rec.obb_pitch_deg):
        extras["obb_pitch_deg"] = round(float(rec.obb_pitch_deg), 2)
    if rec.obb_yaw_deg is not None and math.isfinite(rec.obb_yaw_deg):
        extras["obb_yaw_deg"] = round(float(rec.obb_yaw_deg), 2)
    if _pos_finite(rec.obb_volume) is not None:
        extras["obb_volume_m3"] = round(float(rec.obb_volume), 5)  # type: ignore[arg-type]
    if isinstance(rec.is_solid, bool):
        extras["is_solid"] = rec.is_solid
    if isinstance(rec.is_closed, bool):
        extras["is_closed"] = rec.is_closed
    if rec.planar_face_ratio is not None and math.isfinite(rec.planar_face_ratio):
        extras["planar_face_ratio"] = round(float(rec.planar_face_ratio), 3)
    if rec.curved_face_ratio is not None and math.isfinite(rec.curved_face_ratio):
        extras["curved_face_ratio"] = round(float(rec.curved_face_ratio), 3)
    if rec.block_name:
        extras["block_name"] = rec.block_name

    sh = rec.shape
    if sh is None or not sh.is_valid:
        return {
            "role": rec.role,
            "subsystem": rec.subsystem,
            "geometry_type": rec.geometry_type,
            "bbox_valid": False,
            **extras,
        }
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
        **extras,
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
                    "deleted_count": len(f.deleted),
                    "added_count": len(f.added),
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
    st = target.shape if (target.shape is not None and target.shape.is_valid) else None
    sc = cand.shape if (cand is not None and cand.shape is not None and cand.shape.is_valid) else None

    if st is not None and sc is not None:
        ct = st.centroid
        cc = sc.centroid
        dx, dy, dz = ct[0] - cc[0], ct[1] - cc[1], ct[2] - cc[2]
        cdist: float | None = round(math.sqrt(dx * dx + dy * dy + dz * dz), 4)
        delta_xyz: list[float] | None = [round(dx, 4), round(dy, 4), round(dz, 4)]
        iou_val: float | None = round(st.bbox_iou(sc), 4)
        overlap_3d = bool((iou_val or 0.0) > 0.0 or st.overlaps_expanded(sc, 0.01))
        vt = _pos_finite(st.volume)
        vc = _pos_finite(sc.volume)
        shape_vol_ratio = round(max(vt, vc) / min(vt, vc), 3) if (vt and vc) else None
        at = _pos_finite(st.area)
        ac = _pos_finite(sc.area)
        area_ratio = round(max(at, ac) / min(at, ac), 3) if (at and ac) else None
    else:
        cdist = None
        delta_xyz = None
        iou_val = round(mc.bbox_iou, 4) if mc else None
        overlap_3d = False
        shape_vol_ratio = None
        area_ratio = None

    obb_t = _valid_obb_extents(target.obb_extents)
    obb_c = _valid_obb_extents(cand.obb_extents) if cand is not None else None
    obb_dims_ratio_max: float | None = None
    if obb_t is not None and obb_c is not None:
        ext_t = sorted((max(1e-3, x) for x in obb_t), reverse=True)
        ext_c = sorted((max(1e-3, x) for x in obb_c), reverse=True)
        obb_dims_ratio_max = round(
            max(max(a, b) / max(min(a, b), 1e-3) for a, b in zip(ext_t, ext_c)), 3
        )
        dims_ratio_max: float | None = obb_dims_ratio_max
        dim_match_source = "obb"
    elif st is not None and sc is not None:
        ext_t = sorted(max(1e-3, x) for x in st.extents)
        ext_c = sorted(max(1e-3, x) for x in sc.extents)
        dims_ratio_max = round(
            max(max(a, b) / max(min(a, b), 1e-3) for a, b in zip(ext_t, ext_c)), 3
        )
        dim_match_source = "aabb"
    else:
        dims_ratio_max = None
        dim_match_source = "none"

    obb_vt = _pos_finite(target.obb_volume)
    obb_vc = _pos_finite(cand.obb_volume) if cand is not None else None
    obb_vol_ratio = round(max(obb_vt, obb_vc) / min(obb_vt, obb_vc), 3) if (obb_vt and obb_vc) else None
    vol_ratio = obb_vol_ratio if obb_vol_ratio is not None else shape_vol_ratio

    out: dict[str, Any] = {
        "centroid_dist_m": cdist,
        "delta_xyz_m": delta_xyz,
        "bbox_iou": iou_val,
        "bboxes_overlap_3d": overlap_3d,
        "vol_ratio": vol_ratio,
        "area_ratio": area_ratio,
        "dims_ratio_max": dims_ratio_max,
        "dim_match_source": dim_match_source,
        "role_same": bool(target.role and cand and cand.role and target.role == cand.role),
        "geom_type_match": bool(
            target.geometry_type and cand and cand.geometry_type and target.geometry_type == cand.geometry_type
        ),
        "subsystem_match": bool(target.subsystem and cand and cand.subsystem and target.subsystem == cand.subsystem),
    }
    if obb_dims_ratio_max is not None:
        out["obb_dims_ratio_max"] = obb_dims_ratio_max
    if obb_vol_ratio is not None:
        out["obb_vol_ratio"] = obb_vol_ratio
    if cand is not None:
        dpitch = _abs_finite_delta(target.obb_pitch_deg, cand.obb_pitch_deg, digits=2)
        dnpitch = _abs_finite_delta(target.obb_normal_pitch_deg, cand.obb_normal_pitch_deg, digits=2)
        dyaw = _wrapped_yaw_delta_deg(target.obb_yaw_deg, cand.obb_yaw_deg)
        if dpitch is not None:
            out["delta_pitch_deg"] = dpitch
        if dnpitch is not None:
            out["delta_normal_pitch_deg"] = dnpitch
        if dyaw is not None:
            out["delta_yaw_deg"] = dyaw
        topo = _topology_match_dict(target, cand)
        if topo:
            out["topology_match"] = topo
    return out


def build_correspondence_features(
    after_rec: CanonicalSnapshotRecord,
    candidate_entries: Sequence[tuple[str, CanonicalSnapshotRecord | None, MatchCandidate | None]],
    *,
    revit_datums: Mapping[str, float] | None = None,
    cluster_kind: str = "",
    cluster_reason: str = "",
    is_topology_change: bool = False,
    lineage_trace: Sequence[Mapping[str, Any]] = (),
    include_new_element: bool = True,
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
    if include_new_element:
        options = tuple([*labels, "NEW_ELEMENT", "ESCALATE"])
        criteria_map["NEW_ELEMENT"] = (
            "Target T1 is genuinely new, shifted into another bay (bboxes_overlap_3d=false, centroid_dist_m >= 1.0m), "
            "topologically redesigned (vol_ratio >= 2.0), or role/aspect mismatched (dims_ratio_max >= 2.0)."
        )
        escape_opts: tuple[str, ...] = ("NEW_ELEMENT", "ESCALATE")
        instructions = (
            "Match edited target T1 to C1..Ck ONLY when T1 is a co-located 1:1 edit of that deleted member "
            "(bboxes_overlap_3d=true or very small centroid_dist_m with compatible role, dims_ratio_max < 1.8, vol_ratio < 1.8). "
            "Choose NEW_ELEMENT when T1 jumped bays without 3D overlap, doubled in size/topology, or swapped aspect/role."
        )
    else:
        options = tuple([*labels, "ESCALATE"])
        escape_opts = ("ESCALATE",)
        instructions = (
            "Target T1 passed Stage 1 continuation gating. Match T1 to the single best matching prior candidate "
            "C1..Ck when T1 is a co-located 1:1 revision (bboxes_overlap_3d=true or very small centroid_dist_m with "
            "compatible role, dims_ratio_max < 1.8, vol_ratio < 1.8, plus delta_pitch_deg/delta_yaw_deg when present). "
            "Choose ESCALATE only when candidates are genuinely tied or metadata/topology conflicts."
        )
    criteria_map["ESCALATE"] = "Ambiguous evidence or unresolved conflict; defer to human reviewer."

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
        instructions=instructions,
        options=options,
        criteria=criteria_map,
        escape_options=escape_opts,
        require_escape=True,
    )
    return state_dict, q


def _emit_new_mint(
    out_report: ReconcileReport,
    result: AdjudicatedReconcileResult,
    after_rec: CanonicalSnapshotRecord,
    *,
    uid: str,
    reason: str,
    epoch_str: str,
) -> None:
    fresh_cid = mint_canonical_uuid()
    out = MatchOutcome(
        after_uuid=uid,
        before_canonical_id=None,
        canonical_id=fresh_cid,
        identity_source="new_mint",
        reason=reason,
    )
    out_report.new_minted.append(out)
    out_report.counts_by_source["new_mint"] = (
        out_report.counts_by_source.get("new_mint", 0) + 1
    )
    mut = _build_mutation_for_outcome(after_rec, out, epoch_str=epoch_str)
    if mut is not None:
        out_report.mutations.append(mut)


def _render_diff_asset(
    after_rec: CanonicalSnapshotRecord,
    cand_shapes: Sequence[tuple[str, ShapeMetrics]],
    context_shapes: Sequence[ShapeMetrics],
    revit_datums: Mapping[str, float] | None,
) -> Any | None:
    if after_rec.shape is None or not after_rec.shape.is_valid:
        return None
    cand_tag = f"C1..C{len(cand_shapes)}" if cand_shapes else "PriorContext"
    return render_three_view_diff_png(
        title=f"Target T1 ({after_rec.role or after_rec.geometry_type}) vs {cand_tag}",
        target_shape=after_rec.shape,
        candidate_shapes=cand_shapes,
        context_shapes=context_shapes,
        revit_datums=revit_datums,
        target_label="T1",
    )


def _summarize_best_candidate_metrics(candidates: Sequence[Mapping[str, Any]]) -> dict[str, Any]:
    """Compute top-level deterministic geometric summary cues across C1..Ck for Stage 1 gating."""
    def _min_finite(key: str) -> float | None:
        vals: list[float] = []
        for c in candidates:
            v = c.get(key)
            if isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(float(v)):
                vals.append(float(v))
        return round(min(vals), 4) if vals else None

    return {
        "any_overlap_3d": any(bool(c.get("bboxes_overlap_3d")) for c in candidates),
        "min_centroid_dist_m": _min_finite("centroid_dist_m"),
        "min_dims_ratio_max": _min_finite("dims_ratio_max"),
        "min_vol_ratio": _min_finite("vol_ratio"),
        "any_role_same": any(bool(c.get("role_same")) for c in candidates),
    }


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
    """Resolve Pillar 1 `UnresolvedCluster` shortlists via Wave 4 2-stage micro-decision DAG."""
    out_report = _clone_report_baseline(report)
    result = AdjudicatedReconcileResult(report=out_report)
    if not report.unresolved:
        return result

    epoch_str = str(epoch)
    before_by_cid = {r.canonical_id: r for r in before_snapshot}
    after_by_uuid = {(r.rhino_object_guid or r.canonical_id): r for r in after_snapshot}
    consumed_before_cids: set[str] = (
        claimed_before_ids(out_report.matched)
        | claimed_before_ids(out_report.copy_minted)
    )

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

    tentative: list[dict[str, Any]] = []
    dag_items: list[tuple[str, dict[str, Any]]] = []

    for cluster in report.unresolved:
        is_topo = len(cluster.before_canonical_ids) != len(cluster.after_uuids)
        for uid in cluster.after_uuids:
            after_rec = after_by_uuid.get(uid)
            if after_rec is None:
                continue
            cands = list(cluster.shortlist.get(uid) or [])[:_MAX_SHORTLIST_K]

            # Empty shortlist fast-path BEFORE any DecisionProvider call
            if not cands:
                overlap_notes = _overlapping_before_field_notes(
                    after_rec, cluster.before_canonical_ids, before_by_cid
                )
                if overlap_notes:
                    cand_shapes = [
                        (f"B{idx + 1}", b_rec.shape)
                        for idx, cid in enumerate(cluster.before_canonical_ids)
                        if (b_rec := before_by_cid.get(cid)) is not None
                        and b_rec.shape is not None
                        and b_rec.shape.is_valid
                    ]
                    tentative.append(
                        {
                            "cluster": cluster,
                            "after_rec": after_rec,
                            "uid": uid,
                            "cands": [],
                            "candidate_cids": tuple(cluster.before_canonical_ids),
                            "cand_shapes": cand_shapes,
                            "ans": DecisionAnswer(
                                question_id="correspondence",
                                question_type="choice",
                                selected=None,
                                probability=0.0,
                                calibrated=False,
                            ),
                            "selected": None,
                            "chosen_before_cid": None,
                            "disp": "needs_confirmation",
                            "item_reason": "unmatched_with_overlapping_field_note",
                            "unresolved_reason": "empty_shortlist_field_note_escalation",
                            "has_note_conflict": True,
                            "is_topo": is_topo,
                            "png_bytes": None,
                        }
                    )
                else:
                    esc_reason = (
                        "bipartite_cutoff_new_mint"
                        if cluster.reason == "bipartite_cutoff_unmatched"
                        else "deterministic_unmatched_new_mint"
                    )
                    result.clean_escapes.append(uid)
                    result.clean_escape_reasons[uid] = esc_reason
                    if mint_new_for_unmatched:
                        _emit_new_mint(
                            out_report,
                            result,
                            after_rec,
                            uid=uid,
                            reason=esc_reason,
                            epoch_str=epoch_str,
                        )
                continue

            label_to_cid: dict[str, str] = {}
            cand_entries: list[tuple[str, CanonicalSnapshotRecord | None, MatchCandidate | None]] = []
            cand_shapes = []
            for idx, mc in enumerate(cands):
                lbl = f"C{idx + 1}"
                label_to_cid[lbl] = mc.before_canonical_id
                b_rec = before_by_cid.get(mc.before_canonical_id)
                cand_entries.append((lbl, b_rec, mc))
                if b_rec is not None and b_rec.shape is not None and b_rec.shape.is_valid:
                    cand_shapes.append((lbl, b_rec.shape))

            overlap_notes_all = _overlapping_before_field_notes(
                after_rec, cluster.before_canonical_ids, before_by_cid
            )
            base_state, q2 = build_correspondence_features(
                after_rec,
                cand_entries,
                revit_datums=revit_datums,
                cluster_kind=cluster.kind,
                cluster_reason=cluster.reason,
                is_topology_change=is_topo,
                lineage_trace=_relevant_lineage_trace(
                    uid, list(label_to_cid.values()), before_by_cid, lineage_frames
                ),
                include_new_element=False,
            )

            if provider is None:
                before_notes_in_cluster = [
                    cid
                    for cid in cluster.before_canonical_ids
                    if (b := before_by_cid.get(cid)) is not None and b.field_note and b.field_note.strip()
                ]
                note_change_in_cluster = any(
                    _has_field_note_change(b.field_note, after_rec.field_note)
                    for cid in (set(cluster.before_canonical_ids) | set(label_to_cid.values()))
                    if (b := before_by_cid.get(cid)) is not None
                )
                tentative.append(
                    {
                        "cluster": cluster,
                        "after_rec": after_rec,
                        "uid": uid,
                        "cands": cands,
                        "candidate_cids": tuple(label_to_cid.values()),
                        "cand_shapes": cand_shapes,
                        "ans": DecisionAnswer(
                            question_id=q2.id,
                            question_type="choice",
                            selected=None,
                            probability=0.0,
                            calibrated=False,
                            error="provider_unconfigured",
                        ),
                        "selected": None,
                        "chosen_before_cid": None,
                        "disp": "needs_confirmation",
                        "item_reason": "provider_unconfigured",
                        "has_note_conflict": bool(
                            overlap_notes_all
                            or note_change_in_cluster
                            or len(before_notes_in_cluster) >= 2
                        ),
                        "is_topo": is_topo,
                        "png_bytes": None,
                    }
                )
                continue

            dag_items.append(
                (
                    uid,
                    {
                        "cluster": cluster,
                        "after_rec": after_rec,
                        "uid": uid,
                        "cands": cands,
                        "label_to_cid": label_to_cid,
                        "cand_entries": cand_entries,
                        "cand_shapes": cand_shapes,
                        "overlap_notes": overlap_notes_all,
                        "base_state": base_state,
                        "q2": q2,
                        "is_topo": is_topo,
                    },
                )
            )

    stage1_clean_escapes = 0
    stage1_overlap_escalations = 0
    stage2_items = 0
    stage2_images_rendered = 0
    lazy_confirmation_images_rendered = 0
    dag_telemetry: dict[str, Any] | None = None
    auto_claim_counts: dict[str, int] = {}

    if dag_items and provider is not None:
        def _build_stage1(ctx: MicroDecisionItemContext, _all: Sequence[MicroDecisionItemContext]):
            meta = ctx.payload
            uid = meta["uid"]
            state1 = dict(meta["base_state"])
            state1["after_uuid"] = uid
            state1["stage"] = "is_continuation"
            state1["best_candidate_summary"] = _summarize_best_candidate_metrics(state1.get("candidates") or ())
            state1["overlapping_before_field_notes"] = list(meta["overlap_notes"])
            q1 = NoulQuestion(
                id="is_continuation",
                instructions=(
                    "Decide ONLY whether edited target T1 is a geometric continuation/revision of at least one "
                    "candidate in C1..Ck. Rely primarily on `best_candidate_summary` and candidate deltas rather than "
                    "shared layer/role alone: `any_role_same=true` is NOT a continuation if `any_overlap_3d=false` and "
                    "`min_centroid_dist_m >= 1.5` (bay jump / separate placement), OR if `min_dims_ratio_max >= 2.0` or "
                    "`min_vol_ratio >= 2.5` (radical redesign / aspect swap). Answer TRUE (`YES`) when T1 overlaps or "
                    "closely tracks a candidate (`min_dims_ratio_max < 2.0` and `min_vol_ratio < 2.5`) even when rotated "
                    "or trimmed; answer FALSE (`NO`) when it is a bay jump, radical shape change, or unrelated new element."
                ),
            )
            return DecisionState(state=state1, images=(), state_id=f"{uid}::stage1"), (q1,)

        def _on_stage1(
            ctx: MicroDecisionItemContext,
            answers: Mapping[str, DecisionAnswer],
            eff_profile: Any,
        ) -> None:
            nonlocal stage1_clean_escapes, stage1_overlap_escalations
            meta = ctx.payload
            ans1 = answers.get("is_continuation") or DecisionAnswer(
                question_id="is_continuation",
                question_type="noul",
                selected=None,
                probability=0.0,
                calibrated=False,
                error="missing_answer",
            )
            gate = evaluate_noul_gate(ans1, eff_profile)
            ctx.flags["stage1_ans"] = ans1
            ctx.flags["stage1_gate"] = gate
            if gate == "confident_no":
                ctx.halted = True
                ctx.halt_stage_id = "stage1_is_continuation"
                if meta["overlap_notes"]:
                    ctx.halt_reason = "stage1_overlap_escalation"
                    ctx.flags["stage1_overlap_escalation"] = True
                    stage1_overlap_escalations += 1
                else:
                    ctx.halt_reason = "stage1_clean_escape"
                    ctx.flags["stage1_clean_escape"] = True
                    stage1_clean_escapes += 1

        def _build_stage2(ctx: MicroDecisionItemContext, _all: Sequence[MicroDecisionItemContext]):
            nonlocal stage2_items, stage2_images_rendered
            if ctx.halted:
                return None
            stage2_items += 1
            meta = ctx.payload
            uid = meta["uid"]
            after_rec = meta["after_rec"]
            cand_entries = meta["cand_entries"]
            all_have_native_obb = (
                _valid_obb_extents(after_rec.obb_extents) is not None
                and all(
                    b_rec is not None and _valid_obb_extents(b_rec.obb_extents) is not None
                    for _lbl, b_rec, _mc in cand_entries
                )
            )
            img_asset = None
            if include_imgs and (len(cand_entries) >= 2 or not all_have_native_obb):
                img_asset = _render_diff_asset(
                    after_rec, meta["cand_shapes"], context_shapes, revit_datums
                )
                if img_asset is not None:
                    stage2_images_rendered += 1
                    ctx.flags["png_bytes"] = img_asset.data

            state2 = dict(meta["base_state"])
            state2["after_uuid"] = uid
            state2["stage"] = "correspondence"
            state2["stage1_gate"] = ctx.flags.get("stage1_gate", "confident_yes")
            if meta["overlap_notes"]:
                state2["overlapping_before_field_notes"] = list(meta["overlap_notes"])
            return (
                DecisionState(
                    state=state2,
                    images=(img_asset,) if img_asset is not None else (),
                    state_id=f"{uid}::stage2",
                ),
                (meta["q2"],),
            )

        def _on_stage2(
            ctx: MicroDecisionItemContext,
            answers: Mapping[str, DecisionAnswer],
            _eff_profile: Any,
        ) -> None:
            ctx.flags["stage2_ans"] = answers.get("correspondence") or DecisionAnswer(
                question_id="correspondence",
                question_type="choice",
                selected=None,
                probability=0.0,
                calibrated=False,
                error="missing_answer",
            )

        stages = [
            MicroDecisionStage(
                stage_id="stage1_is_continuation",
                build_item=_build_stage1,
                on_answer=_on_stage1,
                max_concurrency=max_concurrency,
            ),
            MicroDecisionStage(
                stage_id="stage2_correspondence",
                build_item=_build_stage2,
                on_answer=_on_stage2,
                max_concurrency=max_concurrency,
            ),
        ]
        run_res = MicroDecisionGraphRunner().run(provider, dag_items, stages)
        result.total_latency_ms += float(run_res.total_api_latency_ms)
        result.total_input_tokens += int(run_res.total_input_tokens)
        result.total_output_tokens += int(run_res.total_output_tokens)
        result.degraded_calls += int(run_res.degraded_calls)
        result.warnings.extend(run_res.warnings)
        dag_telemetry = run_res.to_telemetry_dict()

        for ctx in run_res.contexts:
            meta = ctx.payload
            cluster = meta["cluster"]
            after_rec = meta["after_rec"]
            uid = meta["uid"]
            cands = meta["cands"]
            label_to_cid = meta["label_to_cid"]
            cand_shapes = meta["cand_shapes"]
            overlap_notes = meta["overlap_notes"]
            is_topo = meta["is_topo"]

            if ctx.flags.get("stage1_clean_escape"):
                ans1 = ctx.flags["stage1_ans"]
                tentative.append(
                    {
                        "cluster": cluster,
                        "after_rec": after_rec,
                        "uid": uid,
                        "cands": cands,
                        "candidate_cids": tuple(label_to_cid.values()),
                        "cand_shapes": cand_shapes,
                        "ans": ans1,
                        "selected": "NEW_ELEMENT",
                        "chosen_before_cid": None,
                        "disp": "clean_escape",
                        "item_reason": "stage1_clean_escape",
                        "has_note_conflict": False,
                        "is_topo": is_topo,
                        "png_bytes": None,
                    }
                )
                continue

            if ctx.flags.get("stage1_overlap_escalation"):
                ans1 = ctx.flags["stage1_ans"]
                tentative.append(
                    {
                        "cluster": cluster,
                        "after_rec": after_rec,
                        "uid": uid,
                        "cands": cands,
                        "candidate_cids": tuple(label_to_cid.values()),
                        "cand_shapes": cand_shapes,
                        "ans": ans1,
                        "selected": "NEW_ELEMENT",
                        "chosen_before_cid": None,
                        "disp": "needs_confirmation",
                        "item_reason": "escape_with_overlapping_field_note",
                        "has_note_conflict": True,
                        "is_topo": is_topo,
                        "png_bytes": None,
                    }
                )
                continue

            ans2: DecisionAnswer = ctx.flags["stage2_ans"]
            selected = ans2.selected if isinstance(ans2.selected, str) else None
            is_escape_sel = selected == "ESCALATE"
            chosen_before_cid = label_to_cid.get(selected) if (selected and not is_escape_sel) else None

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
            esc_overlap = overlap_notes if is_escape_sel else []

            has_note_conflict = bool(
                (is_escape_sel and esc_overlap)
                or (chosen_before_cid and _has_field_note_change(selected_note, after_note))
                or (len(before_notes_in_cluster) >= 2)
            )
            topo_block = bool(
                is_topo
                and (
                    len(before_notes_in_cluster) >= 1
                    or (is_escape_sel and bool(esc_overlap))
                    or cluster.kind in ("split", "union", "split_or_union")
                )
            )

            raw_disp = evaluate_correspondence_policy(
                ans2,
                profile,
                escape_options=("ESCALATE",),
                has_field_note_conflict=has_note_conflict,
                is_topology_change=topo_block,
            )

            # Fail-closed Wave 4 Stage 2 policy: Stage 2 NEVER mints new_mint or clean_escape.
            if raw_disp == "clean_escape":
                disp = "needs_confirmation"
                item_reason = (
                    "stage2_escalate_review"
                    if is_escape_sel
                    else (ans2.error or "stage2_low_confidence_review")
                )
            elif raw_disp == "decision_auto" and ctx.flags.get("stage1_gate") == "borderline":
                disp = "needs_confirmation"
                item_reason = "stage1_borderline_continuation"
            elif raw_disp == "decision_auto" and chosen_before_cid:
                if chosen_before_cid in consumed_before_cids:
                    disp = "needs_confirmation"
                    item_reason = f"already_consumed_before:{chosen_before_cid}"
                else:
                    disp = "decision_auto"
                    item_reason = "decision_policy:decision_auto"
                    auto_claim_counts[chosen_before_cid] = auto_claim_counts.get(chosen_before_cid, 0) + 1
            else:
                disp = "needs_confirmation"
                item_reason = ans2.error or f"decision_policy:{raw_disp}"

            if disp == "needs_confirmation" and is_escape_sel and esc_overlap:
                has_note_conflict = True
                item_reason = "escape_with_overlapping_field_note"

            tentative.append(
                {
                    "cluster": cluster,
                    "after_rec": after_rec,
                    "uid": uid,
                    "cands": cands,
                    "candidate_cids": tuple(label_to_cid.values()),
                    "cand_shapes": cand_shapes,
                    "ans": ans2,
                    "selected": selected,
                    "chosen_before_cid": chosen_before_cid,
                    "disp": disp,
                    "item_reason": item_reason,
                    "has_note_conflict": has_note_conflict,
                    "is_topo": is_topo,
                    "png_bytes": ctx.flags.get("png_bytes"),
                }
            )

    # Resolve global 1:1 collisions and register consumed_before_cids BEFORE emitting UnresolvedClusters
    resolved_actions: list[tuple[dict[str, Any], str, str]] = []
    for item in tentative:
        disp = item["disp"]
        chosen_before_cid = item["chosen_before_cid"]
        item_reason = str(item.get("item_reason") or f"decision_policy:{disp}")
        if disp == "decision_auto" and chosen_before_cid and auto_claim_counts.get(chosen_before_cid, 0) > 1:
            disp = "needs_confirmation"
            item_reason = f"global_1to1_collision_downgrade:{chosen_before_cid}"

        if disp == "decision_auto" and chosen_before_cid:
            if chosen_before_cid not in before_by_cid:
                disp = "needs_confirmation"
                item_reason = f"missing_before_canonical:{chosen_before_cid}"
            else:
                consumed_before_cids.add(chosen_before_cid)
        resolved_actions.append((item, disp, item_reason))

    # Materialize outputs (including lazy ConfirmationProposal PNG rendering)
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
            esc_reason = result.clean_escape_reasons.setdefault(
                uid, "decision_clean_escape_new_mint"
            )
            if mint_new_for_unmatched:
                _emit_new_mint(
                    out_report,
                    result,
                    after_rec,
                    uid=uid,
                    reason=esc_reason,
                    epoch_str=epoch_str,
                )
        else:
            reason_str = item_reason
            png_bytes = item.get("png_bytes")
            if render_images and png_bytes is None and after_rec.shape is not None and after_rec.shape.is_valid:
                lazy_asset = _render_diff_asset(
                    after_rec, item.get("cand_shapes") or (), context_shapes, revit_datums
                )
                if lazy_asset is not None:
                    png_bytes = lazy_asset.data
                    lazy_confirmation_images_rendered += 1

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
                    render_png=png_bytes,
                )
            )
            unresolved_reason = str(item.get("unresolved_reason") or reason_str)
            out_report.unresolved.append(
                UnresolvedCluster(
                    after_uuids=(uid,),
                    before_canonical_ids=tuple(
                        cid for cid in cluster.before_canonical_ids if cid not in consumed_before_cids
                    ),
                    kind=cluster.kind,
                    reason=unresolved_reason,
                    shortlist={uid: item["cands"]},
                )
            )

    base_telemetry = dag_telemetry or {
        "total_wall_latency_ms": 0.0,
        "total_api_latency_ms": 0.0,
        "total_input_tokens": 0,
        "total_output_tokens": 0,
        "degraded_calls": 0,
        "stages": [],
    }
    base_telemetry["stage1_items"] = len(dag_items)
    base_telemetry["stage1_clean_escapes"] = stage1_clean_escapes
    base_telemetry["stage1_overlap_escalations"] = stage1_overlap_escalations
    base_telemetry["stage2_items"] = stage2_items
    base_telemetry["stage2_images_rendered"] = stage2_images_rendered
    base_telemetry["confirmation_lazy_images_rendered"] = lazy_confirmation_images_rendered
    result.stage_telemetry = base_telemetry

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
