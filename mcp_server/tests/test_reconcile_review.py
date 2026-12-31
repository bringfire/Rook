"""Offline unit tests for Edge Case #3: Human Cognitive-Load review layer."""

from __future__ import annotations

import asyncio
import json
import math
from pathlib import Path
from typing import Any

import pytest

from rook import server
from rook.decisions.models import ConfirmationProposal
from rook.reconcile.live_bridge import LiveBridgeError, LiveSceneSnapshot
from rook.reconcile.models import CanonicalSnapshotRecord, ReconcileReport, ShapeMetrics, TagMutationItem
from rook.reconcile.review import (
    build_coordination_status,
    build_ghost_box_corners_m,
    build_overlay_payload,
    build_review_items,
    build_review_session,
    classify_risk_tier,
    meters_to_doc_units,
    render_review_diff_pngs,
    resolve_review_session_path,
    run_reconcile_review,
    save_review_session,
)
from rook.speckle.paths import SpecklePathError


def _uuid(n: int) -> str:
    return f"00000000-0000-4000-8000-{n:012d}"


def _make_record(
    guid: str,
    *,
    cid: str | None = None,
    bbox_min: tuple[float, float, float] = (0.0, 0.0, 0.0),
    bbox_max: tuple[float, float, float] = (1.0, 2.0, 3.0),
    role: str = "wall",
    subsystem: str = "enclosure",
    field_note: str | None = None,
    identity_source: str | None = None,
    bake_object_guid: str | None = None,
    extra_us: dict[str, str] | None = None,
) -> CanonicalSnapshotRecord:
    us = dict(extra_us or {})
    if field_note is not None:
        us["field_note"] = field_note
    if identity_source is not None:
        us["rook:identity_source"] = identity_source
    return CanonicalSnapshotRecord(
        canonical_id=cid or guid,
        rhino_object_guid=guid,
        geometry_type="Brep",
        layer_path="Walls",
        shape=ShapeMetrics(bbox_min=bbox_min, bbox_max=bbox_max),
        subsystem=subsystem,
        role=role,
        field_note=field_note,
        identity_source=identity_source,
        bake_object_guid=bake_object_guid,
        user_strings=us,
    )


def _make_fake_rhino(
    records: list[CanonicalSnapshotRecord],
    *,
    doc_sn: int = 101,
    host_gen: str = "gen-1",
    units: str = "meters",
    unit_scale: float = 1.0,
    lineage_seq: int = 5,
    locked_ids: set[str] | None = None,
    doc_path: str = "",
):
    calls: list[tuple[str, str, dict[str, Any] | None]] = []
    state = {
        "doc_sn": doc_sn,
        "host_gen": host_gen,
        "units": units,
        "lineage_seq": lineage_seq,
        "records": list(records),
        "locked_ids": set(locked_ids or ()),
        "overlay_active": False,
        "overlay_clears": 0,
        "overlay_shows": [],
        "selects": [],
        "writes": [],
        "doc_path": doc_path,
        # The view that the overlay route framed, in pixels; None: an older plug-in.
        "viewport_size": (900, 300),
        "overlay_error": None,
        "captures": [],
        "capture_error": None,
    }

    async def _call(endpoint: str, method: str = "GET", data: dict[str, Any] | None = None, **_kw: Any) -> dict[str, Any]:
        calls.append((method, endpoint, data))
        if endpoint == "/document":
            return {
                "success": True,
                "data": {
                    "documentSerialNumber": state["doc_sn"],
                    "hostGenerationId": state["host_gen"],
                    "units": state["units"],
                    "name": "TestModel.3dm",
                    "path": state["doc_path"],
                    "filePath": state["doc_path"],
                    "objectCount": len(state["records"]),
                },
            }
        if endpoint == "/session/lineage":
            return {
                "success": True,
                "data": {"frames": [], "latestSeq": state["lineage_seq"]},
            }
        if endpoint == "/objects":
            objs = []
            for rec in state["records"]:
                inv = 1.0 / unit_scale
                sh = rec.shape
                obj: dict[str, Any] = {
                    "id": rec.rhino_object_guid,
                    "type": rec.geometry_type,
                    "layer": rec.layer_path,
                    "mode": "locked" if rec.rhino_object_guid in state["locked_ids"] else "normal",
                    "locked": rec.rhino_object_guid in state["locked_ids"],
                    "userStrings": dict(rec.user_strings),
                }
                if sh is not None:
                    obj["bbox"] = {
                        "min": [c * inv for c in sh.bbox_min],
                        "max": [c * inv for c in sh.bbox_max],
                    }
                objs.append(obj)
            return {
                "success": True,
                "data": {"objects": objs, "totalCount": len(objs)},
            }
        if endpoint == "/select":
            state["selects"].append(data)
            return {"success": True, "data": {"selectedCount": len((data or {}).get("ids") or [])}}
        if endpoint == "/reconcile/overlay/show":
            state["overlay_active"] = True
            state["overlay_shows"].append(data)
            if state["overlay_error"]:
                return {"success": False, "data": state["overlay_error"]}
            shown: dict[str, Any] = {"active": True, "cameraFramed": True}
            if state["viewport_size"]:
                width, height = state["viewport_size"]
                shown["viewportSize"] = {"width": width, "height": height}
            return {"success": True, "data": shown}
        if endpoint == "/viewport":
            state["captures"].append(data)
            if state["capture_error"]:
                return {"success": False, "data": state["capture_error"]}
            return {"success": True, "data": {"filePath": "C:/captures/viewport_1.png"}}
        if endpoint == "/reconcile/overlay/clear":
            state["overlay_active"] = False
            state["overlay_clears"] += 1
            return {"success": True, "data": {"active": False}}
        if endpoint == "/usertext/object-set-batch":
            items = (data or {}).get("items") or []
            seen_ids: set[str] = set()
            for idx, item in enumerate(items):
                oid = item["id"]
                if oid in seen_ids:
                    return {
                        "success": False,
                        "data": {
                            "errorCode": "invalid_input",
                            "error": f"Duplicate object id in batch items[{idx}]",
                        },
                    }
                seen_ids.add(oid)
            state["writes"].append(data)
            committed = []
            skipped = []
            us_by_oid = {r.rhino_object_guid: dict(r.user_strings) for r in state["records"]}
            for item in items:
                oid = item["id"]
                if oid in state["locked_ids"]:
                    skipped.append(oid)
                else:
                    committed.append(oid)
                    cur_us = us_by_oid.get(oid, {})
                    for dk in item.get("deleteKeys") or ():
                        cur_us.pop(dk, None)
                    cur_us.update(item.get("userStrings") or {})
                    us_by_oid[oid] = cur_us
            if committed:
                state["lineage_seq"] += 1
                new_records = []
                for r in state["records"]:
                    if r.rhino_object_guid in us_by_oid and r.rhino_object_guid in committed:
                        new_records.append(
                            CanonicalSnapshotRecord(
                                canonical_id=us_by_oid[r.rhino_object_guid].get("rook:canonical_id", r.canonical_id),
                                rhino_object_guid=r.rhino_object_guid,
                                geometry_type=r.geometry_type,
                                layer_path=r.layer_path,
                                shape=r.shape,
                                subsystem=r.subsystem,
                                role=r.role,
                                field_note=us_by_oid[r.rhino_object_guid].get("field_note"),
                                identity_source=us_by_oid[r.rhino_object_guid].get("rook:identity_source", r.identity_source),
                                bake_object_guid=r.bake_object_guid,
                                user_strings=us_by_oid[r.rhino_object_guid],
                            )
                        )
                    else:
                        new_records.append(r)
                state["records"] = new_records
            return {
                "success": True,
                "data": {
                    "committedCount": len(committed),
                    "committedObjectIds": committed,
                    "skippedLockedIds": skipped,
                },
            }
        return {"success": True, "data": {}}

    return _call, state, calls


def _seed_session(
    tmp_path: Path,
    *,
    proposals: list[ConfirmationProposal],
    before_recs: list[CanonicalSnapshotRecord],
    after_recs: list[CanonicalSnapshotRecord],
    auto_claimed: set[str] | None = None,
    auto_mutations: list[TagMutationItem] | None = None,
    revit_datums: dict[str, float] | None = None,
    unit_scale: float = 1.0,
    units: str = "meters",
    doc_sn: int = 101,
    host_gen: str = "gen-1",
    lineage_seq: int = 5,
) -> tuple[Path, dict[str, Any]]:
    live = LiveSceneSnapshot(
        document_serial_number=doc_sn,
        host_generation_id=host_gen,
        document_name="TestModel.3dm",
        document_path=str(tmp_path / "TestModel.3dm"),
        units=units,
        unit_scale=unit_scale,
        records=list(after_recs),
        revit_datums=dict(revit_datums or {}),
    )
    before_by_cid = {r.canonical_id: r for r in before_recs}
    after_by_uid = {r.rhino_object_guid: r for r in after_recs}
    report = ReconcileReport()
    report.mutations = list(auto_mutations or ())
    items = build_review_items(
        proposals,
        before_by_cid=before_by_cid,
        after_by_uid=after_by_uid,
        live=live,
    )
    coord = build_coordination_status(
        live,
        baseline_source="local_snapshot",
        epoch=2,
        ready_for_publish=False,
    )
    snap_path = tmp_path / ".rook" / "last_reconcile_snapshot.json"
    session = build_review_session(
        live=live,
        items=items,
        report=report,
        before_by_cid=before_by_cid,
        after_by_uid=after_by_uid,
        already_claimed_before=set(auto_claimed or ()),
        clean_escape_uids=[],
        baseline_source="local_snapshot",
        snapshot_path=snap_path,
        next_epoch=2,
        latest_lineage_seq=lineage_seq,
        coordination_status=coord,
        provider_id="typesafe_jev",
        calibrated=True,
    )
    diff_warnings = render_review_diff_pngs(
        anchor_root=tmp_path,
        session_id=session["session_id"],
        items=items,
        before_by_cid=before_by_cid,
        after_by_uid=after_by_uid,
        revit_datums=revit_datums,
    )
    assert diff_warnings == []
    rev_path = tmp_path / ".rook" / "reconcile_review.json"
    save_review_session(rev_path, session, tmp_path)
    return rev_path, session


# 1. Risk-tier classification precedence
def test_classify_risk_tier_precedence():
    p_fn = ConfirmationProposal(
        after_uuid=_uuid(1),
        candidate_canonical_ids=(_uuid(10),),
        proposed_canonical_id=_uuid(10),
        selected_option="C1",
        probability=0.92,
        runner_up_margin=0.5,
        has_field_note_conflict=True,
        is_topology_change=True,
        reason="fn",
    )
    assert classify_risk_tier(p_fn) == "critical_field_note"

    p_topo = ConfirmationProposal(
        after_uuid=_uuid(2),
        candidate_canonical_ids=(_uuid(11),),
        proposed_canonical_id=_uuid(11),
        selected_option="C1",
        probability=0.90,
        runner_up_margin=0.4,
        has_field_note_conflict=False,
        is_topology_change=True,
        reason="topo",
    )
    assert classify_risk_tier(p_topo) == "topology_change"

    p_amb_esc = ConfirmationProposal(
        after_uuid=_uuid(3),
        candidate_canonical_ids=(_uuid(12), _uuid(13)),
        proposed_canonical_id=None,
        selected_option="ESCALATE",
        probability=0.55,
        runner_up_margin=0.05,
        has_field_note_conflict=False,
        is_topology_change=False,
        reason="amb",
    )
    assert classify_risk_tier(p_amb_esc) == "ambiguous_sibling"

    p_amb_margin = ConfirmationProposal(
        after_uuid=_uuid(4),
        candidate_canonical_ids=(_uuid(12), _uuid(13)),
        proposed_canonical_id=_uuid(12),
        selected_option="C1",
        probability=0.80,
        runner_up_margin=0.10,
        has_field_note_conflict=False,
        is_topology_change=False,
        reason="close margin",
    )
    assert classify_risk_tier(p_amb_margin) == "ambiguous_sibling"

    p_routine = ConfirmationProposal(
        after_uuid=_uuid(5),
        candidate_canonical_ids=(_uuid(14), _uuid(15)),
        proposed_canonical_id=_uuid(14),
        selected_option="C1",
        probability=0.86,
        runner_up_margin=0.42,
        has_field_note_conflict=False,
        is_topology_change=False,
        reason="routine low conf",
    )
    assert classify_risk_tier(p_routine) == "routine_proposal"


# 2 & 3. accept_routine strict gate + intra-batch collision + field_note choice required
def test_accept_routine_and_field_note_guards(tmp_path: Path):
    b_fn = _make_record(_uuid(100), cid=_uuid(100), field_note="Verify fire rating")
    b_r1 = _make_record(_uuid(101), cid=_uuid(101))
    b_r2 = _make_record(_uuid(102), cid=_uuid(102))

    a_fn = _make_record(_uuid(200), bbox_min=(0.1, 0.0, 0.0), bbox_max=(1.1, 2.0, 3.0))
    a_r1 = _make_record(_uuid(201))
    a_r2 = _make_record(_uuid(202))
    a_r3 = _make_record(_uuid(203))  # collides with a_r1 on b_r1!

    proposals = [
        ConfirmationProposal(
            after_uuid=a_fn.rhino_object_guid,
            candidate_canonical_ids=(b_fn.canonical_id,),
            proposed_canonical_id=b_fn.canonical_id,
            selected_option="C1",
            probability=0.92,
            runner_up_margin=0.5,
            has_field_note_conflict=True,
            is_topology_change=False,
            reason="fn conflict",
        ),
        ConfirmationProposal(
            after_uuid=a_r1.rhino_object_guid,
            candidate_canonical_ids=(b_r1.canonical_id,),
            proposed_canonical_id=b_r1.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.5,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine 1",
        ),
        ConfirmationProposal(
            after_uuid=a_r2.rhino_object_guid,
            candidate_canonical_ids=(b_r2.canonical_id,),
            proposed_canonical_id=b_r2.canonical_id,
            selected_option="C1",
            probability=0.87,
            runner_up_margin=0.5,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine 2",
        ),
        ConfirmationProposal(
            after_uuid=a_r3.rhino_object_guid,
            candidate_canonical_ids=(b_r1.canonical_id,),
            proposed_canonical_id=b_r1.canonical_id,
            selected_option="C1",
            probability=0.86,
            runner_up_margin=0.5,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine collision",
        ),
    ]

    _seed_session(
        tmp_path,
        proposals=proposals,
        before_recs=[b_fn, b_r1, b_r2],
        after_recs=[a_fn, a_r1, a_r2, a_r3],
    )
    call_rhino, state, _ = _make_fake_rhino([a_fn, a_r1, a_r2, a_r3])

    res = asyncio.run(
        run_reconcile_review(call_rhino, {"action": "accept_routine", "project_root": str(tmp_path)})
    )
    data = res["data"]
    assert data["accepted_item_ids"] == ["ITEM-2", "ITEM-3"]
    assert len(data["skipped_collisions"]) == 1
    assert data["skipped_collisions"][0]["item_id"] == "ITEM-4"
    # ITEM-1 (critical_field_note) MUST stay pending & auto-focused!
    assert data["next_pending_item_id"] == "ITEM-1"
    assert state["overlay_active"] is True
    assert state["selects"][-1]["clear"] is True  # verified exact SelectionHandler key

    # Resolving critical_field_note without explicit bool carry_field_note must fail closed
    with pytest.raises(LiveBridgeError) as exc:
        asyncio.run(
            run_reconcile_review(
                call_rhino,
                {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
            )
        )
    assert exc.value.code == "field_note_choice_required"


# 4. Global 1:1 collision against already-claimed auto-matched ID
def test_resolve_blocks_global_1to1_collision(tmp_path: Path):
    b1 = _make_record(_uuid(101), cid=_uuid(101))
    a1 = _make_record(_uuid(201))
    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b1.canonical_id,),
            proposed_canonical_id=b1.canonical_id,
            selected_option="C1",
            probability=0.80,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="collision test",
        )
    ]
    _seed_session(
        tmp_path,
        proposals=proposals,
        before_recs=[b1],
        after_recs=[a1],
        auto_claimed={b1.canonical_id},
    )
    call_rhino, _, _ = _make_fake_rhino([a1])

    with pytest.raises(LiveBridgeError) as exc:
        asyncio.run(
            run_reconcile_review(
                call_rhino,
                {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
            )
        )
    assert exc.value.code == "confirmation_collision"


# 5. Stale custody checks (lineage advance + silent bbox drift on commit)
def test_stale_custody_and_silent_drift_invalidation(tmp_path: Path):
    b1 = _make_record(_uuid(101), cid=_uuid(101))
    a1 = _make_record(_uuid(201))
    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b1.canonical_id,),
            proposed_canonical_id=b1.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine",
        )
    ]
    _seed_session(tmp_path, proposals=proposals, before_recs=[b1], after_recs=[a1], lineage_seq=5)
    call_rhino, state, _ = _make_fake_rhino([a1], lineage_seq=6)

    with pytest.raises(LiveBridgeError) as exc:
        asyncio.run(run_reconcile_review(call_rhino, {"action": "status", "project_root": str(tmp_path)}))
    assert exc.value.code == "review_session_stale"
    assert state["overlay_clears"] == 1

    # Reset lineage_seq back, resolve ITEM-1, then silently mutate bbox before commit
    state["lineage_seq"] = 5
    asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
        )
    )
    # Silent geometry edit (same doc_sn, host_gen, object count)
    state["records"] = [_make_record(_uuid(201), bbox_min=(0.5, 0.0, 0.0), bbox_max=(1.5, 2.0, 3.0))]
    with pytest.raises(LiveBridgeError) as exc2:
        asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))
    assert exc2.value.code == "review_session_stale"
    assert not state["writes"]


# 6. Unit conversion + axis-vector OBB vs AABB fallback
def test_units_and_obb_axis_vector_corners():
    # mm doc: 1.5 m -> 1500 mm
    assert meters_to_doc_units((1.5, -2.0, 0.25), 0.001) == pytest.approx([1500.0, -2000.0, 250.0])
    # ft doc: 0.3048 m -> 1.0 ft
    assert meters_to_doc_units((0.3048, 0.0, 0.0), 0.3048) == pytest.approx([1.0, 0.0, 0.0])
    # in doc: 0.0254 m -> 1.0 in
    assert meters_to_doc_units((0.0254, 0.0, 0.0), 0.0254) == pytest.approx([1.0, 0.0, 0.0])

    with pytest.raises(LiveBridgeError):
        meters_to_doc_units((1.0, 2.0, 3.0), 0.0)

    # Without axis vectors -> deterministic AABB corners
    aabb = build_ghost_box_corners_m((0.0, 0.0, 0.0), (2.0, 4.0, 6.0), obb_extents=(1.0, 2.0, 4.0))
    assert aabb[0] == (0.0, 0.0, 0.0)
    assert aabb[6] == (2.0, 4.0, 6.0)

    # With orthonormal axis vectors rotated 45 deg in XY -> exact oriented OBB
    s = math.sqrt(0.5)
    obb = build_ghost_box_corners_m(
        (-2.0, -2.0, 0.0),
        (2.0, 2.0, 2.0),
        obb_extents=(2.0, 1.0, 4.0),  # (dMin=Z, dMid, dMax)
        obb_primary_axis=(s, s, 0.0),
        obb_normal_axis=(0.0, 0.0, 1.0),
    )
    # Check edge lengths match dMax=4.0 (0->1) and dMid=1.0 (1->2) and dMin=2.0 (0->4)
    def _dist(p, q):
        return math.sqrt(sum((p[i] - q[i]) ** 2 for i in range(3)))

    assert _dist(obb[0], obb[1]) == pytest.approx(4.0, abs=1e-6)
    assert _dist(obb[1], obb[2]) == pytest.approx(1.0, abs=1e-6)
    assert _dist(obb[0], obb[4]) == pytest.approx(2.0, abs=1e-6)

    payload = build_overlay_payload(
        {
            "item_id": "ITEM-1",
            "after_bounds_m": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 1.0]},
            "proposed_canonical_id": _uuid(10),
            "candidates": [
                {
                    "label": "C1",
                    "canonical_id": _uuid(10),
                    "bbox_min_m": [0.5, 0.0, 0.0],
                    "bbox_max_m": [1.5, 1.0, 1.0],
                    "has_field_note": True,
                }
            ],
        },
        document_serial_number=42,
        unit_scale=0.001,
        frame_camera=True,
    )
    assert payload["boxes"][0]["corners"][0] == pytest.approx([500.0, 0.0, 0.0])
    assert any("[FIELD NOTE]" in b["text"] for b in payload["badges"])
    assert len(payload["lines"]) == 1


# 7. Path containment + unanchored explicit review_path rejection
def test_path_containment_and_unanchored_rejection(tmp_path: Path):
    with pytest.raises(SpecklePathError):
        resolve_review_session_path(review_path=str(tmp_path / "evil.json"))
    with pytest.raises(SpecklePathError):
        resolve_review_session_path(
            review_path=str(tmp_path.parent / "escape.json"),
            project_root=str(tmp_path),
        )


# 8 & 9. Auto-advance, GH2/Revit coordination_status, zero-LLM commit & all 3 field_note branches
def test_full_review_auto_advance_and_zero_llm_commit(tmp_path: Path):
    b_fn_carry = _make_record(_uuid(100), cid=_uuid(100), field_note="Keep this note")
    b_fn_strip = _make_record(_uuid(101), cid=_uuid(101), field_note="Old conflicting note")
    b_plain_note = _make_record(_uuid(102), cid=_uuid(102), field_note="Auto carry when absent")

    a1 = _make_record(
        _uuid(200),
        bake_object_guid=_uuid(900),
        identity_source="gh2_bake_slot",
    )
    a2 = _make_record(
        _uuid(201),
        field_note="Live note to strip",
        extra_us={"rook.provenance.v1": "{}"},
    )
    a3 = _make_record(_uuid(202))

    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b_fn_carry.canonical_id,),
            proposed_canonical_id=b_fn_carry.canonical_id,
            selected_option="C1",
            probability=0.90,
            runner_up_margin=0.4,
            has_field_note_conflict=True,
            is_topology_change=False,
            reason="fn carry",
        ),
        ConfirmationProposal(
            after_uuid=a2.rhino_object_guid,
            candidate_canonical_ids=(b_fn_strip.canonical_id,),
            proposed_canonical_id=b_fn_strip.canonical_id,
            selected_option="C1",
            probability=0.90,
            runner_up_margin=0.4,
            has_field_note_conflict=True,
            is_topology_change=False,
            reason="fn strip",
        ),
        ConfirmationProposal(
            after_uuid=a3.rhino_object_guid,
            candidate_canonical_ids=(b_plain_note.canonical_id,),
            proposed_canonical_id=b_plain_note.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine",
        ),
    ]

    rev_path, _ = _seed_session(
        tmp_path,
        proposals=proposals,
        before_recs=[b_fn_carry, b_fn_strip, b_plain_note],
        after_recs=[a1, a2, a3],
        revit_datums={"Level 1": 0.0, "Level 2": 3.5},
    )
    call_rhino, state, _ = _make_fake_rhino([a1, a2, a3])

    # Check coordination_status uses real GH2 markers & revit.has_datums
    st = asyncio.run(run_reconcile_review(call_rhino, {"action": "status", "project_root": str(tmp_path)}))["data"]
    assert st["coordination_status"]["gh2"] == {"tracked_object_count": 2, "status": "linked"}
    assert st["coordination_status"]["revit"] == {"has_datums": True, "datum_count": 2}
    assert all(i["diff_image_path"] and Path(i["diff_image_path"]).is_file() for i in st["items"])

    # Resolve ITEM-1 (carry_field_note=True) -> auto-advances to ITEM-2
    r1 = asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "carry_field_note": True, "project_root": str(tmp_path)},
        )
    )["data"]
    assert r1["focused_next"]["item_id"] == "ITEM-2"

    # Resolve ITEM-2 (carry_field_note=False) -> auto-advances to ITEM-3
    r2 = asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-2", "decision": "match", "candidate_label": "C1", "carry_field_note": False, "project_root": str(tmp_path)},
        )
    )["data"]
    assert r2["focused_next"]["item_id"] == "ITEM-3"

    # Resolve ITEM-3 (routine, carry_field_note omitted -> None) -> clears overlay & stops at ready_to_commit
    r3 = asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-3", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
        )
    )["data"]
    assert r3["status"] == "ready_to_commit"
    assert r3["ready_to_commit"] is True
    assert state["overlay_active"] is False
    assert rev_path.is_file()

    # Commit (zero LLM calls, verifies all 3 field_note branches)
    c_res = asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))["data"]
    assert c_res["zero_llm_commit"] is True
    assert c_res["status"] == "reconciled"
    assert c_res["speckle_handoff"]["ready_for_publish"] is True
    assert not rev_path.is_file()
    assert (tmp_path / ".rook" / "last_reconcile_snapshot.json").is_file()

    written_items = {it["id"]: it for it in state["writes"][0]["items"]}
    assert written_items[a1.rhino_object_guid]["userStrings"]["field_note"] == "Keep this note"
    assert "field_note" in (written_items[a2.rhino_object_guid].get("deleteKeys") or [])
    assert written_items[a3.rhino_object_guid]["userStrings"]["field_note"] == "Auto carry when absent"


# 10. readonly profile hard-blocks rook_reconcile_review
def test_readonly_blocks_rook_reconcile_review(monkeypatch):
    monkeypatch.setenv("ROOK_MCP_TOOL_PROFILE", "readonly")
    result = asyncio.run(server.call_tool("rook_reconcile_review", {"action": "status"}))
    text = result[0].text
    assert text.startswith("Error: ")
    payload = json.loads(text[len("Error: "):])
    assert payload["code"] == "tool_profile_blocked"
    assert payload["tool"] == "rook_reconcile_review"


# 11. Astra P0 regression: clean_escape_uids already in auto_mutations must NOT duplicate batch IDs
def test_commit_deduplicates_clean_escape_uids_in_auto_mutations(tmp_path: Path):
    b1 = _make_record(_uuid(101), cid=_uuid(101))
    a1 = _make_record(_uuid(201))
    a_esc = _make_record(_uuid(202))
    esc_cid = _uuid(902)
    auto_mut = TagMutationItem(
        object_id=a_esc.rhino_object_guid,
        user_strings={
            "rook:canonical_id": esc_cid,
            "rook:identity_source": "new_mint",
            "rook:identity_epoch": "2",
        },
    )
    live = LiveSceneSnapshot(
        document_serial_number=101,
        host_generation_id="gen-1",
        document_name="TestModel.3dm",
        document_path=str(tmp_path / "TestModel.3dm"),
        units="meters",
        unit_scale=1.0,
        records=[a1, a_esc],
    )
    report = ReconcileReport()
    report.mutations = [auto_mut]
    report.counts_by_source["new_mint"] = 1
    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b1.canonical_id,),
            proposed_canonical_id=b1.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine",
        )
    ]
    items = build_review_items(
        proposals,
        before_by_cid={b1.canonical_id: b1},
        after_by_uid={a1.rhino_object_guid: a1, a_esc.rhino_object_guid: a_esc},
        live=live,
    )
    session = build_review_session(
        live=live,
        items=items,
        report=report,
        before_by_cid={b1.canonical_id: b1},
        after_by_uid={a1.rhino_object_guid: a1, a_esc.rhino_object_guid: a_esc},
        already_claimed_before=set(),
        clean_escape_uids=[a_esc.rhino_object_guid],
        baseline_source="local_snapshot",
        snapshot_path=tmp_path / ".rook" / "last_reconcile_snapshot.json",
        next_epoch=2,
        latest_lineage_seq=5,
        coordination_status={},
        provider_id="typesafe_jev",
        calibrated=True,
    )
    save_review_session(tmp_path / ".rook" / "reconcile_review.json", session, tmp_path)
    call_rhino, state, _ = _make_fake_rhino([a1, a_esc])

    asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
        )
    )
    c_res = asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))["data"]
    assert c_res["summary"]["committed_count"] == 2
    assert c_res["auto_reconciled"]["counts_by_source"]["new_mint"] == 1
    assert c_res["added_removed"]["new_elements"][0]["canonical_id"] == esc_cid
    ids_written = [it["id"] for it in state["writes"][0]["items"]]
    assert len(ids_written) == len(set(ids_written)) == 2


# 12. Astra P1 regression: partial commit (apply_auto_only=True) stays resumable
def test_partial_commit_is_resumable_to_final_commit(tmp_path: Path):
    b1 = _make_record(_uuid(101), cid=_uuid(101))
    b2 = _make_record(_uuid(102), cid=_uuid(102))
    a1 = _make_record(_uuid(201))
    a2 = _make_record(_uuid(202))
    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b1.canonical_id,),
            proposed_canonical_id=b1.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine 1",
        ),
        ConfirmationProposal(
            after_uuid=a2.rhino_object_guid,
            candidate_canonical_ids=(b2.canonical_id,),
            proposed_canonical_id=b2.canonical_id,
            selected_option="C1",
            probability=0.87,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="routine 2",
        ),
    ]
    rev_path, _ = _seed_session(tmp_path, proposals=proposals, before_recs=[b1, b2], after_recs=[a1, a2])
    call_rhino, state, _ = _make_fake_rhino([a1, a2])

    # Resolve only ITEM-1, partial commit
    asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
        )
    )
    p_res = asyncio.run(
        run_reconcile_review(call_rhino, {"action": "commit", "apply_auto_only": True, "project_root": str(tmp_path)})
    )["data"]
    assert p_res["status"] == "needs_confirmation"
    assert p_res["summary"]["committed_count"] == 1
    assert rev_path.is_file()

    # Now resolve ITEM-2 and finish final commit without stale errors or replaying ITEM-1!
    asyncio.run(
        run_reconcile_review(
            call_rhino,
            {"action": "resolve", "item_id": "ITEM-2", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)},
        )
    )
    f_res = asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))["data"]
    assert f_res["status"] == "reconciled"
    assert f_res["summary"]["committed_count"] == 1
    assert f_res["speckle_handoff"]["ready_for_publish"] is True
    assert not rev_path.is_file()


# 13. Astra P2 regression: allow_arbitrary_before=True preserves field_note & derived_from
def test_allow_arbitrary_before_preserves_field_note_and_derived_from(tmp_path: Path):
    b_short = _make_record(_uuid(101), cid=_uuid(101))
    b_arb = CanonicalSnapshotRecord(
        canonical_id=_uuid(199),
        rhino_object_guid=_uuid(199),
        geometry_type="Brep",
        layer_path="Walls",
        shape=ShapeMetrics(bbox_min=(10.0, 0.0, 0.0), bbox_max=(11.0, 2.0, 3.0)),
        field_note="Arbitrary target note",
        derived_from=(_uuid(888),),
        user_strings={"field_note": "Arbitrary target note"},
    )
    a1 = _make_record(_uuid(201))
    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b_short.canonical_id,),
            proposed_canonical_id=b_short.canonical_id,
            selected_option="C1",
            probability=0.80,
            runner_up_margin=0.3,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="arb test",
        )
    ]
    _seed_session(tmp_path, proposals=proposals, before_recs=[b_short, b_arb], after_recs=[a1])
    call_rhino, state, _ = _make_fake_rhino([a1])

    # Must demand carry_field_note when matching arbitrary prior carrying a note
    with pytest.raises(LiveBridgeError) as exc:
        asyncio.run(
            run_reconcile_review(
                call_rhino,
                {
                    "action": "resolve",
                    "item_id": "ITEM-1",
                    "decision": "match",
                    "before_canonical_id": b_arb.canonical_id,
                    "allow_arbitrary_before": True,
                    "project_root": str(tmp_path),
                },
            )
        )
    assert exc.value.code == "field_note_choice_required"

    asyncio.run(
        run_reconcile_review(
            call_rhino,
            {
                "action": "resolve",
                "item_id": "ITEM-1",
                "decision": "match",
                "before_canonical_id": b_arb.canonical_id,
                "allow_arbitrary_before": True,
                "carry_field_note": True,
                "project_root": str(tmp_path),
            },
        )
    )
    asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))
    written_us = state["writes"][0]["items"][0]["userStrings"]
    assert written_us["field_note"] == "Arbitrary target note"
    assert _uuid(888) in written_us["rook:derived_from"]


# 14. Astra Round 2 regression: locked match + new_element unlock-and-retry commit + block re-resolve
def test_locked_human_items_unlock_retry_commit_no_duplicates(tmp_path: Path):
    b1 = _make_record(_uuid(101), cid=_uuid(101))
    b2 = _make_record(_uuid(102), cid=_uuid(102))
    a1 = _make_record(_uuid(201))  # locked match
    a2 = _make_record(_uuid(202))  # locked new_element
    a3 = _make_record(_uuid(203))  # unlocked match (commits first)
    b3 = _make_record(_uuid(103), cid=_uuid(103))

    proposals = [
        ConfirmationProposal(
            after_uuid=a1.rhino_object_guid,
            candidate_canonical_ids=(b1.canonical_id,),
            proposed_canonical_id=b1.canonical_id,
            selected_option="C1",
            probability=0.88,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="locked match",
        ),
        ConfirmationProposal(
            after_uuid=a2.rhino_object_guid,
            candidate_canonical_ids=(b2.canonical_id,),
            proposed_canonical_id=b2.canonical_id,
            selected_option="C1",
            probability=0.85,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="locked new_element",
        ),
        ConfirmationProposal(
            after_uuid=a3.rhino_object_guid,
            candidate_canonical_ids=(b3.canonical_id,),
            proposed_canonical_id=b3.canonical_id,
            selected_option="C1",
            probability=0.87,
            runner_up_margin=0.4,
            has_field_note_conflict=False,
            is_topology_change=False,
            reason="unlocked match",
        ),
    ]
    rev_path, _ = _seed_session(tmp_path, proposals=proposals, before_recs=[b1, b2, b3], after_recs=[a1, a2, a3])
    call_rhino, state, _ = _make_fake_rhino([a1, a2, a3], locked_ids={a1.rhino_object_guid, a2.rhino_object_guid})

    asyncio.run(run_reconcile_review(call_rhino, {"action": "resolve", "item_id": "ITEM-1", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)}))
    asyncio.run(run_reconcile_review(call_rhino, {"action": "resolve", "item_id": "ITEM-2", "decision": "new_element", "project_root": str(tmp_path)}))
    asyncio.run(run_reconcile_review(call_rhino, {"action": "resolve", "item_id": "ITEM-3", "decision": "match", "candidate_label": "C1", "project_root": str(tmp_path)}))

    # First commit: a3 commits, a1 & a2 skipped as locked
    c1 = asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))["data"]
    assert c1["status"] == "needs_confirmation"
    assert c1["summary"]["committed_count"] == 1
    assert c1["summary"]["skipped_locked_count"] == 2
    assert rev_path.is_file()

    # Re-resolving already-committed ITEM-3 must fail closed
    with pytest.raises(LiveBridgeError) as exc:
        asyncio.run(run_reconcile_review(call_rhino, {"action": "resolve", "item_id": "ITEM-3", "decision": "skip", "project_root": str(tmp_path)}))
    assert exc.value.code == "invalid_input"

    # Unlock a1 & a2, retry commit -> MUST succeed with NO duplicate IDs, exact counts, and reason=="human_new_element"
    state["locked_ids"].clear()
    c2 = asyncio.run(run_reconcile_review(call_rhino, {"action": "commit", "project_root": str(tmp_path)}))["data"]
    assert c2["status"] == "reconciled"
    assert c2["summary"]["committed_count"] == 2
    assert c2["auto_reconciled"]["counts_by_source"]["human_confirmed"] == 2
    assert c2["auto_reconciled"]["counts_by_source"]["new_mint"] == 1
    assert c2["added_removed"]["new_elements"][0]["reason"] == "human_new_element"
    assert c2["speckle_handoff"]["ready_for_publish"] is True
    assert not rev_path.is_file()


def test_wave5a_dense_overlay_framing_and_badge_declutter() -> None:
    from rook.reconcile.review import build_overlay_payload_with_meta

    c1_id = _uuid(10)
    c2_id = _uuid(11)
    # 1. T1 on Level_05, C1* at 3.29m (field note), C2 at 12.92m on Level_02 -> C2 omitted from 3D
    item_far = {
        "item_id": "ITEM-1",
        "after_bounds_m": {"min": [0.0, 0.0, 15.0], "max": [1.0, 0.3, 18.0]},
        "proposed_canonical_id": c1_id,
        "candidates": [
            {
                "label": "C1",
                "canonical_id": c1_id,
                "bbox_min_m": [3.29, 0.0, 15.0],
                "bbox_max_m": [4.29, 0.3, 18.0],
                "has_field_note": True,
            },
            {
                "label": "C2",
                "canonical_id": c2_id,
                "bbox_min_m": [0.0, 0.0, 2.08],
                "bbox_max_m": [1.0, 0.3, 5.08],
                "has_field_note": False,
            },
        ],
    }
    payload, omitted = build_overlay_payload_with_meta(
        item_far,
        document_serial_number=42,
        unit_scale=0.001,
        frame_camera=True,
    )
    assert len(payload["boxes"]) == 1
    assert payload["boxes"][0]["label"] == "C1"
    assert len(omitted) == 1 and omitted[0]["label"] == "C2" and omitted[0]["dist_m"] == pytest.approx(12.92, abs=0.05)
    texts = [b["text"] for b in payload["badges"]]
    assert any("T1 (ITEM-1) (+1 far)" in t for t in texts)
    assert any("C1* [FIELD NOTE]" in t for t in texts)
    assert any("Δ 3.29m" in t for t in texts)
    assert not any("12.92" in t for t in texts)

    # 2. Short shift (<0.50m): line kept, Δ pill suppressed
    item_short = {
        "item_id": "ITEM-2",
        "after_bounds_m": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 1.0]},
        "proposed_canonical_id": c1_id,
        "candidates": [
            {
                "label": "C1",
                "canonical_id": c1_id,
                "bbox_min_m": [0.30, 0.0, 0.0],
                "bbox_max_m": [1.30, 1.0, 1.0],
                "has_field_note": False,
            }
        ],
    }
    p_short, o_short = build_overlay_payload_with_meta(item_short, document_serial_number=42, unit_scale=0.001)
    assert len(o_short) == 0
    assert len(p_short["lines"]) == 1
    assert not any("Δ" in b["text"] for b in p_short["badges"])

    # 3. Single primary candidate far away (10.0m) -> NEVER omitted
    item_primary_far = {
        "item_id": "ITEM-3",
        "after_bounds_m": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 1.0]},
        "proposed_canonical_id": c1_id,
        "candidates": [
            {
                "label": "C1",
                "canonical_id": c1_id,
                "bbox_min_m": [10.0, 0.0, 0.0],
                "bbox_max_m": [11.0, 1.0, 1.0],
                "has_field_note": False,
            }
        ],
    }
    p_pf, o_pf = build_overlay_payload_with_meta(item_primary_far, document_serial_number=42, unit_scale=0.001)
    assert len(o_pf) == 0 and len(p_pf["boxes"]) == 1
    assert any("Δ 10.00m" in b["text"] for b in p_pf["badges"])

    # 4. Local secondary candidate (2.5m <= 5.0m) -> box & line kept, secondary Δ pill suppressed
    item_sec_local = {
        "item_id": "ITEM-4",
        "after_bounds_m": {"min": [0.0, 0.0, 0.0], "max": [1.0, 1.0, 1.0]},
        "proposed_canonical_id": c1_id,
        "candidates": [
            {"label": "C1", "canonical_id": c1_id, "bbox_min_m": [1.0, 0.0, 0.0], "bbox_max_m": [2.0, 1.0, 1.0]},
            {"label": "C2", "canonical_id": c2_id, "bbox_min_m": [2.5, 0.0, 0.0], "bbox_max_m": [3.5, 1.0, 1.0]},
        ],
    }
    p_sl, o_sl = build_overlay_payload_with_meta(item_sec_local, document_serial_number=42, unit_scale=0.001)
    assert len(o_sl) == 0 and len(p_sl["boxes"]) == 2 and len(p_sl["lines"]) == 2
    delta_badges = [b["text"] for b in p_sl["badges"] if "Δ" in b["text"]]
    assert delta_badges == ["Δ 1.00m"]

    # 5. Real Nordic EC_Split_Wall size (6.54 x 0.05 x 1.61 m, diag=6.73m) with C2 at 12.92m -> 10.0m cap omits C2
    item_nordic_wall = {
        "item_id": "ITEM-1",
        "after_bounds_m": {"min": [0.0, 0.0, 15.0], "max": [6.54, 0.05, 16.61]},
        "proposed_canonical_id": c1_id,
        "candidates": [
            {"label": "C1", "canonical_id": c1_id, "bbox_min_m": [3.29, 0.0, 15.0], "bbox_max_m": [9.83, 0.05, 16.61], "has_field_note": True},
            {"label": "C2", "canonical_id": c2_id, "bbox_min_m": [0.0, 0.0, 2.08], "bbox_max_m": [6.54, 0.05, 3.69], "has_field_note": False},
        ],
    }
    p_nw, o_nw = build_overlay_payload_with_meta(item_nordic_wall, document_serial_number=42, unit_scale=0.001)
    assert len(p_nw["boxes"]) == 1 and len(o_nw) == 1 and o_nw[0]["label"] == "C2"
    assert any("(+1 far)" in b["text"] for b in p_nw["badges"])


# Picture of a focused item: Rhino fills a picture of another shape than the viewport by its
# shorter side, so a picture without a size (800 x 600) cuts off what the overlay framed.
def _focus_with_picture(tmp_path: Path, **rhino: Any) -> tuple[dict[str, Any], dict[str, Any]]:
    before = _make_record(_uuid(100), cid=_uuid(100))
    after = _make_record(_uuid(200))
    _seed_session(
        tmp_path,
        proposals=[
            ConfirmationProposal(
                after_uuid=after.rhino_object_guid,
                candidate_canonical_ids=(before.canonical_id,),
                proposed_canonical_id=before.canonical_id,
                selected_option="C1",
                probability=0.60,
                runner_up_margin=0.1,
                has_field_note_conflict=False,
                is_topology_change=False,
                reason="low margin",
            )
        ],
        before_recs=[before],
        after_recs=[after],
    )
    call_rhino, state, _calls = _make_fake_rhino([after])
    state.update(rhino)
    result = asyncio.run(
        run_reconcile_review(
            call_rhino,
            {
                "action": "focus",
                "after_uuid": after.rhino_object_guid,
                "capture_viewport": True,
                "project_root": str(tmp_path),
            },
        )
    )
    return result["data"]["focused"], state


@pytest.mark.parametrize(
    ("viewport", "picture"),
    [
        ((900, 300), (900, 300)),
        ((300, 900), (300, 900)),
        # /viewport takes 100 to 4000 pixels a side.
        ((5120, 1440), (4000, 1125)),
        ((1440, 5120), (1125, 4000)),
        ((600, 40), (1500, 100)),
    ],
)
def test_review_picture_has_the_shape_of_the_viewport(
    tmp_path: Path, viewport: tuple[int, int], picture: tuple[int, int]
) -> None:
    focused, state = _focus_with_picture(tmp_path, viewport_size=viewport)
    (asked,) = state["captures"]
    assert (asked.get("width"), asked.get("height")) == picture
    # It would replace the framing of the review.
    assert not asked.get("zoomExtents")
    assert focused["viewport_image_path"] == "C:/captures/viewport_1.png"
    assert focused["viewport_image_error"] is None


@pytest.mark.parametrize(
    ("rhino", "cause", "next_call", "captures"),
    [
        ({"viewport_size": None}, "did not report the size", "Update Rook", 0),
        # The active view of a minimized Rhino, for example.
        ({"viewport_size": (0, 0)}, "0 x 0", "action='focus' again", 0),
        ({"viewport_size": (8000, 60)}, "8000 x 60", "action='focus' again", 0),
        ({"overlay_error": "No active Rhino document available"}, "No active Rhino document", "action='focus' again", 0),
        ({"capture_error": "Rhino is minimized. Restore it"}, "Rhino is minimized. Restore it", "action='focus' again", 1),
    ],
)
def test_review_says_why_there_is_no_picture(
    tmp_path: Path, rhino: dict[str, Any], cause: str, next_call: str, captures: int
) -> None:
    focused, state = _focus_with_picture(tmp_path, **rhino)
    assert focused["viewport_image_path"] is None
    assert cause in focused["viewport_image_error"]
    assert next_call in focused["viewport_image_error"]
    assert len(state["captures"]) == captures
