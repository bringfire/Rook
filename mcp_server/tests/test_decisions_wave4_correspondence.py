"""Wave 4 tests for composable micro-decision correspondence, OBB persistence, and safety invariants."""

from __future__ import annotations

import json
import uuid
from pathlib import Path
from typing import Any

from rook.decisions import (
    ChoiceQuestion,
    DecisionAnswer,
    DecisionBatchResult,
    DecisionState,
    NoulQuestion,
    StructuredFallbackProvider,
    adjudicate_unresolved_clusters,
    build_correspondence_features,
    get_calibration_profile,
)
from rook.decisions.adjudicator import _compute_pair_deltas
from rook.reconcile.baseline import load_local_snapshot, save_local_snapshot
from rook.reconcile.bipartite_pass import _shape_log_ratio, resolve_bipartite_pass
from rook.reconcile.models import (
    CanonicalSnapshotRecord,
    MatchCandidate,
    ReconcileReport,
    ShapeMetrics,
    UnresolvedCluster,
)


def _uid(n: int) -> str:
    return str(uuid.UUID(int=n))


def test_baseline_snapshot_obb_roundtrip_legacy_and_malformed_resilience(tmp_path: Path) -> None:
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    rec_full = CanonicalSnapshotRecord(
        canonical_id=_uid(101),
        rhino_object_guid=_uid(101),
        geometry_type="Extrusion",
        layer_path="Roof::Purlin",
        shape=ShapeMetrics((0.0, 0.0, 10.0), (4.0, 0.2, 10.3), area=8.0, volume=0.24),
        subsystem="Roof",
        role="Purlin",
        block_name="TIMBER_PURLIN_200X300",
        obb_extents=(4.0, 0.3, 0.2),
        obb_pitch_deg=12.5,
        obb_normal_pitch_deg=77.5,
        obb_yaw_deg=178.0,
        obb_volume=0.24,
        is_solid=True,
        is_closed=True,
        planar_face_ratio=1.0,
        curved_face_ratio=0.0,
    )
    rec_sheet = CanonicalSnapshotRecord(
        canonical_id=_uid(102),
        rhino_object_guid=_uid(102),
        geometry_type="Brep",
        layer_path="Envelope::GlazingFin",
        shape=ShapeMetrics((1.0, 1.0, 1.0), (3.0, 1.0, 4.0), area=6.0, volume=0.0),
        subsystem="Envelope",
        role="GlazingFin",
        obb_extents=(3.0, 2.0, 0.0),
        is_solid=False,
        is_closed=False,
        planar_face_ratio=1.0,
        curved_face_ratio=0.0,
    )

    save_local_snapshot(snap_path, [rec_full, rec_sheet], epoch=4, document_serial=17, last_lineage_seq=9)
    loaded, meta = load_local_snapshot(snap_path)
    assert len(loaded) == 2
    assert meta["epoch"] == 4
    assert loaded[0].block_name == "TIMBER_PURLIN_200X300"
    assert loaded[0].obb_extents == (4.0, 0.3, 0.2)
    assert loaded[0].obb_pitch_deg == 12.5
    assert loaded[0].obb_normal_pitch_deg == 77.5
    assert loaded[0].obb_yaw_deg == 178.0
    assert loaded[0].obb_volume == 0.24
    assert loaded[0].is_solid is True
    assert loaded[0].is_closed is True
    assert loaded[0].planar_face_ratio == 1.0
    assert loaded[0].curved_face_ratio == 0.0

    # Zero-thickness planar sheet keeps 0.0 extent intact
    assert loaded[1].obb_extents == (3.0, 2.0, 0.0)
    assert loaded[1].is_solid is False

    # Legacy file without any OBB/topology keys + malformed values load cleanly without crashing
    payload = json.loads(snap_path.read_text(encoding="utf-8"))
    for k in (
        "blockName",
        "obbExtents",
        "obbPitchDeg",
        "obbNormalPitchDeg",
        "obbYawDeg",
        "obbVolume",
        "isSolid",
        "isClosed",
        "planarFaceRatio",
        "curvedFaceRatio",
    ):
        payload["records"][0].pop(k, None)
    payload["records"][1]["obbExtents"] = "not-a-sequence"
    payload["records"][1]["obbPitchDeg"] = "NaN"
    payload["records"][1]["obbVolume"] = float("inf") if False else "inf"
    payload["records"][1]["isSolid"] = "true"
    snap_path.write_text(json.dumps(payload), encoding="utf-8")

    reloaded, _ = load_local_snapshot(snap_path)
    assert len(reloaded) == 2
    assert reloaded[0].obb_extents is None and reloaded[0].block_name == "" and reloaded[0].is_solid is None
    assert reloaded[1].obb_extents is None and reloaded[1].obb_pitch_deg is None
    assert reloaded[1].obb_volume is None and reloaded[1].is_solid is None


def test_bipartite_pass_prefers_obb_for_rotated_beams_and_planar_sheets() -> None:
    # Rotated 45-deg slender beam: world AABB expands from (6, 0.2, 0.3) to (~4.4, ~4.4, 0.3),
    # while native OBB remains (6.0, 0.3, 0.2). Plus decoy thicker box sitting nearby.
    b_beam = CanonicalSnapshotRecord(
        canonical_id=_uid(201),
        rhino_object_guid=_uid(201),
        role="PrimaryBeam",
        subsystem="Roof",
        shape=ShapeMetrics((0.0, 0.0, 4.0), (6.0, 0.2, 4.3)),
        obb_extents=(6.0, 0.3, 0.2),
        obb_volume=0.36,
    )
    a_beam_rot = CanonicalSnapshotRecord(
        canonical_id=_uid(202),
        rhino_object_guid=_uid(202),
        role="PrimaryBeam",
        subsystem="Roof",
        shape=ShapeMetrics((0.8, -2.0, 4.0), (5.2, 2.4, 4.3)),
        obb_extents=(6.0, 0.3, 0.2),
        obb_volume=0.36,
    )
    # 2-arg backwards-compatibility still works on ShapeMetrics only
    assert _shape_log_ratio(b_beam.shape, a_beam_rot.shape) > 0.8

    # Zero-thickness planar fin rotated 45 deg
    b_fin = CanonicalSnapshotRecord(
        canonical_id=_uid(203),
        rhino_object_guid=_uid(203),
        role="GlazingFin",
        subsystem="Facade",
        shape=ShapeMetrics((0.0, 0.0, 0.0), (2.0, 0.01, 3.0)),
        obb_extents=(3.0, 2.0, 0.0),
    )
    a_fin_rot = CanonicalSnapshotRecord(
        canonical_id=_uid(204),
        rhino_object_guid=_uid(204),
        role="GlazingFin",
        subsystem="Facade",
        shape=ShapeMetrics((0.3, -0.7, 0.0), (1.7, 0.7, 3.0)),
        obb_extents=(3.0, 2.0, 0.0),
    )

    res = resolve_bipartite_pass(
        {b_beam.canonical_id: b_beam, b_fin.canonical_id: b_fin},
        {a_beam_rot.canonical_id: a_beam_rot, a_fin_rot.canonical_id: a_fin_rot},
    )
    matched_pairs = {(m.before_canonical_id, m.after_uuid) for m in res.outcomes}
    unresolved_pairs = {
        (uc.before_canonical_ids[0], uc.after_uuids[0])
        for uc in res.unresolved
        if uc.before_canonical_ids and uc.after_uuids
    }
    all_linked = matched_pairs | unresolved_pairs
    assert (b_beam.canonical_id, a_beam_rot.canonical_id) in all_linked
    assert (b_fin.canonical_id, a_fin_rot.canonical_id) in all_linked


def test_pairwise_deltas_obb_mod180_yaw_and_ring2_compat() -> None:
    before = CanonicalSnapshotRecord(
        canonical_id=_uid(301),
        rhino_object_guid=_uid(301),
        geometry_type="Extrusion",
        role="TimberBeam",
        subsystem="Roof",
        block_name="GLULAM_180X360",
        shape=ShapeMetrics((0.0, 0.0, 3.0), (5.0, 0.2, 3.36)),
        obb_extents=(5.0, 0.36, 0.2),
        obb_pitch_deg=0.0,
        obb_normal_pitch_deg=90.0,
        obb_yaw_deg=179.0,
        obb_volume=0.36,
        is_solid=True,
        is_closed=True,
        planar_face_ratio=1.0,
        curved_face_ratio=0.0,
    )
    after = CanonicalSnapshotRecord(
        canonical_id=_uid(302),
        rhino_object_guid=_uid(302),
        geometry_type="Extrusion",
        role="TimberBeam",
        subsystem="Roof",
        block_name="GLULAM_180X360",
        # Rotated ~35 deg in plan so world AABB looks wide, while OBB matches 1:1 and yaw wrapped across 0/180 seam!
        shape=ShapeMetrics((0.4, -1.5, 3.0), (4.6, 1.5, 3.36)),
        obb_extents=(5.0, 0.36, 0.2),
        obb_pitch_deg=1.5,
        obb_normal_pitch_deg=88.5,
        obb_yaw_deg=1.0,
        obb_volume=0.36,
        is_solid=True,
        is_closed=True,
        planar_face_ratio=1.0,
        curved_face_ratio=0.0,
    )

    deltas = _compute_pair_deltas(after, before, MatchCandidate(before.canonical_id, 0.2, 0.8, 0.4, 0.1, 0.0, "rot"))
    assert deltas["dim_match_source"] == "obb"
    assert deltas["dims_ratio_max"] == 1.0
    assert deltas["obb_dims_ratio_max"] == 1.0
    assert deltas["obb_vol_ratio"] == 1.0
    assert deltas["vol_ratio"] == 1.0
    # 179 deg vs 1 deg under mod-180 undirected OBB azimuth must be 2.0 deg, NOT 178 deg!
    assert deltas["delta_yaw_deg"] == 2.0
    assert deltas["delta_pitch_deg"] == 1.5
    assert deltas["topology_match"] == {
        "solid_match": True,
        "closed_match": True,
        "planar_face_ratio_delta": 0.0,
        "curved_face_ratio_delta": 0.0,
        "block_name_match": True,
    }

    # build_correspondence_features preserves NEW_ELEMENT by default (Ring-2 eval compat) and removes when False
    st_default, q_default = build_correspondence_features(after, [("C1", before, None)])
    assert "NEW_ELEMENT" in q_default.options and "NEW_ELEMENT" in q_default.criteria
    assert st_default["candidates"][0]["dim_match_source"] == "obb"

    _st_s2, q_s2 = build_correspondence_features(after, [("C1", before, None)], include_new_element=False)
    assert q_s2.options == ("C1", "ESCALATE")
    assert "NEW_ELEMENT" not in q_s2.criteria


def test_wave4_dag_safety_guards_fail_closed_and_image_policy() -> None:
    u_clean_esc = _uid(401)
    u_overlap_esc = _uid(402)
    u_borderline = _uid(403)
    u_s2_escalate = _uid(404)
    u_s2_low_p = _uid(405)
    u_col1 = _uid(406)
    u_col2 = _uid(407)
    u_obb_1cand = _uid(408)
    u_2cand = _uid(409)

    b_esc = _uid(501)
    b_note = _uid(502)
    b_border = _uid(503)
    b_s2esc = _uid(504)
    b_lowp = _uid(505)
    b_col = _uid(506)
    b_obb = _uid(507)
    b_2a = _uid(508)
    b_2b = _uid(509)

    def _rec(cid: str, bmin: tuple[float, float, float], bmax: tuple[float, float, float], *, obb=None, note=None):
        return CanonicalSnapshotRecord(
            canonical_id=cid,
            rhino_object_guid=cid,
            role="Beam",
            subsystem="Roof",
            shape=ShapeMetrics(bmin, bmax, area=4.0, volume=0.5),
            obb_extents=obb,
            field_note=note,
        )

    before_snap = [
        _rec(b_esc, (0, 0, 0), (1, 1, 1)),
        _rec(b_note, (10, 0, 0), (14, 0.3, 0.3), note="Fire-stop detail required"),
        _rec(b_border, (20, 0, 0), (24, 0.3, 0.3)),
        _rec(b_s2esc, (30, 0, 0), (34, 0.3, 0.3)),
        _rec(b_lowp, (40, 0, 0), (44, 0.3, 0.3)),
        _rec(b_col, (50, 0, 0), (54, 0.3, 0.3)),
        _rec(b_obb, (60, 0, 0), (64, 0.3, 0.3), obb=(4.0, 0.3, 0.3)),
        _rec(b_2a, (70, 0, 0), (74, 0.3, 0.3), obb=(4.0, 0.3, 0.3)),
        _rec(b_2b, (70, 1, 0), (74, 1.3, 0.3), obb=(4.0, 0.3, 0.3)),
    ]
    after_snap = [
        _rec(u_clean_esc, (2, 0, 0), (3, 1, 1)),
        _rec(u_overlap_esc, (10.1, 0.1, 0), (14.1, 0.4, 0.3)),
        _rec(u_borderline, (20.1, 0, 0), (24.1, 0.3, 0.3)),
        _rec(u_s2_escalate, (30.1, 0, 0), (34.1, 0.3, 0.3)),
        _rec(u_s2_low_p, (40.1, 0, 0), (44.1, 0.3, 0.3)),
        _rec(u_col1, (50.1, 0, 0), (54.1, 0.3, 0.3), obb=(4.0, 0.3, 0.3)),
        _rec(u_col2, (50.2, 0, 0), (54.2, 0.3, 0.3), obb=(4.0, 0.3, 0.3)),
        _rec(u_obb_1cand, (60.1, 0, 0), (64.1, 0.3, 0.3), obb=(4.0, 0.3, 0.3)),
        _rec(u_2cand, (70.0, 0.5, 0), (74.0, 0.8, 0.3), obb=(4.0, 0.3, 0.3)),
    ]

    def _uc(uid: str, *bids: str) -> UnresolvedCluster:
        return UnresolvedCluster(
            after_uuids=(uid,),
            before_canonical_ids=bids,
            kind="ambiguous_shift",
            reason="test",
            shortlist={uid: [MatchCandidate(b, 0.25, 0.75, 0.5, 0.1, 0.0, "c") for b in bids]},
        )

    rep = ReconcileReport(
        unresolved=[
            _uc(u_clean_esc, b_esc),
            _uc(u_overlap_esc, b_note),
            _uc(u_borderline, b_border),
            _uc(u_s2_escalate, b_s2esc),
            _uc(u_s2_low_p, b_lowp),
            UnresolvedCluster(
                after_uuids=(u_col1, u_col2),
                before_canonical_ids=(b_col,),
                kind="symmetric_cluster",
                reason="col",
                shortlist={
                    u_col1: [MatchCandidate(b_col, 0.2, 0.8, 0.8, 0.1, 0.0, "c")],
                    u_col2: [MatchCandidate(b_col, 0.21, 0.79, 0.8, 0.1, 0.0, "c")],
                },
            ),
            _uc(u_obb_1cand, b_obb),
            _uc(u_2cand, b_2a, b_2b),
        ]
    )

    seen_calls: list[tuple[str, str, int]] = []

    class _MatrixProvider:
        provider_id = "gemini_decision"
        model_id = "gemini-decision-2"
        calibrated = True
        calibration_profile = get_calibration_profile("gemini_decision")

        def evaluate(self, state: DecisionState, questions):
            q = questions[0]
            uid = str(state.state["after_uuid"])
            seen_calls.append((uid, q.id, len(state.images)))
            if q.id == "is_continuation":
                assert len(state.images) == 0
                best_sum = state.state.get("best_candidate_summary")
                assert isinstance(best_sum, dict)
                assert {"any_overlap_3d", "min_centroid_dist_m", "min_dims_ratio_max", "min_vol_ratio", "any_role_same"} <= set(best_sum.keys())
                if uid == u_clean_esc:
                    assert best_sum["any_overlap_3d"] is False and best_sum["min_centroid_dist_m"] == 2.0
                if uid in (u_clean_esc, u_overlap_esc):
                    ans = DecisionAnswer(
                        q.id, "noul", False, 0.96, 0.92,
                        distribution={"true": 0.04, "false": 0.96},
                        calibrated=True, provider_id=self.provider_id,
                    )
                elif uid == u_borderline:
                    # p_yes below tau_auto=0.88 and p_no below 0.75 -> borderline!
                    ans = DecisionAnswer(
                        q.id, "noul", True, 0.70, 0.40,
                        distribution={"true": 0.70, "false": 0.30},
                        calibrated=True, provider_id=self.provider_id,
                    )
                else:
                    ans = DecisionAnswer(
                        q.id, "noul", True, 0.98, 0.96,
                        distribution={"true": 0.98, "false": 0.02},
                        calibrated=True, provider_id=self.provider_id,
                    )
            else:
                if uid == u_s2_escalate:
                    ans = DecisionAnswer(q.id, "choice", "ESCALATE", 0.95, 0.90, calibrated=True, provider_id=self.provider_id)
                elif uid == u_s2_low_p:
                    # Low confidence C1 < tau_review (0.55) returns clean_escape from evaluate_correspondence_policy -> MUST still confirm!
                    ans = DecisionAnswer(q.id, "choice", "C1", 0.40, 0.10, calibrated=True, provider_id=self.provider_id)
                elif uid in (u_borderline, u_col1, u_col2, u_obb_1cand):
                    ans = DecisionAnswer(q.id, "choice", "C1", 0.97, 0.94, calibrated=True, provider_id=self.provider_id)
                else:  # u_2cand low-margin triggers needs_confirmation while keeping Stage 2 image
                    ans = DecisionAnswer(q.id, "choice", "C1", 0.90, 0.20, calibrated=True, provider_id=self.provider_id)
            return DecisionBatchResult(
                answers={q.id: ans},
                provider_id=self.provider_id,
                model_id=self.model_id,
                calibrated=True,
                api_latency_ms=5.0,
                input_tokens=50,
                output_tokens=10,
            )

        def evaluate_many(self, items, *, max_concurrency=4):
            return [self.evaluate(st, qs) for st, qs in items]

    res = adjudicate_unresolved_clusters(
        rep,
        before_snap,
        after_snap,
        provider=_MatrixProvider(),
        mint_new_for_unmatched=True,
        render_images=True,
    )

    by_conf = {c.after_uuid: c for c in res.confirmations}
    auto_uids = {o.after_uuid: o.canonical_id for o in res.auto_accepted}

    # 1. Clean escape skipped Stage 2 completely and minted new element
    assert (u_clean_esc, "is_continuation", 0) in seen_calls
    assert not any(uid == u_clean_esc and qid == "correspondence" for uid, qid, _ in seen_calls)
    assert u_clean_esc in res.clean_escapes
    assert any(m.after_uuid == u_clean_esc and m.identity_source == "new_mint" for m in res.report.new_minted)

    # 2. Overlapping field_note blocked Stage 1 clean escape -> needs_confirmation with lazy PNG!
    assert not any(uid == u_overlap_esc and qid == "correspondence" for uid, qid, _ in seen_calls)
    assert by_conf[u_overlap_esc].reason == "escape_with_overlapping_field_note"
    assert by_conf[u_overlap_esc].has_field_note_conflict is True
    assert by_conf[u_overlap_esc].render_png is not None and len(by_conf[u_overlap_esc].render_png) > 200

    # 3. Borderline Stage 1 blocked Stage 2 high-confidence auto-merge -> needs_confirmation + lazy PNG!
    assert by_conf[u_borderline].reason == "stage1_borderline_continuation"
    assert u_borderline not in auto_uids
    assert by_conf[u_borderline].render_png is not None

    # 4. Stage 2 ESCALATE -> needs_confirmation (NEVER new_mint!)
    assert by_conf[u_s2_escalate].reason == "stage2_escalate_review"
    assert u_s2_escalate not in res.clean_escapes
    assert not any(m.after_uuid == u_s2_escalate for m in res.report.new_minted)

    # 5. Stage 2 low-confidence C1 (< tau_review) -> needs_confirmation (NEVER new_mint!)
    assert by_conf[u_s2_low_p].reason == "stage2_low_confidence_review"
    assert u_s2_low_p not in res.clean_escapes
    assert not any(m.after_uuid == u_s2_low_p for m in res.report.new_minted)

    # 6. Global 1:1 collision downgrade -> both downgraded cleanly
    assert "global_1to1_collision_downgrade" in by_conf[u_col1].reason
    assert "global_1to1_collision_downgrade" in by_conf[u_col2].reason

    # 7. Single-cand native OBB match ran Stage 2 text-only (0 PNGs attached during inference) and auto-merged!
    assert (u_obb_1cand, "correspondence", 0) in seen_calls
    assert auto_uids[u_obb_1cand] == b_obb

    # 8. Multi-cand cluster (2+ cands) received Stage 2 3-view PNG during inference
    assert (u_2cand, "correspondence", 1) in seen_calls
    assert by_conf[u_2cand].render_png is not None

    # 9. Stage telemetry populated cleanly
    assert res.stage_telemetry is not None
    assert res.stage_telemetry["stage1_items"] == 9
    assert res.stage_telemetry["stage1_clean_escapes"] == 1
    assert res.stage_telemetry["stage1_overlap_escalations"] == 1
    assert res.stage_telemetry["stage2_items"] == 7
    assert res.stage_telemetry["stage2_images_rendered"] >= 1
    assert res.stage_telemetry["confirmation_lazy_images_rendered"] >= 1

    # 10. StructuredFallbackProvider still populates proposed candidates while failing closed
    def _fake_completion(**kwargs):
        props = kwargs["response_format"]["json_schema"]["schema"]["properties"]
        if "is_continuation" in props:
            payload = {"is_continuation": {"selected": True, "probability_yes": 0.99}}
        else:
            payload = {"correspondence": {"selected": "C1", "probability": 0.99}}
        return {"choices": [{"message": {"content": json.dumps(payload)}}], "usage": {"prompt_tokens": 10, "completion_tokens": 5}}

    fb = StructuredFallbackProvider(model="gpt-4o-mini", api_key="sk-test", completion_fn=_fake_completion)
    fb_res = adjudicate_unresolved_clusters(
        ReconcileReport(unresolved=[_uc(u_obb_1cand, b_obb)]),
        before_snap,
        after_snap,
        provider=fb,
        render_images=False,
    )
    assert len(fb_res.auto_accepted) == 0
    assert len(fb_res.confirmations) == 1
    assert fb_res.confirmations[0].proposed_canonical_id == b_obb
    assert fb_res.confirmations[0].calibrated is False
