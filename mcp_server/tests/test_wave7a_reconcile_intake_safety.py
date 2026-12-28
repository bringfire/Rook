"""Wave 7A unit & regression tests (FL-001, FL-002, FL-003, FL-004, FL-005, FL-009, FL-013, FL-014, FL-016)."""

from __future__ import annotations

import asyncio
import json
import uuid
from dataclasses import replace
from pathlib import Path
from typing import Any
from unittest.mock import patch

import pytest

from rook import server
from rook.decisions import (
    DecisionAnswer,
    ProviderCalibrationProfile,
    adjudicate_unresolved_clusters,
)
from rook.reconcile.baseline import load_local_snapshot, save_local_snapshot
from rook.reconcile.bipartite_pass import (
    DEFAULT_MAX_ZERO_IOU_AUTO_DIST_M,
    has_field_note_change,
    resolve_bipartite_pass,
)
from rook.reconcile.engine import reconcile_changes
from rook.reconcile.intake import (
    _layer_matches,
    cluster_intake_objects,
    cluster_intake_objects_paginated,
    run_classify_and_tag,
)
from rook.reconcile.live_bridge import LiveBridgeError, LiveSceneSnapshot
from rook.reconcile.models import CanonicalSnapshotRecord, ShapeMetrics
from rook.reconcile.review import (
    build_review_session,
    run_reconcile_review,
    save_review_session,
)
from rook.reconcile.workflow import run_reconcile_changes


def _box_rec(
    guid: str,
    bmin: tuple[float, float, float],
    bmax: tuple[float, float, float],
    *,
    cid: str | None = None,
    layer: str = "A3US",
    subsystem: str = "enclosure",
    role: str = "wall",
    category: str = "Walls",
    field_note: str | None = None,
    identity_source: str = "human_confirmed",
    identity_epoch: int = 1,
) -> CanonicalSnapshotRecord:
    eff_cid = cid or guid
    dx, dy, dz = bmax[0] - bmin[0], bmax[1] - bmin[1], bmax[2] - bmin[2]
    us: dict[str, str] = {}
    if cid is not None:
        us["rook:canonical_id"] = cid
        us["rook:identity_source"] = identity_source
        us["rook:identity_epoch"] = str(identity_epoch)
    if subsystem:
        us["subsystem"] = subsystem
    if role:
        us["role"] = role
    if category:
        us["category"] = category
    if field_note is not None:
        us["field_note"] = field_note
    return CanonicalSnapshotRecord(
        canonical_id=eff_cid,
        rhino_object_guid=guid,
        geometry_type="Brep",
        layer_path=layer,
        subsystem=subsystem,
        role=role,
        category=category,
        field_note=field_note,
        identity_source=identity_source,
        identity_epoch=identity_epoch,
        shape=ShapeMetrics(
            bbox_min=bmin,
            bbox_max=bmax,
            area=2.0 * (dx * dy + dy * dz + dx * dz),
            volume=dx * dy * dz,
        ),
        user_strings=us,
    )


def _make_live_snapshot(
    records: list[CanonicalSnapshotRecord],
    *,
    doc_path: Path | None = None,
    scene_neighbors: dict[str, tuple[dict[str, Any], ...]] | None = None,
) -> LiveSceneSnapshot:
    return LiveSceneSnapshot(
        document_serial_number=101,
        host_generation_id="gen-w7a",
        document_path=str(doc_path) if doc_path else None,
        document_name="w7a_test.3dm",
        units="meters",
        unit_scale=1.0,
        records=records,
        locked_object_ids=set(),
        scene_neighbors=scene_neighbors or {},
        revit_datums=(),
        warnings=[],
    )


def _fake_call_rhino_factory(live: LiveSceneSnapshot, committed: list[dict[str, Any]] | None = None):
    async def _call(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any) -> dict[str, Any]:
        if endpoint == "/usertext/object-set-batch":
            items = (data or {}).get("items") or []
            if committed is not None:
                committed.extend(items)
            return {
                "success": True,
                "data": {
                    "committedCount": len(items),
                    "committedObjectIds": [str(it.get("id")) for it in items],
                    "skippedLockedIds": [],
                },
            }
        if endpoint == "/session/lineage":
            return {"success": True, "data": {"frames": [], "latestSeq": 42}}
        if endpoint == "/scene/graph/geometry/features":
            return {"success": True, "data": {"features": []}}
        if endpoint == "/scene/graph/adjacency/exact":
            return {"success": True, "data": {"neighbors": []}}
        if endpoint == "/scene/graph/overlay":
            return {"success": True, "data": {"status": "ok", "active": False}}
        raise AssertionError(f"Unexpected endpoint call: {method} {endpoint}")

    return _call


# ── FL-013: Unified Pass 3 + Pass 4 field_note safety gate ──────────────────


def test_has_field_note_change_semantics() -> None:
    assert has_field_note_change(None, None) is False
    assert has_field_note_change("", "new note") is False
    assert has_field_note_change("   ", "new note") is False
    assert has_field_note_change("Same note", "  Same note  ") is False
    assert has_field_note_change("Verify firestop", "Superseded") is True
    assert has_field_note_change("Verify firestop", None) is True
    assert has_field_note_change("Verify firestop", "") is True


def test_fl013_pass3_escalates_conflicting_and_dropped_field_notes() -> None:
    b_cid = str(uuid.uuid4())
    b_rec = _box_rec(
        str(uuid.uuid4()),
        (0.0, 0.0, 0.0),
        (0.5, 0.1, 3.0),
        cid=b_cid,
        layer="A4VS",
        subsystem="interior",
        field_note="Verify firestop collar",
    )
    a_conflict = _box_rec(
        str(uuid.uuid4()),
        (0.04, 0.0, 0.0),
        (0.54, 0.1, 3.08),
        layer="A4VS",
        subsystem="interior",
        field_note="Superseded",
    )
    res_conflict = resolve_bipartite_pass({b_cid: b_rec}, {a_conflict.rhino_object_guid: a_conflict})
    assert res_conflict.outcomes == []
    assert len(res_conflict.unresolved) == 1
    assert res_conflict.unresolved[0].reason == "bipartite_field_note_escalated"

    # Blank after field_note also escalates
    a_blank = _box_rec(
        str(uuid.uuid4()),
        (0.04, 0.0, 0.0),
        (0.54, 0.1, 3.08),
        layer="A4VS",
        subsystem="interior",
        field_note=None,
    )
    res_blank = resolve_bipartite_pass({b_cid: b_rec}, {a_blank.rhino_object_guid: a_blank})
    assert res_blank.outcomes == []
    assert res_blank.unresolved[0].reason == "bipartite_field_note_escalated"

    # Identical note auto-matches cleanly
    a_same = _box_rec(
        str(uuid.uuid4()),
        (0.04, 0.0, 0.0),
        (0.54, 0.1, 3.08),
        layer="A4VS",
        subsystem="interior",
        field_note="  Verify firestop collar  ",
    )
    res_same = resolve_bipartite_pass({b_cid: b_rec}, {a_same.rhino_object_guid: a_same})
    assert len(res_same.outcomes) == 1
    assert res_same.outcomes[0].identity_source == "bipartite_auto"
    assert res_same.unresolved == []


def test_fl013_adjudicator_unconfigured_escalates_field_note_change() -> None:
    b_cid = str(uuid.uuid4())
    b_rec = _box_rec(
        str(uuid.uuid4()),
        (0.0, 0.0, 0.0),
        (0.5, 0.1, 3.0),
        cid=b_cid,
        layer="A4VS",
        subsystem="interior",
        field_note="Verify firestop collar",
    )
    a_rec = _box_rec(
        str(uuid.uuid4()),
        (0.04, 0.0, 0.0),
        (0.54, 0.1, 3.08),
        layer="A4VS",
        subsystem="interior",
        field_note="Superseded",
    )
    p1 = reconcile_changes([b_rec], [a_rec], epoch=2, mint_new_for_unmatched=False)
    adj = adjudicate_unresolved_clusters(p1, [b_rec], [a_rec], provider=None, epoch=2)
    assert len(adj.confirmations) == 1
    assert adj.confirmations[0].has_field_note_conflict is True


# ── FL-014: Escape provenance + zero-overlap physical guard ─────────────────


def test_fl014_m_jump_cutoff_and_zero_iou_guard() -> None:
    # M_JUMP: 150x150x4500mm column moved 4.53m with 0 overlap
    b_cid = str(uuid.uuid4())
    b_col = _box_rec(
        str(uuid.uuid4()),
        (49.45, 1.01, 54.50),
        (49.60, 1.16, 59.00),
        cid=b_cid,
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    a_col = _box_rec(
        str(uuid.uuid4()),
        (53.95, 1.51, 54.50),
        (54.10, 1.66, 59.00),
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    p3 = resolve_bipartite_pass({b_cid: b_col}, {a_col.rhino_object_guid: a_col})
    assert p3.outcomes == []
    assert a_col.rhino_object_guid in p3.cutoff_after_uuids

    # Untagged brand-new element (no same-class before candidate)
    a_new = _box_rec(
        str(uuid.uuid4()),
        (56.0, 28.0, 54.0),
        (57.5, 29.5, 56.8),
        layer="Default",
        subsystem="",
        role="",
        category="",
    )
    p1 = reconcile_changes([b_col], [a_col, a_new], epoch=2, mint_new_for_unmatched=False)
    adj = adjudicate_unresolved_clusters(p1, [b_col], [a_col, a_new], provider=None, epoch=2, mint_new_for_unmatched=True)
    assert adj.clean_escape_reasons[a_col.rhino_object_guid] == "bipartite_cutoff_new_mint"
    assert adj.clean_escape_reasons[a_new.rhino_object_guid] == "deterministic_unmatched_new_mint"
    by_uid = {o.after_uuid: o.reason for o in adj.report.new_minted}
    assert by_uid[a_col.rhino_object_guid] == "bipartite_cutoff_new_mint"
    assert by_uid[a_new.rhino_object_guid] == "deterministic_unmatched_new_mint"

    # Zero-overlap teleport > 2.0m inside a HUGE multi-bay component cannot auto-match
    assert DEFAULT_MAX_ZERO_IOU_AUTO_DIST_M == 2.0
    b2_cid = str(uuid.uuid4())
    b_far = _box_rec(
        str(uuid.uuid4()),
        (0.0, 0.0, 0.0),
        (0.5, 0.5, 3.0),
        cid=b2_cid,
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    a_far = _box_rec(
        str(uuid.uuid4()),
        (4.0, 0.0, 0.0),
        (4.5, 0.5, 3.0),
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    # Add a huge anchor pair so asm_diag becomes ~80m
    b_anc_cid = str(uuid.uuid4())
    b_anc = _box_rec(
        str(uuid.uuid4()),
        (70.0, 40.0, 0.0),
        (71.0, 41.0, 3.0),
        cid=b_anc_cid,
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    a_anc = _box_rec(
        str(uuid.uuid4()),
        (70.05, 40.0, 0.0),
        (71.05, 41.0, 3.0),
        layer="A3PILARIT",
        subsystem="structure",
        role="column",
        category="StructuralColumns",
    )
    p3_big = resolve_bipartite_pass(
        {b2_cid: b_far, b_anc_cid: b_anc},
        {a_far.rhino_object_guid: a_far, a_anc.rhino_object_guid: a_anc},
    )
    assert not any(o.after_uuid == a_far.rhino_object_guid for o in p3_big.outcomes)
    assert any(o.after_uuid == a_anc.rhino_object_guid for o in p3_big.outcomes)


def test_fl014_review_session_persists_clean_escape_reasons(tmp_path: Path) -> None:
    b_rec = _box_rec(str(uuid.uuid4()), (0, 0, 0), (1, 1, 3), cid=str(uuid.uuid4()))
    a_esc = _box_rec(str(uuid.uuid4()), (56, 28, 54), (57.5, 29.5, 56.8), layer="Default", subsystem="", role="", category="")
    a_jmp = _box_rec(str(uuid.uuid4()), (20, 0, 0), (21, 1, 3))
    live = _make_live_snapshot([a_esc, a_jmp], doc_path=tmp_path / "m.3dm")
    p1 = reconcile_changes([b_rec], [a_esc, a_jmp], epoch=2, mint_new_for_unmatched=False)
    sess = build_review_session(
        live=live,
        items=[],
        report=p1,
        before_by_cid={b_rec.canonical_id: b_rec},
        after_by_uid={a_esc.rhino_object_guid: a_esc, a_jmp.rhino_object_guid: a_jmp},
        already_claimed_before=set(),
        clean_escape_uids=[a_esc.rhino_object_guid, a_jmp.rhino_object_guid],
        clean_escape_reasons={
            a_esc.rhino_object_guid: "deterministic_unmatched_new_mint",
            a_jmp.rhino_object_guid: "bipartite_cutoff_new_mint",
        },
        baseline_source="local_snapshot",
        snapshot_path=tmp_path / ".rook" / "last_reconcile_snapshot.json",
        next_epoch=2,
        latest_lineage_seq=10,
        coordination_status={"rhino": {}, "gh2": {}, "speckle": {}, "revit": {}},
        provider_id="unconfigured",
        calibrated=False,
    )
    assert sess["frozen_plan"]["clean_escape_reasons"][a_esc.rhino_object_guid] == "deterministic_unmatched_new_mint"
    assert sess["frozen_plan"]["clean_escape_reasons"][a_jmp.rhino_object_guid] == "bipartite_cutoff_new_mint"

    # Also verify commit path emits persisted escape reasons & gives human_new_element priority
    a_human = _box_rec(str(uuid.uuid4()), (30, 0, 0), (31, 1, 3))
    live2 = _make_live_snapshot([a_esc, a_jmp, a_human], doc_path=tmp_path / "m.3dm")
    sess_commit = build_review_session(
        live=live2,
        items=[
            {
                "item_id": "ITEM-1",
                "after_uuid": a_human.rhino_object_guid,
                "risk_tier": "routine",
                "resolution": {"decision": "new_element"},
                "candidates": [],
                "after_summary": {"role": "wall", "subsystem": "enclosure", "layer_path": "A3US"},
            }
        ],
        report=p1,
        before_by_cid={b_rec.canonical_id: b_rec},
        after_by_uid={
            a_esc.rhino_object_guid: a_esc,
            a_jmp.rhino_object_guid: a_jmp,
            a_human.rhino_object_guid: a_human,
        },
        already_claimed_before=set(),
        clean_escape_uids=[a_esc.rhino_object_guid, a_jmp.rhino_object_guid],
        clean_escape_reasons={
            a_esc.rhino_object_guid: "deterministic_unmatched_new_mint",
            a_jmp.rhino_object_guid: "bipartite_cutoff_new_mint",
        },
        baseline_source="local_snapshot",
        snapshot_path=tmp_path / ".rook" / "last_reconcile_snapshot.json",
        next_epoch=2,
        latest_lineage_seq=10,
        coordination_status={"rhino": {}, "gh2": {}, "speckle": {}, "revit": {}},
        provider_id="unconfigured",
        calibrated=False,
    )
    rev_path = tmp_path / ".rook" / "reconcile_review.json"
    save_review_session(rev_path, sess_commit, tmp_path)
    with patch("rook.reconcile.review.capture_live_rhino_snapshot", return_value=live2):
        commit_res = asyncio.run(
            run_reconcile_review(
                _fake_call_rhino_factory(live2),
                {"action": "commit", "project_root": str(tmp_path)},
            )
        )
    reasons_by_uid = {
        e["after_uuid"]: e["reason"]
        for e in commit_res["data"]["added_removed"]["new_elements"]
    }
    assert reasons_by_uid[a_esc.rhino_object_guid] == "deterministic_unmatched_new_mint"
    assert reasons_by_uid[a_jmp.rhino_object_guid] == "bipartite_cutoff_new_mint"
    assert reasons_by_uid[a_human.rhino_object_guid] == "human_new_element"


def test_fl013_mixed_component_and_provider_none_shortlist_note() -> None:
    # Mixed balanced component: pair 1 fails field_note_blocked, pair 2 fails cost/margin
    c1, c2 = str(uuid.uuid4()), str(uuid.uuid4())
    b1 = _box_rec(str(uuid.uuid4()), (0.0, 0.0, 0.0), (0.5, 0.1, 3.0), cid=c1, layer="A4VS", subsystem="interior", field_note="Hold firestop")
    a1 = _box_rec(str(uuid.uuid4()), (0.04, 0.0, 0.0), (0.54, 0.1, 3.0), layer="A4VS", subsystem="interior", field_note=None)
    b2 = _box_rec(str(uuid.uuid4()), (2.0, 0.0, 0.0), (2.5, 0.1, 3.0), cid=c2, layer="A4VS", subsystem="interior")
    a2 = _box_rec(str(uuid.uuid4()), (2.0, 0.0, 0.0), (2.5, 0.1, 3.0), layer="A4VS", subsystem="interior")
    p3 = resolve_bipartite_pass({c1: b1, c2: b2}, {a1.rhino_object_guid: a1, a2.rhino_object_guid: a2})
    assert any(uc.reason == "bipartite_field_note_escalated" for uc in p3.unresolved)

    # provider=None with shortlist candidate outside cluster.before_canonical_ids carrying a field_note
    from rook.reconcile.models import MatchCandidate, ReconcileReport, UnresolvedCluster

    c_note = str(uuid.uuid4())
    b_note = _box_rec(str(uuid.uuid4()), (1.0, 0.0, 0.0), (1.5, 0.1, 3.0), cid=c_note, layer="A4VS", subsystem="interior", field_note="Critical shaft note")
    a_tgt = _box_rec(str(uuid.uuid4()), (1.02, 0.0, 0.0), (1.52, 0.1, 3.0), layer="A4VS", subsystem="interior", field_note=None)
    rep = ReconcileReport(
        unresolved=[
            UnresolvedCluster(
                after_uuids=(a_tgt.rhino_object_guid,),
                before_canonical_ids=(),
                kind="ambiguous_shift",
                reason="bipartite_gate_refused",
                shortlist={
                    a_tgt.rhino_object_guid: [
                        MatchCandidate(
                            before_canonical_id=c_note,
                            cost=0.1,
                            score=0.9,
                            bbox_iou=0.9,
                            centroid_dist_norm=0.05,
                            shape_log_ratio=0.0,
                            reason="class_bipartite",
                        )
                    ]
                },
            )
        ]
    )
    adj = adjudicate_unresolved_clusters(rep, [b_note], [a_tgt], provider=None, epoch=2)
    assert len(adj.confirmations) == 1
    assert adj.confirmations[0].has_field_note_conflict is True


# ── FL-016: Actionable reconciliation receipt ───────────────────────────────


def test_fl016_receipt_includes_matched_details_and_moved_exact_uuid(tmp_path: Path) -> None:
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    c_ip = str(uuid.uuid4())
    g_ip = str(uuid.uuid4())
    c_rev = str(uuid.uuid4())
    g_rev_old = str(uuid.uuid4())
    g_rev_new = str(uuid.uuid4())

    before = [
        _box_rec(g_ip, (0.0, 0.0, 0.0), (0.2, 0.2, 3.0), cid=c_ip, layer="A3PILARIT", subsystem="structure", role="column", category="StructuralColumns"),
        _box_rec(g_rev_old, (5.0, 0.0, 0.0), (5.2, 3.0, 3.0), cid=c_rev),
    ]
    save_local_snapshot(snap_path, before, epoch=1, document_serial=101, host_generation_id="gen-w7a", last_lineage_seq=100, snapshot_origin="reconcile_baseline")

    after = [
        _box_rec(g_ip, (0.12, 0.0, 0.0), (0.32, 0.2, 3.0), cid=c_ip, layer="A3PILARIT", subsystem="structure", role="column", category="StructuralColumns"),
        _box_rec(g_rev_new, (5.06, 0.0, 0.0), (5.26, 2.8, 3.0)),
    ]
    live = _make_live_snapshot(after, doc_path=tmp_path / "m.3dm")

    with patch("rook.reconcile.workflow.capture_live_rhino_snapshot", return_value=live):
        res = asyncio.run(
            run_reconcile_changes(
                _fake_call_rhino_factory(live),
                {"dry_run": True, "project_root": str(tmp_path), "use_decision_provider": False},
            )
        )
    assert res["success"] is True
    auto = res["data"]["auto_reconciled"]
    assert auto["matched_details_total"] == 1
    assert auto["matched_details"][0]["after_uuid"] == g_rev_new
    assert auto["matched_details"][0]["before_canonical_id"] == c_rev
    assert auto["moved_exact_uuid_total"] == 1
    assert auto["moved_exact_uuid"][0]["guid"] == g_ip
    assert abs(auto["moved_exact_uuid"][0]["max_bbox_delta_mm"] - 120.0) < 0.5


def _moved_report(
    tmp_path: Path, before_box, before_method: str, after_box, after_method: str, *, source: str = "local_snapshot"
) -> dict:
    """Reconcile one object, known by its GUID, against a baseline."""
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    guid = str(uuid.uuid4())
    save_local_snapshot(
        snap_path,
        [replace(_box_rec(guid, *before_box, cid=guid), bbox_method=before_method)],
        epoch=1, document_serial=101, host_generation_id="gen-w7a", last_lineage_seq=100,
        snapshot_origin="reconcile_baseline",
    )
    if not before_method:
        assert "bboxMethod" not in snap_path.read_text(encoding="utf-8")  # as older versions wrote it
    live = _make_live_snapshot(
        [replace(_box_rec(guid, *after_box, cid=guid), bbox_method=after_method)],
        doc_path=tmp_path / "m.3dm",
    )
    baseline = load_local_snapshot(snap_path)[0]
    with (
        patch("rook.reconcile.workflow.capture_live_rhino_snapshot", return_value=live),
        patch("rook.reconcile.workflow.load_before_snapshot", return_value=(baseline, source)),
    ):
        res = asyncio.run(
            run_reconcile_changes(
                _fake_call_rhino_factory(live),
                {"dry_run": True, "project_root": str(tmp_path), "use_decision_provider": False},
            )
        )
    assert res["success"] is True
    auto = res["data"]["auto_reconciled"]
    return {
        "moved": auto["moved_exact_uuid_total"],
        "unverified": auto["moved_unverified_total"],
        "items": auto["moved_unverified"],
        "guid": guid,
        "warnings": " ".join(res["data"].get("warnings") or []),
    }


_UNTRIMMED = ((-0.006, -0.012, 0.0), (0.066, 0.132, 0.1))  # a bracket's surfaces
_VISIBLE = ((0.0, 0.0, 0.0), (0.06, 0.12, 0.1))  # the bracket itself


def test_an_unmoved_object_is_not_reported_as_moved_after_the_box_reader_changed(tmp_path: Path) -> None:
    got = _moved_report(tmp_path, _UNTRIMMED, "", _VISIBLE, "tight_geometry")
    assert got["moved"] == 0
    assert got["unverified"] == 1
    item = got["items"][0]
    assert item["guid"] == got["guid"]
    assert item["baseline_bbox_method"] is None
    assert item["bbox_method"] == "tight_geometry"
    assert "baseline" in got["warnings"]


def test_a_real_move_still_shows_after_the_box_reader_changed(tmp_path: Path) -> None:
    # The old box held the whole object, so a box that leaves it has moved.
    moved = tuple(tuple(v + (0.5 if i == 0 else 0.0) for i, v in enumerate(p)) for p in _VISIBLE)
    got = _moved_report(tmp_path, _UNTRIMMED, "", moved, "tight_geometry")
    assert (got["moved"], got["unverified"]) == (1, 0)


@pytest.mark.parametrize(
    "before, after",
    [("tight_geometry", "tight_geometry"), ("loose_fallback", "loose_block")],
)
def test_boxes_read_the_same_way_are_compared_as_before(tmp_path: Path, before: str, after: str) -> None:
    got = _moved_report(tmp_path, _UNTRIMMED, before, _VISIBLE, after)
    assert (got["moved"], got["unverified"]) == (1, 0)


_UNIT = ((0.0, 0.0, 0.0), (1.0, 1.0, 1.0))


@pytest.mark.parametrize(
    "before, after, method",
    [
        # Exported from a mesh, whose corners lie inside the surface.
        (((0.002, 0.002, 0.002), (0.998, 0.998, 0.998)), _UNIT, "tight_geometry"),
        (_UNIT, ((-0.1, -0.1, -0.1), (1.1, 1.1, 1.1)), "loose_block"),
        (_UNTRIMMED, _VISIBLE, ""),
    ],
)
def test_a_baseline_without_a_method_can_be_smaller_or_larger(tmp_path: Path, before, after, method: str) -> None:
    got = _moved_report(tmp_path, before, "", after, method)
    assert (got["moved"], got["unverified"]) == (0, 1)


def test_a_small_move_still_shows_against_a_baseline_without_a_method(tmp_path: Path) -> None:
    moved = ((0.005, 0.0, 0.0), (1.005, 1.0, 1.0))
    got = _moved_report(tmp_path, _UNIT, "", moved, "tight_geometry")
    assert (got["moved"], got["unverified"]) == (1, 0)


def test_the_advice_fits_the_baseline_that_was_used(tmp_path: Path) -> None:
    saved = _moved_report(tmp_path, _UNTRIMMED, "", _VISIBLE, "tight_geometry")["warnings"]
    assert "Committing this reconcile saves a new baseline" in saved
    # A supplied bundle wins over the saved baseline, so committing changes nothing.
    bundle = _moved_report(tmp_path, _UNTRIMMED, "", _VISIBLE, "tight_geometry", source="speckle_parquet")["warnings"]
    assert "Committing this reconcile saves" not in bundle
    assert "speckle_bundle_dir" in bundle


def test_an_unchanged_box_is_silent_whatever_the_method(tmp_path: Path) -> None:
    got = _moved_report(tmp_path, _VISIBLE, "", _VISIBLE, "tight_geometry")
    assert (got["moved"], got["unverified"], got["warnings"]) == (0, 0, "")


def test_the_box_method_survives_capture_and_the_saved_baseline(tmp_path: Path) -> None:
    from rook.reconcile.live_bridge import _record_from_wire

    guid = str(uuid.uuid4())
    rec, _ = _record_from_wire(
        {
            "id": guid,
            "type": "Brep",
            "bbox": {"min": [0, 0, 0], "max": [1, 1, 1]},
            "bboxMethod": "tight_geometry",
        },
        unit_scale=1.0,
    )
    assert rec.bbox_method == "tight_geometry"
    path = tmp_path / "snap.json"
    save_local_snapshot(path, [rec], epoch=1)
    loaded, _ = load_local_snapshot(path)
    assert loaded[0].bbox_method == "tight_geometry"


# ── FL-001: scene_graph guard + _project_tool_result wire safety valve ──────


def test_fl001_scene_graph_guard_and_wire_safety_valve(monkeypatch: pytest.MonkeyPatch) -> None:
    huge_sg = {
        "success": True,
        "data": {
            "nodes": [{"id": f"n{i}"} for i in range(50)],
            "edges": [{"from": "n0", "to": "n1", "type": "near"} for _ in range(5001)],
            "sequence": 99,
            "profile": "full",
        },
    }
    guarded = server._guard_scene_graph_payload(huge_sg, "FULL".lower())
    assert guarded["success"] is False
    d = guarded["data"]
    assert d["errorCode"] == "payload_too_large"
    assert d["node_count"] == 50
    assert d["edge_count"] == 5001
    assert d["sequence"] == 99
    assert "summary" not in d
    assert "scene_query" in d["nextAction"]

    # Unrecognized/mixed-case depth returning "edges" is also guarded; summary passes untouched
    weird_sg = server._guard_scene_graph_payload(huge_sg, "foo")
    assert weird_sg["success"] is False and weird_sg["data"]["errorCode"] == "payload_too_large"
    summary_sg = {"success": True, "data": {"nodeCount": 1575, "edgeCount": 59000}}
    assert server._guard_scene_graph_payload(summary_sg, "summary") is summary_sg

    # _project_tool_result compact fallback preserves "Error: " prefix on failure dicts
    monkeypatch.setenv("ROOK_MCP_MAX_WIRE_BYTES", "75")
    small_err = {"success": False, "data": {"code": "bad", "msg": "x" * 40}}
    proj_compact = server._project_tool_result(small_err, public_mcp=False)
    assert proj_compact[0].text.startswith("Error: {")
    assert "\n" not in proj_compact[0].text

    # Universal hard guard trips cleanly instead of emitting oversized frame
    huge_res = {"success": True, "data": {"blob": "A" * 5000}}
    proj_big = server._project_tool_result(huge_res, public_mcp=True)
    assert proj_big.isError is True
    assert proj_big.structuredContent["data"]["errorCode"] == "payload_too_large"
    assert proj_big.content[0].text.startswith("Error: ")


# ── FL-002, FL-005, FL-003, FL-009, FL-004: Intake & Baseline ───────────────


def test_fl002_cluster_id_invariant_to_neighbor_roles() -> None:
    g1 = str(uuid.uuid4())
    rec = _box_rec(g1, (0, 0, 0), (1, 0.2, 3), layer="A3TASOT", subsystem="", role="", category="")
    live_a = _make_live_snapshot([rec], scene_neighbors={g1: ()})
    live_b = _make_live_snapshot([rec], scene_neighbors={g1: ({"neighbor_role": "beam", "neighbor_is_locked": True},)})
    ca, _, _ = cluster_intake_objects(live_a)
    cb, _, _ = cluster_intake_objects(live_b)
    assert ca[0].cluster_id == cb[0].cluster_id
    assert ca[0].neighbor_roles == ()
    assert cb[0].neighbor_roles == ("beam",)


def test_fl005_exact_layer_match_and_prefix() -> None:
    assert _layer_matches("A3US", layer_filter="a3us") is True
    assert _layer_matches("Parent::A3US", layer_filter="A3US") is True
    assert _layer_matches("A3USK", layer_filter="A3US") is False
    assert _layer_matches("A3USLASI", layer_filter="A3US") is False
    assert _layer_matches("A3USK", layer_prefix="A3US") is True
    assert _layer_matches("A3USLASI", layer_prefix="A3US") is True
    assert _layer_matches("A4VS", layer_prefix="A3US") is False


def test_fl003_fl009_fl004_pagination_bulk_override_skip_provider_and_baseline(tmp_path: Path) -> None:
    # 3 objects: 2 identical on LayerA (same cluster), 1 on LayerB
    g1, g2, g3 = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
    r1 = _box_rec(g1, (0, 0, 0), (1, 0.2, 3), layer="LayerA", subsystem="", role="", category="")
    r2 = _box_rec(g2, (2, 0, 0), (3, 0.2, 3), layer="LayerA", subsystem="", role="", category="")
    r3 = _box_rec(g3, (0, 5, 0), (1, 5.2, 3), layer="LayerB", subsystem="", role="", category="")
    live = _make_live_snapshot([r1, r2, r3], doc_path=tmp_path / "m.3dm")

    # cluster_intake_objects still returns a 3-tuple
    c3, sl3, df3 = cluster_intake_objects(live, max_clusters=1)
    assert len(c3) == 1 and sl3 == [] and df3 == 1

    # Paginated returns 4-tuple and walks cleanly
    p0, _, d0, tot = cluster_intake_objects_paginated(live, max_clusters=1, cluster_offset=0)
    p1, _, d1, _ = cluster_intake_objects_paginated(live, max_clusters=1, cluster_offset=1)
    assert tot == 2 and d0 == 1 and d1 == 0
    assert p0[0].cluster_id != p1[0].cluster_id

    # Filtered commit with layer override skips create_decision_provider AND does NOT auto-create snapshot
    committed: list[dict[str, Any]] = []
    with (
        patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live),
        patch("rook.reconcile.intake.create_decision_provider", side_effect=AssertionError("Must not call provider!")),
    ):
        res = asyncio.run(
            run_classify_and_tag(
                _fake_call_rhino_factory(live, committed),
                {
                    "dry_run": False,
                    "layer": "LayerB",
                    "project_root": str(tmp_path),
                    "use_decision_provider": True,
                    "confirmations": [
                        {"layer": "LayerB", "action": "override", "subsystem": "structure", "role": "beam"}
                    ],
                },
            )
        )
    assert res["success"] is True
    assert res["data"]["provider_id"] == "skipped_overridden"
    assert res["data"]["committed_count"] == 1
    assert res["data"]["baseline_initialized"] is False
    assert not (tmp_path / ".rook" / "last_reconcile_snapshot.json").exists()

    # Partial-cluster object_ids override leaves unmentioned sibling in remaining_confirmation -> error
    with patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live):
        with pytest.raises(LiveBridgeError) as exc_info:
            asyncio.run(
                run_classify_and_tag(
                    _fake_call_rhino_factory(live),
                    {
                        "dry_run": False,
                        "layer": "LayerA",
                        "project_root": str(tmp_path),
                        "use_decision_provider": False,
                        "confirmations": [
                            {"object_ids": [g1], "action": "override", "subsystem": "enclosure", "role": "wall"}
                        ],
                    },
                )
            )
    assert exc_info.value.code == "unresolved_confirmations_required"

    # Unfiltered full pass creates snapshot with snapshotOrigin='intake_auto'
    with patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live):
        res_full = asyncio.run(
            run_classify_and_tag(
                _fake_call_rhino_factory(live),
                {
                    "dry_run": False,
                    "project_root": str(tmp_path),
                    "use_decision_provider": True,
                    "confirmations": [
                        {"layer": "LayerA", "action": "override", "subsystem": "enclosure", "role": "wall"},
                        {"layer": "LayerB", "action": "override", "subsystem": "structure", "role": "beam"},
                    ],
                },
            )
        )
    assert res_full["data"]["baseline_initialized"] is True
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    _, meta = load_local_snapshot(snap_path)
    assert meta["snapshotOrigin"] == "intake_auto"

    # dry_run=True against intake_auto snapshot MUST NOT return baseline_missing
    with patch("rook.reconcile.workflow.capture_live_rhino_snapshot", return_value=live):
        rec_dry = asyncio.run(
            run_reconcile_changes(
                _fake_call_rhino_factory(live),
                {"dry_run": True, "initialize_baseline": True, "project_root": str(tmp_path), "use_decision_provider": False},
            )
        )
    assert rec_dry["data"]["status"] != "baseline_missing"

    # dry_run=False, initialize_baseline=True cleanly replaces intake_auto with reconcile_baseline
    with patch("rook.reconcile.workflow.capture_live_rhino_snapshot", return_value=live):
        rec_init = asyncio.run(
            run_reconcile_changes(
                _fake_call_rhino_factory(live),
                {"dry_run": False, "initialize_baseline": True, "project_root": str(tmp_path), "use_decision_provider": False},
            )
        )
    assert rec_init["data"]["status"] == "baseline_initialized"
    _, meta2 = load_local_snapshot(snap_path)
    assert meta2["snapshotOrigin"] == "reconcile_baseline"

    # load_local_snapshot omits snapshotOrigin when absent from JSON
    plain_snap = tmp_path / "plain_snap.json"
    save_local_snapshot(plain_snap, [r1], epoch=3, document_serial=9)
    _, plain_meta = load_local_snapshot(plain_snap)
    assert plain_meta == {"epoch": 3, "documentSerialNumber": 9}


def test_fl003_fl004_fl009_astra_edge_cases(tmp_path: Path) -> None:
    g1, g2 = str(uuid.uuid4()), str(uuid.uuid4())
    r1 = _box_rec(g1, (0, 0, 0), (1, 0.2, 3), layer="Parent::A3US", subsystem="", role="", category="")
    r2 = _box_rec(g2, (0, 5, 0), (1, 5.2, 3), layer="LayerB", subsystem="", role="", category="")
    live = _make_live_snapshot([r1, r2], doc_path=tmp_path / "m.3dm")

    # Overlapping layer selectors at same specificity must raise invalid_input
    with patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live):
        with pytest.raises(LiveBridgeError) as exc_dup:
            asyncio.run(
                run_classify_and_tag(
                    _fake_call_rhino_factory(live),
                    {
                        "dry_run": False,
                        "project_root": str(tmp_path),
                        "use_decision_provider": False,
                        "confirmations": [
                            {"layer": "Parent::A3US", "action": "override", "subsystem": "enclosure", "role": "wall"},
                            {"layer": "A3US", "action": "override", "subsystem": "structure", "role": "column"},
                        ],
                    },
                )
            )
    assert exc_dup.value.code == "invalid_input"

    # Partial-skip when provider is unconfigured: overridden cluster must NOT be stamped decision_provider_unconfigured
    with (
        patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live),
        patch("rook.reconcile.intake.create_decision_provider", return_value=None),
    ):
        res_ps = asyncio.run(
            run_classify_and_tag(
                _fake_call_rhino_factory(live),
                {
                    "dry_run": False,
                    "apply_auto_only": True,
                    "project_root": str(tmp_path),
                    "use_decision_provider": True,
                    "confirmations": [
                        {"layer": "LayerB", "action": "override", "subsystem": "structure", "role": "beam"},
                    ],
                },
            )
        )
    assert res_ps["data"]["committed_count"] == 1
    assert res_ps["data"]["committed_object_ids"] == [g2]
    assert len(res_ps["data"]["needs_confirmation"]) == 1
    assert res_ps["data"]["needs_confirmation"][0]["object_ids"] == [g1]
    assert res_ps["data"]["needs_confirmation"][0]["reason"] == "decision_provider_unconfigured"

    # override missing subsystem/role when run_result is None raises invalid_input
    with (
        patch("rook.reconcile.intake.capture_live_rhino_snapshot", return_value=live),
        patch("rook.reconcile.intake.create_decision_provider", return_value=None),
    ):
        with pytest.raises(LiveBridgeError) as exc_miss:
            asyncio.run(
                run_classify_and_tag(
                    _fake_call_rhino_factory(live),
                    {
                        "dry_run": False,
                        "project_root": str(tmp_path),
                        "use_decision_provider": True,
                        "confirmations": [
                            {"layer": "LayerB", "action": "override", "category": "StructuralFraming"},
                        ],
                    },
                )
            )
    assert exc_miss.value.code == "invalid_input"

    # Established reconcile_baseline (epoch=1, lastLineageSeq=0) must NOT be overwritten by initialize_baseline=True
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    c1 = str(uuid.uuid4())
    r_tagged = _box_rec(g1, (0, 0, 0), (1, 0.2, 3), cid=c1, layer="Parent::A3US", subsystem="enclosure", role="wall")
    save_local_snapshot(
        snap_path,
        [r_tagged],
        epoch=1,
        document_serial=101,
        host_generation_id="gen-w7a",
        last_lineage_seq=0,
        snapshot_origin="reconcile_baseline",
    )
    live_tagged = _make_live_snapshot([r_tagged], doc_path=tmp_path / "m.3dm")
    with patch("rook.reconcile.workflow.capture_live_rhino_snapshot", return_value=live_tagged):
        res_prot = asyncio.run(
            run_reconcile_changes(
                _fake_call_rhino_factory(live_tagged),
                {"dry_run": False, "initialize_baseline": True, "project_root": str(tmp_path), "use_decision_provider": False},
            )
        )
    assert res_prot["data"]["status"] == "reconciled"
    assert res_prot["data"]["epoch"] == 2
    _, m_after = load_local_snapshot(snap_path)
    assert m_after["epoch"] == 2 and m_after["snapshotOrigin"] == "reconcile_baseline"
